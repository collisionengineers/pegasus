using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core;
using Pegasus.Core.Identity;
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
    Guid OriginReceiptId);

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
    string CustodyState);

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
    IReadOnlyList<string>? FilesAlreadyHeld = null);

/// <summary>
/// The Image Intake record (staff label Vehicle images) for the Automation
/// Actor: the list the Cases page's images awaiting instruction shows, the
/// record as its page shows it, and the page's two changes, recording the known
/// Principal and Close with reason, through the same store commands under
/// <c>automation.intake</c>. Each change presents an Image Intake lease from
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
    ListAwaitingImageIntakesByCursor listAwaiting,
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
        Title = "List Vehicle images awaiting instruction",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the Image Intake records (staff label Vehicle images) awaiting instruction with no Case, newest first, as the Cases page lists them. Each item carries its id, Image Intake Reference, registration and state; pass the id as imageIntakeId to pegasus_image_intake_get. To find one, give its exact Image Intake Reference or a registration.")]
    public async Task<ImageIntakeListToolResult> ListAsync(
        [Description("Find the record waiting for an instruction under this exact Image Intake Reference. Give this or registration, not both, and no cursor: a lookup is one bounded answer.")] string? reference = null,
        [Description("Find the records waiting for an instruction under this vehicle registration (spaces and case are ignored), newest first. Give this or reference, not both, and no cursor.")] string? registration = null,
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
                    if (!string.IsNullOrWhiteSpace(reference) && !string.IsNullOrWhiteSpace(registration))
                    {
                        throw new McpException("Give reference or registration, not both.");
                    }

                    if (!string.IsNullOrWhiteSpace(cursor))
                    {
                        throw new McpException("A reference or registration lookup has no continuation; omit cursor.");
                    }

                    StaffAuthorization.Require(context.Actor, StaffAccessRight.PerformCasework);
                    var found = await FindAwaitingAsync(reference, registration, cancellationToken);
                    var size = CursorPaging.NormalizeLimit(limit);
                    return new ImageIntakeListToolResult(
                        [.. found.Take(size).Select(ToSummary)],
                        null,
                        size,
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
        item.OriginReceiptId);

    /// <summary>
    /// The records waiting for an instruction with no Case that an exact reference or a registration
    /// finds, as the Cases page's Search finds them: the same two queries, kept to the list's own rows.
    /// </summary>
    private async Task<IReadOnlyList<ImageIntakeSummary>> FindAwaitingAsync(
        string? reference,
        string? registration,
        CancellationToken cancellationToken)
    {
        string normalized;
        if (!string.IsNullOrWhiteSpace(reference))
        {
            var detail = await imageIntakes.GetByReferenceAsync(reference.Trim().ToUpperInvariant(), cancellationToken);
            if (detail is null)
            {
                return [];
            }

            normalized = detail.Record.NormalizedVehicleRegistration;
            var sameRegistration = await imageIntakes.SearchByRegistrationAsync(normalized, cancellationToken);
            return [.. sameRegistration.Where(item => item.Id == detail.Record.Id && IsAwaiting(item))];
        }

        normalized = ImageIntakeLifecycleRules.NormalizeRegistrationInput(registration);
        if (normalized.Length == 0)
        {
            throw new McpException("registration must hold letters or digits.");
        }

        return [.. (await imageIntakes.SearchByRegistrationAsync(normalized, cancellationToken)).Where(IsAwaiting)];
    }

    private static bool IsAwaiting(ImageIntakeSummary item) =>
        item.State == ImageInitiatedCaseState.AwaitingInstruction && item.AssociatedCaseId is null;

    [McpServerTool(
        Name = "pegasus_image_intake_get",
        Title = "Get a Vehicle images record",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Gets one Image Intake record (staff label Vehicle images) as its page shows it: Image Intake Reference, registration, state and version, the known Principal, the Case it is associated with, its images, its registration readings, the eligible Cases its registration matches while it has none, why automatic association leaves it to staff, the Triage its origin opened, its history, and the active Principals pegasus_image_intake_action set_principal takes. For a record whose photographs came from a WhatsApp chat, a caller holding the WhatsApp scope as well also gets imageSource: the chat, who sent, its confirmed contacts by type and the Principals they suggest; it is read, never stored, and a suggested Principal is not the known Principal.")]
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
    [Description("One change to an Image Intake record (staff label Vehicle images), as on its page. set_principal records, replaces or clears the known Principal: principalId from pegasus_image_intake_get principalOptions, or omitted for Not known; it takes no reason. close is Close with reason: the record leaves those awaiting instruction for good. Each needs the record version from pegasus_image_intake_get and returns the updated record.")]
    public async Task<ImageIntakeToolDetail> ActAsync(
        [Description(IdDescription)] Guid imageIntakeId,
        [Description("set_principal or close.")] string action,
        [Description("The record version the caller observed; a stale value fails closed.")] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("set_principal only: the active Principal's identifier; omit for Not known.")] Guid? principalId = null,
        [Description("close only: why the record is closed, at most 500 characters.")] string? reason = null,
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
                var close = action?.Trim() switch
                {
                    "set_principal" => false,
                    "close" => true,
                    _ => throw new McpException("action must be set_principal or close.")
                };
                if (close ? principalId is not null : reason is not null)
                {
                    throw new McpException(close
                        ? "close takes reason and no principalId."
                        : "set_principal takes principalId and no reason.");
                }

                _ = await imageIntakes.GetAsync(id, cancellationToken)
                    ?? throw new McpException("The Image Intake record was not found.");
                try
                {
                    await leases.RunImageIntakeAsync(
                        id,
                        expectedVersion,
                        editLeaseToken,
                        context.Actor,
                        key,
                        async token => close
                            ? await imageIntakes.CloseAsync(
                                new(id, context.Actor, key, reason ?? string.Empty, expectedVersion)
                                {
                                    EditLeaseToken = token
                                },
                                cancellationToken)
                            : await imageIntakes.SetPrincipalAsync(
                                new(id, principalId, context.Actor, expectedVersion)
                                {
                                    EditLeaseToken = token
                                },
                                cancellationToken),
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

                return await ReadDetailAsync(id, AutomationMcpAuditor.CorrelationId(context, key), MayReadChats(context), cancellationToken);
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
                image.CustodyState.ToString())).ToArray(),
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
