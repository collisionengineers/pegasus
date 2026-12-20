using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.Mcp;

/// <summary>Which of the two record pages a read or a note is about.</summary>
internal enum IntakeRecordKind
{
    ImageIntake,
    Unidentified
}

/// <summary>One note of the record, as its Notes tab shows it.</summary>
internal sealed record IntakeRecordNoteToolItem(
    Guid EntryId,
    string ActorKind,
    string ActorSubjectId,
    DateTimeOffset OccurredAtUtc,
    string Note,
    bool ViaConnector,
    Guid? UnidentifiedItemId,
    string? UnidentifiedReference);

internal sealed record IntakeRecordNotesToolPage(
    IReadOnlyList<IntakeRecordNoteToolItem> Items,
    int Total,
    int Page);

/// <summary>
/// One entry of the record's History: a Vehicle images event, an Unidentified
/// event or a registration reading, at the time it was made.
/// </summary>
internal sealed record IntakeRecordHistoryToolItem(
    DateTimeOffset OccurredAtUtc,
    ImageIntakeToolHistoryEntry? Image,
    UnidentifiedHistoryEntry? Unidentified,
    RegistrationReadingToolItem? Reading);

internal sealed record IntakeRecordHistoryToolPage(
    IReadOnlyList<IntakeRecordHistoryToolItem> Items,
    int Total,
    int Page);

/// <summary>The retained e-mail the record's material came in, as its Correspondence tab names it.</summary>
internal sealed record IntakeRecordMailToolItem(
    Guid RetainedMessageId,
    DateTimeOffset ReceivedAtUtc,
    string? EffectiveSenderAddress,
    string? SenderDisplayName,
    string? SenderAddress,
    string? Subject,
    string? Classification,
    long? ClassificationVersion);

/// <summary>A page of the record's WhatsApp conversation, as its Correspondence tab reads it.</summary>
internal sealed record IntakeRecordChatToolItem(
    IReadOnlyList<WhatsAppMessageRow> Messages,
    WhatsAppCursorToolItem? Next,
    Guid? MergedIntoCaseId);

internal sealed record IntakeRecordToolDetail(
    string RecordKind,
    Guid RecordId,
    string Reference,
    string State,
    bool CanAddNote,
    IntakeRecordNotesToolPage Notes,
    IntakeRecordHistoryToolPage History,
    string CorrelationId,
    [property: Description("The retained e-mail the material came in, carried only for a caller holding the Mail scope; its retainedMessageId opens it with pegasus_mail_get. Null when there is none or the scope is not held.")] IntakeRecordMailToolItem? Mail = null,
    [property: Description("The record's WhatsApp conversation, newest first, carried only for a caller holding the WhatsApp scope where the reader is configured. next gives the beforeUtc and beforeId of the page of earlier messages; null when there are no more. Null when the record has no conversation or the scope is not held.")] IntakeRecordChatToolItem? Chat = null);

/// <summary>
/// The Notes, History and Correspondence the Vehicle images and Unidentified
/// pages share (<c>Pegasus.Web.Pages.IntakeRecordPageModel</c>) for the
/// Automation Actor: one read of either record and its Add note, through the
/// same timeline store, note command and correspondence read the pages use,
/// under <c>automation.intake</c>. The retained e-mail is carried only under
/// the Mail scope and the WhatsApp conversation only under the WhatsApp scope.
/// </summary>
[McpServerToolType]
internal sealed class IntakeRecordMcpTools(
    IImageIntakeQueries imageIntakes,
    IUnidentifiedStore unidentified,
    GetUnidentifiedItemContext unidentifiedContexts,
    IVrmSuggestionStore vrmSuggestions,
    IIntakeRecordTimelineStore timeline,
    AddIntakeRecordNote addNote,
    GetIntakeRecordCorrespondence correspondence,
    AutomationMcpAuditor auditor,
    Pegasus.Web.WhatsApp.WhatsAppBridgeSettings? whatsAppBridge = null)
{
    /// <summary>The record's WhatsApp tab reads the page the Case page does.</summary>
    private const int ChatTake = Pegasus.Web.Pages.Cases.DetailsModel.DefaultCaseWhatsAppTake;

    /// <summary>The tab reads one page plus one, to know whether an earlier page exists.</summary>
    private static WhatsAppPage ChatPageOf(DateTimeOffset? beforeUtc, Guid? beforeId) =>
        new(beforeUtc, beforeId, ChatTake + 1).Normalized();

    [McpServerTool(
        Name = "pegasus_intake_record_get",
        Title = "Read a Vehicle images or Unidentified record",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads the Notes, History and available Correspondence of one Vehicle images record (recordKind ImageIntake) or Unidentified item (recordKind Unidentified), as its page shows them. Notes are newest first with who wrote them and when, and History is one list of the record's events and registration readings in time order; each pages separately in groups of 50 (notesPage, historyPage). canAddNote says whether pegasus_intake_record_note_add is offered: while Vehicle images awaits instruction or the Unidentified item is open; merge, resolution and closure leave the notes and history readable. mail is the retained e-mail the material came in, carried only for a caller holding the Mail scope. chat is the record's WhatsApp conversation, newest first, carried only for a caller holding the WhatsApp scope where the reader is configured; give its next.beforeUtc and next.beforeId back as beforeUtc and beforeId for the page of earlier messages.")]
    public async Task<IntakeRecordToolDetail> GetAsync(
        [Description(AutomationIntakeRecords.RecordKindDescription)] IntakeRecordKind recordKind,
        [Description(AutomationIntakeRecords.RecordIdDescription)] Guid recordId,
        [Description("The Notes page to read, 1-based; omit for the first.")] int? notesPage = null,
        [Description("The History page to read, 1-based; omit for the first.")] int? historyPage = null,
        [Description("With beforeId: only messages sent before this time (the previous answer's chat.next.beforeUtc).")] DateTimeOffset? beforeUtc = null,
        [Description("With beforeUtc: the previous answer's chat.next.beforeId.")] Guid? beforeId = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_intake_record_get",
            AutomationMcpAuditor.Resource(recordId),
            async context =>
            {
                var resolved = await ResolveAsync(recordKind, recordId, context.Actor, cancellationToken);
                var chatPage = ChatPageOf(beforeUtc, beforeId);
                return await ReadAsync(resolved, notesPage, historyPage, chatPage, context, cancellationToken);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_intake_record_note_add",
        Title = "Add a note to a Vehicle images or Unidentified record",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Adds a note to a Vehicle images record awaiting instruction or to an open Unidentified item, as Add note on its page. The note, at most 2,000 characters, is recorded under the caller's name and time; it needs no edit lease and changes neither the record's version nor its place in the queue. It stays with the record through merge, resolution and closure, and Register images shows an Unidentified item's notes on its Vehicle images record. Requires a mcp:-prefixed operation key; the same key with the same note adds nothing again, and the same key with a different note is refused. Returns the record as pegasus_intake_record_get reads it.")]
    public async Task<IntakeRecordToolDetail> AddNoteAsync(
        [Description(AutomationIntakeRecords.RecordKindDescription)] IntakeRecordKind recordKind,
        [Description(AutomationIntakeRecords.RecordIdDescription)] Guid recordId,
        [Description("The note, at most 2,000 characters.")] string note,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_intake_record_note_add",
            AutomationMcpAuditor.Resource(recordId),
            operationKey,
            async (context, key) =>
            {
                var resolved = await ResolveAsync(recordKind, recordId, context.Actor, cancellationToken);
                await addNote.ExecuteAsync(new(resolved.Key, context.Actor, key, note), cancellationToken);
                // A note changes neither the record's version nor its state, so
                // the record read first is the record read back.
                return await ReadAsync(resolved, null, null, ChatPageOf(null, null), context, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Whether this caller may read what the chats say: the conversation is
    /// read from the WhatsApp messages, so a caller holding the intake scope
    /// alone gets the record without it, and nothing is read where no reader
    /// is configured.
    /// </summary>
    private bool MayReadChats(AutomationActorContext context) =>
        whatsAppBridge?.IsConfigured == true
        && context.Scopes.Contains(AutomationMcp.WhatsAppScope, StringComparer.Ordinal);

    /// <summary>Whether this caller may read which retained e-mail the material came in.</summary>
    private static bool MayReadMail(AutomationActorContext context) =>
        context.Scopes.Contains(AutomationMcp.MailScope, StringComparer.Ordinal);

    /// <summary>
    /// The record and the registration readings its History lists with its
    /// events: the origin receipt's for Vehicle images, the members' in order
    /// for an Unidentified group.
    /// </summary>
    private async Task<Resolved> ResolveAsync(
        IntakeRecordKind recordKind,
        Guid recordId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var record = await AutomationIntakeRecords.ResolveAsync(
            recordKind, recordId, imageIntakes, unidentified, cancellationToken);
        if (record.Kind == IntakeRecordKind.ImageIntake)
        {
            return new Resolved(
                record,
                record.Record,
                await vrmSuggestions.ListForReceiptAsync(record.OriginReceiptId!.Value, cancellationToken));
        }

        var context = await unidentifiedContexts.ExecuteAsync(actor, record.Id, cancellationToken)
            ?? throw new McpException("The Unidentified item was not found.");
        return new Resolved(
            record,
            record.Record,
            context.SubmissionGroup is not null
                ? context.MemberReceipts.SelectMany(receipt => context.MemberReadings[receipt.Id]).ToArray()
                : context.RegistrationReadings);
    }

    private async Task<IntakeRecordToolDetail> ReadAsync(
        Resolved resolved,
        int? notesPage,
        int? historyPage,
        WhatsAppPage chatPage,
        AutomationActorContext context,
        CancellationToken cancellationToken)
    {
        var notes = await timeline.ListNotesAsync(resolved.Key, notesPage ?? 1, cancellationToken);
        var history = await timeline.ListHistoryAsync(resolved.Key, resolved.Readings, historyPage ?? 1, cancellationToken);
        var mail = MayReadMail(context)
            ? await correspondence.ReadMailAsync(context.Actor, resolved.Key, cancellationToken)
            : null;
        var chat = MayReadChats(context)
            ? await correspondence.ReadChatAsync(context.Actor, resolved.Key, chatPage, cancellationToken)
            : null;
        return new IntakeRecordToolDetail(
            resolved.Kind.ToString(),
            resolved.Id,
            resolved.Reference,
            resolved.State,
            resolved.IsOpen,
            new IntakeRecordNotesToolPage(
                notes.Items.Select(entry => new IntakeRecordNoteToolItem(
                    entry.EntryId,
                    entry.ActorKind,
                    entry.Actor,
                    entry.OccurredAtUtc,
                    entry.Reason ?? string.Empty,
                    entry.ViaConnector,
                    entry.UnidentifiedItemId,
                    entry.UnidentifiedReference)).ToArray(),
                notes.Total,
                notes.Page),
            new IntakeRecordHistoryToolPage(
                history.Items.Select(entry => new IntakeRecordHistoryToolItem(
                    entry.OccurredAtUtc,
                    entry.Image is null ? null : new ImageIntakeToolHistoryEntry(
                        entry.Image.EventType,
                        entry.Image.Actor.Kind.ToString(),
                        entry.Image.Actor.SubjectId,
                        entry.OccurredAtUtc,
                        entry.Image.Reason,
                        entry.Image.BeforeVersion,
                        entry.Image.AfterVersion,
                        entry.Image.CaseReference),
                    entry.Unidentified,
                    entry.Reading is null ? null : RegistrationReadingToolItem.From(entry.Reading))).ToArray(),
                history.Total,
                history.Page),
            context.TraceIdentifier,
            mail is null ? null : new IntakeRecordMailToolItem(
                mail.RetainedMessageId,
                mail.ReceivedAtUtc,
                mail.EffectiveSenderAddress,
                mail.SenderDisplayName,
                mail.SenderAddress,
                mail.Subject,
                mail.Classification?.ToString(),
                mail.ClassificationVersion),
            ChatOf(chat));
    }

    /// <summary>
    /// The page of the conversation the tab shows, and where the page of
    /// earlier messages starts, when the read brought more than one page.
    /// </summary>
    private static IntakeRecordChatToolItem? ChatOf(IntakeRecordChat? chat)
    {
        if (chat is null)
        {
            return null;
        }

        var shown = chat.Messages.Take(ChatTake).ToArray();
        return new IntakeRecordChatToolItem(
            shown,
            chat.Messages.Count > ChatTake ? new WhatsAppCursorToolItem(shown[^1].TimestampUtc, shown[^1].MessageId) : null,
            chat.MergedIntoCaseId);
    }

    /// <summary>
    /// A record, the key its notes and timeline are kept under, and the
    /// registration readings its History lists.
    /// </summary>
    private sealed record Resolved(
        ResolvedIntakeRecord Record,
        IntakeRecord Key,
        IReadOnlyList<ImageVrmSuggestion> Readings)
    {
        public IntakeRecordKind Kind => Record.Kind;

        public Guid Id => Record.Id;

        public string Reference => Record.Reference;

        public string State => Record.State;

        public bool IsOpen => Record.IsOpen;
    }
}
