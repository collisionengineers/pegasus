using Microsoft.Extensions.Logging;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Glass;

/// <summary>
/// The vehicle picker for an unknown plate or a sole candidate whose type
/// number differs from the lookup. The launch stops before anything is made at
/// Glass's and the session waits, Active and holding the account
/// (<see cref="GlassVehiclePick.AwaitsVehiclePick"/>); the window reads
/// Glass's search tree for the Engineer's filters, and the pick, or a blank
/// vehicle, hands the session back to the launch as Prepared.
/// </summary>
public sealed partial class GlassRepairEstimateGateway
{
    /// <summary>
    /// The earliest plate year the picker offers; the latest is the current year.
    /// Glass's year list starts at 1999 and its tree answers nothing earlier, while
    /// it answers for the current year beyond its list (lead's live read, 10 December 2026).
    /// </summary>
    private const int EarliestPlateYear = 1999;

    public async Task<GlassVehiclePicker?> ReadVehiclePickerAsync(
        ActionActor actor, Guid sessionId, GlassTreeQuery? query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        RequireStaff(actor);
        var material = await store.GetAsync(sessionId, cancellationToken);
        if (material is null)
        {
            return null;
        }
        var session = material.Session;
        GlassRepairEstimateSessionPolicy.RequireActor(actor, session);
        var provider = Unprotect(material.ProtectedProviderState);
        if (!provider.AwaitingPick || !GlassVehiclePick.AwaitsVehiclePick(session))
        {
            return null;
        }

        var credential = await AccountForAsync(actor, session, cancellationToken);
        try
        {
            return (await TreeReadAsync(session, provider, credential, query, cancellationToken)).Picker;
        }
        catch (Exception failure)
            when (failure is GlassMvaStageException || IsTransportFailure(failure, cancellationToken))
        {
            await SettleTreeFailureAsync(session, provider, material.CallbackDigest, failure);
            return null;
        }
    }

    public async Task<GlassRepairEstimateStep> PrepareVehiclePickAsync(
        GlassVehiclePickRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Query);
        RequireStaff(request.Actor);
        // The claim is made against the version the picker was read at, so a
        // second answer (a double submit, or Blank racing a row) finds the
        // session moved on and makes nothing.
        var material = await RequireSessionAsync(request.SessionId, request.ExpectedVersion, cancellationToken);
        var session = material.Session;
        GlassRepairEstimateSessionPolicy.RequireActor(request.Actor, session);
        var provider = Unprotect(material.ProtectedProviderState);
        if (!provider.AwaitingPick || !GlassVehiclePick.AwaitsVehiclePick(session))
        {
            throw new GlassRepairEstimateRefusalException(
                "This Glass's session is not waiting for its vehicle to be chosen.");
        }

        // Edit authority is proved by the Case version and lease the session
        // recorded, as its import does, before Glass's is asked or anything is
        // claimed: a picker left open after the lease lapsed or was taken over,
        // or after the Case moved on, makes nothing. A press records fresh
        // authority and comes back to the picker.
        var facts = await caseAuthority.RequireEditAuthorityAsync(
            request.Actor, session.CaseId, provider.CaseVersion, provider.LeaseToken, session.Work, cancellationToken);
        GlassRepairEstimateSessionPolicy.RequireWork(session.WorkId, facts.WorkId);
        (provider.Registration, provider.MileageMiles) = GlassRepairEstimateSessionPolicy.RequireUnchangedVehicle(
            provider.Registration, provider.MileageMiles, provider.Placeholder,
            vehicleRecorded: provider.MvaVehicleId is not null, facts.Registration, facts.MileageMiles);
        var credential = await AccountForAsync(request.Actor, session, cancellationToken);
        GlassVehicleChoice? choice = null;
        if (!request.Blank)
        {
            // The row is Glass's, not the page's: the tree is read again for
            // the pick's own filters and must list the type number once.
            GlassVehiclePicker picker;
            IReadOnlyList<GlassTreeRow> rows;
            try
            {
                (picker, rows) = await TreeReadAsync(session, provider, credential, request.Query, cancellationToken);
            }
            catch (Exception failure)
                when (failure is GlassMvaStageException || IsTransportFailure(failure, cancellationToken))
            {
                return new(
                    await SettleTreeFailureAsync(session, provider, material.CallbackDigest, failure) ?? session,
                    GlassRepairEstimateContinuation.None);
            }
            var row = picker.Answer == GlassTreeAnswer.List
                ? GlassVehiclePick.PickedRow(rows, request.NatCode!)
                : null;
            if (row is null)
            {
                // Glass's does not list the chosen vehicle for these choices:
                // nothing is claimed and the picker reads Glass's again.
                return new(session, GlassRepairEstimateContinuation.None);
            }

            provider.PickTypeId = row.TypeId;
            provider.NatCode = row.NatCode;
            choice = new GlassVehicleChoice(provider.Registration, row.NatCode, row.TypeId, picker.Query);
        }

        // Either way the vehicle has no plate of its own and is proved as a
        // placeholder is; a row's type number is known from the start, so the
        // launch never searches the plate again. Prepared is the truth: the
        // plate search and the tree reads made nothing at Glass's.
        provider.Placeholder = true;
        provider.AwaitingPick = false;
        var next = session with { State = GlassRepairEstimateSessionState.Prepared, FailureCode = null };
        await store.SavePickAsync(
            new(next, Protect(provider), material.CallbackDigest, null),
            session.Version,
            choice,
            session.PegasusUserId,
            cancellationToken);
        LogState(logger, session.Id, session.CaseId, session.Version + 1, next.State, null);
        LogVehiclePicked(logger, session.Id, session.CaseId, choice?.NatCode ?? "blank");
        return new(
            next with { Version = session.Version + 1 },
            next.Build is { Running: true }
                ? GlassRepairEstimateContinuation.Build
                : GlassRepairEstimateContinuation.Launch);
    }

    /// <summary>
    /// A read of the tree for a waiting session, with a copy of its cookies:
    /// nothing is written when it succeeds. Glass's own session may have ended
    /// since the launch, so a refused read signs in again, in memory only, and
    /// reads once more.
    /// </summary>
    private async Task<(GlassVehiclePicker Picker, IReadOnlyList<GlassTreeRow> Rows)> TreeReadAsync(
        GlassRepairEstimateSession session, ProviderState provider, GlassLogin credential,
        GlassTreeQuery? query, CancellationToken cancellationToken)
    {
        // The current Case selects the tree, never a posted filter. If the
        // type changed to one without a picker, no old row may create a vehicle.
        var facts = await caseAuthority.ReadVehicleFactsAsync(session.CaseId, session.WorkId, provider.Registration, cancellationToken);
        var vehicleType = GlassVehiclePick.VehicleTypeFor(facts.VehicleType, provider.CandidateMismatch)
            ?? throw new GlassMvaStageException(GlassFailure.TreeRequest, detail: "vehicle_type=unsupported");
        var cookies = new Dictionary<string, string>(provider.Cookies, StringComparer.Ordinal);
        var client = NewClient(cookies);
        try
        {
            return await PickerAsync(client, session, provider, facts, vehicleType, query, cancellationToken);
        }
        catch (GlassMvaStageException refused) when (refused.FailureCode == GlassFailure.TreeRequest)
        {
            cookies.Clear();
            await StageAsync(session, "SignIn", () => client.SignInAsync(
                credential.Username, credential.Password, cancellationToken));
            return await PickerAsync(client, session, provider, facts, vehicleType, query, cancellationToken);
        }
    }

    /// <summary>
    /// Fails a waiting session whose tree cannot be read, and frees
    /// the account, only while it still waits at the version that was read: a
    /// read racing an accepted pick writes nothing.
    /// </summary>
    private async Task<GlassRepairEstimateSession?> SettleTreeFailureAsync(
        GlassRepairEstimateSession session, ProviderState provider, string digest, Exception failure)
    {
        var stopped = failure as GlassMvaStageException;
        provider.AwaitingPick = false;
        try
        {
            return await SettleAsync(
                session,
                new GlassMvaStageException(
                    stopped?.FailureCode ?? GlassFailure.TreeRequest, outcomeUnknown: false, stopped?.Detail),
                provider, digest, null, CancellationToken.None);
        }
        catch (GlassRepairEstimateSessionConflictException lost)
            when (lost.Conflict == GlassRepairEstimateSessionConflict.Version)
        {
            return null;
        }
    }

    /// <summary>
    /// The picker for the filters asked, or, with none, for the Case: its kept
    /// vehicle's filters for the same registration and tree, otherwise its
    /// own facts. Each filter is tagged where its value is the one the Case's
    /// facts give.
    /// </summary>
    private async Task<(GlassVehiclePicker Picker, IReadOnlyList<GlassTreeRow> Rows)> PickerAsync(
        GlassMvaClient client, GlassRepairEstimateSession session, ProviderState provider,
        GlassVehicleFacts facts, string vehicleType, GlassTreeQuery? asked, CancellationToken cancellationToken)
    {
        var kept = GlassVehiclePick.KeptFor(facts, provider.CandidateMismatch);
        var plate = GlassVehiclePick.PlateDate(facts.Year, facts.FirstUsedOn);
        var preset = asked ?? kept?.Query;
        var query = (preset ?? new GlassTreeQuery(
                null, plate.Year, plate.Month, null, null, null, null, null, null, null))
            with { VehicleType = vehicleType };

        var years = PlateYears();
        query = query with
        {
            PlateYear = query.PlateYear is { } year && years.Any(option => option.Key == Key(year)) ? year : null,
            PlateMonth = query.PlateMonth is >= 1 and <= 12 ? query.PlateMonth : null,
        };

        var bare = query with { Make = null, Model = null, BodyType = null, Doors = null, Fuel = null, Transmission = null, EngineSize = null };
        var makes = await client.TreeOptionsAsync(GlassMvaClient.TreeField.Make, bare, cancellationToken);
        var caseMake = GlassVehiclePick.MatchMake(makes, facts.Make)?.Key;
        query = query with { Make = GlassVehiclePick.Offered(makes, preset is null ? caseMake : query.Make) };

        IReadOnlyList<GlassTreeOption> models = [];
        string? caseModel = null;
        if (query.Make is not null)
        {
            models = await client.TreeOptionsAsync(GlassMvaClient.TreeField.Model, bare with { Make = query.Make }, cancellationToken);
            caseModel = GlassVehiclePick.MatchModel(models, facts.Model)?.Key;
        }
        query = query with { Model = GlassVehiclePick.Offered(models, preset is null ? caseModel : query.Model) };

        IReadOnlyList<GlassTreeOption> bodies = [], doors = [], fuels = [], transmissions = [], engines = [];
        if (query.Make is not null)
        {
            var model = bare with { Make = query.Make, Model = query.Model };
            if (GlassVehiclePick.OffersBodyAndDoors(vehicleType))
            {
                bodies = await client.TreeOptionsAsync(GlassMvaClient.TreeField.BodyType, model, cancellationToken);
                doors = await client.TreeOptionsAsync(GlassMvaClient.TreeField.Doors, model, cancellationToken);
            }
            fuels = await client.TreeOptionsAsync(GlassMvaClient.TreeField.Fuel, model, cancellationToken);
            transmissions = await client.TreeOptionsAsync(GlassMvaClient.TreeField.Transmission, model, cancellationToken);
            engines = await client.TreeOptionsAsync(GlassMvaClient.TreeField.EngineSize, model, cancellationToken);
        }
        var caseBody = GlassVehiclePick.MatchWords(bodies, facts.BodyType)?.Key;
        var caseFuel = GlassVehiclePick.MatchWords(fuels, facts.Fuel)?.Key;
        var caseTransmission = GlassVehiclePick.MatchWords(transmissions, facts.Transmission)?.Key;
        query = query with
        {
            BodyType = GlassVehiclePick.Offered(bodies, preset is null ? caseBody : query.BodyType),
            Doors = GlassVehiclePick.Offered(doors, query.Doors),
            Fuel = GlassVehiclePick.Offered(fuels, preset is null ? caseFuel : query.Fuel),
            Transmission = GlassVehiclePick.Offered(transmissions, preset is null ? caseTransmission : query.Transmission),
            // The engine is never preset: DVLA's and Glass's sizes differ (operator, 10 December 2026).
            EngineSize = GlassVehiclePick.Offered(engines, query.EngineSize),
        };

        // Use the same offered choices for the decision and the window.
        var body = Filter(bodies, query.BodyType, caseBody);
        var door = Filter(doors, query.Doors, null);
        var fuel = Filter(fuels, query.Fuel, caseFuel);
        var transmission = Filter(transmissions, query.Transmission, caseTransmission);
        var engine = Filter(engines, query.EngineSize, null);
        long? count = null;
        IReadOnlyList<GlassTreeRow> rows = [];
        if (GlassVehiclePick.Countable(query))
        {
            count = await client.TreeCountAsync(query, cancellationToken);
        }
        var answer = GlassVehiclePick.Answer(query, count, [body, door, fuel, transmission, engine]);
        if (answer == GlassTreeAnswer.List)
        {
            rows = await client.TreeRowsAsync(query, provider.MileageMiles, cancellationToken);
            if (rows.Count == 0)
            {
                // The tree changed between the count and the list.
                answer = GlassTreeAnswer.None;
            }
        }

        var picker = new GlassVehiclePicker(
            session.Id,
            session.Version,
            provider.Registration,
            provider.CandidateMismatch,
            query,
            new([new(vehicleType, facts.VehicleType?.Trim() ?? string.Empty)], vehicleType,
                string.IsNullOrWhiteSpace(facts.VehicleType) ? GlassPresetSource.None : GlassPresetSource.Case),
            new(years, Key(query.PlateYear),
                plate.Year is not null && plate.Year == query.PlateYear ? plate.YearSource : GlassPresetSource.None),
            new(GlassVehiclePick.PlateMonths, Key(query.PlateMonth),
                plate.Month is not null && plate.Month == query.PlateMonth ? plate.MonthSource : GlassPresetSource.None),
            Filter(makes, query.Make, caseMake),
            Filter(models, query.Model, caseModel),
            body,
            door,
            fuel,
            transmission,
            engine,
            answer,
            count,
            rows,
            GlassVehiclePick.Chosen(rows, kept));
        return (picker, rows);
    }

    private static GlassTreeFilterView Filter(IReadOnlyList<GlassTreeOption> options, string? value, string? fromCase) =>
        new(options, value, value is not null && value == fromCase ? GlassPresetSource.Case : GlassPresetSource.None);

    private GlassTreeOption[] PlateYears()
    {
        var current = timeProvider.GetUtcNow().Year;
        return Enumerable.Range(EarliestPlateYear, current - EarliestPlateYear + 1)
            .Reverse()
            .Select(year => new GlassTreeOption(Key(year)!, Key(year)!))
            .ToArray();
    }

    private static string? Key(int? value) =>
        value?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Glass's session {SessionId} for case {CaseId} waits for its vehicle to be chosen after lookup {Detail}")]
    private static partial void LogVehiclePickAwaited(ILogger logger, Guid sessionId, Guid caseId, string detail);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Glass's session {SessionId} for case {CaseId} continues on the chosen vehicle {NatCode}")]
    private static partial void LogVehiclePicked(ILogger logger, Guid sessionId, Guid caseId, string natCode);
}
