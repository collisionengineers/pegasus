using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Web.WhatsApp;
using Labels = Pegasus.Web.Presentation.OperatorLabels.WorkflowConfiguration;

namespace Pegasus.Web.Pages.Administration;

/// <summary>
/// Workflow configuration: one panel per concern, each with its own
/// Save (v50 A to E). A panel posts only its
/// own settings; the handler reads the stored settings, lays the panel's over
/// them and saves under the version the page was drawn with, so a save made
/// after another Administrator's is still refused. Send a photo link's
/// settings are on Administration › Photo links and are kept as stored.
/// Workflow profiles lists the requirements and prompts. Each row is a
/// record of its own, saved under its own version, as is each recognised
/// insurer's Audit reports setting.
/// </summary>
[Authorize(Policy = StaffRoleNames.Administrator)]
public sealed class ConfigurationModel(
    GetWorkflowConfiguration getWorkflowConfiguration,
    UpdateWorkflowConfiguration updateWorkflowConfiguration,
    ListWorkflowProfiles listWorkflowProfiles,
    SaveWorkflowProfile saveWorkflowProfile,
    RemoveWorkflowProfile removeWorkflowProfile,
    InsurerAuditReportsAdministration insurerAuditReports,
    LabourRateCardAdministration rateCards,
    ICaseReferenceSuffixControl caseReferenceSuffix,
    WhatsAppBridgeSettings whatsApp) : AdministrationPageModel
{
    /// <summary>The panel a post came from.</summary>
    private enum Panel { Reference, Targets, WhatsApp }

    /// <summary>One switch of a profile: the name it posts under, what staff read and how it stands.</summary>
    public sealed record ProfileSwitch(string Field, string Label, Func<WorkflowProfileRequirements, bool> Asks);

    /// <summary>The nine switches, in the order their items are asked for; Core owns each name.</summary>
    public static IReadOnlyList<ProfileSwitch> ProfileSwitches { get; } =
    [
        Switch(nameof(WorkflowProfileRequirements.ClaimantName), CaseReadinessItemKey.ClaimantName, requires => requires.ClaimantName),
        Switch(nameof(WorkflowProfileRequirements.ClaimNumber), CaseReadinessItemKey.ClaimNumber, requires => requires.ClaimNumber),
        Switch(nameof(WorkflowProfileRequirements.VehicleRegistration), CaseReadinessItemKey.VehicleRegistration, requires => requires.VehicleRegistration),
        Switch(nameof(WorkflowProfileRequirements.VehicleMake), CaseReadinessItemKey.VehicleMake, requires => requires.VehicleMake),
        Switch(nameof(WorkflowProfileRequirements.VehicleModel), CaseReadinessItemKey.VehicleModel, requires => requires.VehicleModel),
        Switch(nameof(WorkflowProfileRequirements.VehicleMileage), CaseReadinessItemKey.VehicleMileage, requires => requires.VehicleMileage),
        Switch(nameof(WorkflowProfileRequirements.IncidentDate), CaseReadinessItemKey.IncidentDate, requires => requires.IncidentDate),
        Switch(nameof(WorkflowProfileRequirements.InspectionAddress), CaseReadinessItemKey.InspectionAddress, requires => requires.InspectionAddress),
        Switch(nameof(WorkflowProfileRequirements.Images), CaseReadinessItemKey.Images, requires => requires.Images)
    ];

    private static ProfileSwitch Switch(
        string property, CaseReadinessItemKey key, Func<WorkflowProfileRequirements, bool> asks) =>
        new($"Requires.{property}", CaseReadiness.Items.Single(item => item.Key == key).Name, asks);

    /// <summary>One prompt of a profile: the name it posts under, what staff read and how it stands.</summary>
    public sealed record ProfilePrompt(string Field, string Label, Func<WorkflowProfile, CreateAuditPrompt> Stands);

    /// <summary>The two prompts: an Inspection's, then a standalone Audit's.</summary>
    public static IReadOnlyList<ProfilePrompt> ProfilePrompts { get; } =
    [
        new("createAuditPrompt", Labels.CreateAuditPrompt, profile => profile.Prompt),
        new("standaloneAuditPrompt", Labels.StandaloneAuditPrompt, profile => profile.StandaloneAuditPrompt)
    ];

    /// <summary>
    /// One row of the table: a profile as stored, or as typed when its save
    /// was refused. Version 0 is the last row, which adds one.
    /// </summary>
    public sealed record ProfileRow(WorkflowProfile Profile, int Principals, string OperationKey, bool NameRefused = false)
    {
        public bool IsNew => Profile.Version == 0;

        /// <summary>The Default's name is fixed.</summary>
        public bool IsDefault => Profile.Id == WorkflowProfile.DefaultId;

        /// <summary>Only a profile no Principal uses is removed, and never the Default.</summary>
        public bool MayRemove => !IsNew && !IsDefault && Principals == 0;
    }

    public IReadOnlyList<WorkflowProfileUse> Profiles { get; private set; } = [];

    /// <summary>The row whose save was refused, as typed.</summary>
    private ProfileRow? postedProfile;

    /// <summary>Every profile, the Default first, then the empty row, which starts with the Default's answers as stored.</summary>
    public IReadOnlyList<ProfileRow> ProfileRows =>
    [
        .. Profiles.Select(use => postedProfile is { } posted && posted.Profile.Id == use.Profile.Id
            ? posted with { Principals = use.Principals }
            : new ProfileRow(use.Profile, use.Principals, NewOperationKey())),
        postedProfile is { IsNew: true } added && Profiles.All(use => use.Profile.Id != added.Profile.Id)
            ? added
            : new(
                Profiles.Single(use => use.Profile.Id == WorkflowProfile.DefaultId).Profile with
                {
                    Id = Guid.NewGuid(),
                    Name = string.Empty,
                    Version = 0
                },
                Principals: 0,
                NewOperationKey())
    ];

    public CaseWorkflowConfiguration Configuration { get; private set; } = null!;
    public IReadOnlyList<LabourRateCard> RateCards { get; private set; } = [];

    /// <summary>Every insurer Core recognises, with its Audit reports setting as stored.</summary>
    public IReadOnlyList<InsurerAuditReports> Insurers { get; private set; } = [];

    /// <summary>Whether this deployment takes WhatsApp, and so shows its settings.</summary>
    public bool WhatsAppConfigured => whatsApp.IsConfigured;

    /// <summary>The temporary Case/PO suffix switch as stored.</summary>
    public CaseReferenceSuffixSetting CaseReferenceSuffixStored { get; private set; } = null!;

    [BindProperty] public long WorkflowExpectedVersion { get; set; }
    [BindProperty] public string WorkflowOperationKey { get; set; } = NewOperationKey();
    [BindProperty] public bool CaseReferenceSuffix { get; set; }

    /// <summary>The switch's own version the page was drawn with; posted by the Case/PO panel alone.</summary>
    [BindProperty] public int? CaseReferenceSuffixVersion { get; set; }
    [BindProperty] public int? ChaseIntervalDays { get; set; }
    [BindProperty] public int? UnidentifiedTargetDays { get; set; }
    [BindProperty] public int? TriageTargetDays { get; set; }
    [BindProperty] public int? HeldTargetDays { get; set; }
    [BindProperty] public int? ReviewTargetDays { get; set; }
    [BindProperty] public int? AiDraftTargetDays { get; set; }
    [BindProperty] public int? WhatsAppRetentionDays { get; set; }

    /// <summary>
    /// Whether photos from chats linked to a contact are received into Image
    /// Intake; posted by the WhatsApp panel alone, where an unticked box
    /// posts nothing.
    /// </summary>
    [BindProperty] public bool WhatsAppAutoIngestLinkedChatImages { get; set; }

    // The labour-rate cards save together (v50 E): one row per card, each
    // with its own version and operation key.
    [BindProperty] public Guid[] CardIds { get; set; } = [];
    [BindProperty] public string[] HourlyRates { get; set; } = [];
    [BindProperty] public long[] CardVersions { get; set; } = [];
    [BindProperty] public string[] CardOperationKeys { get; set; } = [];

    /// <summary>The rates as typed on a refused save, by card; empty otherwise.</summary>
    public IReadOnlyDictionary<Guid, string> PostedRates { get; private set; } = new Dictionary<Guid, string>();

    /// <summary>
    /// The chase interval and five Work Centre due targets, each with the value
    /// the form carries; Core owns every label and range.
    /// </summary>
    public IReadOnlyList<(WorkflowDaySetting Setting, int? Posted)> WorkflowSettings =>
    [
        (WorkflowDaySetting.ChaseInterval, ChaseIntervalDays),
        (WorkflowDaySetting.UnidentifiedTarget, UnidentifiedTargetDays),
        (WorkflowDaySetting.TriageTarget, TriageTargetDays),
        (WorkflowDaySetting.HeldTarget, HeldTargetDays),
        (WorkflowDaySetting.ReviewTarget, ReviewTargetDays),
        (WorkflowDaySetting.AiDraftTarget, AiDraftTargetDays)
    ];

    /// <summary>The WhatsApp retention box, with the value the form carries.</summary>
    public (WorkflowDaySetting Setting, int? Posted) WhatsAppRetentionSetting =>
        (WorkflowDaySetting.WhatsAppRetention, WhatsAppRetentionDays);

    public string WorkflowInputValue(string field, int? posted) =>
        ModelState.TryGetValue(field, out var entry) && entry.AttemptedValue is { } attempted
            ? attempted
            : posted?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public string RateInputValue(LabourRateCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return PostedRates.TryGetValue(card.Id, out var posted)
            ? posted
            : card.HourlyRate.ToString(CultureInfo.InvariantCulture);
    }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        await LoadAsync(actor, cancellationToken);
        DrawStored();
        return Page();
    }

    /// <summary>
    /// Saves one row of the profiles, or adds one from the last row. Every
    /// save states all nine switches, on or off, and both prompts.
    /// </summary>
    public Task<IActionResult> OnPostSaveProfileAsync(
        Guid profileId,
        string? profileName,
        int? profileVersion,
        string? profileOperationKey,
        string? createAuditPrompt,
        string? standaloneAuditPrompt,
        [FromForm(Name = "Requires")] WorkflowProfileRequirements requires,
        CancellationToken cancellationToken)
    {
        // The page always posts these, each one readable, and its box stops at
        // the longest name. A switch that cannot be read is not its default.
        if (profileId == Guid.Empty
            || profileVersion is not >= 0
            || !IsOperationKeyValid(profileOperationKey)
            || createAuditPrompt is not (CreateAuditPrompts.Never or CreateAuditPrompts.Always or CreateAuditPrompts.OnTotalLoss)
            || standaloneAuditPrompt is not (CreateAuditPrompts.Never or CreateAuditPrompts.Always or CreateAuditPrompts.OnTotalLoss)
            || ProfilePrompts.Any(item => Request.Form[item.Field].Count != 1)
            || profileName?.Trim().Length > WorkflowProfile.MaximumNameLength
            || ProfileSwitches.Any(item => !Request.Form.ContainsKey(item.Field)
                || ModelState.GetFieldValidationState(item.Field) == ModelValidationState.Invalid))
        {
            return Task.FromResult<IActionResult>(BadRequest());
        }

        var version = profileVersion.Value;
        var prompt = CreateAuditPrompts.Parse(createAuditPrompt);
        var auditPrompt = CreateAuditPrompts.Parse(standaloneAuditPrompt);

        return ChangeProfilesAsync(
            actor => saveWorkflowProfile.ExecuteAsync(
                new(
                    profileId, profileName ?? string.Empty, requires, version, actor, profileOperationKey!,
                    prompt, auditPrompt),
                cancellationToken),
            error => postedProfile = new(
                new(profileId, profileName ?? string.Empty, requires, version, prompt, auditPrompt),
                Principals: 0,
                error == WorkflowProfileError.OperationConflict ? NewOperationKey() : profileOperationKey!,
                NameRefused: error is WorkflowProfileError.NameMissing or WorkflowProfileError.DuplicateName),
            cancellationToken);
    }

    public Task<IActionResult> OnPostRemoveProfileAsync(
        Guid profileId,
        int profileVersion,
        string? profileOperationKey,
        CancellationToken cancellationToken) =>
        profileId == Guid.Empty || profileVersion < 1 || !IsOperationKeyValid(profileOperationKey)
            ? Task.FromResult<IActionResult>(BadRequest())
            : ChangeProfilesAsync(
                actor => removeWorkflowProfile.ExecuteAsync(
                    new(profileId, profileVersion, actor, profileOperationKey!), cancellationToken),
                _ => { },
                cancellationToken);

    /// <param name="refused">Keeps what the refused row held, so it is drawn as typed.</param>
    private async Task<IActionResult> ChangeProfilesAsync(
        Func<ActionActor, Task> change,
        Action<WorkflowProfileError> refused,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        ModelState.Remove(nameof(WorkflowOperationKey));
        try
        {
            await change(actor);
            TempData["Confirmation"] = Labels.Saved;
            return RedirectToPage();
        }
        catch (WorkflowProfileException exception) when (exception.Error is not WorkflowProfileError.DefaultIsFixed)
        {
            refused(exception.Error);
            ModelState.AddModelError(string.Empty, exception.Error switch
            {
                WorkflowProfileError.NameMissing => Labels.NameMissing,
                WorkflowProfileError.DuplicateName => Labels.NameTaken,
                WorkflowProfileError.OperationConflict => Labels.FormUsed,
                _ => Labels.Changed
            });
        }
        catch (WorkflowProfileException)
        {
            // The page offers neither a new name for the Default nor its removal.
            return BadRequest();
        }

        await LoadAsync(actor, cancellationToken);
        DrawStored();
        return Page();
    }

    /// <summary>Saves one recognised insurer's Audit reports setting.</summary>
    public async Task<IActionResult> OnPostSaveInsurerAsync(
        string? insurer,
        string? auditReports,
        int? insurerVersion,
        string? insurerOperationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        // The page always posts these, each one readable.
        if (insurer is null
            || !ThirdPartyInsurers.Recognised.Contains(insurer)
            || !ClaimSourceAuditReportsPolicy.IsKnown(auditReports)
            || insurerVersion is not >= 1
            || !IsOperationKeyValid(insurerOperationKey))
        {
            return BadRequest();
        }

        ModelState.Remove(nameof(WorkflowOperationKey));
        try
        {
            await insurerAuditReports.SaveAsync(
                new(
                    insurer, ClaimSourceAuditReportsPolicy.Parse(auditReports!), insurerVersion.Value, actor,
                    insurerOperationKey!),
                cancellationToken);
            TempData["Confirmation"] = Labels.Saved;
            return RedirectToPage();
        }
        catch (WorkflowConfigurationVersionConflictException)
        {
            ModelState.AddModelError(string.Empty, Labels.Changed);
        }
        catch (WorkflowConfigurationOperationConflictException)
        {
            ModelState.AddModelError(string.Empty, Labels.FormUsed);
        }

        await LoadAsync(actor, cancellationToken);
        DrawStored();
        return Page();
    }

    public Task<IActionResult> OnPostSaveReferenceAsync(CancellationToken cancellationToken) =>
        SavePanelAsync(Panel.Reference, cancellationToken);

    public Task<IActionResult> OnPostSaveTargetsAsync(CancellationToken cancellationToken) =>
        SavePanelAsync(Panel.Targets, cancellationToken);

    public Task<IActionResult> OnPostSaveWhatsAppAsync(CancellationToken cancellationToken) =>
        whatsApp.IsConfigured
            ? SavePanelAsync(Panel.WhatsApp, cancellationToken)
            : Task.FromResult<IActionResult>(NotFound());

    private async Task<IActionResult> SavePanelAsync(Panel panel, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();

        // What this panel posted; every other setting is drawn as stored.
        var version = WorkflowExpectedVersion;
        var operationKey = WorkflowOperationKey;
        var (suffix, suffixVersion) = (CaseReferenceSuffix, CaseReferenceSuffixVersion);
        var days = WorkflowSettings.Select(entry => entry.Posted).ToArray();
        var retention = WhatsAppRetentionDays;
        var automaticImageIntake = WhatsAppAutoIngestLinkedChatImages;
        await LoadAsync(actor, cancellationToken);
        DrawStored();
        if (panel != Panel.Reference) WorkflowExpectedVersion = version;
        WorkflowOperationKey = operationKey;
        switch (panel)
        {
            case Panel.Reference:
                (CaseReferenceSuffix, CaseReferenceSuffixVersion) = (suffix, suffixVersion);
                break;
            case Panel.Targets:
                (ChaseIntervalDays, UnidentifiedTargetDays, TriageTargetDays, HeldTargetDays, ReviewTargetDays, AiDraftTargetDays) =
                    (days[0], days[1], days[2], days[3], days[4], days[5]);
                ValidateWorkflowRanges();
                break;
            case Panel.WhatsApp:
                WhatsAppRetentionDays = retention;
                WhatsAppAutoIngestLinkedChatImages = automaticImageIntake;
                ValidateWorkflowRanges();
                break;
        }

        if (WorkflowExpectedVersion < 1 || WorkflowExpectedVersion > int.MaxValue || CaseReferenceSuffixVersion is null or < CaseReferenceSuffixSetting.NeverSetVersion)
            ModelState.AddModelError(string.Empty, "The settings version is invalid. Reload and try again.");
        if (!IsOperationKeyValid(WorkflowOperationKey))
            ModelState.AddModelError(string.Empty, "The form has expired. Reload and try again.");
        if (!ModelState.IsValid) return Page();

        try
        {
            if (panel == Panel.Reference)
            {
                // The suffix switch is its own record: saved only when it
                // changes, so an unchanged save writes no history. A save
                // from a page showing an older version goes to the store,
                // which refuses it.
                if (CaseReferenceSuffix != CaseReferenceSuffixStored.Enabled
                    || CaseReferenceSuffixVersion != CaseReferenceSuffixStored.Version)
                {
                    await caseReferenceSuffix.SetEnabledAsync(
                        CaseReferenceSuffix, CaseReferenceSuffixVersion!.Value, actor, WorkflowOperationKey, cancellationToken);
                }
            }
            else
            {
                // ValidateWorkflowRanges refused every missing value above; the
                // other panels' values are the stored ones.
                await updateWorkflowConfiguration.ExecuteAsync(
                    new(checked((int)WorkflowExpectedVersion), actor, WorkflowOperationKey)
                    {
                        ChaseIntervalDays = ChaseIntervalDays!.Value,
                        UnidentifiedTargetDays = UnidentifiedTargetDays!.Value,
                        TriageTargetDays = TriageTargetDays!.Value,
                        HeldTargetDays = HeldTargetDays!.Value,
                        ReviewTargetDays = ReviewTargetDays!.Value,
                        AiDraftTargetDays = AiDraftTargetDays!.Value,
                        WhatsAppRetentionDays = WhatsAppRetentionDays!.Value,
                        WhatsAppAutoIngestLinkedChatImages = WhatsAppAutoIngestLinkedChatImages,
                        PhotoLinkStartMode = Configuration.PhotoLinkStartMode,
                        PhotoLinkStartLiveCameraOnly = Configuration.PhotoLinkStartLiveCameraOnly,
                        PhotoLinkStartOriginals = Configuration.PhotoLinkStartOriginals,
                        PhotoLinkLifetimesOffered = Configuration.PhotoLinkLifetimesOffered,
                        PhotoLinkDefaultLifetimeDays = Configuration.PhotoLinkDefaultLifetimeDays
                    },
                    cancellationToken);
            }

            TempData["Confirmation"] = Labels.Saved;
            return RedirectToPage();
        }
        catch (WorkflowConfigurationVersionConflictException)
        {
            ModelState.AddModelError(string.Empty, Labels.Changed);
        }
        catch (WorkflowConfigurationOperationConflictException)
        {
            ModelState.AddModelError(string.Empty, Labels.FormUsed);
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }

        return Page();
    }

    /// <summary>
    /// Saves whichever labour-rate card the Administrator changed (v50 E), each
    /// under its own version; an unchanged card is not written.
    /// </summary>
    public async Task<IActionResult> OnPostSaveCardsAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        ModelState.Remove(nameof(WorkflowOperationKey));
        var posted = CardIds.Length == HourlyRates.Length
            && CardIds.Length == CardVersions.Length
            && CardIds.Length == CardOperationKeys.Length;
        await LoadAsync(actor, cancellationToken);
        DrawStored();
        if (!posted || CardIds.Length == 0)
        {
            ModelState.AddModelError(string.Empty, "The rate-card form has expired. Reload the page and try again.");
            return Page();
        }

        PostedRates = CardIds.Zip(HourlyRates).ToDictionary(pair => pair.First, pair => pair.Second ?? string.Empty);
        var changes = new List<(LabourRateCard Card, decimal Rate, long Version, string Key)>();
        for (var index = 0; index < CardIds.Length; index++)
        {
            var card = RateCards.FirstOrDefault(candidate => candidate.Id == CardIds[index]);
            if (card is null || !IsOperationKeyValid(CardOperationKeys[index]))
            {
                ModelState.AddModelError(string.Empty, "The rate-card form has expired. Reload the page and try again.");
                return Page();
            }

            // The box is a required number box; a rate it cannot hold is not the page's post.
            if (!decimal.TryParse(HourlyRates[index], NumberStyles.Number, CultureInfo.InvariantCulture, out var rate))
            {
                return BadRequest();
            }

            if (rate != card.HourlyRate)
            {
                changes.Add((card, rate, CardVersions[index], CardOperationKeys[index]));
            }
        }

        try
        {
            foreach (var (card, rate, version, key) in changes)
            {
                await rateCards.SaveAsync(new(card.Id, rate, version, actor, Reason: null, key), cancellationToken);
            }

            TempData["Confirmation"] = Labels.CardSaved;
            return RedirectToPage();
        }
        catch (LabourRateCardConflictException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }

        // A card saved before the refusal shows as stored; the rest as typed.
        await LoadAsync(actor, cancellationToken);
        return Page();
    }

    // A value the binder could not read keeps the binder's own refusal; an
    // omitted or out-of-range value is refused with the setting's range.
    private void ValidateWorkflowRanges()
    {
        foreach (var (setting, posted) in WorkflowSettings.Append(WhatsAppRetentionSetting))
        {
            if (!setting.Accepts(posted)
                && ModelState.GetFieldValidationState(setting.Field) != ModelValidationState.Invalid)
            {
                ModelState.AddModelError(setting.Field, setting.RangeMessage);
            }
        }
    }

    private async Task LoadAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        // Independent reads, each on a context of its own from the factory,
        // so they run side by side.
        var configuration = getWorkflowConfiguration.ExecuteAsync(actor, cancellationToken);
        var cards = rateCards.ListAsync(actor, cancellationToken);
        var suffix = caseReferenceSuffix.ReadAsync(cancellationToken);
        var profiles = listWorkflowProfiles.ExecuteAsync(actor, cancellationToken);
        var insurers = insurerAuditReports.ListAsync(actor, cancellationToken);
        await Task.WhenAll(configuration, cards, suffix, profiles, insurers);
        Configuration = await configuration;
        RateCards = await cards;
        CaseReferenceSuffixStored = await suffix;
        Profiles = await profiles;
        Insurers = await insurers;
    }

    /// <summary>Every panel's values as stored, with a fresh version and operation key.</summary>
    private void DrawStored()
    {
        WorkflowExpectedVersion = Configuration.PolicyVersion;
        WorkflowOperationKey = NewOperationKey();
        CaseReferenceSuffix = CaseReferenceSuffixStored.Enabled;
        CaseReferenceSuffixVersion = CaseReferenceSuffixStored.Version;
        ChaseIntervalDays = Configuration.ChaseIntervalDays;
        UnidentifiedTargetDays = Configuration.UnidentifiedTargetDays;
        TriageTargetDays = Configuration.TriageTargetDays;
        HeldTargetDays = Configuration.HeldTargetDays;
        ReviewTargetDays = Configuration.ReviewTargetDays;
        AiDraftTargetDays = Configuration.AiDraftTargetDays;
        WhatsAppRetentionDays = Configuration.WhatsAppRetentionDays;
        WhatsAppAutoIngestLinkedChatImages = Configuration.WhatsAppAutoIngestLinkedChatImages;
    }
}
