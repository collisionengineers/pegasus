using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Assessment;
using Pegasus.Core.Vehicle;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Tools;

/// <summary>
/// The Tools page: a registration with no Case gives DVLA and DVSA, the
/// Experian check, guide values and a percentage of the chosen value. Looking
/// up is a GET; the Experian check and each valuation are charged, so each is
/// a POST of its own, answered as JSON to the page's script and as the page
/// without it. Nothing is recorded.
/// </summary>
[Authorize]
public sealed class IndexModel(VehicleTools tools) : StaffPageModel
{
    /// <summary>The registration as it was typed.</summary>
    public string? Typed { get; private set; }

    /// <summary>A lookup was asked for with something that is not a registration.</summary>
    public bool NotARegistration { get; private set; }

    public VehicleLookupProcessedOutcome? Answer { get; private set; }

    /// <summary>DVLA or DVSA described the vehicle, so the rest of the page is offered.</summary>
    public bool HasVehicle => Answer?.Result.HasEvidence == true;

    /// <summary>Show the answers just requested even when the later lookup had no evidence.</summary>
    public bool ShowAnswers => HasVehicle || History is not null || Valuation is not null;

    public VehicleToolsHistory? History { get; private set; }

    public VehicleToolsValuation? Valuation { get; private set; }

    /// <summary>The Mileage box: the MOT estimate's figure until another is posted.</summary>
    public long? Miles { get; private set; }

    public long? EstimatedMiles => Answer is null ? null : MotMileagePackage.FillMiles(Answer.Estimate);

    public bool IsHistoryConnected => tools.IsHistoryConnected;

    public bool IsConnected(ValuationSource source) => tools.IsConnected(source);

    /// <summary>
    /// What a retail comes to after each previous total loss choice, keyed
    /// "none", "10" and "20", for the script to pick from. None without a
    /// retail figure.
    /// </summary>
    public static RetailFigures? Figures(GuideValuationQuote? quote)
    {
        if (quote is not { RetailValue: > 0m })
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var losses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var calculation in VehicleTools.EngineerValues(quote.RetailValue))
        {
            var choice = calculation.PriorTotalLossPercentage is { } percentage
                ? (percentage * 100m).ToString("0", CultureInfo.InvariantCulture)
                : "none";
            values[choice] = calculation.Proposal.ToString("0.00", CultureInfo.InvariantCulture);
            if (calculation.PriorTotalLossPercentage is not null)
            {
                losses[choice] = calculation.PriorTotalLossAmount.ToString("0.00", CultureInfo.InvariantCulture);
            }
        }

        return new(values, losses);
    }

    /// <summary>The month a source's month box holds.</summary>
    public DateOnly GuideMonth(ValuationSource source) =>
        Valuation?.Quote is { } quote && Valuation.Source == source
            ? quote.GuideMonth
            : PostedMonth(source) ?? tools.CurrentGuideMonth();

    public async Task<IActionResult> OnGetAsync(string? registration, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        // An empty box binds as null, so the query says whether it was sent.
        if (Request.Query.ContainsKey("registration"))
        {
            Typed = registration;
            Answer = await tools.LookUpAsync(actor, registration, cancellationToken);
            NotARegistration = Answer is null;
            Miles = EstimatedMiles;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostHistoryAsync(string? registration, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (VehicleTools.Registration(registration) is not { } asked)
        {
            return BadRequest();
        }

        var history = await tools.CheckHistoryAsync(actor, asked.Registration, cancellationToken);
        if (IsScriptRequest)
        {
            return new JsonResult(new
            {
                status = history.Outcome switch
                {
                    VehicleToolsHistoryOutcome.Checked => "ok",
                    VehicleToolsHistoryOutcome.NoVehicleData => "no_data",
                    _ => "unavailable",
                },
                text = history.Text,
                previousTotalLoss = history.WriteOffFound,
            });
        }

        History = history;
        Typed = registration;
        Answer = await tools.LookUpAsync(actor, registration, cancellationToken);
        Miles = EstimatedMiles;
        return Page();
    }

    public async Task<IActionResult> OnPostValueAsync(
        string? registration,
        ValuationSource source,
        long? mileage,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!ModelState.IsValid
            || !VehicleTools.GuideSources.Contains(source)
            || mileage is not >= 0
            || VehicleTools.Registration(registration) is not { } asked)
        {
            return BadRequest();
        }

        var valuation = await tools.ValueAsync(
            actor, source, asked.Registration, mileage.Value, PostedMonth(source), cancellationToken);
        if (IsScriptRequest)
        {
            var figures = Figures(valuation.Quote);
            return new JsonResult(valuation switch
            {
                { Quote: { } quote } => (object)new
                {
                    status = "ok",
                    retail = quote.RetailValue.ToString("0.00", CultureInfo.InvariantCulture),
                    trade = quote.TradeValue.ToString("0.00", CultureInfo.InvariantCulture),
                    guideMonth = quote.GuideMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    values = figures?.Values,
                    ptl = figures?.Losses,
                },
                { Reason: { } reason } => new
                {
                    status = "not_valued",
                    message = CaseWorkspaceLabels.Valuation.NotValued(source, reason),
                },
                _ => new { status = "unavailable" },
            });
        }

        Valuation = valuation;
        Typed = registration;
        Answer = await tools.LookUpAsync(actor, registration, cancellationToken);
        Miles = mileage;
        return Page();
    }

    private DateOnly? PostedMonth(ValuationSource source) =>
        Request.HasFormContentType
        && DateOnly.TryParseExact(
            Request.Form[$"guideMonth-{source}"].ToString(),
            "yyyy-MM",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var month)
            ? month
            : null;
}

/// <summary>The Engineer's Value and the amount taken off for each previous total loss choice.</summary>
public sealed record RetailFigures(
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyDictionary<string, string> Losses);
