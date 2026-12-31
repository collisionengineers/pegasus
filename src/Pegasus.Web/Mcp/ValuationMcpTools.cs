using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record ValuationToolItem(
    Guid ValuationId,
    string Source,
    string Date,
    long? Mileage,
    decimal? RetailValue,
    decimal? TradeValue,
    string? GuideMonth,
    string RecordedBy,
    DateTimeOffset RecordedAtUtc);

internal sealed record ValuationListToolResult(
    Guid CaseId,
    IReadOnlyList<ValuationToolItem> Valuations,
    string CorrelationId,
    [property: Description("Suggested prior total loss deduction (0.20) when the latest Experian check found a write-off and no valuation has been saved yet, else null.")] decimal? SuggestedPriorTotalLossPercentage = null,
    IReadOnlyList<AppliedValuation>? AppliedValuations = null,
    IReadOnlyList<ValuationPreset>? Presets = null,
    bool? ClaimantVatRegistered = null);

internal sealed record ValuationSaveToolResult(
    Guid CaseId,
    long CaseVersion,
    IReadOnlyList<ValuationToolItem> Valuations,
    string OperationKey,
    IReadOnlyList<AppliedValuation>? AppliedValuations = null,
    IReadOnlyList<ValuationPreset>? Presets = null,
    bool? ClaimantVatRegistered = null,
    bool IsReplay = false);

internal sealed record ValuationGetToolResult(
    Guid CaseId,
    [property: Description("Recorded, Unavailable, VehicleAge, NoVehicleData, MileageTooHigh, MileageTooLow, Declined or AlreadyAsked.")] string Outcome,
    string? Message,
    decimal? RetailValue,
    decimal? TradeValue,
    string? GuideMonth,
    long? CaseVersion,
    IReadOnlyList<ValuationToolItem> Valuations,
    string OperationKey,
    [property: Description("Suggested prior total loss deduction (0.20) when the latest Experian check found a write-off and no valuation has been saved yet, else null.")] decimal? SuggestedPriorTotalLossPercentage = null,
    bool IsReplay = false);

internal sealed record GuideCardToolInput(
    [property: Description("The guide the figures come from: Glasses, Cazana, Brego, SuperCap or Cap; or ManualMarketResearch, market research typed on the case, which carries its retail value only. The Engineer's Value is not a card: write assessment.values.engineer with pegasus_assessment_update.")] string Source,
    [property: Description("Retail value in pounds.")] decimal? RetailValue = null,
    [property: Description("Trade value in pounds.")] decimal? TradeValue = null,
    [property: Description("The guide month the figures are for, yyyy-MM. A Cap card is always recorded for the current month, whatever is sent.")] string? GuideMonth = null);

internal sealed record ValuationAdditionToolInput(
    [property: Description("The valuation addition preset identifier; the empty identifier 00000000-0000-0000-0000-000000000000 is an Other increase, which counts only with a label and an amount above zero and is otherwise left out.")] Guid PresetId,
    [property: Description("The preset version the amount was read at.")] long PresetVersion,
    [property: Description("The addition's label.")] string? Label,
    [property: Description("The addition amount in pounds.")] decimal Amount);

internal sealed record ValuationAdoptionToolInput(
    [property: Description("The recorded guide card the calculation is based on (pegasus_valuation_list); omit when the basis is a card saved in this same call, and name its guideSource instead.")] Guid? GuideValuationId,
    [property: Description("The basis card's source when it is saved in this same call: Glasses, Cazana, Brego, SuperCap, Cap or ManualMarketResearch.")] string? GuideSource,
    [property: Description("Whether commercial VAT applies.")] bool CommercialVat,
    [property: Description("A prior total-loss percentage deduction, if any: 0.10 or 0.20.")] decimal? PriorTotalLossPercentage,
    [property: Description("Additions to the basis value.")] IReadOnlyList<ValuationAdditionToolInput>? Additions,
    [property: Description("Condition deduction in pounds.")] decimal ConditionDeduction);

/// <summary>
/// Automation Actor valuation cards: the guide cards and
/// valuation calculation a staff member records in the Case's Valuation
/// section, written through the same Core commands as the staff Case page.
/// </summary>
[McpServerToolType]
internal sealed class ValuationMcpTools(
    IGetCaseHeader getCaseHeader,
    ISaveCaseWorkspace saveCaseWorkspace,
    FindCaseWorkspaceSave findWorkspaceSave,
    IListCaseValuations listValuations,
    IListAppliedValuations listAppliedValuations,
    IListValuationPresets listValuationPresets,
    IGetCaseValuationSection getValuationSection,
    IPreviewValuationCalculation previewValuation,
    IFetchGuideValuation fetchGuideValuation,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor,
    OneCommandEdit leases)
{
    [McpServerTool(
        Name = "pegasus_valuation_list",
        Title = "List case valuations",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the valuation cards recorded on a case: each guide card, the Engineer's Value card, any AI market research card and any market research typed on the case (ManualMarketResearch), with its figures and identifier, plus suggestedPriorTotalLossPercentage (0.20 when Experian found a write-off and no valuation has been saved yet). Also returns applied calculations, claimant VAT and value increase presets with their identifiers and versions.")]
    public async Task<ValuationListToolResult> ListValuationsAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_valuation_list",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (selector, _) = await AutomationCaseWork.ReadWorkAsync(
                    getCaseHeader, caseId, context.Actor, work, cancellationToken);
                var valuations = await listValuations.ExecuteAsync(caseId, selector, cancellationToken);
                var suggestedPtl = await listAppliedValuations.SuggestedPriorTotalLossAsync(
                    caseId, selector, cancellationToken);
                var applied = await listAppliedValuations.ExecuteAsync(caseId, selector, cancellationToken);
                var presets = await listValuationPresets.ExecuteAsync(context.Actor, cancellationToken);
                var section = await getValuationSection.ExecuteAsync(new(caseId, context.Actor, Work: selector), cancellationToken);
                return new ValuationListToolResult(
                    caseId, valuations.Select(Map).ToArray(), context.TraceIdentifier, suggestedPtl,
                    applied, presets, VatRegistered(section));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_valuation_save",
        Title = "Save case valuation cards",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Records valuation guide cards on a case and, optionally, the valuation calculation against a basis card, as the Valuation section's Save does. A card for the same source and guide month replaces the earlier one. A calculation writes the report's Retail and Trade values (assessment.values.retail, assessment.values.trade) from its basis card, sets the Engineer's Value (assessment.values.engineer) to the calculation's figure in place of the one the case holds, and automatically ticks and fills PAV commentary for Brego or a prior total loss deduction unless staff or Automation already wrote or unticked it; nothing else writes Retail and Trade. An Engineer's own figure, with no calculation, is written with pegasus_assessment_update. Needs the expected case version.")]
    public async Task<ValuationSaveToolResult> SaveValuationsAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("The guide cards to record.")] IReadOnlyList<GuideCardToolInput>? guideCards = null,
        [Description("The calculation to record against its basis card.")] ValuationAdoptionToolInput? adoption = null,
        [Description("Why the valuation is being recorded (case history reason).")] string? reason = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_valuation_save",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (selector, _) = await AutomationCaseWork.ReadWorkAsync(
                    getCaseHeader, caseId, context.Actor, work, cancellationToken);
                var callerRequestHash = AutomationReplayHash.For("pegasus_valuation_save", context.Actor,
                    new { expectedVersion, guideCards, adoption, reason, work });
                var replayed = await findWorkspaceSave.FindReplayAsync(caseId, key, context.Actor, callerRequestHash, cancellationToken);
                var recordedAt = LondonCalendar.TimeAt(timeProvider.GetUtcNow());
                var cards = (guideCards ?? [])
                    .Select(card =>
                    {
                        var cardSource = ParseCardSource(card.Source);
                        return new ValuationDetails(
                            cardSource,
                            DateOnly.FromDateTime(recordedAt),
                            TimeOnly.FromDateTime(recordedAt),
                            // A guide card carries no mileage: the Case's own is used
                            // wherever a valuation needs one (operator, 24 September 2026).
                            null,
                            card.RetailValue,
                            card.TradeValue,
                            // A CAP card is the current month's whatever was sent.
                            ValuationPolicy.GuideMonthToRecord(
                                cardSource, ParseGuideMonth(card.GuideMonth), DateOnly.FromDateTime(recordedAt)));
                    })
                    .ToArray();
                // An adoption is the decision to use its card, as a click on the
                // card is on the Case page: the save records the calculation or
                // is refused, and never writes Retail and Trade without it.
                var selection = adoption is null ? null : SelectionOf(adoption) with { Use = true };
                if (selection is null
                    && cards.All(card => ValuationSources.IsGuide(card.Source) && ValuationPolicy.IsEmptyCard(card)))
                {
                    throw new McpException("Name at least one guide card or a calculation to record.");
                }
                // A repeat saves nothing, so it works out no Engineer's Value either.
                var engineerValue = selection is null || replayed
                    ? null
                    : await AdoptedEngineerValueAsync(caseId, selector, context.Actor, selection, cards, cancellationToken);
                var engineerValueField = engineerValue is { } figure
                    ? new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ValueEngineer] = figure.ToString("0.00", CultureInfo.InvariantCulture),
                    }
                    : null;
                var savedVersion = replayed
                    ? (await getCaseHeader.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                        ?? throw new McpException("The case was not found.")).Workflow.Version
                    : (await leases.RunCaseAsync(
                    caseId,
                    expectedVersion,
                    editLeaseToken,
                    context.Actor,
                    key,
                    token => saveCaseWorkspace.ExecuteAsync(
                        new(caseId, expectedVersion, context.Actor, key, reason, token)
                        {
                            CallerRequestHash = callerRequestHash,
                            Work = selector,
                            Valuation = new(cards, selection, engineerValueField),
                        },
                        cancellationToken),
                    cancellationToken)).Version;
                var valuations = await listValuations.ExecuteAsync(caseId, selector, cancellationToken);
                var applied = await listAppliedValuations.ExecuteAsync(caseId, selector, cancellationToken);
                var presets = await listValuationPresets.ExecuteAsync(context.Actor, cancellationToken);
                var section = await getValuationSection.ExecuteAsync(new(caseId, context.Actor, Work: selector), cancellationToken);
                return new ValuationSaveToolResult(
                    caseId,
                    savedVersion,
                    valuations.Select(Map).ToArray(),
                    key, applied, presets, VatRegistered(section), replayed);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_valuation_get",
        Title = "Get a guide valuation",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Runs the Valuation section's Get valuation for one guide source and records that source's card on the case with the figures it answers, as a member of staff pressing Get valuation and saving does. Pegasus asks the source's connected provider (Glass's, Brego, Cazana, or CAP through Experian) for the case's confirmed registration and mileage in the guide month, files the provider's own valuation report on the case afterwards and fills an empty case VIN the provider names (Glass's, Brego and Cazana offer both; CAP offers neither). CAP is valued only as it stands today, so its card is always the current month. Outcome Recorded carries the figures; a repeat returns the card as it stands, which can be none. Unavailable (no connected provider, or it could not answer), VehicleAge (the source does not value a vehicle of this age), NoVehicleData (the source holds no data for the registration), MileageTooHigh and MileageTooLow (the source does not value a vehicle at this mileage), Declined (the source answered without a valuation and gave no more specific reason) and AlreadyAsked (the case's card already holds the source's answer for this guide month at the current registration and mileage, the source is still answering that ask, or its answer is from before Pegasus kept the figures, so it is not asked or charged again) record nothing. Adopting a basis card, which writes the report's Retail and Trade values and the Engineer's Value, stays with pegasus_valuation_save; an Engineer's own figure stays with pegasus_assessment_update. A source is asked once per case and guide month at its confirmed registration and mileage: only an answer with figures uses that ask, and a corrected registration or mileage allows one more. An answer already paid for that no card of the work holds is Recorded from its stored figures, with no second ask or charge. Needs the expected case version.")]
    public async Task<ValuationGetToolResult> GetValuationAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("The guide source to value with: Glasses, Cazana, Brego, SuperCap or Cap.")] string source,
        [Description("The guide month to value in, yyyy-MM; omit for the case's accident month (CAP, or a case with no accident date: the current month).")] string? guideMonth = null,
        [Description("Why the valuation is being recorded (case history reason).")] string? reason = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_valuation_get",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (selector, _) = await AutomationCaseWork.ReadWorkAsync(
                    getCaseHeader, caseId, context.Actor, work, cancellationToken);
                var valuationSource = ParseGuideSource(source);
                // An omitted month is the fetch's own default: the accident month, else the current one.
                var month = ParseGuideMonth(guideMonth);
                var callerRequestHash = AutomationReplayHash.For("pegasus_valuation_get", context.Actor,
                    new { expectedVersion, source, guideMonth, reason, work });
                var replay = await findWorkspaceSave.FindValuationReplayAsync(
                    caseId, key, context.Actor, callerRequestHash, cancellationToken);
                if (replay is not null)
                {
                    var current = await listValuations.ExecuteAsync(caseId, selector, cancellationToken);
                    var card = current.FirstOrDefault(item => item.Details.Source == replay.Source
                        && item.Details.GuideMonth == replay.GuideMonth);
                    var header = await getCaseHeader.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                        ?? throw new McpException("The case was not found.");
                    var suggested = await listAppliedValuations.SuggestedPriorTotalLossAsync(caseId, selector, cancellationToken);
                    return new ValuationGetToolResult(caseId, "Recorded", null,
                        card?.Details.RetailValue, card?.Details.TradeValue,
                        card?.Details.GuideMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        header.Workflow.Version, current.Select(Map).ToArray(), key, suggested, IsReplay: true);
                }
                var fetched = await leases.RunCaseAsync(
                    caseId,
                    expectedVersion,
                    editLeaseToken,
                    context.Actor,
                    key,
                    async token =>
                    {
                        GuideValuationQuote quote;
                        try
                        {
                            quote = await fetchGuideValuation.ExecuteAsync(
                                new(caseId, expectedVersion, context.Actor, key, token, valuationSource, month) { Work = selector },
                                cancellationToken);
                        }
                        catch (GuideValuationProviderUnavailableException)
                        {
                            return new FetchedValuation(
                                "Unavailable", CaseWorkspaceLabels.Valuation.Unavailable(valuationSource), null, null);
                        }
                        catch (GuideValuationNotValuedException notValued)
                        {
                            return new FetchedValuation(
                                notValued.Reason.ToString(), CaseWorkspaceLabels.Valuation.NotValued(valuationSource, notValued.Reason), null, null);
                        }
                        catch (GuideValuationAlreadyFetchedException)
                        {
                            return new FetchedValuation(
                                "AlreadyAsked", CaseWorkspaceLabels.Valuation.AlreadyFetched(valuationSource), null, null);
                        }

                        // The fetched figures are recorded as the card's Save records them.
                        // A VIN the fetch filled advanced the version as system work, which
                        // the lease this command holds still covers.
                        var recordedAt = LondonCalendar.TimeAt(timeProvider.GetUtcNow());
                        var card = new ValuationDetails(
                            valuationSource,
                            DateOnly.FromDateTime(recordedAt),
                            TimeOnly.FromDateTime(recordedAt),
                            // A guide card carries no mileage: the Case's own is used.
                            null,
                            quote.RetailValue,
                            quote.TradeValue,
                            quote.GuideMonth,
                            // Which ask gave these figures, as the Case page's own
                            // Get valuation carries it: the card is tied to it.
                            quote.AnswerId);
                        var saved = await saveCaseWorkspace.ExecuteAsync(
                            new(caseId, expectedVersion, context.Actor, key, reason, token)
                            {
                                CallerRequestHash = callerRequestHash,
                                CallerValuationTarget = new(valuationSource, quote.GuideMonth),
                                Work = selector,
                                Valuation = new([card], null),
                            },
                            cancellationToken);
                        return new FetchedValuation("Recorded", null, quote, saved.Version);
                    },
                    cancellationToken);
                var valuations = await listValuations.ExecuteAsync(caseId, selector, cancellationToken);
                var suggestedPtl = await listAppliedValuations.SuggestedPriorTotalLossAsync(
                    caseId, selector, cancellationToken);
                return new ValuationGetToolResult(
                    caseId,
                    fetched.Outcome,
                    fetched.Message,
                    fetched.Quote?.RetailValue,
                    fetched.Quote?.TradeValue,
                    fetched.Quote?.GuideMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    fetched.CaseVersion,
                    valuations.Select(Map).ToArray(),
                    key,
                    suggestedPtl);
            },
            cancellationToken);
    }

    private sealed record FetchedValuation(
        string Outcome, string? Message, GuideValuationQuote? Quote, long? CaseVersion);

    /// <summary>
    /// The Engineer's Value an adoption's save carries: the calculation's
    /// figure, so the Engineer's Value follows the chosen card in the same
    /// save as Retail and Trade (operator, 31 December 2026: "set the
    /// engineer's value on adoption"). The figure is the preview's, which is
    /// what the Save uses, from the basis card as the save leaves it: the card
    /// this call posts for the basis source, else the recorded one. Null when
    /// that card is not found or holds no retail, which the save refuses.
    /// </summary>
    private async Task<decimal?> AdoptedEngineerValueAsync(
        Guid caseId,
        CaseWorkSelector work,
        ActionActor actor,
        ValuationCalculationSelection selection,
        ValuationDetails[] cards,
        CancellationToken cancellationToken)
    {
        var recorded = await listValuations.ExecuteAsync(caseId, work, cancellationToken);
        CaseValuation? chosen = null;
        if (selection.GuideValuationId != Guid.Empty)
        {
            chosen = recorded.FirstOrDefault(card => card.ValuationId == selection.GuideValuationId);
            if (chosen is null)
            {
                return null;
            }
        }
        if ((chosen?.Details.Source ?? selection.GuideSource) is not { } source)
        {
            return null;
        }
        var posted = cards.LastOrDefault(card => card.Source == source && !ValuationPolicy.IsEmptyCard(card));
        var basis = posted ?? (chosen ?? recorded.FirstOrDefault(card => card.Details.Source == source))?.Details;
        if (basis?.RetailValue is not { } retail)
        {
            return null;
        }
        var preview = await previewValuation.ExecuteAsync(
            new(caseId, actor, selection) { GuideRetailValue = retail, Work = work },
            cancellationToken);
        return ValuationCalculationPolicy.AcceptedValue(preview.Calculation);
    }

    internal static ValuationCalculationSelection SelectionOf(ValuationAdoptionToolInput adoption) =>
        new(adoption.GuideValuationId ?? Guid.Empty, adoption.CommercialVat, adoption.PriorTotalLossPercentage,
            [.. (adoption.Additions ?? [])
                .Select(addition => new ValuationAdditionSelection(addition.PresetId, addition.PresetVersion, addition.Label, addition.Amount))
                .Where(addition => addition.Counts)], adoption.ConditionDeduction)
        {
            GuideSource = adoption.GuideSource is { } source ? ParseCardSource(source) : null,
        };

    private static bool? VatRegistered(CaseValuationSection? section) =>
        section is null ? null : (section.Data.Instruction.VatStatus.Confirmed ?? section.Data.Instruction.VatStatus.Fact)?.Value == true;

    /// <summary>The sources a saved card takes: the guides and typed market research.</summary>
    internal static readonly string[] CardSourceNames =
        [.. Enum.GetValues<ValuationSource>().Where(ValuationSources.IsTypedCard).Select(source => source.ToString())];

    /// <summary>The guides pegasus_valuation_get can fetch.</summary>
    internal static readonly string[] GuideSourceNames =
        [.. Enum.GetValues<ValuationSource>().Where(ValuationSources.IsGuide).Select(source => source.ToString())];

    private static ValuationSource ParseCardSource(string value) =>
        ParseSource(value, ValuationSources.IsTypedCard, CardSourceNames);

    private static ValuationSource ParseGuideSource(string value) =>
        ParseSource(value, ValuationSources.IsGuide, GuideSourceNames);

    private static ValuationSource ParseSource(string value, Func<ValuationSource, bool> accepted, string[] names) =>
        AutomationMcpErrors.TryParseName<ValuationSource>(value, out var parsed) && accepted(parsed)
            ? parsed
            : throw new McpException("The valuation source must be one of: " + string.Join(", ", names) + ".");


    private static DateOnly? ParseGuideMonth(string? value) =>
        AutomationMcpErrors.OptionalMonth(value, "The guide month must be yyyy-MM.");

    private static ValuationToolItem Map(CaseValuation valuation) => new(
        valuation.ValuationId,
        valuation.Details.Source.ToString(),
        valuation.Details.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        valuation.Details.Mileage,
        valuation.Details.RetailValue,
        valuation.Details.TradeValue,
        valuation.Details.GuideMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        valuation.RecordedBy,
        valuation.RecordedAtUtc);
}
