using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Glass;
using Pegasus.Web.Background;
using Pegasus.Web.Pages.Cases;
using GlassLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession;

namespace Pegasus.Web.Pages.Integrations.Glass;

/// <summary>
/// The vehicle picker in the Glass's window (round v65, operator, 10 December
/// 2026): a new estimate whose plate search needs an Engineer's choice
/// waits here, holding the account, until the Engineer chooses the vehicle
/// from Glass's search tree or opens on a blank vehicle.
/// </summary>
/// <remarks>
/// <para>
/// Every filter change is a GET that asks Glass's again: the filters narrow
/// at Glass's, not in the page, so "More than 200" can be narrowed by any of
/// them. A read changes nothing; a tree Glass's will not answer fails the
/// session as any launch stage does, and the window hands that back to the
/// Case through Opening.
/// </para>
/// <para>
/// The pick posts only the filters and the row's type number. The gateway
/// reads the tree again and takes the row from Glass's own answer, and claims
/// the session at the version the page was read at, so a second answer makes
/// nothing. The launch that follows is queued as any launch's work is and
/// the window waits on it in Opening.
/// </para>
/// </remarks>
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class VehicleModel(
    IGlassRepairEstimateSessionReader glassSessions,
    GlassRepairEstimateAvailability glassAvailability,
    IGlassRepairEstimateGateway glassEstimates,
    ProviderWorkQueue glassWork,
    IGetCaseSectionFrame caseFrames,
    TimeProvider clock) : StaffPageModel, Pegasus.Web.Presentation.IShellFreeGet
{
    public GlassVehiclePicker Picker { get; private set; } = null!;

    /// <summary>The Case the window belongs to, by reference and registration (v52 F).</summary>
    public string? CaseLine { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(out var actor, out var staffId)
            || await glassSessions.GetOwnAsync(sessionId, staffId, cancellationToken) is not { } session)
        {
            return NotFound();
        }
        if (glassWork.IsInFlight(sessionId) || !GlassVehiclePick.AwaitsVehiclePick(session))
        {
            return Opening(sessionId);
        }

        GlassVehiclePicker? picker;
        try
        {
            picker = await glassEstimates.ReadVehiclePickerAsync(actor, sessionId, AskedQuery(), cancellationToken);
        }
        catch (GlassRepairEstimateRefusalException)
        {
            picker = null;
        }
        if (picker is null)
        {
            // Picked meanwhile, closed, or failed reading the tree: Opening
            // waits on the work or hands the outcome back to the Case.
            return Opening(sessionId);
        }

        Picker = picker;
        CaseLine = await GlassWaitingView.CaseLineAsync(caseFrames, actor, session.CaseId, cancellationToken);
        return Page();
    }

    /// <summary>Use this vehicle: the row of the listed filters the Engineer chose.</summary>
    public Task<IActionResult> OnPostUseAsync(
        Guid sessionId, long version, string? vehicle, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(vehicle)
            ? Task.FromResult<IActionResult>(Picking(sessionId, AskedQuery(form: true)))
            : PickAsync(sessionId, version, AskedQuery(form: true) ?? Empty, vehicle.Trim(), cancellationToken);

    /// <summary>Open on a blank vehicle: the estimate starts on a placeholder, as before the picker.</summary>
    public Task<IActionResult> OnPostBlankAsync(Guid sessionId, long version, CancellationToken cancellationToken) =>
        PickAsync(sessionId, version, Empty, null, cancellationToken);

    private static readonly GlassTreeQuery Empty = new(null, null, null, null, null, null, null, null, null, null);

    private async Task<IActionResult> PickAsync(
        Guid sessionId, long version, GlassTreeQuery query, string? natCode, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(out var actor, out var staffId)
            || await glassSessions.GetOwnAsync(sessionId, staffId, cancellationToken) is not { } session)
        {
            return NotFound();
        }
        if (glassWork.IsInFlight(sessionId))
        {
            return Opening(sessionId);
        }

        // Held busy before the claim, so no window settles it before its work runs.
        using var reservation = glassWork.Reserve(sessionId);
        GlassRepairEstimateStep step;
        try
        {
            step = await glassEstimates.PrepareVehiclePickAsync(
                new GlassVehiclePickRequest(actor, sessionId, version, query, natCode), cancellationToken);
        }
        catch (GlassRepairEstimateSessionConflictException)
        {
            // Another answer claimed the session first: the window waits on it.
            return Opening(sessionId);
        }
        catch (Exception exception) when (exception is GlassRepairEstimateRefusalException
            or CaseVersionConflictException or CaseEditLeaseConflictException or CaseEditLeaseExpiredException)
        {
            // The Case moved on, its edit lease lapsed or was taken over, or its
            // vehicle changed since the press: nothing was made, and the window
            // hands back to the Case, whose next Glass's press proves current
            // authority and comes back to the picker.
            TempData["CaseError"] = GlassLabels.LaunchRefused;
            var target = await GlassWaitingView.ReadReturnAsync(caseFrames, actor, session, cancellationToken);
            return DetailsModel.GlassReturn(this, session.CaseId, target.View);
        }

        if (step.Continuation == GlassRepairEstimateContinuation.None)
        {
            // Glass's no longer lists the row for these filters: the picker
            // reads Glass's again.
            return GlassVehiclePick.AwaitsVehiclePick(step.Session) ? Picking(sessionId, query) : Opening(sessionId);
        }

        var work = GlassSessionWork.For(actor, step);
        if (reservation.Admit(work) == ProviderWorkAdmission.Full)
        {
            using var cap = new CancellationTokenSource(work.Cap ?? ProviderWorkService.TimeCap, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cap.Token);
            await reservation.RunHereAsync(work, HttpContext.RequestServices, linked.Token);
        }

        return Opening(sessionId);
    }

    /// <summary>
    /// The filters the request carries, or null on the first read, which
    /// starts from the Case. A select left at "Any" sends an empty value.
    /// </summary>
    private GlassTreeQuery? AskedQuery(bool form = false)
    {
        string? Value(string name)
        {
            var value = form ? Request.Form[name].ToString() : Request.Query[name].ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        int? Number(string name) =>
            int.TryParse(Value(name), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

        var asked = form ? Request.HasFormContentType && Request.Form.ContainsKey(Field.Year)
            : Request.Query.ContainsKey(Field.Year);
        return asked
            ? new GlassTreeQuery(
                VehicleType: null, // The Case supplies the tree on every read.
                Number(Field.Year),
                Number(Field.Month),
                Value(Field.Make),
                Value(Field.Model),
                Value(Field.Body),
                Value(Field.Doors),
                Value(Field.Fuel),
                Value(Field.Transmission),
                Value(Field.Engine))
            : null;
    }

    /// <summary>The names the picker's filters are sent under.</summary>
    public static class Field
    {
        public const string Year = "year";
        public const string Month = "month";
        public const string Make = "make";
        public const string Model = "model";
        public const string Body = "body";
        public const string Doors = "doors";
        public const string Fuel = "fuel";
        public const string Transmission = "transmission";
        public const string Engine = "engine";
    }

    /// <summary>The picker's address for a query, so a refused pick reads Glass's again.</summary>
    public static Dictionary<string, string?> RouteOf(GlassTreeQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var route = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Field.Year] = query.PlateYear?.ToString(culture) ?? string.Empty,
            [Field.Month] = query.PlateMonth?.ToString(culture) ?? string.Empty,
            [Field.Make] = query.Make ?? string.Empty,
            [Field.Model] = query.Model ?? string.Empty,
            [Field.Fuel] = query.Fuel ?? string.Empty,
            [Field.Transmission] = query.Transmission ?? string.Empty,
            [Field.Engine] = query.EngineSize ?? string.Empty,
        };
        if (GlassVehiclePick.OffersBodyAndDoors(query.VehicleType))
        {
            route[Field.Body] = query.BodyType ?? string.Empty;
            route[Field.Doors] = query.Doors ?? string.Empty;
        }
        return route;
    }

    private RedirectToPageResult Picking(Guid sessionId, GlassTreeQuery? query = null)
    {
        Response.Headers.CacheControl = "no-store";
        var route = new RouteValueDictionary { ["sessionId"] = sessionId };
        if (query is not null && !ReferenceEquals(query, Empty))
        {
            foreach (var (name, value) in RouteOf(query))
            {
                route[name] = value;
            }
        }
        return RedirectToPage("/Integrations/Glass/Vehicle", route);
    }

    private RedirectToPageResult Opening(Guid sessionId)
    {
        Response.Headers.CacheControl = "no-store";
        return RedirectToPage("/Integrations/Glass/Opening", new { sessionId });
    }

    private bool TryGetOwner(
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ActionActor? actor, out Guid staffId)
    {
        staffId = default;
        actor = null;
        if (!glassAvailability.Enabled || !TryGetActor(out actor))
        {
            return false;
        }
        return actor.Kind == ActorKind.Staff && Guid.TryParse(actor.SubjectId, out staffId);
    }
}
