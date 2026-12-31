using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;
using Pegasus.Web.Intake;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record UnidentifiedToolItem(
    Guid Id,
    string Reference,
    string OriginKind,
    Guid OriginId,
    string ReasonCode,
    string SafeDetail,
    string State,
    DateTimeOffset CreatedAtUtc,
    long Version,
    bool IsReplay = false);

internal sealed record UnidentifiedListToolResult(
    IReadOnlyList<UnidentifiedQueueToolItem> Items,
    string? NextCursor,
    int Limit,
    string CorrelationId);

internal sealed record UnidentifiedQueueToolItem(
    Guid Id,
    string Reference,
    string MediaKind,
    string? FileName,
    string? EmailSubject,
    string? EmailSender,
    DateTimeOffset ReceivedAtUtc,
    string ReasonCode,
    [property: Description("A closed item's reason for closing; null for an open item.")] string? ClosedReason = null);

internal sealed record UnidentifiedToolDetail(
    UnidentifiedToolItem Item,
    IReadOnlyList<UnidentifiedSourceToolItem> Sources,
    IReadOnlyList<UnidentifiedHistoryEntry> History,
    IReadOnlyList<UnidentifiedReadingToolItem> Readings,
    bool CanRegisterImages,
    string? SuggestedRegistration,
    string CorrelationId,
    ImageIntakeSourceToolItem? ImageSource = null,
    IReadOnlyList<string>? FilesAlreadyHeld = null,
    bool CanLinkCase = false,
    long? ReceiptVersion = null,
    IReadOnlyList<UnidentifiedLinkDestinationToolItem>? LinkDestinations = null,
    Guid? SourceMessageId = null,
    [property: Description("The images the record shows.")] IReadOnlyList<UnidentifiedImageToolItem>? Images = null);

/// <summary>
/// A Case or Triage Case the item's received file may be linked to, with the
/// version <c>link_case</c> checks: the Case workflow version, or the Triage
/// version for a Triage Case.
/// </summary>
internal sealed record UnidentifiedLinkDestinationToolItem(
    Guid CaseId,
    string Reference,
    string? Registration,
    string? Claimant,
    string? Principal,
    string? State,
    string? TriageState,
    bool IsTriageCase,
    long Version);

/// <summary>
/// One registration reading of retained image material: what the plate
/// recognition read from one image and the staff decision on it.
/// </summary>
internal record RegistrationReadingToolItem(
    Guid Id,
    Guid ReceiptId,
    string Outcome,
    string? SuggestedRegistration,
    double? Confidence,
    string Disposition,
    string? DispositionReason,
    DateTimeOffset OccurredAtUtc)
{
    public static RegistrationReadingToolItem From(ImageVrmSuggestion reading) => new(
        reading.Id,
        reading.IntakeReceiptId,
        reading.Outcome.ToString(),
        reading.SuggestedRegistration,
        reading.Confidence,
        reading.Disposition.ToString(),
        reading.DispositionReason,
        reading.OccurredAtUtc);
}

/// <summary>
/// A registration reading as the Unidentified record shows it, with whether
/// the record offers Dismiss on it.
/// </summary>
internal sealed record UnidentifiedReadingToolItem(
    Guid Id,
    Guid ReceiptId,
    string Outcome,
    string? SuggestedRegistration,
    double? Confidence,
    string Disposition,
    string? DispositionReason,
    DateTimeOffset OccurredAtUtc,
    bool CanDismiss)
    : RegistrationReadingToolItem(
        Id,
        ReceiptId,
        Outcome,
        SuggestedRegistration,
        Confidence,
        Disposition,
        DispositionReason,
        OccurredAtUtc)
{
    public static UnidentifiedReadingToolItem From(ImageVrmSuggestion reading, UnidentifiedItemContext itemContext) => new(
        reading.Id,
        reading.IntakeReceiptId,
        reading.Outcome.ToString(),
        reading.SuggestedRegistration,
        reading.Confidence,
        reading.Disposition.ToString(),
        reading.DispositionReason,
        reading.OccurredAtUtc,
        itemContext.OffersDismiss(reading));
}

internal sealed record UnidentifiedActionToolResult(
    UnidentifiedToolItem Item,
    string Action,
    Guid? ImageIntakeId,
    string? ImageIntakeReference,
    RegistrationReadingToolItem? Reading,
    bool IsReplay,
    string OperationKey,
    Guid? LinkedCaseId = null,
    string? LinkedCaseReference = null);

internal sealed record UnidentifiedSourceToolItem(
    Guid ReceiptId,
    int? GroupOrdinal,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256,
    string SourceChannel,
    string SourceIdentity);

/// <summary>One image of the item as its record shows it, with the file it came in.</summary>
internal sealed record UnidentifiedImageToolItem(
    Guid ReceiptId,
    Guid AssetId,
    string FileName,
    string MediaType,
    [property: Description("Whether split_images of pegasus_unidentified_action takes this image's assetId.")] bool CanSplit);

[McpServerToolType]
internal sealed class UnidentifiedMcpTools(
    IUploadImageReview imageFilings,
    IUnidentifiedStore store,
    ListUnidentifiedQueueByCursor listQueue,
    ICloseUnidentified close,
    ReopenUnidentified reopen,
    IGetIntake getIntake,
    GetIntakeSourceMetadata getSourceMetadata,
    IDownloadIntakeSource downloadSource,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    IIntakeSubmissionGroupStore groupStore,
    GetUnidentifiedItemContext getContext,
    GetIntakeRecordCorrespondence correspondence,
    DismissRegistrationReading dismissReading,
    StaffIntakeActions intakeActions,
    IImageIntakeStore imageIntakes,
    IIntakeAssociationDestinationQueries destinations,
    ILinkIntake linkIntake,
    OneCommandEdit leases,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor,
    IImageIntakeSourceReads? sourceReads = null,
    Pegasus.Web.WhatsApp.WhatsAppBridgeSettings? whatsAppBridge = null)
{
    private const string ReferenceDescription = "Exact canonical U-reference, for example U17.";

    /// <summary>
    /// Whether this caller may read what the chats say: the Image Source is
    /// read from the WhatsApp messages, so a connector holding the intake
    /// scope alone gets the item without it, and nothing is read where the
    /// reader's token is not configured.
    /// </summary>
    private bool MayReadChats(AutomationActorContext context) =>
        whatsAppBridge?.IsConfigured == true
        && sourceReads is not null
        && context.Scopes.Contains(AutomationMcp.WhatsAppScope, StringComparer.Ordinal);

    [McpServerTool(
        Name = "pegasus_unidentified_list",
        Title = "List Unidentified work",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the open Unidentified queue, or with state Closed the newest items closed with a reason, newest closed first. Each item has an immutable U-reference and canonical reason; pass the reference to pegasus_unidentified_get. An open list uses protected continuations; the Closed list is the newest closed items only (at most 100, the ceiling of the Cases page's Closed filter) and has no continuation, so a cursor with it is refused.")]
    public async Task<UnidentifiedListToolResult> ListAsync(
        [Description("Optional media filter: Image, Email or Document.")] string? mediaKind = null,
        [Description("Open (the default) or Closed.")] string? state = null,
        [Description("Opaque continuation returned by the preceding list call.")] string? cursor = null,
        [Description("Items to return; omit for the default 50, maximum 100.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_unidentified_list",
            "unidentified",
            async context =>
            {
                UnidentifiedMediaKind? filter = string.IsNullOrWhiteSpace(mediaKind)
                    ? null
                    : AutomationMcpErrors.ParseName<UnidentifiedMediaKind>(
                        mediaKind,
                        "The Unidentified media filter is not recognized: Image, Email or Document.");

                var effectiveLimit = CursorPaging.NormalizeLimit(limit);
                var queueState = (state ?? "Open").Trim();
                if (string.Equals(queueState, "Closed", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(cursor))
                    {
                        throw new McpException("The Closed list has no continuation; omit cursor.");
                    }

                    StaffAuthorization.Require(context.Actor, StaffAccessRight.PerformCasework);
                    var closed = await store.ListClosedQueueAsync(filter, effectiveLimit, cancellationToken);
                    return new UnidentifiedListToolResult(
                        closed.Select(MapQueue).ToArray(),
                        null,
                        effectiveLimit,
                        context.TraceIdentifier);
                }

                if (!string.Equals(queueState, "Open", StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpException("The Unidentified state is not recognized: Open or Closed.");
                }

                var page = await listQueue.ExecuteAsync(
                    new(context.Actor, filter, cursor, effectiveLimit), cancellationToken);
                return new UnidentifiedListToolResult(
                    page.Items.Select(MapQueue).ToArray(),
                    page.NextCursor,
                    effectiveLimit,
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_unidentified_get",
        Title = "Get Unidentified detail",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Gets one Unidentified item by exact U-reference, including safe detail, immutable history, the registration readings the record shows (each with the readingId pegasus_unidentified_action dismiss_reading takes) and whether Register images is offered and whether Link to Case is offered (canLinkCase, with the item's received file's version as receiptVersion and the linkDestinations it may go to: without caseQuery the Cases intake already matched, with caseQuery of at least two characters a search over reference, registration, claimant and claim number, each with the version link_case checks: the Case workflow version, or the Triage version for a Triage Case), the retained message the item came from when it came by e-mail and one is on record or found for it (sourceMessageId, read with pegasus_mail_get under the Mail scope), with suggestedRegistration carrying the Register images prefill (the one agreeing pending plate reading, null on conflicting plate readings, or for a caller holding automation.whatsapp the chat's single registration within burst ±15 minutes when photographs offer none; never authorizes automatic registration without confirmation). For photographs that came from a WhatsApp chat, a caller holding the WhatsApp scope as well also gets imageSource: the chat, who sent, its confirmed contacts by type, the Principals they suggest, and chatRegistrations and registrationMessages naming UK registrations within burst ±15 minutes; read, never stored.")]
    public async Task<UnidentifiedToolDetail> GetAsync(
        [Description(ReferenceDescription)] string reference,
        [Description("Optional search text for linkDestinations, at least two characters; omit it for the matched suggestions.")] string? caseQuery = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_unidentified_get",
            reference?.Trim() ?? "invalid",
            async context =>
            {
                var normalizedReference = RequireReference(reference);
                var item = await store.GetByReferenceAsync(normalizedReference, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                var itemContext = await getContext.ExecuteAsync(context.Actor, item.Id, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                // A WhatsApp burst's chat is named by the member tokens its
                // receipts were submitted under, which its messages keep.
                var rawSource = MayReadChats(context)
                    && (itemContext.SubmissionGroup?.Channel == IntakeSourceChannel.WhatsApp
                        || itemContext.Receipt?.SourceIdentity.Channel == IntakeSourceChannel.WhatsApp)
                    ? await sourceReads!.ReadAsync(
                        (itemContext.Receipt is { } singleReceipt
                            ? new[] { singleReceipt.SourceIdentity.ExternalReceiptToken }
                            : itemContext.MemberReceipts.Select(receipt => receipt.SourceIdentity.ExternalReceiptToken)).ToArray(),
                        cancellationToken,
                        includeRegistrationMessages: true)
                    : null;
                var source = ImageSourceToolItem.From(rawSource, includeChatRegistrations: true);
                var canLinkCase = OffersLinkCase(itemContext);
                var offers = canLinkCase && itemContext.Receipt is { } offeredReceipt
                    ? await LinkOffersAsync(offeredReceipt, context.Actor, caseQuery, cancellationToken)
                    : [];
                var splittable = ImageIntakeSplitRules.SplittableImages(itemContext);
                return new UnidentifiedToolDetail(
                    Map(item),
                    await GetSourcesAsync(item, context.Actor, cancellationToken),
                    await store.HistoryAsync(item.Id, cancellationToken),
                    ShownReadings(itemContext)
                        .Select(reading => UnidentifiedReadingToolItem.From(reading, itemContext))
                        .ToArray(),
                    itemContext.CanRegisterImages,
                    itemContext.SuggestedRegistrationWithChat(rawSource?.ChatRegistrations),
                    context.TraceIdentifier,
                    source,
                    await imageFilings.FilesAlreadyHeldAsync(
                        itemContext.Receipt is { } receipt ? [receipt.Id]
                            : itemContext.MemberReceipts.Select(member => member.Id).ToArray(),
                        null, cancellationToken),
                    canLinkCase,
                    itemContext.Receipt?.Version,
                    offers,
                    await SourceMessageIdAsync(context.Actor, item.Id, itemContext, cancellationToken),
                    [.. (itemContext.Receipt is { } own ? [own] : itemContext.MemberReceipts)
                        .SelectMany(member => InstructionEvidenceImages.Select(member.AssetRecords)
                            .Select(image => new UnidentifiedImageToolItem(
                                member.Id, image.Id, image.FileName, image.MediaType, splittable.Contains(image.Id))))]);
            },
            cancellationToken);
    }

    /// <summary>
    /// The retained message to open, as the record finds it: the one recorded on the item, and for
    /// material that came by mailbox or upload the message correspondence finds by the receipt's
    /// token, which covers mail retained after the item was registered.
    /// </summary>
    private async Task<Guid?> SourceMessageIdAsync(
        ActionActor actor,
        Guid itemId,
        UnidentifiedItemContext itemContext,
        CancellationToken cancellationToken)
    {
        var channel = itemContext.Receipt?.SourceIdentity.Channel;
        CaseCorrespondenceEmail? mail = null;
        if (itemContext.SourceMessageId.HasValue
            || channel is IntakeSourceChannel.Mailbox or IntakeSourceChannel.ManualUpload)
        {
            try
            {
                mail = await correspondence.ReadMailAsync(actor, IntakeRecord.Unidentified(itemId), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                and not StaffAuthorizationException)
            {
                // The record shows the item without its mail when the read fails; so does the tool.
            }
        }

        return channel switch
        {
            IntakeSourceChannel.Mailbox => mail?.RetainedMessageId ?? itemContext.SourceMessageId,
            IntakeSourceChannel.ManualUpload => null,
            _ => itemContext.SourceMessageId
        };
    }

    /// <summary>
    /// Whether the record offers Link to Case: the item is open and its own received file is one a
    /// Case can take (<see cref="IntakeAssociationDestinationPolicy.CanOffer"/>), as the record's
    /// <c>CanLinkCase</c> reads it.
    /// </summary>
    private static bool OffersLinkCase(UnidentifiedItemContext itemContext) =>
        itemContext.Item.State == UnidentifiedState.Open
        && itemContext.Receipt is { } receipt
        && IntakeAssociationDestinationPolicy.CanOffer(receipt);

    /// <summary>
    /// The Link to Case dialog's list, as the record reads it: the matched Cases without a query
    /// of two characters, else a search on the query cut at 300 characters.
    /// </summary>
    private async Task<IReadOnlyList<UnidentifiedLinkDestinationToolItem>> LinkOffersAsync(
        IntakeReceipt receipt,
        ActionActor actor,
        string? caseQuery,
        CancellationToken cancellationToken)
    {
        var query = caseQuery?.Trim();
        var items = string.IsNullOrWhiteSpace(query) || query.Length < 2
            ? await destinations.GetSuggestedAsync(receipt, actor, cancellationToken)
            : await destinations.SearchAsync(receipt, query.Length > 300 ? query[..300] : query, actor, cancellationToken);
        return items.Select(item => new UnidentifiedLinkDestinationToolItem(
            item.CaseId,
            item.Reference,
            item.Registration,
            item.Claimant,
            item.Principal,
            item.State?.ToString(),
            item.TriageState?.ToString(),
            item.IsTriageCase,
            item.Version)).ToArray();
    }

    [McpServerTool(
        Name = "pegasus_unidentified_source_download",
        Title = "Download Unidentified source",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Returns the retained source of an exact U-reference as native content: an image as a JPEG image block re-encoded to fit maxInlineBytes, a PDF as its page text, a small text file as text; anything else as metadata only. Every result carries the file name, media type, size, SHA-256 and an authenticated contentUrl for the original bytes (same bearer token, Intake scope). A grouped origin requires the exact member receipt identifier returned by pegasus_unidentified_get.")]
    public async Task<CallToolResult> DownloadSourceAsync(
        [Description(ReferenceDescription)] string reference,
        [Description("For a grouped origin, the exact member receipt identifier from pegasus_unidentified_get.")] Guid? memberReceiptId = null,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        CancellationToken cancellationToken = default)
    {
        var normalizedReference = reference?.Trim() ?? "invalid";
        return await auditor.CallAsync(
            "pegasus_unidentified_source_download",
            normalizedReference,
            async context =>
            {
                normalizedReference = RequireReference(normalizedReference);
                var item = await store.GetByReferenceAsync(normalizedReference, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                Guid receiptId;
                if (item.Origin.Kind == UnidentifiedOriginKind.Receipt)
                {
                    if (memberReceiptId is not null && memberReceiptId != item.Origin.Id)
                    {
                        throw new McpException("A receipt-origin U-reference does not accept a different member receipt identifier.");
                    }
                    receiptId = item.Origin.Id;
                }
                else
                {
                    receiptId = memberReceiptId
                        ?? throw new McpException("An exact member receipt identifier is required for a grouped U-reference.");
                    var group = await groupStore.GetAsync(item.Origin.Id, cancellationToken)
                        ?? throw new McpException("The retained Unidentified submission group was not found.");
                    if (!group.Members.Any(member => MemberReceiptId(member) == receiptId))
                    {
                        throw new McpException("The receipt is not a member of this Unidentified submission group.");
                    }
                }

                return await IntakeSourceMcpContent.DownloadAsync(
                    getSourceMetadata,
                    downloadSource,
                    images,
                    pdfText,
                    receiptId,
                    context.Actor,
                    maxInlineBytes,
                    context.TraceIdentifier,
                    cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// A member's retained receipt is the one its processing produced, as the
    /// record page reads it; once processed, the staged id names no receipt row.
    /// </summary>
    private static Guid MemberReceiptId(IntakeSubmissionGroupMember member) =>
        member.ProcessedReceiptId ?? member.StagedReceiptId;

    private async Task<IReadOnlyList<UnidentifiedSourceToolItem>> GetSourcesAsync(
        UnidentifiedItem item,
        Pegasus.Core.Identity.ActionActor actor,
        CancellationToken cancellationToken)
    {
        if (item.Origin.Kind == UnidentifiedOriginKind.Receipt)
        {
            var receipt = await getIntake.ExecuteAsync(new(item.Origin.Id, actor), cancellationToken)
                ?? throw new McpException("The retained Unidentified receipt was not found.");
            return [MapSource(receipt, null)];
        }

        var group = await groupStore.GetAsync(item.Origin.Id, cancellationToken)
            ?? throw new McpException("The retained Unidentified submission group was not found.");
        var members = group.Members.OrderBy(member => member.Ordinal).ToList();
        var memberReceiptIds = members.Select(MemberReceiptId).ToArray();
        var receipts = (await getIntake.ExecuteManyAsync(memberReceiptIds, actor, cancellationToken))
            .ToDictionary(receipt => receipt.Id);
        var result = new List<UnidentifiedSourceToolItem>(members.Count);
        for (var index = 0; index < members.Count; index++)
        {
            result.Add(MapSource(
                receipts.TryGetValue(memberReceiptIds[index], out var receipt)
                    ? receipt
                    : throw new McpException("A retained Unidentified group member was not found."),
                members[index].Ordinal));
        }
        return result;
    }

    /// <summary>
    /// The readings the Unidentified record shows: a group item's every member
    /// receipt's, any other item's own.
    /// </summary>
    private static IEnumerable<ImageVrmSuggestion> ShownReadings(UnidentifiedItemContext itemContext) =>
        itemContext.Item.Origin.Kind == UnidentifiedOriginKind.SubmissionGroup && itemContext.SubmissionGroup is not null
            ? itemContext.MemberReceipts.SelectMany(receipt => itemContext.MemberReadings[receipt.Id])
            : itemContext.RegistrationReadings;

    private static UnidentifiedSourceToolItem MapSource(IntakeReceipt receipt, int? ordinal) => new(
        receipt.Id,
        ordinal,
        receipt.SourceFileName,
        receipt.MediaType,
        receipt.SourceLength,
        receipt.SourceHash,
        receipt.SourceIdentity.Channel.ToString(),
        receipt.SourceIdentity.ExternalReceiptToken);

    [McpServerTool(
        Name = "pegasus_unidentified_resolve",
        Title = "Resolve Unidentified work",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Records the resolution of one open Unidentified item as Close with reason, the item's one refusal, which names no destination and keeps the U-reference reachable under Closed. Refused while somebody else is editing the item. Requires a mcp:-prefixed operation key, reason and expected version. pegasus_unidentified_reopen withdraws it.")]
    public async Task<UnidentifiedToolItem> ResolveAsync(
        [Description(ReferenceDescription)] string reference,
        [Description("The item version the caller observed; a stale value fails closed.")] long expectedVersion,
        [Description("Why, for the item's history, at most 500 characters. For Closed it is the closure reason.")] string reason,
        [Description("Closed (close with reason).")] string targetKind,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_unidentified_resolve",
            reference?.Trim() ?? "invalid",
            operationKey,
            async (context, key) =>
            {
                // The one value: a caller still naming a removed destination
                // is refused here, never closed.
                if (!string.Equals(targetKind?.Trim(), nameof(UnidentifiedResolutionTargetKind.Closed), StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpException("The Unidentified resolution is not recognized: Closed.");
                }

                var normalizedReference = RequireReference(reference);
                var item = await store.GetByReferenceAsync(normalizedReference, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                StaffAuthorization.Require(context.Actor, StaffAccessRight.PerformCasework);
                var hash = AutomationReplayHash.For("pegasus_unidentified_resolve", context.Actor,
                    new { reference, expectedVersion, reason, targetKind });
                var request = new CloseUnidentifiedRequest(item.Id, expectedVersion, context.Actor, key, reason, timeProvider.GetUtcNow())
                {
                    CallerRequestHash = hash
                };
                var replay = await store.HasCallerReplayAsync(item.Id, key, hash, cancellationToken);
                var closed = replay
                    ? await close.ExecuteAsync(request, cancellationToken)
                    : await leases.RunScopeAsync(
                        EditScopeKind.Unidentified, item.Id, expectedVersion, heldToken: null, context.Actor, key,
                        token => close.ExecuteAsync(request with { EditLeaseToken = token }, cancellationToken),
                        cancellationToken);
                return Map(closed.Item) with { IsReplay = closed.IsReplay };
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_unidentified_action",
        Title = "Act on Unidentified work",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One staff act on an open Unidentified item's material, as on the Unidentified record, refused while somebody else is editing the item. register_images is Register images: the item's images become an Image Intake record (staff label Vehicle images) under vehicleRegistration, with a reason; an upload group item registers its whole group as one record. It is refused where the record does not offer Register images (pegasus_unidentified_get canRegisterImages). split_images registers only the images named by assetIds, under vehicleRegistration with a reason, for an item whose images show two vehicles: they become an Image Intake record of their own and the item stays open with the rest. It takes the images pegasus_unidentified_get images marks canSplit (never one inside a PDF or a Word file), and at least one image must stay. dismiss_reading is Dismiss on a registration reading: readingId, from pegasus_unidentified_get readings, with a reason; a reading already decided is refused. link_case is Link to Case: the item's received file is linked to the Case or Triage Case caseId, which resolves the item; filing continues in the Worker. It is refused where the record does not offer Link to Case (pegasus_unidentified_get canLinkCase), and takes caseId and expectedCaseVersion from linkDestinations, expectedReceiptVersion from receiptVersion, and the edit authority of the destination: a Case's edit lease token or a Triage Case's edit scope token from pegasus_edit_begin, or, when none is given, the tool runs under the Case lease the member of staff you act as already holds (a colleague's lease refuses the call), or else holds that authority for this one command. A repeat of the same operation key and request returns the recorded link with isReplay true, without a token. Requires a mcp:-prefixed operation key; replaying it returns what it recorded.")]
    public async Task<UnidentifiedActionToolResult> ActAsync(
        [Description(ReferenceDescription)] string reference,
        [Description("register_images, split_images, dismiss_reading or link_case.")] string action,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("register_images, split_images and dismiss_reading: why, for the record's history, at most 500 characters (440 for split_images). link_case takes none: the link records \"Linked from\" and the item's reference, as the record does.")] string? reason = null,
        [Description("register_images and split_images: the vehicle registration the images are registered under.")] string? vehicleRegistration = null,
        [Description("split_images only: assetId of each image to split off, from pegasus_unidentified_get images.")] IReadOnlyList<Guid>? assetIds = null,
        [Description("dismiss_reading only: the reading identifier from pegasus_unidentified_get readings.")] Guid? readingId = null,
        [Description("link_case only: the Case or Triage Case identifier from pegasus_unidentified_get linkDestinations.")] Guid? caseId = null,
        [Description("link_case only: the item's received file version, from pegasus_unidentified_get receiptVersion.")] long? expectedReceiptVersion = null,
        [Description("link_case only: the version of the Case or Triage Case caseId names, from pegasus_unidentified_get linkDestinations (the Case workflow version, or the Triage version).")] long? expectedCaseVersion = null,
        [Description("link_case only: the edit lease token from pegasus_edit_begin of the Case or Triage Case caseId names; omit it and the tool runs under the Case lease the member of staff you act as already holds (a colleague's lease refuses the call), or else holds that authority for this one command.")] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_unidentified_action",
            reference?.Trim() ?? "invalid",
            operationKey,
            async (context, key) =>
            {
                var normalizedReference = RequireReference(reference);
                var item = await store.GetByReferenceAsync(normalizedReference, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                var itemContext = await getContext.ExecuteAsync(context.Actor, item.Id, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                if (assetIds is not null && action?.Trim() is not "split_images")
                {
                    throw new McpException("Only split_images takes assetIds.");
                }

                switch (action?.Trim())
                {
                    case "split_images":
                    {
                        if (readingId is not null || HasLinkCaseArguments(caseId, expectedReceiptVersion, expectedCaseVersion, editLeaseToken))
                        {
                            throw new McpException("split_images takes assetIds, vehicleRegistration and reason.");
                        }

                        var split = await intakeActions.SplitItemImagesAsync(
                            context.Actor, itemContext, assetIds ?? [], vehicleRegistration,
                            reason ?? throw new McpException("split_images needs reason."),
                            AutomationMcpErrors.DeriveOperationGuid("split-images", context.Actor, key).ToString("N"),
                            editLeaseToken: string.Empty, cancellationToken);
                        return new UnidentifiedActionToolResult(
                            await ReloadAsync(item, cancellationToken),
                            "split_images",
                            split.Record.Id,
                            split.Record.ImageIntakeReference,
                            Reading: null,
                            split.IsReplay,
                            key);
                    }
                    case "register_images":
                    {
                        if (readingId is not null || HasLinkCaseArguments(caseId, expectedReceiptVersion, expectedCaseVersion, editLeaseToken))
                        {
                            throw new McpException("register_images takes vehicleRegistration and reason.");
                        }

                        var (record, isReplay) = await RegisterImagesAsync(
                            context.Actor, itemContext, vehicleRegistration,
                            reason ?? throw new McpException("register_images needs reason."), key, cancellationToken);
                        return new UnidentifiedActionToolResult(
                            await ReloadAsync(item, cancellationToken),
                            "register_images",
                            record.Id,
                            record.ImageIntakeReference,
                            Reading: null,
                            isReplay,
                            key);
                    }
                    case "dismiss_reading":
                    {
                        if (vehicleRegistration is not null || HasLinkCaseArguments(caseId, expectedReceiptVersion, expectedCaseVersion, editLeaseToken))
                        {
                            throw new McpException("dismiss_reading takes readingId and reason.");
                        }

                        var reading = AutomationMcpErrors.RequireId(
                            readingId ?? throw new McpException("dismiss_reading needs readingId."),
                            "reading identifier");
                        itemContext.RequireReading(reading);
                        var dismissReason = reason ?? throw new McpException("dismiss_reading needs reason.");
                        var dismissHash = AutomationReplayHash.For("pegasus_unidentified_action", context.Actor,
                            new { reference, action, readingId, reason });
                        if (await dismissReading.FindReplayAsync(
                                itemContext, reading, context.Actor, key, dismissHash, cancellationToken) is { } recorded)
                        {
                            return new UnidentifiedActionToolResult(
                                await ReloadAsync(item, cancellationToken),
                                "dismiss_reading",
                                ImageIntakeId: null,
                                ImageIntakeReference: null,
                                RegistrationReadingToolItem.From(recorded),
                                IsReplay: true,
                                key);
                        }

                        var current = itemContext.RegistrationReadings.First(candidate => candidate.Id == reading);
                        // A reading already decided is refused unless this key decided it.
                        var decided = current.Disposition != ImageVrmSuggestionDisposition.Pending;
                        if (!decided && !itemContext.OffersDismiss(current))
                        {
                            throw new McpException(
                                "dismiss_reading is not offered on this reading; pegasus_unidentified_get lists the readings that offer it.");
                        }

                        var dismissed = await leases.RunScopeAsync(
                            EditScopeKind.Unidentified, item.Id, item.Version, heldToken: null, context.Actor, key,
                            _ => dismissReading.ExecuteAsync(
                                itemContext, reading, context.Actor, dismissReason, key, cancellationToken, dismissHash),
                            cancellationToken);
                        return new UnidentifiedActionToolResult(
                            await ReloadAsync(item, cancellationToken),
                            "dismiss_reading",
                            ImageIntakeId: null,
                            ImageIntakeReference: null,
                            RegistrationReadingToolItem.From(dismissed),
                            decided,
                            key);
                    }
                    case "link_case":
                    {
                        if (vehicleRegistration is not null || readingId is not null)
                        {
                            throw new McpException("link_case takes caseId, expectedReceiptVersion and expectedCaseVersion, and optionally editLeaseToken.");
                        }

                        var (linked, linkReplayed) = await AutomationMcpErrors.IntakeRefusalsAsync(
                            "pegasus_unidentified_get",
                            () => LinkCaseAsync(
                                context.Actor, itemContext, caseId, expectedReceiptVersion, expectedCaseVersion,
                                editLeaseToken, $"Linked from {item.Reference}.", key, cancellationToken));
                        return new UnidentifiedActionToolResult(
                            await ReloadAsync(item, cancellationToken),
                            "link_case",
                            ImageIntakeId: null,
                            ImageIntakeReference: null,
                            Reading: null,
                            linkReplayed,
                            key,
                            linked.CaseId,
                            linked.Reference);
                    }
                    default:
                        throw new McpException("action must be register_images, split_images, dismiss_reading or link_case.");
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// Register images on the item as its record runs it
    /// (<see cref="StaffIntakeActions.RegisterItemImagesAsync"/>): the offer is
    /// checked there, so an item whose images are registered is refused as on
    /// the record; only then is the refusal read as a replay of the same key,
    /// which returns the record it registered.
    /// </summary>
    private async Task<(ImageIntakeRecord Record, bool IsReplay)> RegisterImagesAsync(
        Pegasus.Core.Identity.ActionActor actor,
        UnidentifiedItemContext itemContext,
        string? vehicleRegistration,
        string reason,
        string key,
        CancellationToken cancellationToken)
    {
        var operationKey = IntakeMcpTools.RegistrationOperationKey(actor, key);
        try
        {
            return (await intakeActions.RegisterItemImagesAsync(
                    actor, itemContext, vehicleRegistration, reason, operationKey, cancellationToken),
                false);
        }
        catch (InvalidOperationException)
        {
            var replayed = await IntakeMcpTools.RegistrationReplayAsync(
                imageIntakes,
                itemContext.ImageIntake?.Record,
                vehicleRegistration,
                actor,
                operationKey,
                reason,
                itemContext.SubmissionGroup?.Id,
                cancellationToken);
            if (replayed is null)
            {
                throw;
            }

            return (replayed, true);
        }
    }

    private static bool HasLinkCaseArguments(
        Guid? caseId, long? expectedReceiptVersion, long? expectedCaseVersion, string? editLeaseToken) =>
        caseId is not null || expectedReceiptVersion is not null || expectedCaseVersion is not null
        || editLeaseToken is not null;

    /// <summary>
    /// Link to Case as the record runs it (<c>Details.OnPostLinkCaseAsync</c>): the offer is the
    /// record's (<see cref="OffersLinkCase"/>), the destination is read through the same
    /// destination query, and <see cref="ILinkIntake"/> links under the destination's edit
    /// authority, which resolves the item. A presented lease token runs the command unchanged;
    /// with none the authority is held for this one command.
    /// </summary>
    private async Task<(IntakeAssociationDestination Destination, bool IsReplay)> LinkCaseAsync(
        ActionActor actor,
        UnidentifiedItemContext itemContext,
        Guid? caseId,
        long? expectedReceiptVersion,
        long? expectedCaseVersion,
        string? editLeaseToken,
        string reason,
        string key,
        CancellationToken cancellationToken)
    {
        if (itemContext.Receipt is not { } receipt)
        {
            throw new McpException(
                "link_case is not offered on this item; pegasus_unidentified_get canLinkCase says whether it is.");
        }

        var id = AutomationMcpErrors.RequireId(
            caseId ?? throw new McpException("link_case needs caseId, from pegasus_unidentified_get linkDestinations."),
            "case identifier");
        var receiptVersion = expectedReceiptVersion
            ?? throw new McpException("link_case needs expectedReceiptVersion, from pegasus_unidentified_get receiptVersion.");
        var caseVersion = expectedCaseVersion
            ?? throw new McpException("link_case needs expectedCaseVersion, from pegasus_unidentified_get linkDestinations.");
        var request = new LinkIntakeRequest(
            receipt.Id, id, receiptVersion, caseVersion, editLeaseToken ?? string.Empty, actor, key, reason);

        // The same key repeating a link already on record answers what was recorded, before the
        // offer, the versions and the lease are looked at: the link has moved the receipt, the
        // Case and the item on. The steps after the commit (the Case's engineer told, pairing, the
        // item resolved, the hand-off) are not run again here. The hand-off leaves the filing to
        // the Worker, which finishes it; the engineer's notification is separate from that filing
        // and is not repeated by a retry.
        if (await linkIntake.IsRecordedAsync(request, cancellationToken))
        {
            var recorded = await destinations.GetAuthorityAsync(id, actor, cancellationToken)
                ?? throw new IntakeVersionConflictException();
            return (recorded, true);
        }

        if (!OffersLinkCase(itemContext))
        {
            throw new McpException(
                "link_case is not offered on this item; pegasus_unidentified_get canLinkCase says whether it is.");
        }

        if (receipt.Version != receiptVersion)
        {
            throw new IntakeVersionConflictException();
        }

        var destination = await destinations.GetAsync(receipt, id, actor, cancellationToken)
            ?? throw new McpException("The selected case is not available for association.");
        await leases.RunDestinationAsync(
            destination,
            caseVersion,
            editLeaseToken,
            actor,
            key,
            async token =>
            {
                await linkIntake.ExecuteAsync(request with { EditLeaseToken = token }, cancellationToken);
                return true;
            },
            cancellationToken);
        return (destination, false);
    }

    private async Task<UnidentifiedToolItem> ReloadAsync(UnidentifiedItem item, CancellationToken cancellationToken) =>
        Map(await store.GetAsync(item.Id, cancellationToken) ?? item);

    [McpServerTool(
        Name = "pegasus_unidentified_reopen",
        Title = "Reopen Unidentified work",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reopens one resolved or closed Unidentified item with a reason, as the item's Reopen does: the resolution is withdrawn, stays in the item's history, and the item returns to the open list. Requires a mcp:-prefixed operation key and the expected version.")]
    public async Task<UnidentifiedToolItem> ReopenAsync(
        [Description(ReferenceDescription)] string reference,
        [Description("The item version the caller observed; a stale value fails closed.")] long expectedVersion,
        [Description("Why the item is reopened, for its history, at most 500 characters.")] string reason,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_unidentified_reopen",
            reference?.Trim() ?? "invalid",
            operationKey,
            async (context, key) =>
            {
                var normalizedReference = RequireReference(reference);
                var item = await store.GetByReferenceAsync(normalizedReference, cancellationToken)
                    ?? throw new McpException("The Unidentified reference was not found.");
                StaffAuthorization.Require(context.Actor, StaffAccessRight.PerformCasework);
                var hash = AutomationReplayHash.For("pegasus_unidentified_reopen", context.Actor,
                    new { reference, expectedVersion, reason });
                var request = new ReopenUnidentifiedRequest(item.Id, expectedVersion, context.Actor, key, reason, timeProvider.GetUtcNow())
                {
                    CallerRequestHash = hash
                };
                var replay = await store.HasCallerReplayAsync(item.Id, key, hash, cancellationToken);
                var result = replay
                    ? await reopen.ExecuteAsync(request, cancellationToken)
                    : await leases.RunScopeAsync(
                        EditScopeKind.Unidentified, item.Id, expectedVersion, heldToken: null, context.Actor, key,
                        token => reopen.ExecuteAsync(request with { EditLeaseToken = token }, cancellationToken),
                        cancellationToken);
                return Map(result.Item) with { IsReplay = result.IsReplay };
            },
            cancellationToken);
    }

    private static UnidentifiedToolItem Map(UnidentifiedItem item) => new(
        item.Id,
        item.Reference,
        item.Origin.Kind.ToString(),
        item.Origin.Id,
        item.ReasonCode.ToString(),
        item.SafeDetail,
        item.State.ToString(),
        item.CreatedAtUtc,
        item.Version);

    private static UnidentifiedQueueToolItem MapQueue(UnidentifiedQueueRow item) => new(
        item.Id,
        item.Reference,
        item.MediaKind.ToString(),
        item.FileName,
        item.EmailSubject,
        item.EmailSender,
        item.ReceivedAtUtc,
        item.ReasonCode.ToString(),
        item.ResolutionReason);

    private static string RequireReference(string? reference)
    {
        var normalized = reference?.Trim();
        return UnidentifiedReferenceFormat.TryParse(normalized, out _)
            ? normalized!
            : throw new McpException("An exact canonical U-reference is required.");
    }
}
