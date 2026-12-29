using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record ImageIntakeToolSummary(
    Guid Id,
    string Reference,
    string Registration,
    string State,
    DateTimeOffset RegisteredAtUtc,
    int ImageCount,
    string Source,
    string? PrincipalCode,
    Guid OriginReceiptId,
    [property: Description("The Case the record is associated with now (an association can change after a reversal); null when it has none. With a t. reference it is a Triage Case: open it with pegasus_triage_get and this caseId. Any other Case opens with pegasus_case_get, which needs the Cases grant.")] Guid? AssociatedCaseId = null,
    [property: Description("The reference of that Case; a t. reference marks a Triage Case.")] string? AssociatedCaseReference = null,
    [property: Description("Why the record was closed, for a Staff-closed record.")] string? ClosureReason = null);

internal sealed record ImageIntakeListToolResult(
    IReadOnlyList<ImageIntakeToolSummary> Items,
    string? NextCursor,
    int Limit,
    string CorrelationId);

internal sealed record ImageIntakeToolImage(
    Guid ReceiptId,
    Guid? AssetId,
    string FileName,
    string MediaType,
    string CustodyState,
    [property: Description("Whether the split_images action of pegasus_image_intake_action takes this image's assetId.")] bool CanSplit = false);

internal sealed record ImageIntakeToolCandidate(
    Guid CaseId,
    string CaseReference,
    long CaseVersion,
    string ConfirmedRegistration,
    string? PrincipalCode,
    bool IsTriage);

internal sealed record ImageIntakeToolPrincipal(Guid PrincipalId, string Code);

/// <summary>
/// The Image Source of a record's photographs as its page shows it: the chat
/// they came from, who sent them, the chat's confirmed contacts by type, and
/// the active Principals they suggest. Carried only for a caller that also
/// holds the WhatsApp scope, because it is read from the chats.
/// </summary>
internal sealed record ImageIntakeChatRegistrationMessageToolItem(
    Guid MessageId,
    DateTimeOffset TimestampUtc,
    string Sender,
    string Text,
    IReadOnlyList<string> Registrations);

internal sealed record ImageIntakeSourceToolItem(
    string ChatName,
    IReadOnlyList<string> Senders,
    IReadOnlyList<ImageIntakeSourceToolContact> Contacts,
    IReadOnlyList<ImageIntakeToolPrincipal> SuggestedPrincipals)
{
    public IReadOnlyList<string>? ChatRegistrations { get; init; }

    public IReadOnlyList<ImageIntakeChatRegistrationMessageToolItem>? RegistrationMessages { get; init; }
}

internal sealed record ImageIntakeSourceToolContact(Guid OrganizationId, string Name, string Role);

internal sealed record ImageIntakeToolHistoryEntry(
    string EventType,
    string ActorKind,
    string ActorSubjectId,
    DateTimeOffset OccurredAtUtc,
    string Reason,
    long BeforeVersion,
    long AfterVersion,
    string? CaseReference);

internal sealed record ImageIntakeToolDetail(
    Guid Id,
    string Reference,
    string Registration,
    string State,
    long Version,
    Guid? PrincipalId,
    string? PrincipalCode,
    Guid OriginReceiptId,
    Guid? SubmissionGroupId,
    string Source,
    DateTimeOffset RegisteredAtUtc,
    Guid? AssociatedCaseId,
    string? AssociatedCaseReference,
    string? ClosureReason,
    DateTimeOffset? ClosedAtUtc,
    IReadOnlyList<ImageIntakeToolImage> Images,
    IReadOnlyList<RegistrationReadingToolItem> Readings,
    IReadOnlyList<ImageIntakeToolCandidate> Candidates,
    string? AutomationWithheld,
    Guid? TriageCaseId,
    string? TriageReference,
    IReadOnlyList<ImageIntakeToolPrincipal> PrincipalOptions,
    IReadOnlyList<ImageIntakeToolHistoryEntry> History,
    string CorrelationId,
    ImageIntakeSourceToolItem? ImageSource = null,
    IReadOnlyList<string>? FilesAlreadyHeld = null,
    [property: Description("split_images only: the Image Intake record the images were split off to.")] Guid? SplitImageIntakeId = null,
    string? SplitImageIntakeReference = null,
    [property: Description("set_principal, close and correct_registration only: whether the operation key had already recorded this change.")] bool? IsReplay = null);

/// <summary>
/// The Image Intake record (staff label Vehicle images) for the Automation
/// Actor: the list the Cases page's images awaiting instruction shows, the
/// record as its page shows it, and the page's four changes, recording the known
/// Principal, Close with reason, correcting the registration and splitting images
/// off, through the same Core commands under <c>automation.intake</c>. Each change presents an Image Intake lease from
/// <c>pegasus_edit_begin</c>, or holds the record's edit scope for its one
/// command.
/// </summary>
[McpServerToolType]
internal sealed class ImageIntakeMcpTools(
    IImageIntakeStore imageIntakes,
    Pegasus.Core.Intake.IUploadImageReview imageFilings,
    IVrmSuggestionStore vrmSuggestions,
    IImageIntakeCaseCandidates caseCandidates,
    ITriageQueries triages,
    OneCommandEdit leases,
    CorrectImageIntakeRegistration correctRegistration,
    SplitImageIntake splitImages,
    ListAwaitingImageIntakesByCursor listAwaiting,
    FindImageIntakesByCursor find,
    AutomationMcpAuditor auditor,
    IImageIntakeSourceReads? sourceReads = null,
    Pegasus.Web.WhatsApp.WhatsAppBridgeSettings? whatsAppBridge = null)
{
    private const string IdDescription = "The Image Intake record identifier (id from pegasus_image_intake_list).";

    /// <summary>
    /// Whether this caller may read what the chats say: the Image Source and
    /// the suggested Principals are read from the WhatsApp messages, so a
    /// connector holding the intake scope alone gets the record without them,
    /// and nothing is read where the reader's token is not configured.
    /// </summary>
    private bool MayReadChats(AutomationActorContext context) =>
        whatsAppBridge?.IsConfigured == true
        && sourceReads is not null
        && context.Scopes.Contains(AutomationMcp.WhatsAppScope, StringComparer.Ordinal);

    [McpServerTool(
        Name = "pegasus_image_intake_list",
        Title = "List or find Vehicle images",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the Image Intake records (staff label Vehicle images) awaiting instruction with no Case, newest first, as the Cases page lists them. Each item carries its id, Image Intake Reference, registration and state; pass the id as imageIntakeId to pegasus_image_intake_get. With reference, registration or both it instead finds records in every state (Awaiting instruction, Merged, Staff-closed), as the Cases page's Search does (with both, the records either one finds, each once, newest first), each with the Case it is associated with now (associatedCaseId and associatedCaseReference; a t. reference is a Triage Case, opened with pegasus_triage_get and that caseId, any other Case with pegasus_case_get under the Cases grant) and its closure reason.")]
    public async Task<ImageIntakeListToolResult> ListAsync(
        [Description("Find the record under this exact Image Intake Reference, in any state. With registration as well, the records either one finds are listed. The result pages with a cursor tied to this lookup.")] string? reference = null,
        [Description("Find the records under this vehicle registration (spaces and case are ignored), newest first, in any state. With reference as well, the records either one finds are listed. The result pages with a cursor tied to this lookup.")] string? registration = null,
        [Description(AutomationToolText.Cursor)] string? cursor = null,
        [Description(AutomationToolText.PageSize)] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_image_intake_list",
            "image-intake",
            async context =>
            {
                if (!string.IsNullOrWhiteSpace(reference) || !string.IsNullOrWhiteSpace(registration))
                {
                    if (!string.IsNullOrWhiteSpace(registration)
                        && ImageIntakeLifecycleRules.NormalizeRegistrationInput(registration).Length == 0)
                    {
                        throw new McpException("registration must hold letters or digits.");
                    }

                    var found = await find.ExecuteAsync(
                        context.Actor, reference, registration, cursor, limit, cancellationToken);
                    return new ImageIntakeListToolResult(
                        found.Items.Select(ToSummary).ToArray(),
                        found.NextCursor,
                        CursorPaging.NormalizeLimit(limit),
                        context.TraceIdentifier);
                }

                var page = await listAwaiting.ExecuteAsync(
                    context.Actor, cursor, limit, cancellationToken);
                return new ImageIntakeListToolResult(
                    page.Items.Select(ToSummary).ToArray(),
                    page.NextCursor,
                    CursorPaging.NormalizeLimit(limit),
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    private static ImageIntakeToolSummary ToSummary(ImageIntakeSummary item) => new(
        item.Id,
        item.ImageIntakeReference,
        item.NormalizedVehicleRegistration,
        item.State.ToString(),
        item.RegisteredAtUtc,
        item.ImageCount,
        item.Source.ToString(),
        item.PrincipalCode,
        item.OriginReceiptId,
        item.AssociatedCaseId,
        item.AssociatedCaseReference,
        item.ClosureReason);

    [McpServerTool(
        Name = "pegasus_image_intake_get",
        Title = "Get a Vehicle images record",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Gets one Image Intake record (staff label Vehicle images) as its page shows it: Image Intake Reference, registration, state and version, the known Principal, the Case it is associated with, its images, its registration readings, the eligible Cases its registration matches while it has none, why automatic association leaves it to staff, the Triage its origin opened, its history, and the active Principals pegasus_image_intake_action set_principal takes. For a record whose photographs came from a WhatsApp chat, a caller holding the WhatsApp scope as well also gets imageSource: the chat, who sent, its confirmed contacts by type and the Principals they suggest; it is read, never stored, and a suggested Principal is not the known Principal. Notes and History are read with pegasus_intake_record_get. set_principal, close and correct_registration are offered while state is AwaitingInstruction, and refused once it is MergedIntoInstructionCase or StaffClosed, when Principal, registration, notes and photographs can no longer change.")]
    public async Task<ImageIntakeToolDetail> GetAsync(
        [Description(IdDescription)] Guid imageIntakeId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_image_intake_get",
            AutomationMcpAuditor.Resource(imageIntakeId),
            context => ReadDetailAsync(
                AutomationMcpErrors.RequireId(imageIntakeId, "Image Intake record identifier"),
                context.TraceIdentifier,
                MayReadChats(context),
                cancellationToken),
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_image_intake_action",
        Title = "Act on a Vehicle images record",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One change to an Image Intake record (staff label Vehicle images), as on its page. set_principal records, replaces or clears the known Principal: principalId from pegasus_image_intake_get principalOptions, or omitted for Not known; it takes no reason. close is Close with reason: the record leaves those awaiting instruction for good. correct_registration corrects the as-read registration of a record awaiting its Case: vehicleRegistration, and it takes no reason; the correction is a named history event that states the old and the new registration, the Image reference keeps its name, and pairing runs again on the corrected registration. split_images moves the images named by assetIds to a new Image Intake record under vehicleRegistration, with a reason: for a record whose images show two vehicles. It takes the images pegasus_image_intake_get marks canSplit (never one inside a PDF or a Word file), of a record awaiting instruction with no linked Case; the new record is named by splitImageIntakeId and splitImageIntakeReference, and in both records' history. Each needs the record version from pegasus_image_intake_get and returns the updated record. The same key repeating a recorded set_principal, close or correct_registration returns the record as it stands, with isReplay true; the key with other details is refused.")]
    public async Task<ImageIntakeToolDetail> ActAsync(
        [Description(IdDescription)] Guid imageIntakeId,
        [Description("set_principal, close, correct_registration or split_images.")] string action,
        [Description("The record version the caller observed; a stale value fails closed.")] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("set_principal only: the active Principal's identifier; omit for Not known.")] Guid? principalId = null,
        [Description("close: why the record is closed, at most 500 characters. split_images: why the images are split, at most 440 characters.")] string? reason = null,
        [Description("correct_registration: the vehicle registration as it should read. split_images: the registration of the images split off. It is uppercased and separators are removed, as register_images takes it.")] string? vehicleRegistration = null,
        [Description("split_images only: assetId of each image to split off, from pegasus_image_intake_get images.")] IReadOnlyList<Guid>? assetIds = null,
        [Description(AutomationToolText.ImageIntakeLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_image_intake_action",
            AutomationMcpAuditor.Resource(imageIntakeId),
            operationKey,
            async (context, key) =>
            {
                var id = AutomationMcpErrors.RequireId(imageIntakeId, "Image Intake record identifier");
                var close = false;
                var correct = false;
                var split = false;
                if (assetIds is not null && action?.Trim() is not "split_images")
                {
                    throw new McpException("Only split_images takes assetIds.");
                }

                switch (action?.Trim())
                {
                    case "set_principal":
                        if (reason is not null || vehicleRegistration is not null)
                        {
                            throw new McpException("set_principal takes principalId and no reason or vehicleRegistration.");
                        }

                        break;
                    case "close":
                        close = true;
                        if (principalId is not null || vehicleRegistration is not null)
                        {
                            throw new McpException("close takes reason and no principalId or vehicleRegistration.");
                        }

                        break;
                    case "correct_registration":
                        correct = true;
                        if (principalId is not null || reason is not null)
                        {
                            throw new McpException("correct_registration takes vehicleRegistration and no principalId or reason.");
                        }

                        break;
                    case "split_images":
                        split = true;
                        if (principalId is not null)
                        {
                            throw new McpException("split_images takes assetIds, vehicleRegistration and reason, and no principalId.");
                        }

                        break;
                    default:
                        throw new McpException("action must be set_principal, close, correct_registration or split_images.");
                }
                _ = await imageIntakes.GetAsync(id, cancellationToken)
                    ?? throw new McpException("The Image Intake record was not found.");
                // Core's own refusal of a missing registration is read before any
                // lease is claimed, as a page's form refuses it before posting.
                var correction = correct
                    ? new CorrectImageIntakeRegistrationRequest(
                        id, ImageIntakeLifecycleRules.NormalizeRegistrationInput(vehicleRegistration), context.Actor, expectedVersion)
                    { OperationKey = key }
                    : null;
                if (correction is not null)
                {
                    ImageIntakeLifecycleRules.ValidateCorrectRegistration(correction);
                }

                var closure = new CloseImageInitiatedCaseRequest(
                    id, context.Actor, key, reason ?? string.Empty, expectedVersion);
                var principal = new SetImageIntakePrincipalRequest(id, principalId, context.Actor, expectedVersion)
                { OperationKey = key };
                var splitRequest = split
                    ? new SplitImageIntakeRequest(
                        Pegasus.Core.Intake.IntakeRecord.VehicleImages(id), assetIds ?? [],
                        ImageIntakeLifecycleRules.NormalizeRegistrationInput(vehicleRegistration), context.Actor,
                        AutomationMcpErrors.DeriveOperationGuid("split-images", context.Actor, key).ToString("N"),
                        reason ?? string.Empty)
                    { ExpectedVersion = expectedVersion }
                    : null;
                // Each act moved the record on, so a repeat of its key is
                // answered before the version and the lease are looked at.
                bool? isReplay = null;
                var splitOff = splitRequest is null
                    ? null
                    : await splitImages.FindReplayAsync(splitRequest, cancellationToken);
                if (splitOff is not null)
                {
                    return await ReadSplitAsync(splitOff);
                }

                if (!split)
                {
                    isReplay = correction is not null
                        ? await imageIntakes.IsRecordedAsync(correction, cancellationToken)
                        : close
                            ? await imageIntakes.IsRecordedAsync(closure, cancellationToken)
                            : await imageIntakes.IsRecordedAsync(principal, cancellationToken);
                    if (isReplay is true)
                    {
                        return await ReadSplitAsync(null);
                    }
                }

                try
                {
                    await leases.RunScopeAsync(
                        EditScopeKind.ImageIntake,
                        id,
                        expectedVersion,
                        editLeaseToken,
                        context.Actor,
                        key,
                        async token =>
                        {
                            if (splitRequest is not null)
                            {
                                splitOff = (await splitImages.ExecuteAsync(
                                    splitRequest with { EditLeaseToken = token }, cancellationToken)).Record;
                            }
                            else if (correction is not null)
                            {
                                await correctRegistration.ExecuteAsync(correction with { EditLeaseToken = token }, cancellationToken);
                            }
                            else if (close)
                            {
                                await imageIntakes.CloseAsync(closure with { EditLeaseToken = token }, cancellationToken);
                            }
                            else
                            {
                                await imageIntakes.SetPrincipalAsync(principal with { EditLeaseToken = token }, cancellationToken);
                            }

                            return true;
                        },
                        cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // The store refuses a record that moved past the version read
                    // as changed; the refusal names the version it is at now.
                    var current = await imageIntakes.GetAsync(id, cancellationToken);
                    throw new EditScopeVersionConflictException(
                        EditScopeKind.ImageIntake,
                        id,
                        expectedVersion,
                        current?.LifecycleVersion ?? expectedVersion);
                }

                return await ReadSplitAsync(splitOff);

                async Task<ImageIntakeToolDetail> ReadSplitAsync(ImageIntakeRecord? made) =>
                    await ReadDetailAsync(id, AutomationMcpAuditor.CorrelationId(context, key), MayReadChats(context), cancellationToken)
                        with
                        {
                            SplitImageIntakeId = made?.Id,
                            SplitImageIntakeReference = made?.ImageIntakeReference,
                            IsReplay = isReplay
                        };
            },
            cancellationToken);
    }

    /// <summary>The record and what its page reads beside it.</summary>
    private async Task<ImageIntakeToolDetail> ReadDetailAsync(
        Guid id,
        string correlationId,
        bool mayReadChats,
        CancellationToken cancellationToken)
    {
        var detail = await imageIntakes.GetAsync(id, cancellationToken)
            ?? throw new McpException("The Image Intake record was not found.");
        var record = detail.Record;
        var images = await imageIntakes.ListImagesAsync(id, cancellationToken);
        var readings = await vrmSuggestions.ListForReceiptAsync(record.Origin.ReceiptId, cancellationToken);
        IReadOnlyList<ImageIntakeCaseCandidate> candidates = detail.AssociatedCaseId is null
            ? await caseCandidates.FindEligibleByRegistrationAsync(record.NormalizedVehicleRegistration, cancellationToken)
            : [];
        var triage = await triages.GetByOriginReceiptAsync(record.Origin.ReceiptId, cancellationToken);
        var principals = await imageIntakes.ListActivePrincipalsAsync(cancellationToken);
        var history = await imageIntakes.ListHistoryAsync(id, cancellationToken);
        var withheld = detail.State == ImageInitiatedCaseState.AwaitingInstruction
            ? ImageIntakeCasePairing.ExplainWithheld(
                candidates,
                record.NormalizedVehicleRegistration,
                record.PrincipalId,
                detail.GroupExpectedMemberCount,
                detail.DeclaredIncidentDate)
            : null;
        var splittable = ImageIntakeSplitRules.SplittableImages(detail, images);
        return new ImageIntakeToolDetail(
            record.Id,
            record.ImageIntakeReference,
            record.NormalizedVehicleRegistration,
            detail.State.ToString(),
            detail.LifecycleVersion,
            record.PrincipalId,
            detail.PrincipalCode,
            record.Origin.ReceiptId,
            record.SubmissionGroupId,
            record.Origin.SourceIdentity.Channel.ToString(),
            detail.RegisteredAtUtc,
            detail.AssociatedCaseId,
            detail.AssociatedCaseReference,
            detail.ClosureReason,
            detail.ClosedAtUtc,
            images.Select(image => new ImageIntakeToolImage(
                image.ReceiptId,
                image.AssetId,
                image.FileName,
                image.MediaType,
                image.CustodyState.ToString(),
                image.AssetId is { } assetId && splittable.Contains(assetId))).ToArray(),
            readings.Select(RegistrationReadingToolItem.From).ToArray(),
            candidates.Select(candidate => new ImageIntakeToolCandidate(
                candidate.CaseId,
                candidate.CaseReference,
                candidate.CaseVersion,
                candidate.ConfirmedRegistration,
                candidate.PrincipalCode,
                candidate.IsTriage)).ToArray(),
            withheld?.ToString(),
            triage?.CaseId,
            triage?.Reference,
            principals.Select(principal => new ImageIntakeToolPrincipal(principal.Id, principal.Code)).ToArray(),
            history.Select(entry => new ImageIntakeToolHistoryEntry(
                entry.EventType,
                entry.Actor.Kind.ToString(),
                entry.Actor.SubjectId,
                entry.OccurredAtUtc,
                entry.Reason,
                entry.BeforeVersion,
                entry.AfterVersion,
                entry.CaseReference)).ToArray(),
            correlationId,
            mayReadChats && record.Origin.SourceIdentity.Channel == Pegasus.Core.Intake.IntakeSourceChannel.WhatsApp
                ? ImageSourceToolItem.From(await sourceReads!.ReadAsync([record.Origin.SourceIdentity.ExternalReceiptToken], cancellationToken))
                : null,
            detail.AssociatedCaseId is { } destination
                ? await imageFilings.FilesAlreadyHeldAsync(
                    images.Select(image => image.ReceiptId).Distinct().ToArray(), destination, cancellationToken)
                : []);
    }
}

internal static class ImageSourceToolItem
{
    public static ImageIntakeSourceToolItem? From(ImageIntakeSource? source, bool includeChatRegistrations = false) =>
        source is null
            ? null
            : new(
                source.ChatName,
                source.Senders,
                [.. source.Contacts.Select(contact => new ImageIntakeSourceToolContact(
                    contact.OrganizationId,
                    contact.Name,
                    OperatorLabels.Contacts.Type(contact.Role)))],
                [.. source.SuggestedPrincipals.Select(principal => new ImageIntakeToolPrincipal(principal.Id, principal.Code))])
            {
                ChatRegistrations = includeChatRegistrations ? source.ChatRegistrations : null,
                RegistrationMessages = includeChatRegistrations
                    ? [.. source.RegistrationMessages.Select(message =>
                        new ImageIntakeChatRegistrationMessageToolItem(
                            message.MessageId,
                            message.TimestampUtc,
                            message.Sender,
                            message.Text,
                            message.Registrations))]
                    : null
            };
}
