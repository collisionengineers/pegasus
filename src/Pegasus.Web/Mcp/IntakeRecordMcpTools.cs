using System.ComponentModel;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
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

internal sealed record IntakeRecordNoteToolItem(
    Guid EntryId,
    string ActorKind,
    string ActorSubjectId,
    [property: Description("Who wrote it, as the record resolves the name: a member of staff's username, Former staff when their account is gone, Unknown user when the writer cannot be recognised, Automation, System or Principal API.")] string Actor,
    DateTimeOffset OccurredAtUtc,
    string Note,
    bool ViaConnector,
    Guid? UnidentifiedItemId,
    string? UnidentifiedReference);

internal sealed record IntakeRecordNotesToolPage(
    IReadOnlyList<IntakeRecordNoteToolItem> Items,
    int Total,
    int Page);

/// <summary>One event of a Vehicle images record's History.</summary>
internal sealed record IntakeRecordImageEventToolItem(
    Guid Id,
    string EventType,
    string ActorKind,
    string ActorSubjectId,
    string Actor,
    string Reason,
    string OperationKey,
    long BeforeVersion,
    long AfterVersion,
    Guid? CaseId,
    string? CaseReference);

/// <summary>One event of an Unidentified item's History.</summary>
internal sealed record IntakeRecordUnidentifiedEventToolItem(
    Guid Id,
    string PreviousState,
    string NewState,
    string ActorKind,
    string ActorSubjectId,
    string Actor,
    string Reason,
    string OperationKey,
    string? TargetKind,
    string? TargetId,
    string? TargetReference);

/// <summary>
/// One entry of the record's History: a Vehicle images event, an Unidentified
/// event or a registration reading, at the time it was made.
/// </summary>
internal sealed record IntakeRecordHistoryToolItem(
    DateTimeOffset OccurredAtUtc,
    IntakeRecordImageEventToolItem? Image,
    IntakeRecordUnidentifiedEventToolItem? Unidentified,
    [property: Description("A registration reading. canDismiss says whether pegasus_unidentified_action dismiss_reading is offered on it, as pegasus_unidentified_get does.")] UnidentifiedReadingToolItem? Reading);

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
/// The acknowledgement of a note: the record it was added to and the caller's
/// key, the same on every retry of that key, whether the record has since
/// moved on or not.
/// </summary>
internal sealed record IntakeRecordNoteToolResult(
    string RecordKind,
    Guid RecordId,
    string OperationKey);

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
    GetUnidentifiedItemContext unidentifiedContexts,
    IVrmSuggestionStore vrmSuggestions,
    IIntakeRecordTimelineStore timeline,
    AddIntakeRecordNote addNote,
    GetIntakeRecordCorrespondence correspondence,
    IStaffAccountQueries staffAccounts,
    AutomationMcpAuditor auditor,
    Pegasus.Web.WhatsApp.WhatsAppBridgeSettings? whatsAppBridge = null)
{
    /// <summary>The record's WhatsApp tab reads the page the Case page does.</summary>
    private const int ChatTake = Pegasus.Web.Pages.Cases.DetailsModel.DefaultCaseWhatsAppTake;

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
        [Description(AutomationIntakeRecords.RecordKindDescription)] string recordKind,
        [Description(AutomationIntakeRecords.RecordIdDescription)] Guid recordId,
        [Description("The Notes page to read, 1-based; omit for the first.")] int? notesPage = null,
        [Description("The History page to read, 1-based; omit for the first.")] int? historyPage = null,
        [Description("With beforeId: the previous answer's chat.next.beforeUtc; together they say where the page of earlier messages starts.")] DateTimeOffset? beforeUtc = null,
        [Description("With beforeUtc: the previous answer's chat.next.beforeId; messages sent at the same time are told apart by it.")] Guid? beforeId = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_intake_record_get",
            AutomationMcpAuditor.Resource(recordId),
            async context =>
            {
                var record = await ResolveAsync(recordKind, recordId, context.Actor, cancellationToken);
                var notes = await timeline.ListNotesAsync(record.Record, notesPage ?? 1, cancellationToken);
                var history = await timeline.ListHistoryAsync(
                    record.Record, await ReadingsAsync(record, cancellationToken), historyPage ?? 1, cancellationToken);
                var authors = await IntakeRecordTimeline.ReadAuthorsAsync(notes, history, staffAccounts, cancellationToken);
                var mail = MayReadMail(context)
                    ? await correspondence.ReadMailAsync(context.Actor, record.Record, cancellationToken)
                    : null;
                var chat = MayReadChats(context)
                    ? await correspondence.ReadChatAsync(
                        context.Actor,
                        record.Record,
                        new WhatsAppPage(beforeUtc, beforeId, ChatTake + 1).Normalized(),
                        cancellationToken)
                    : null;
                return DetailOf(record, notes, history, authors, mail, chat, context.TraceIdentifier);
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
    [Description("Adds a note to a Vehicle images record awaiting instruction or to an open Unidentified item, as Add note on its page. The note, at most 2,000 characters, is recorded under the caller's name and time; it needs no edit lease and changes neither the record's version nor its place in the queue. It stays with the record through merge, resolution and closure, and Register images shows an Unidentified item's notes on its Vehicle images record. Requires a mcp:-prefixed operation key; the same key with the same note adds nothing again, and the same key with a different note is refused. Answers with the record's kind and identifier and the operation key, the same on every retry of that key; read the record with pegasus_intake_record_get.")]
    public async Task<IntakeRecordNoteToolResult> AddNoteAsync(
        [Description(AutomationIntakeRecords.RecordKindDescription)] string recordKind,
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
                var record = await ResolveAsync(recordKind, recordId, context.Actor, cancellationToken);
                await addNote.ExecuteAsync(new(record.Record, context.Actor, key, note), cancellationToken);
                // The acknowledgement names the note's record and the key alone:
                // the record's state and timeline move on, and a retry of the key
                // answers the same after a closure as before it.
                return new IntakeRecordNoteToolResult(record.Kind.ToString(), record.Id, key);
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

    private async Task<ResolvedIntakeRecord> ResolveAsync(
        string recordKind,
        Guid recordId,
        ActionActor actor,
        CancellationToken cancellationToken) =>
        await AutomationIntakeRecords.ResolveAsync(
            AutomationIntakeRecords.ParseKind(recordKind),
            recordId,
            imageIntakes,
            unidentifiedContexts,
            actor,
            cancellationToken);

    /// <summary>
    /// The registration readings the History lists: the origin receipt's for
    /// Vehicle images, the members' in member order for an Unidentified group
    /// and the item's own otherwise, by the item context's one rule.
    /// </summary>
    private async Task<IReadOnlyList<ImageVrmSuggestion>> ReadingsAsync(
        ResolvedIntakeRecord record,
        CancellationToken cancellationToken) =>
        record.OriginReceiptId is { } origin
            ? await vrmSuggestions.ListForReceiptAsync(origin, cancellationToken)
            : record.Unidentified!.HistoryReadings;

    private static IntakeRecordToolDetail DetailOf(
        ResolvedIntakeRecord record,
        CaseTimelinePage notes,
        IntakeRecordHistory history,
        IntakeRecordTimeline authors,
        CaseCorrespondenceEmail? mail,
        IntakeRecordChat? chat,
        string correlationId) => new(
            record.Kind.ToString(),
            record.Id,
            record.Reference,
            record.State,
            record.IsOpen,
            new IntakeRecordNotesToolPage(
                notes.Items.Select(entry => new IntakeRecordNoteToolItem(
                    entry.EntryId,
                    entry.ActorKind,
                    entry.Actor,
                    authors.Author(Enum.Parse<ActorKind>(entry.ActorKind), entry.Actor),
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
                    entry.Image is null ? null : new IntakeRecordImageEventToolItem(
                        entry.Image.Id,
                        entry.Image.EventType,
                        entry.Image.Actor.Kind.ToString(),
                        entry.Image.Actor.SubjectId,
                        authors.Author(entry.Image.Actor.Kind, entry.Image.Actor.SubjectId),
                        entry.Image.Reason,
                        entry.Image.OperationKey,
                        entry.Image.BeforeVersion,
                        entry.Image.AfterVersion,
                        entry.Image.CaseId,
                        entry.Image.CaseReference),
                    entry.Unidentified is null ? null : new IntakeRecordUnidentifiedEventToolItem(
                        entry.Unidentified.Id,
                        entry.Unidentified.PreviousState.ToString(),
                        entry.Unidentified.NewState.ToString(),
                        entry.Unidentified.Actor.Kind.ToString(),
                        entry.Unidentified.Actor.SubjectId,
                        authors.Author(entry.Unidentified.Actor.Kind, entry.Unidentified.Actor.SubjectId),
                        entry.Unidentified.Reason,
                        entry.Unidentified.OperationKey,
                        entry.Unidentified.TargetKind?.ToString(),
                        entry.Unidentified.TargetId,
                        entry.Unidentified.TargetReference),
                    entry.Reading is null ? null : ReadingOf(entry.Reading, record.Unidentified))).ToArray(),
                history.Total,
                history.Page),
            correlationId,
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

    /// <summary>
    /// A reading as the record shows it. On an Unidentified item it says
    /// whether Dismiss is offered, by the item context's own rule; a Vehicle
    /// images record offers none.
    /// </summary>
    private static UnidentifiedReadingToolItem ReadingOf(ImageVrmSuggestion reading, UnidentifiedItemContext? unidentified) =>
        unidentified is not null
            ? UnidentifiedReadingToolItem.From(reading, unidentified)
            : new UnidentifiedReadingToolItem(
                reading.Id,
                reading.IntakeReceiptId,
                reading.Outcome.ToString(),
                reading.SuggestedRegistration,
                reading.Confidence,
                reading.Disposition.ToString(),
                reading.DispositionReason,
                reading.OccurredAtUtc,
                CanDismiss: false);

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
}
