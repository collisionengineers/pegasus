using System.Globalization;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Presentation;

public static partial class OperatorLabels
{
    /// <summary>
    /// Every operator-facing label on <c>/WhatsApp</c> and Case <c>Files → WhatsApp</c> (v56).
    /// No raw enum names, snake_case codes, JIDs or byte counts reach markup.
    /// </summary>
    public static class WhatsApp
    {
        public const string Title = "WhatsApp";
        public const string Chats = "Chats";
        public const string BackToWhatsApp = "Back to WhatsApp";
        public const string Waiting = "Waiting";
        public const string Activity = "Activity";
        public const string ActivityPeriods = "Today / Last 7 days";
        public const string PicturesReceived = "Pictures received";
        public const string MessagesLinkedToCases = "Messages linked to Cases";
        public const string Linked = "Linked";
        public const string LatestMessage = "Latest message";
        public const string Messages = "Messages";
        public const string Case = "Case";
        public const string NoChatsNeedACase = "No chats need a Case.";
        public const string NoPicturesReceived = "No pictures received in the last 7 days";
        public const string NoMessagesLinked = "No messages linked in the last 7 days";
        public const string MessagesNotLoaded = "WhatsApp messages could not be loaded.";
        public const string TabLabel = "WhatsApp";
        public const string OpenInWhatsApp = "Open in WhatsApp";
        public const string ChatList = "Chat list";
        public const string ChatThread = "Chat thread";
        public const string View = "View";
        public const string Contact = "Contact";
        public const string Category = "Category";
        public const string SearchPlaceholder = "Search chats, phones or plates";
        public const string SelectChat = "Select a chat to view messages.";
        public const string NoChatsYet = "No chats yet.";
        public const string NoMatchingChats = "No chats match the current filters.";
        public const string NoSuggestedLinks = "No suggested links.";
        public const string SelectMessages = "Select";
        public const string Manage = "Manage";
        public const string GroupChat = "Group chat";
        public const string DirectChat = "Direct chat";
        public const string LinkedContact = "Linked contact";
        public const string NoContactLinked = "No contact linked.";
        public const string SelectMessagesHint = "Select messages to link to a Case";
        public const string SelectMessagesShortHint = "Select messages";
        public const string NoCaseNeeded = "No Case needed";
        public const string PrePegasus = "Pre-Pegasus";

        /// <summary>The bulk bar action that sends selected pictures to Vehicle images.</summary>
        public const string SendToImageIntake = "Send to Vehicle images";
        public const string Retry = "Retry";
        public const string Query = "Query";
        public const string SystemNotice = "System notice";
        public const string Poll = "Poll";
        public const string Event = "Event";
        public const string Sticker = "Sticker";
        public const string UnsupportedMessage = "Unsupported message";
        public const string NoMessagesKept = "No messages kept for this chat.";
        public const string NoLinkedMessages = "No WhatsApp messages linked to this Case.";
        public const string NoContactChats = "None of this Case's contacts have a linked WhatsApp chat.";
        public const string NoMatchingMessages = "No messages match the current filters.";
        public const string NextChats = "Next";
        public const string PreviousChats = "Previous";
        public const string LoadEarlierMessages = "Load earlier messages";
        public const string NewestMessages = "Newest messages";
        public const string LinkToCase = "Link to Case";
        public const string Unlink = "Unlink";
        public const string LinkedToThisCase = "Linked to this Case.";
        public const string UnlinkedFromThisCase = "Unlinked from this Case.";
        public const string Confirm = "Confirm";
        public const string Dismiss = "Dismiss";
        public const string EditNote = "Edit note";
        public const string AddContactLink = "Add contact link";
        public const string LinkToContactTitle = "Link to contact";
        public const string SaveLink = "Save link";
        public const string ContactSearchPlaceholder = "Contact name or type";
        public const string SaveNote = "Save note";
        public const string ContactNoteLabel = "How this chat relates to the contact";
        public const string FileCollection = "File collection";
        public const string FileCollectionFollow = "Follow setting";
        public const string FileCollectionOn = "On";
        public const string FileCollectionOff = "Off";
        public const string Save = "Save";
        public const string FileToCase = "File to Case";
        public const string FileReadyMediaToCase = "File ready media to Case";
        public const string StartEditingToFileMedia = "Start editing the Case to file media";
        public const string ReadyFilesSelectionSingleTemplate = "Files ready to file on {ready} of {selected} selected message.";
        public const string ReadyFilesSelectionPluralTemplate = "Files ready to file on {ready} of {selected} selected messages.";
        public const string ReadyFilesModalSingleTemplate = "Files ready to file on {ready} of {selected} selected message ({files} {fileWord}).";
        public const string ReadyFilesModalPluralTemplate = "Files ready to file on {ready} of {selected} selected messages ({files} {fileWord}).";
        public const string NoSelectedMessageReadyToFile = "No selected message has a file ready to file.";
        public const string NoSelectedMessageHadReadyFile = "No selected message had a file ready to file.";
        public const string UnnamedFile = "File";
        public const string RecordChase = "Record chase";
        public const string OpenQuery = "Open query";
        public const string FileToCaseLeaseHint =
            "JPEG and PNG files are filed to Case Images; PDFs and other files to Case Documents. Pegasus briefly claims the Case edit lease for this action and refuses if a colleague is editing the Case.";
        public const string RecordChaseLeaseHint =
            "Recorded on the Case with channel WhatsApp. Briefly claims the Case edit lease and refuses if a colleague is editing or the Case is not Not ready with due work scheduled.";
        public const string OpenQueryHint =
            "Opened on the Case with channel WhatsApp once the report has been sent. Needs no Case edit lease.";
        public const string CaseCannotTakeFilesFromWhatsApp =
            "Closed, Held, archived and Triage Cases cannot take files from WhatsApp.";
        public const string ContactLinkSaved = "Contact link saved.";
        public const string ContactDismissed = "Suggested link dismissed.";
        public const string ContactUnlinked = "Contact link removed.";
        public const string ContactNoteSaved = "Note updated.";
        public const string FileCollectionSaved = "File collection updated.";
        public const string FiledToCaseImages = "Filed to Case Images.";
        public const string FiledToCaseDocuments = "Filed to Case Documents.";
        public const string ChaseRecordedNotice = "Chase recorded.";
        public const string QueryOpenedNotice = "Query opened.";
        public const string EditLeaseRequiredNotice = "Start editing the Case to perform this action.";
        public const string Clear = "Clear";
        public const string Receipts = "Receipts";
        public const string MessageReceipts = "Message receipts";
        public const string Recipient = "Recipient";
        public const string Members = "Members";
        public const string GroupAdmin = "Group admin";
        public const string Phone = "Phone";
        public const string Role = "Role";
        public const string Name = "Name";
        public const string AllMessages = "All messages";
        public const string NotOnThisCase = "Not on this Case";
        public const string SearchContactMessages = "Search contact messages";
        public const string MessageDeleted = "Message deleted";
        public const string Edited = "Edited";
        public const string EarlierMessageRemoved = "Earlier message no longer kept";
        public const string VoiceCall = "Voice call";
        public const string LocationShared = "Location shared";
        public const string ContactCard = "Contact card";
        public const string AudioNotCollected = "Audio not collected";
        public const string ReadyToFile = "Ready to file";
        public const string NotOnOfficePc = "Not on office PC";
        public const string WaitingForUpload = "Waiting for upload";
        public const string NotCollectedNoContact = "Not collected (no confirmed contact)";
        public const string NotCollectedOff = "Not collected (collection off)";
        public const string NotCollected = "Not collected";
        public const string NotCollectedVideo = "Not collected (video)";
        public const string FiledInImages = "Filed in Images";
        public const string FiledInDocuments = "Filed in Documents";
        public const string ChaseRecorded = "Chase recorded";
        public const string Suggested = "Suggested";
        public const string NoContact = "No contact";
        public const string DesktopClosed = "WhatsApp Desktop closed";
        public const string ConnectionStale = "WhatsApp connection stale";
        public const string StoreUnchanged = "WhatsApp store not updating";

        // A contact's own page (Administration › Contacts).
        public const string Chat = "Chat";
        public const string LastActivity = "Last activity";
        public const string Confirmed = "Confirmed";
        public const string LinkChat = "Link a chat";
        public const string NoChatsLinkedToContact = "No WhatsApp chats linked to this contact.";

        /// <summary>
        /// The display text of a WhatsApp message: body, else caption, else file name,
        /// else the message type's fallback label; a revoked message reads Message deleted.
        /// </summary>
        public static string MessageText(
            bool revoked,
            string? body,
            string? caption,
            string? fileName,
            string messageType)
        {
            if (revoked)
            {
                return MessageDeleted;
            }

            var raw = !string.IsNullOrWhiteSpace(body)
                ? body
                : !string.IsNullOrWhiteSpace(caption)
                    ? caption
                    : !string.IsNullOrWhiteSpace(fileName)
                        ? fileName
                        : FallbackMessageTypeLabel(messageType);
            return raw.Trim();
        }

        public static string LinkedToCaseTab(int count) =>
            string.Create(CultureInfo.InvariantCulture, $"Linked to Case ({count})");

        public static string AllFromContactTab(string? contactName) =>
            string.IsNullOrWhiteSpace(contactName) ? "All from contact" : $"All from {contactName}";

        public static string KeptMessagesFrom(DateTimeOffset receivedAtUtc) =>
            $"Kept messages from {OfficeDate(receivedAtUtc)} onwards";

        public static string ChaseCaseOptionLabel(string caseReference, CaseWorkflowRecord? workflow)
        {
            if (workflow is null)
            {
                return $"{caseReference} · Triage (no scheduled due work)";
            }

            if (workflow.State == CaseLifecycleState.NotReady
                && workflow.DueWork is { State: CaseDueWorkState.Scheduled })
            {
                return $"{caseReference} · Not ready (due work scheduled)";
            }

            return $"{caseReference} · {CaseStage(workflow.State)} (no scheduled due work)";
        }

        public static string QueryCaseOptionLabel(string caseReference, CaseWorkflowRecord? workflow)
        {
            if (workflow is null)
            {
                return $"{caseReference} · Triage (report not sent)";
            }

            return CaseQueryRules.CanOpen(workflow)
                ? $"{caseReference} · {CaseStage(workflow.State)}"
                : $"{caseReference} · {CaseStage(workflow.State)} (report not sent)";
        }

        public static string FileCaseOptionLabel(string caseReference, CaseWorkflowRecord? workflow)
        {
            if (workflow is null)
            {
                return $"{caseReference} · Triage";
            }

            if (workflow.Archive is not null)
            {
                return $"{caseReference} · Archived";
            }

            if (CaseLifecycleRules.IsTerminal(workflow.State))
            {
                return $"{caseReference} · {ClosedStage}";
            }

            if (workflow.State == CaseLifecycleState.Held)
            {
                return $"{caseReference} · {CaseStage(workflow.State)}";
            }

            return $"{caseReference} · Open ({CaseStage(workflow.State)})";
        }

        public static string LinkedTo(string caseReference) => $"Linked to {caseReference}.";

        public static string ChaseRecordedOn(string caseReference) => $"Chase recorded on {caseReference}.";

        public static string QueryOpenedOn(string caseReference) => $"Query opened on {caseReference}.";

        public static string TriageDecisionLabel(WhatsAppTriageDecision decision) => decision switch
        {
            WhatsAppTriageDecision.NoCaseNeeded => NoCaseNeeded,
            WhatsAppTriageDecision.PrePegasusCase => PrePegasus,
            _ => Humanise(decision.ToString())
        };

        public static string? TriageDecisionLabel(string? decision) => decision switch
        {
            nameof(WhatsAppTriageDecision.NoCaseNeeded) => NoCaseNeeded,
            nameof(WhatsAppTriageDecision.PrePegasusCase) => PrePegasus,
            _ => null
        };

        public static string DeletedMessagesNotice(int count) => count == 1
            ? "Left unchanged: 1 message deleted."
            : string.Create(CultureInfo.InvariantCulture, $"Left unchanged: {count} messages deleted.");

        public static (string Text, bool IsWarning) MarkOutcomeNotice(
            WhatsAppTriageDecision decision,
            IReadOnlyList<WhatsAppMarkedMessage> outcomes)
        {
            ArgumentNullException.ThrowIfNull(outcomes);
            var deleted = outcomes.Count(item => item.Outcome == WhatsAppMarkOutcome.Revoked);
            if (deleted == outcomes.Count && deleted > 0) return (ActionNotApplied, true);
            var label = TriageDecisionLabel(decision);
            var marked = 0;
            var alreadySame = 0;
            var linked = 0;
            var different = 0;
            var notFound = 0;

            foreach (var item in outcomes)
            {
                switch (item.Outcome)
                {
                    case WhatsAppMarkOutcome.Marked:
                        marked++;
                        break;
                    case WhatsAppMarkOutcome.AlreadyMarked:
                        alreadySame++;
                        break;
                    case WhatsAppMarkOutcome.StandsLinked:
                        linked++;
                        break;
                    case WhatsAppMarkOutcome.AlreadyDecided:
                        different++;
                        break;
                    case WhatsAppMarkOutcome.NotFound:
                        notFound++;
                        break;
                }
            }

            var skips = new List<string>(3);
            if (linked > 0)
            {
                skips.Add(linked == 1
                    ? "1 stands linked to a Case"
                    : string.Create(CultureInfo.InvariantCulture, $"{linked} stand linked to a Case"));
            }

            if (different > 0)
            {
                skips.Add(different == 1
                    ? "1 already marked differently"
                    : string.Create(CultureInfo.InvariantCulture, $"{different} already marked differently"));
            }

            if (deleted > 0)
            {
                skips.Add(deleted == 1
                    ? "1 message deleted"
                    : string.Create(CultureInfo.InvariantCulture, $"{deleted} messages deleted"));
            }

            if (notFound > 0)
            {
                var found = outcomes.Where(item => item.Outcome != WhatsAppMarkOutcome.NotFound).ToList();
                var prefix = found.Count == 0 ? null : MarkOutcomeNotice(decision, found).Text;
                var missing = CaseLinkErrorText(WhatsAppCaseLinkError.MessageNotFound);
                return (prefix is null ? missing : $"{prefix} {missing}", true);
            }

            if (marked > 0 && skips.Count == 0)
            {
                var mWord = marked == 1
                    ? "1 message"
                    : string.Create(CultureInfo.InvariantCulture, $"{marked} messages");
                var sameNote = alreadySame > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" ({alreadySame} already marked)")
                    : string.Empty;
                return ($"Marked {mWord} as {label}.{sameNote}", false);
            }

            if (marked > 0 && skips.Count > 0)
            {
                var mWord = marked == 1
                    ? "1 message"
                    : string.Create(CultureInfo.InvariantCulture, $"{marked} messages");
                return ($"Marked {mWord} as {label}. Left unchanged: {string.Join(", ", skips)}.", true);
            }

            if (alreadySame > 0 && skips.Count == 0)
            {
                return ($"Already marked as {label}; nothing changed.", false);
            }

            if (skips.Count > 0)
            {
                return ($"No messages marked: {string.Join(", ", skips)}.", true);
            }

            return (ActionNotApplied, true);
        }

        /// <summary>
        /// The notice after Send to Vehicle images, including any unchanged pictures.
        /// </summary>
        public static (string Text, bool IsWarning) SendToImageIntakeNotice(IReadOnlyList<WhatsAppSentMessage> outcomes)
        {
            ArgumentNullException.ThrowIfNull(outcomes);
            var sent = outcomes.Count(item => item.Outcome == WhatsAppSendOutcome.Sent);
            var sets = outcomes.Where(item => item.Set is not null).Select(item => item.Set).Distinct().Count();
            var skips = new List<string>(7);
            void Skip(WhatsAppSendOutcome outcome, string one, string many)
            {
                var count = outcomes.Count(item => item.Outcome == outcome);
                if (count > 0)
                {
                    skips.Add(count == 1 ? one : string.Create(CultureInfo.InvariantCulture, $"{count} {many}"));
                }
            }

            Skip(WhatsAppSendOutcome.FromCollisionEngineers, "1 sent by Collision Engineers", "sent by Collision Engineers");
            Skip(WhatsAppSendOutcome.NotAPicture, "1 not a JPEG or PNG picture", "not JPEG or PNG pictures");
            Skip(WhatsAppSendOutcome.Revoked, "1 message deleted", "messages deleted");
            Skip(WhatsAppSendOutcome.AlreadyInImageIntake, "1 already in Vehicle images", "already in Vehicle images");
            Skip(WhatsAppSendOutcome.StandsLinked, "1 stands linked to a Case", "stand linked to a Case");
            Skip(WhatsAppSendOutcome.FileNotAvailable, "1 file not on office PC", "files not on office PC");
            if (outcomes.Any(item => item.Outcome == WhatsAppSendOutcome.NotFound))
            {
                return (CaseLinkErrorText(WhatsAppCaseLinkError.MessageNotFound), true);
            }

            if (sent == 0)
            {
                return skips.Count == 0
                    ? (ActionNotApplied, true)
                    : ($"Nothing sent to Vehicle images: {string.Join(", ", skips)}.", true);
            }

            var pictures = sent == 1
                ? "1 picture"
                : string.Create(CultureInfo.InvariantCulture, $"{sent} pictures");
            var head = sets > 1
                ? string.Create(CultureInfo.InvariantCulture, $"Sent {pictures} to Vehicle images as {sets} sets.")
                : $"Sent {pictures} to Vehicle images.";
            return skips.Count == 0
                ? (head, false)
                : ($"{head} Left unchanged: {string.Join(", ", skips)}.", true);
        }

        public static (string Text, bool IsWarning) FileToCaseOutcomeNotice(
            string caseReference,
            IReadOnlyList<WhatsAppReadyFileOutcome> files)
        {
            ArgumentNullException.ThrowIfNull(files);
            var filedImages = files.Count(file =>
                file.Target == WhatsAppFileTarget.Image
                && file.State == WhatsAppReadyFileState.Filed);
            var filedDocuments = files.Count(file =>
                file.Target == WhatsAppFileTarget.Document
                && file.State == WhatsAppReadyFileState.Filed);

            var filedParts = new List<string>(2);
            if (filedImages > 0)
            {
                filedParts.Add(filedImages == 1
                    ? "1 file filed to Images"
                    : string.Create(CultureInfo.InvariantCulture, $"{filedImages} files filed to Images"));
            }

            if (filedDocuments > 0)
            {
                filedParts.Add(filedDocuments == 1
                    ? "1 file filed to Documents"
                    : string.Create(CultureInfo.InvariantCulture, $"{filedDocuments} files filed to Documents"));
            }

            var hasAlreadyFiled = files.Any(file => file.State == WhatsAppReadyFileState.AlreadyFiled);
            var notFiled = new List<string>();
            foreach (var file in files)
            {
                if (UnfiledReason(file) is { } reason)
                {
                    var name = string.IsNullOrWhiteSpace(file.FileName) ? UnnamedFile : file.FileName.Trim();
                    notFiled.Add($"{name} ({reason})");
                }
            }

            if (notFiled.Count == 0)
            {
                var head = filedParts.Count > 0
                    ? $"{string.Join(", ", filedParts)} on {caseReference}."
                    : hasAlreadyFiled
                        ? $"Already filed on {caseReference}; nothing added."
                        : NoSelectedMessageHadReadyFile;
                return (head, false);
            }

            var count = notFiled.Count == 1
                ? "1 file was not filed"
                : string.Create(CultureInfo.InvariantCulture, $"{notFiled.Count} files were not filed");
            if (filedParts.Count > 0)
            {
                return ($"{string.Join(", ", filedParts)} on {caseReference}. {count}: {string.Join(", ", notFiled)}.", true);
            }

            if (hasAlreadyFiled)
            {
                return ($"Already filed on {caseReference}; nothing added. {count}: {string.Join(", ", notFiled)}.", true);
            }

            return ($"{count}: {string.Join(", ", notFiled)}.", true);
        }

        public static string FileToCaseMidBatchStopNotice(
            string caseReference,
            int filedCount,
            int totalAttemptedCount,
            string reason)
        {
            var remaining = Math.Max(1, totalAttemptedCount - filedCount);
            var remWord = remaining == 1 ? "file" : "files";
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Filed {filedCount} of {totalAttemptedCount} files to {caseReference} before the edit session ended ({TrimOneTrailingFullStop(reason)}). Retry files only the remaining {remWord}.");
        }

        public static string UnlinkExistingRoleFirst(string? role) =>
            string.IsNullOrWhiteSpace(role)
                ? "A contact of that role is already linked to this chat."
                : $"Unlink existing {ContactRoleLabel(role)} first.";

        /// <summary>The longer figure under today's on the landing page's Activity card.</summary>
        public static string LastSevenDays(int count) =>
            string.Create(CultureInfo.InvariantCulture, $"Last 7 days: {count}");

        public static string AlbumPhotosCount(int count) =>
            string.Create(CultureInfo.InvariantCulture, $"{count} photos");

        public static string ChatListTime(DateTimeOffset atUtc, DateTimeOffset nowUtc) =>
            string.Equals(OfficeDate(atUtc), OfficeDate(nowUtc), StringComparison.Ordinal)
                ? OfficeClock(atUtc)
                : OfficeDate(atUtc);

        public static string SenderDisplayName(
            bool fromMe,
            bool isCollisionEngineersSender,
            string? senderName,
            string? senderPhone,
            string fallbackChatName)
        {
            if (fromMe)
            {
                return "Collision Engineers";
            }

            if (!string.IsNullOrWhiteSpace(senderName)
                && !(isCollisionEngineersSender && string.Equals(senderName.Trim(), "Me", StringComparison.OrdinalIgnoreCase)))
            {
                return senderName;
            }

            if (isCollisionEngineersSender)
            {
                return "Collision Engineers";
            }

            return !string.IsNullOrWhiteSpace(senderPhone) ? senderPhone : fallbackChatName;
        }

        public static bool IsSystemNoticeType(string? messageType) =>
            string.Equals(messageType, "gp2", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "e2e_notification", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "notification", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "notification_template", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "protocol", StringComparison.OrdinalIgnoreCase);

        public static string FormatCoordinates(double? latitude, double? longitude) =>
            latitude is { } lat && longitude is { } lon
                ? string.Create(CultureInfo.InvariantCulture, $"{lat:0.#####}, {lon:0.#####}")
                : string.Empty;

        public static string UncachedMediaLabel(
            bool isVideo,
            bool linkAsksForFile,
            bool cachedOnOfficePc,
            bool hasConfirmedContact,
            bool? autoIngestOverride) =>
            isVideo
                ? NotCollectedVideo
                : linkAsksForFile
                    ? WaitingForUpload
                    : !cachedOnOfficePc
                        ? NotOnOfficePc
                        : !hasConfirmedContact
                            ? NotCollectedNoContact
                            : autoIngestOverride == false
                                ? NotCollectedOff
                                : NotCollected;

        public static string FallbackMessageTypeLabel(string? messageType) =>
            (messageType ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "call_log" => VoiceCall,
                "location" or "live_location" => LocationShared,
                "vcard" => ContactCard,
                "audio" or "ptt" => AudioNotCollected,
                "poll_creation" => Poll,
                "event_creation" => Event,
                "sticker" => Sticker,
                _ when IsSystemNoticeType(messageType) => SystemNotice,
                _ => UnsupportedMessage
            };
        public static string ShowingChatsRange(int skip, int shown, int total)
        {
            if (shown == 0 || total == 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"Showing 0 of {total} chats");
            }

            return skip == 0
                ? string.Create(CultureInfo.InvariantCulture, $"Showing {shown} of {total} chats")
                : string.Create(CultureInfo.InvariantCulture, $"Showing {skip + 1}–{skip + shown} of {total} chats");
        }

        public static string ShowingSuggestedLinksRange(int skip, int shown, int total)
        {
            if (shown <= 0 || total <= 0)
            {
                return string.Empty;
            }

            if (total == 1)
            {
                return "Showing 1–1 of 1 suggested link";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Showing {skip + 1}–{skip + shown} of {total} suggested links");
        }

        public static string MembersCount(int count) =>
            count == 1 ? "1 member" : string.Create(CultureInfo.InvariantCulture, $"{count} members");

        /// <summary>A chat marked unread on the office PC without an unread message reads -1.</summary>
        public static string UnreadOnWhatsApp(int count) =>
            count < 0
                ? "Marked unread on WhatsApp"
                : string.Create(CultureInfo.InvariantCulture, $"{count} unread on WhatsApp");

        public static string UnlinkedFrom(string caseReference) => $"Unlinked from {caseReference}";
        public static string UnlinkFrom(string caseReference) => $"Unlink from {caseReference}";
        public static string OnCase(string caseReference) => $"On {caseReference}";
        public static string MentionsVrm(string registration) => $"Mentions {registration}";
        public static string MentionsVrmNotOnCase(string registration) => $"Mentions {registration} · Not on this Case";

        public static string Scope(WhatsAppChatScope scope) => scope switch
        {
            WhatsAppChatScope.All => "All chats",
            WhatsAppChatScope.Groups => "Groups",
            WhatsAppChatScope.Direct => "Direct",
            WhatsAppChatScope.NeedsCase => "Needs Case",
            WhatsAppChatScope.Unread => "Unread",
            WhatsAppChatScope.SuggestedLinks => "Suggested links",
            _ => Humanise(scope.ToString())
        };

        public static string ContactFilterLabel(WhatsAppContactFilter filter) => filter switch
        {
            WhatsAppContactFilter.Any => "All contacts",
            WhatsAppContactFilter.Principal => "Principal",
            WhatsAppContactFilter.ClaimSource => "Claim Source",
            WhatsAppContactFilter.Repairer => "Repairer",
            WhatsAppContactFilter.Suggested => "Suggested",
            WhatsAppContactFilter.NoContact => "No contact",
            _ => Humanise(filter.ToString())
        };

        public static string CategoryLabel(string? category) => category switch
        {
            null or "" => "Business",
            WhatsAppAuditCategories.Business => "Business",
            WhatsAppAuditCategories.CeInternal => "CE internal",
            WhatsAppAuditCategories.Private => "Private",
            WhatsAppAuditCategories.All => "All categories",
            _ => category
        };

        public static string ContactRoleLabel(string? role) =>
            (role ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "principal" => "Principal",
                "claim_source" or "claimsource" or "claim source" => "Claim Source",
                "repairer" => "Repairer",
                "" => NoContact,
                _ => Humanise(role!)
            };

        /// <summary>
        /// A chat's confirmed contacts as one marker: the first one's name and
        /// role, then how many more contacts there are; none, as No contact.
        /// </summary>
        public static string ContactMarker(IReadOnlyList<WhatsAppContactChip> confirmedContacts)
        {
            ArgumentNullException.ThrowIfNull(confirmedContacts);
            if (confirmedContacts.Count == 0)
            {
                return NoContact;
            }

            var first = confirmedContacts[0];
            var more = confirmedContacts.Count - 1;
            return more > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{first.ContactName} · {ContactRoleLabel(first.ContactRole)} +{more}")
                : $"{first.ContactName} · {ContactRoleLabel(first.ContactRole)}";
        }

        /// <summary>The notice class for a reader's state on a page: red when it fails, amber when it is partial, blue otherwise.</summary>
        public static string HealthNotice(ServiceHealthState state) => state switch
        {
            ServiceHealthState.Failed => "notice--danger",
            ServiceHealthState.Partial => "notice--warning",
            _ => "notice--info"
        };

        /// <summary>
        /// Operator-facing evidence sentence for a suggested chat-to-contact link.
        /// Audit-seeded evidence words (audit=contact_details|mail|messages|name_only)
        /// are proposed for operator sign-off in PR P6a ("Waiting for the operator").
        /// </summary>
        public static string SuggestionEvidence(string? kind, string? summary)
        {
            var value = ExtractSummaryValue(summary);
            return kind switch
            {
                WhatsAppLinkEvidence.Phone => string.IsNullOrWhiteSpace(value)
                    ? "Matched by phone"
                    : $"Matched by phone ({value})",
                WhatsAppLinkEvidence.SharedMembers => string.IsNullOrWhiteSpace(value)
                    ? "Matched by shared group members"
                    : $"Matched by shared group members ({value})",
                WhatsAppLinkEvidence.VerifiedBusinessName => "Matched by verified business name",
                WhatsAppLinkEvidence.Name => "Matched by chat name",
                "audit" => value switch
                {
                    "contact_details" => "Matched in audit by contact details",
                    "mail" => "Matched in audit by e-mail history",
                    "messages" => "Matched in audit by message history",
                    "name_only" => "Matched in audit by chat name",
                    _ => "Matched in audit"
                },
                WhatsAppLinkEvidence.Staff => "Linked by staff",
                _ => "Suggested match"
            };
        }

        private static string? ExtractSummaryValue(string? summary)
        {
            if (string.IsNullOrWhiteSpace(summary))
            {
                return null;
            }

            var eq = summary.IndexOf('=', StringComparison.Ordinal);
            return eq >= 0 && eq < summary.Length - 1 ? summary[(eq + 1)..].Trim() : summary.Trim();
        }

        public static string AckLabel(int? ackStatus) => ackStatus switch
        {
            0 => "Pending",
            1 => "Sent",
            2 => "Delivered",
            3 => "Read",
            4 => "Played",
            -1 => "Failed",
            _ => string.Empty
        };

        public static string AckTone(int? ackStatus) => ackStatus switch
        {
            -1 => "status--red",
            0 => "status--amber",
            3 or 4 => "status--blue",
            _ => "status--neutral"
        };

        public static string HealthSummary(WhatsAppBridgeState? state, DateTimeOffset nowUtc)
        {
            var assessment = WhatsAppBridgeHealthPolicy.Assess(state, nowUtc);
            if (assessment.State == ServiceHealthState.Configured || state?.LastHeartbeatUtc is not { } heartbeat)
            {
                return "No recorded activity";
            }

            var reportClock = OfficeClock(heartbeat);
            var batchPart = state.LastSuccessfulBatchUtc is { } batch ? $" · Last batch {OfficeClock(batch)}" : string.Empty;
            if (assessment.State == ServiceHealthState.Failed)
            {
                var faults = state.Report.DecryptionFailureCount
                    + state.Report.ProtobufFailureCount
                    + state.Report.UndecodedRecordCount;
                return faults > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"Failed · Could not read {faults} messages · Last report {reportClock}")
                    : $"Failed · Last report {reportClock}";
            }

            if (assessment.State == ServiceHealthState.Partial)
            {
                var reason = assessment.Reason switch
                {
                    WhatsAppBridgeHealthReason.DesktopClosed => DesktopClosed,
                    WhatsAppBridgeHealthReason.StoreUnchanged => StoreUnchanged,
                    _ => ConnectionStale
                };
                return $"Partial · {reason} · Last report {reportClock}";
            }

            return $"Current · Last report {reportClock}{batchPart}";
        }

        public static string HealthTone(WhatsAppBridgeState? state, DateTimeOffset nowUtc) =>
            HealthTone(WhatsAppBridgeHealthPolicy.State(state, nowUtc));

        public static string HealthTone(ServiceHealthState state) =>
            state switch
            {
                ServiceHealthState.Current => "status--green",
                ServiceHealthState.Partial => "status--amber",
                ServiceHealthState.Failed => "status--red",
                _ => "status--neutral"
            };

        public static string FormatFileSizeMb(long? bytes)
        {
            if (bytes is null or <= 0)
            {
                return string.Empty;
            }

            var mb = bytes.Value / (1024d * 1024d);
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
        }

        public static string ReadyFilesSelectionLine(int readyCount, int selectedCount)
        {
            if (readyCount <= 0)
            {
                return NoSelectedMessageReadyToFile;
            }

            var template = selectedCount == 1
                ? ReadyFilesSelectionSingleTemplate
                : ReadyFilesSelectionPluralTemplate;
            return template
                .Replace("{ready}", readyCount.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{selected}", selectedCount.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private static string TrimOneTrailingFullStop(string text) =>
            text.EndsWith('.') ? text[..^1] : text;

        public static string? UnfiledReason(WhatsAppReadyFileOutcome outcome) => outcome.State switch
        {
            WhatsAppReadyFileState.WaitingForUpload => WaitingForUpload,
            WhatsAppReadyFileState.NotOnOfficePc => NotOnOfficePc,
            WhatsAppReadyFileState.NotCollectedVideo => NotCollectedVideo,
            WhatsAppReadyFileState.NotCollectedAudio => AudioNotCollected,
            WhatsAppReadyFileState.NotCollected => NotCollected,
            WhatsAppReadyFileState.Refused when outcome.Error is { } error => TrimOneTrailingFullStop(CaseLinkErrorText(error)),
            _ => null
        };

        public static (string Text, bool IsWarning) LinkAndFileOutcomeNotice(WhatsAppLinkAndFileResult result)
        {
            var head = result.Linked == 1
                ? "Linked 1 message to this Case."
                : string.Create(CultureInfo.InvariantCulture, $"Linked {result.Linked} messages to this Case.");

            var filedImages = result.Files.Count(file =>
                file.Target == WhatsAppFileTarget.Image
                && file.State == WhatsAppReadyFileState.Filed);
            var filedDocuments = result.Files.Count(file =>
                file.Target == WhatsAppFileTarget.Document
                && file.State == WhatsAppReadyFileState.Filed);

            var filedParts = new List<string>(2);
            if (filedImages > 0)
            {
                filedParts.Add(filedImages == 1
                    ? "1 file filed to Images"
                    : string.Create(CultureInfo.InvariantCulture, $"{filedImages} files filed to Images"));
            }

            if (filedDocuments > 0)
            {
                filedParts.Add(filedDocuments == 1
                    ? "1 file filed to Documents"
                    : string.Create(CultureInfo.InvariantCulture, $"{filedDocuments} files filed to Documents"));
            }

            var filed = filedParts.Count > 0 ? " " + string.Join(", ", filedParts) + "." : string.Empty;

            var notFiled = new List<string>();
            foreach (var file in result.Files)
            {
                if (UnfiledReason(file) is { } reason)
                {
                    var name = string.IsNullOrWhiteSpace(file.FileName) ? UnnamedFile : file.FileName.Trim();
                    notFiled.Add($"{name} ({reason})");
                }
            }

            if (notFiled.Count == 0)
            {
                var hasAlreadyFiled = result.Files.Any(file => file.State == WhatsAppReadyFileState.AlreadyFiled);
                var tail = filed.Length > 0
                    ? filed
                    : result.Stop == WhatsAppFilingStop.None && !hasAlreadyFiled
                        ? " " + NoSelectedMessageHadReadyFile
                        : string.Empty;
                return ($"{head}{tail}", false);
            }

            var count = notFiled.Count == 1
                ? "1 file was not filed"
                : string.Create(CultureInfo.InvariantCulture, $"{notFiled.Count} files were not filed");
            return ($"{head}{filed} {count}: {string.Join(", ", notFiled)}.", true);
        }

        public static string CaseLinkErrorText(WhatsAppCaseLinkError error) => error switch
        {
            WhatsAppCaseLinkError.CaseNotFound => "The Case could not be found.",
            WhatsAppCaseLinkError.CaseNotLinkable => "An archived Case cannot have WhatsApp messages linked to it.",
            WhatsAppCaseLinkError.MessageNotFound => "One or more selected messages could not be found.",
            WhatsAppCaseLinkError.LinkNotFound => "The message is not linked to this Case.",
            WhatsAppCaseLinkError.NoFileToFile => "This message has no kept file to file to the Case.",
            WhatsAppCaseLinkError.NotAnImage => "Only image files can be filed in Images.",
            WhatsAppCaseLinkError.AlreadyRecorded => "That action has already been recorded for this message.",
            _ => ActionNotApplied
        };

        public static string ConfirmedContact(string? role, string? name) =>
            string.IsNullOrWhiteSpace(name)
                ? ContactLinkSaved
                : $"Confirmed {ContactRoleLabel(role)}: {name}.";

        public static string ContactLinkErrorText(WhatsAppLinkError error, string? role = null) => error switch
        {
            WhatsAppLinkError.ChatNotFound => "The chat could not be found.",
            WhatsAppLinkError.ContactNotFound => "The contact could not be found.",
            WhatsAppLinkError.LinkNotFound => "That contact link could not be found.",
            WhatsAppLinkError.StaleVersion => "Another change was saved first. Refresh and try again.",
            WhatsAppLinkError.InvalidTransition => "That contact link cannot be changed in its current state.",
            WhatsAppLinkError.RoleAlreadyLinked => UnlinkExistingRoleFirst(role),
            WhatsAppLinkError.OperationConflict => "That change has already been submitted with different details.",
            _ => ActionNotApplied
        };

        public static bool IsImageMime(string? mimeType, string? messageType) =>
            (!string.IsNullOrWhiteSpace(mimeType) && mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            || string.Equals(messageType, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "sticker", StringComparison.OrdinalIgnoreCase);

        public static bool IsPdfMime(string? mimeType, string? fileName) =>
            string.Equals(mimeType, "application/pdf", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(fileName) && fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));

        public static bool IsVideoType(string? mimeType, string? messageType) =>
            (!string.IsNullOrWhiteSpace(mimeType) && mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            || string.Equals(messageType, "video", StringComparison.OrdinalIgnoreCase);
    }
}
