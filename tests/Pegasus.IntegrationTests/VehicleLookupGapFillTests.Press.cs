using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Case page's lookup button: a press records the answer and checks the
/// kept mileage again, and of the answer only what a person ticks is written.
/// </summary>
public sealed partial class VehicleLookupGapFillTests
{
    [Fact]
    public async Task APressRecordsTheAnswerAndPutsNoneOfItOnTheCase()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var unpressed = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "press-claim");

        var observation = await PressAsync(database, caseId, lease, "press-1", "st66 bce");

        Assert.Equal(FixtureRegistration, observation.Registration);
        Assert.Equal("RENAULT", observation.Vehicle?.Make);
        Assert.Equal(lease.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageCandidates WHERE WorkId = '{caseId:D}'"));
        Assert.Equal("completed", await database.ScalarAsync<string>(
            $"SELECT State FROM ExternalWorkItems WHERE CaseId = '{caseId:D}'"));

        // A repeated submit answers with the same record.
        var repeated = await PressAsync(database, caseId, lease, "press-1", FixtureRegistration);
        Assert.Equal(observation.Id, repeated.Id);

        // The automatic lookup asks only the Case nobody pressed.
        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ReconcileAutomaticVehicleLookups>()
                .ExecuteAsync(50, CancellationToken.None);
        }
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{unpressed:D}'"));
    }

    [Fact]
    public async Task UsingTickedValuesWritesOnlyThoseAsThePersonsOwn()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await database.ExecuteAsync($"""
            INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc)
            VALUES ('{caseId:D}', 'vehicle_make', 'confirmed', 'text', 'AUSTIN', 'staff_correction', 'typed', 'Staff', 'case-edit', 1, '{Staff.SubjectId}', SYSUTCDATETIME())
            """);
        var lease = await ClaimPressLeaseAsync(database, caseId, "picks-claim");
        var observation = await PressAsync(database, caseId, lease, "picks-press", FixtureRegistration);
        var miles = MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn).Miles!.Value
            .ToString(CultureInfo.InvariantCulture);

        var applied = await UsePicksAsync(
            database, caseId, lease, observation.Id, "picks-use",
            VehicleLookupPick.Make, VehicleLookupPick.VehicleType, VehicleLookupPick.Fuel, VehicleLookupPick.Mileage);

        Assert.Equal(lease.Version + 1, applied.Version);
        Assert.NotNull(applied.SessionLease);
        Assert.Equal("RENAULT", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMake));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'confirmed'"));
        Assert.Equal(Staff.SubjectId, await database.ScalarAsync<string>(
            $"SELECT ConfirmedByActor FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'confirmed'"));
        // What was not ticked stays as it was.
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName IN ('vehicle_model', 'vehicle_year')"));
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}'"));
        Assert.Equal("Staff", await database.ScalarAsync<string>(
            $"SELECT RecordedByKind FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal(VehicleLookupFillPolicy.RecorderId, await database.ScalarAsync<string>(
            $"SELECT RecordedBy FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleFuel}'"));
        // The mileage is the person's pick of the MOT figure.
        Assert.Equal(miles, await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMileage));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'confirmed'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageCandidates picked JOIN WorkMileageCandidates staff ON staff.PickedCandidateId = picked.Id WHERE picked.WorkId = '{caseId:D}' AND picked.SourceKind = 'MotEstimate' AND staff.SourceKind = 'Staff'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseHistory WHERE CaseId = '{caseId:D}' AND EventType = 'case_workspace_saved'"));
    }

    [Fact]
    public async Task ACaseTheOrdinaryLookupFilledMatchesOnEveryRow()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var offered = VehicleLookupPicks.Offered(await LatestObservationAsync(database, caseId));

        await using var context = await database.CreateContextAsync();
        var data = await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == caseId)
            .ToListAsync();
        var assessment = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == caseId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        string? Data(string name) => CaseDataFieldValues.Accepted(data, name);
        var held = new Dictionary<VehicleLookupPick, string?>
        {
            [VehicleLookupPick.Make] = Data(CaseDataFieldNames.VehicleMake),
            [VehicleLookupPick.Model] = Data(CaseDataFieldNames.VehicleModel),
            [VehicleLookupPick.Year] = Data(CaseDataFieldNames.VehicleYear),
            [VehicleLookupPick.VehicleType] = assessment.GetValueOrDefault(AssessmentVocabulary.VehicleType),
            [VehicleLookupPick.EngineCc] = assessment.GetValueOrDefault(AssessmentVocabulary.VehicleEngineCc),
            [VehicleLookupPick.Fuel] = assessment.GetValueOrDefault(AssessmentVocabulary.VehicleFuel),
            [VehicleLookupPick.Colour] = assessment.GetValueOrDefault(AssessmentVocabulary.VehicleColour),
            [VehicleLookupPick.TaxExpiry] = assessment.GetValueOrDefault(AssessmentVocabulary.VehicleTaxExpiry),
            [VehicleLookupPick.MotExpiry] = assessment.GetValueOrDefault(AssessmentVocabulary.VehicleMotExpiry),
            [VehicleLookupPick.Mileage] = Data(CaseDataFieldNames.VehicleMileage)
        };

        Assert.Equal(held.Count, offered.Count);
        Assert.All(offered, row => Assert.True(
            VehicleLookupPicks.Matches(
                row.Key, row.Value, held[row.Key], Data(CaseDataFieldNames.VehicleMileageUnit)),
            row.Key.ToString()));
        // So the dialog of a Case filled by an ordinary lookup and left alone
        // says every value is an exact match and offers nothing.
        Assert.True(VehicleLookupPicks.AllMatch(
            offered, held, Data(CaseDataFieldNames.VehicleMileageUnit)));
    }

    /// <summary>
    /// The press is checked before DVLA and DVSA are asked: a refused press
    /// asks nothing, and a repeated one is answered with what it recorded.
    /// </summary>
    [Fact]
    public async Task ARefusedOrRepeatedPressDoesNotAskDvlaAndDvsa()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "ask-claim");
        var adapter = new AnsweringAdapter();
        await using var scope = database.CreateAsyncScope();
        var press = Press(
            scope.ServiceProvider.GetRequiredService<IVehicleLookupPressStore>(),
            scope.ServiceProvider.GetRequiredService<TimeProvider>(),
            adapter);

        await Assert.ThrowsAsync<AcceptedVehicleRegistrationConflictException>(() => press.ExecuteAsync(
            new(caseId, lease.Version, CorrectedRegistration, Staff, "ask-wrong-plate", lease.Token),
            CancellationToken.None));
        var wrongLease = await Assert.ThrowsAnyAsync<Exception>(() => press.ExecuteAsync(
            new(caseId, lease.Version, FixtureRegistration, Staff, "ask-wrong-lease", "not-the-lease"),
            CancellationToken.None));
        Assert.True(
            wrongLease is CaseEditLeaseConflictException or CaseEditLeaseExpiredException,
            wrongLease.GetType().Name);
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => press.ExecuteAsync(
            new(caseId, lease.Version + 7, FixtureRegistration, Staff, "ask-wrong-version", lease.Token),
            CancellationToken.None));
        Assert.Equal(0, adapter.Calls);

        var first = await press.ExecuteAsync(
            new(caseId, lease.Version, FixtureRegistration, Staff, "ask-once", lease.Token),
            CancellationToken.None);
        var again = await press.ExecuteAsync(
            new(caseId, lease.Version, FixtureRegistration, Staff, "ask-once", lease.Token),
            CancellationToken.None);

        Assert.Equal(first.Observation.Id, again.Observation.Id);
        Assert.Equal(1, adapter.Calls);
    }

    /// <summary>
    /// A provider that does not answer is a failed lookup that is recorded, as
    /// the Worker records one, so the dialog says so and the automatic lookup
    /// does not fill what the person left.
    /// </summary>
    [Fact]
    public async Task AProviderThatDoesNotAnswerIsRecordedAsAFailedPress()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "down-claim");
        await using var scope = database.CreateAsyncScope();
        var press = Press(
            scope.ServiceProvider.GetRequiredService<IVehicleLookupPressStore>(),
            scope.ServiceProvider.GetRequiredService<TimeProvider>(),
            new TimedOutAdapter());

        var (observation, _, _) = await press.ExecuteAsync(
            new(caseId, lease.Version, FixtureRegistration, Staff, "down-press", lease.Token),
            CancellationToken.None);

        Assert.Equal(VehicleLookupOutcome.Failed, observation.Outcome);
        Assert.Equal("lookup_dependency_failure", observation.Failure?.Code);
        Assert.Equal("failed", await database.ScalarAsync<string>(
            $"SELECT State FROM ExternalWorkItems WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>
    /// A value the Case already holds is not written again: the same words
    /// around spaces change neither the Case nor its source.
    /// </summary>
    [Fact]
    public async Task ATickedValueTheCaseAlreadyHoldsIsNotWrittenAgain()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await database.ExecuteAsync($"""
            INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc)
            VALUES ('{caseId:D}', 'vehicle_make', 'confirmed', 'text', ' RENAULT ', 'staff_correction', 'typed', 'Staff', 'case-edit', 1, '{Staff.SubjectId}', SYSUTCDATETIME())
            """);
        var lease = await ClaimPressLeaseAsync(database, caseId, "held-claim");
        var observation = await PressAsync(database, caseId, lease, "held-press", FixtureRegistration);

        var applied = await UsePicksAsync(
            database, caseId, lease, observation.Id, "held-use", VehicleLookupPick.Make);

        Assert.Equal(lease.Version, applied.Version);
        Assert.Equal(lease.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal("staff_correction", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'confirmed'"));
        Assert.Equal(" RENAULT ", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMake));
    }

    /// <summary>A Model and Year the Case does not hold are new rows, recorded as the lookup's.</summary>
    [Fact]
    public async Task TickingAModelAndYearTheCaseLacksRecordsThem()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "identity-claim");
        var observation = await PressAsync(database, caseId, lease, "identity-press", FixtureRegistration);

        await UsePicksAsync(
            database, caseId, lease, observation.Id, "identity-use", VehicleLookupPick.Model, VehicleLookupPick.Year);

        Assert.Equal("CAPTUR", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleModel));
        Assert.Equal("2016", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleYear));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make'"));
    }

    /// <summary>The same figure in kilometres is a different mileage from the offered miles.</summary>
    [Fact]
    public async Task TheSameMileageFigureInKilometresIsTakenAsMiles()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var miles = MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn).Miles!.Value
            .ToString(CultureInfo.InvariantCulture);
        await database.ExecuteAsync($"""
            INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc)
            VALUES ('{caseId:D}', 'vehicle_mileage', 'confirmed', 'integer', '{miles}', 'staff_correction', 'typed', 'Staff', 'case-edit', 1, '{Staff.SubjectId}', SYSUTCDATETIME()),
                   ('{caseId:D}', 'vehicle_mileage_unit', 'confirmed', 'text', 'kilometres', 'staff_correction', 'typed', 'Staff', 'case-edit', 1, '{Staff.SubjectId}', SYSUTCDATETIME())
            """);
        var lease = await ClaimPressLeaseAsync(database, caseId, "km-claim");
        var observation = await PressAsync(database, caseId, lease, "km-press", FixtureRegistration);

        var applied = await UsePicksAsync(
            database, caseId, lease, observation.Id, "km-use", VehicleLookupPick.Mileage);

        Assert.Equal(lease.Version + 1, applied.Version);
        Assert.Equal(miles, await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMileage));
        // Miles is the unit a mileage has when no other is stated: the kilometres row
        // goes, and none stands in its place.
        Assert.Equal(0L, await database.ScalarAsync<long>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = '{CaseDataFieldNames.VehicleMileageUnit}' AND ValueKind = 'confirmed'"));
    }

    /// <summary>
    /// A report that printed what a pick changes goes stale; one that did not
    /// print it stays current.
    /// </summary>
    [Fact]
    public async Task APickOfAPrintedValueMakesTheReportStaleAndOfAnUnprintedOneDoesNot()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);
        var lease = await ClaimPressLeaseAsync(database, caseId, "stale-claim");
        var observation = await PressAsync(database, caseId, lease, "stale-press", FixtureRegistration);

        var colour = await UsePicksAsync(
            database, caseId, lease, observation.Id, "stale-colour", VehicleLookupPick.Colour);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));

        var next = new PressLease(colour.Version, colour.SessionLease!.Token);
        await UsePicksAsync(
            database, caseId, next, observation.Id, "stale-fuel", VehicleLookupPick.Fuel);
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));
    }

    [Fact]
    public async Task UsingNothingChangesNothing()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "none-claim");
        var observation = await PressAsync(database, caseId, lease, "none-press", FixtureRegistration);

        var applied = await UsePicksAsync(database, caseId, lease, observation.Id, "none-use");

        Assert.Equal(lease.Version, applied.Version);
        Assert.Null(applied.SessionLease);
        Assert.Equal(lease.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseHistory WHERE CaseId = '{caseId:D}' AND EventType = 'case_workspace_saved'"));
    }

    [Fact]
    public async Task AnotherCasesLookupOrAnotherRegistrationIsRefused()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var other = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "refuse-claim");
        var otherLease = await ClaimPressLeaseAsync(database, other, "refuse-claim-other");
        var observation = await PressAsync(database, caseId, lease, "refuse-press", FixtureRegistration);

        await Assert.ThrowsAsync<InvalidOperationException>(() => UsePicksAsync(
            database, other, otherLease, observation.Id, "refuse-other", VehicleLookupPick.Make));

        await database.ExecuteAsync(
            $"UPDATE CaseDataFields SET Value = '{CorrectedRegistration}' WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_registration'");
        await Assert.ThrowsAsync<AcceptedVehicleRegistrationConflictException>(() => UsePicksAsync(
            database, caseId, lease, observation.Id, "refuse-stale", VehicleLookupPick.Make));
        await Assert.ThrowsAsync<AcceptedVehicleRegistrationConflictException>(() => PressAsync(
            database, caseId, lease, "refuse-press-stale", FixtureRegistration));
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM CaseDataFields WHERE FieldName = 'vehicle_make'"));
    }

    [Fact]
    public async Task ThePressAndItsPicksRunUnderTheWebRole()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        // A figure the press empties, on a printed report: the press writes
        // everything it can write.
        await KeepDocumentMileageAsync(database, caseId, 50_000);
        var (generationId, _) = await SeedGenerationsAsync(database, caseId);
        var lease = await ClaimPressLeaseAsync(database, caseId, "role-claim");
        TimeProvider clock;
        await using (var scope = database.CreateAsyncScope())
        {
            clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        }
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_lookup_web] WITHOUT LOGIN;
            ALTER ROLE [pegasus_web_runtime_role] ADD MEMBER [pegasus_test_lookup_web];
            """);

        await database.AsDatabaseUserAsync("pegasus_test_lookup_web", async connection =>
        {
            var store = new EfVehicleLookupPressStore(new ConnectedContextFactory(connection), clock);
            var press = await Press(store, clock).ExecuteAsync(
                new(caseId, lease.Version, FixtureRegistration, Staff, "role-press", lease.Token),
                CancellationToken.None);
            Assert.Equal(lease.Version + 1, press.Version);
            await new ApplyVehicleLookupPicks(store).ExecuteAsync(
                new(caseId, press.Version, press.Observation.Id,
                    [VehicleLookupPick.Make, VehicleLookupPick.Colour, VehicleLookupPick.Mileage],
                    Staff, "role-use", press.SessionLease!.Token),
                CancellationToken.None);
        });

        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));

        Assert.Equal("RENAULT", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMake));
    }

    /// <summary>
    /// A connector holding an older version sends the new registration with the
    /// make, model and year emptied. The lookup of the old registration filled
    /// them since: none of that fill is the new vehicle's.
    /// </summary>
    [Fact]
    public async Task ACorrectionFromAnOlderVersionKeepsNoneOfTheOldVehiclesFill()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var lease = await ClaimPressLeaseAsync(database, caseId, "older-claim");
        await RecordLookupAsync(database, caseId);
        Assert.True(await CaseVersionAsync(database, caseId) > lease.Version);
        await using (var before = await database.CreateContextAsync())
        {
            var filled = await before.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Equal("2016", CaseDataFieldValues.Accepted(filled, CaseDataFieldNames.VehicleYear));
        }

        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, Staff, "older-correction", null, lease.Token)
                {
                    ClearVehicleData = true,
                    VehicleValuesSent = CaseVehicleValues.Make | CaseVehicleValues.Model | CaseVehicleValues.Year,
                    Vehicle = new(CorrectedRegistration, string.Empty, string.Empty, null, null, string.Empty)
                }, CancellationToken.None);
        }

        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleYear));
        Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMake));
        Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleModel));
    }

    private sealed record PressLease(long Version, string Token);

    private static async Task<PressLease> ClaimPressLeaseAsync(
        LocalDbTestDatabase database, Guid caseId, string operationKey)
    {
        var version = await CaseVersionAsync(database, caseId);
        await using var scope = database.CreateAsyncScope();
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, version, Staff, operationKey), CancellationToken.None);
        return new(await CaseVersionAsync(database, caseId), lease.Token);
    }

    private static Task<long> CaseVersionAsync(LocalDbTestDatabase database, Guid caseId) =>
        database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

    private static Task<string> ConfirmedValueAsync(
        LocalDbTestDatabase database, Guid caseId, string fieldName) =>
        database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = '{fieldName}' AND ValueKind = 'confirmed'");

    private static PressVehicleLookup Press(
        IVehicleLookupPressStore store, TimeProvider clock, IVehicleLookupAdapter? adapter = null) => new(
        new VehicleTools(adapter ?? new AnsweringAdapter(), [], [], clock),
        store,
        VehicleLookupAvailability.DevelopmentOfflineReplay,
        clock);

    private static async Task<VehicleLookupObservation> PressAsync(
        LocalDbTestDatabase database, Guid caseId, PressLease lease, string operationKey, string registration) =>
        (await RecordPressAsync(database, caseId, lease, operationKey, registration)).Observation;

    private static async Task<RecordedVehicleLookupPress> RecordPressAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        PressLease lease,
        string operationKey,
        string registration = FixtureRegistration,
        IVehicleLookupAdapter? adapter = null)
    {
        await using var scope = database.CreateAsyncScope();
        var press = Press(
            scope.ServiceProvider.GetRequiredService<IVehicleLookupPressStore>(),
            scope.ServiceProvider.GetRequiredService<TimeProvider>(),
            adapter);
        return await press.ExecuteAsync(
            new(caseId, lease.Version, registration, Staff, operationKey, lease.Token), CancellationToken.None);
    }

    private static async Task<AppliedVehicleLookupPicks> UsePicksAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        PressLease lease,
        Guid observationId,
        string operationKey,
        params VehicleLookupPick[] picks)
    {
        await using var scope = database.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplyVehicleLookupPicks>().ExecuteAsync(
            new(caseId, lease.Version, observationId, picks, Staff, operationKey, lease.Token),
            CancellationToken.None);
    }

    /// <summary>DVLA and DVSA's answer, the same one the queued lookup fixtures record.</summary>
    private sealed class TimedOutAdapter : IVehicleLookupAdapter
    {
        public Task<VehicleLookupResult> LookupAsync(
            VehicleLookupRequest request, CancellationToken cancellationToken) =>
            throw new TimeoutException("DVLA did not answer.");
    }

    private sealed class AnsweringAdapter : IVehicleLookupAdapter
    {
        public int Calls { get; private set; }

        public Task<VehicleLookupResult> LookupAsync(
            VehicleLookupRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Answer(request));

        private VehicleLookupResult Answer(VehicleLookupRequest request)
        {
            Calls++;
            return new VehicleLookupResult(
                request.Registration,
                VehicleLookupOutcome.Current,
                "offline-replay",
                "fixture-v1",
                "press-response",
                FixedUtcNow,
                FixedUtcNow,
                FixedUtcNow,
                new(
                    "RENAULT",
                    "CAPTUR",
                    2016,
                    1_461,
                    "DIESEL",
                    "M1",
                    "2 AXLE RIGID BODY",
                    1_800,
                    Colour: "BLUE",
                    TaxDueDate: FixtureTaxDueDate),
                FixtureMotHistory(),
                null,
                null);
        }
    }
}
