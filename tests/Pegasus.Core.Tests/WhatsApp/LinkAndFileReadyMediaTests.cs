using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tests.Assessment;
using Pegasus.Core.Tests.Lifecycle;
using Pegasus.Core.Tests.Workflow;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// Linking messages and filing each one's ready file in one action: what is
/// filed, under which key and lease, and what a retry or a lost edit session
/// reports.
/// </summary>
public sealed class LinkAndFileReadyMediaTests
{
    private static readonly Guid CaseId = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Pdf = new("00000000-0000-0000-0000-000000000101");
    private static readonly Guid Photo = new("00000000-0000-0000-0000-000000000102");
    private static readonly Guid Uncollected = new("00000000-0000-0000-0000-000000000103");
    private static readonly Guid OffCase = new("00000000-0000-0000-0000-000000000104");
    private static readonly Guid FiledBefore = new("00000000-0000-0000-0000-000000000105");
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly byte[] Content = [1, 2, 3];
    private const string Token = "lease-token-from-the-page";

    private static ActionActor Staff() => ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    [Fact]
    public async Task APhotoAlreadyHeldByContentProducesNoFilingNotice()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        h.Hold(Photo, "image/jpeg", "blob-photo");
        h.Add.AlreadyHeld = true;
        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Photo], null, "link-held", 7, Token), default);
        Assert.Empty(result.Files);
        Assert.Empty(h.Links.FiledKeys);
    }

    [Fact]
    public void TheFilingKeyIsTheSameOnEveryRetryAndDiffersForTheSameMessageOnAnotherCase()
    {
        var key = LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(CaseId, Pdf);

        Assert.StartsWith("whatsapp-file:", key, StringComparison.Ordinal);
        Assert.InRange(key.Length, 1, LinkWhatsAppMessagesToCase.MaximumOperationKeyLength);
        Assert.Equal(key, LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(CaseId, Pdf));
        Assert.NotEqual(key, LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(Guid.NewGuid(), Pdf));
        Assert.NotEqual(key, LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(CaseId, Guid.NewGuid()));
    }

    [Fact]
    public async Task ReadyFilesAreFiledOnceEachUnderStableKeysAndAStaffLeaseIsClaimedAgainBetweenTheWrites()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        h.Hold(Photo, "image/jpeg", "blob-photo");
        h.Hold(Uncollected, "image/jpeg", null);

        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Pdf, Photo, Uncollected], null, "link-file-1", 7, Token), CancellationToken.None);

        Assert.Equal(3, result.Linked);
        Assert.Equal(0, result.AlreadyLinked);
        Assert.Equal(WhatsAppFilingStop.None, result.Stop);
        Assert.Collection(
            result.Files,
            pdf =>
            {
                Assert.Equal(WhatsAppReadyFileState.Filed, pdf.State);
                Assert.Equal(WhatsAppFileTarget.Document, pdf.Target);
                Assert.NotNull(pdf.CaseDocumentId);
            },
            photo =>
            {
                Assert.Equal(WhatsAppReadyFileState.Filed, photo.State);
                Assert.Equal(WhatsAppFileTarget.Image, photo.Target);
                Assert.NotNull(photo.CaseDocumentId);
            },
            none =>
            {
                Assert.Equal(WhatsAppReadyFileState.NotOnOfficePc, none.State);
                Assert.True(none.IsWaitingForMedia);
                Assert.Null(none.Target);
                Assert.Null(none.CaseDocumentId);
            });

        // Each filing's key is the Case's and the message's own, within the sixty characters an action allows; the
        // document add FileWhatsAppMediaToCase makes under it carries the key with the suffix it gives every add.
        Assert.Equal(
            [LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(CaseId, Pdf) + "-document", LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(CaseId, Photo) + "-document"],
            h.Add.Commands.Select(command => command.OperationKey).ToArray());
        Assert.Equal(LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(CaseId, Pdf), h.Links.FiledKeys[0]);

        // The first write carries the page's version and lease; the second the version read again and a lease claimed again.
        Assert.Equal(7, h.Add.Commands[0].ExpectedCaseVersion);
        Assert.Equal(Token, h.Add.Commands[0].EditLeaseToken);
        Assert.Equal(1, h.Workflows.Reads);
        Assert.Equal(8, h.Add.Commands[1].ExpectedCaseVersion);
        Assert.Equal(ScriptedCaseLeases.Token, h.Add.Commands[1].EditLeaseToken);
        var claim = Assert.Single(h.Leases.Claims);
        Assert.Equal(CaseId, claim.CaseId);
        Assert.Equal(8, claim.ExpectedVersion);
    }

    [Fact]
    public async Task ARetryWithTheSameKeyAddsNothingAndReportsEachFileAsItStands()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        h.Hold(Photo, "image/jpeg", "blob-photo");
        h.Hold(Uncollected, "image/jpeg", null);
        var request = new WhatsAppLinkAndFileRequest(Staff(), CaseId, [Pdf, Photo, Uncollected], null, "link-file-1", 7, Token);
        _ = await h.UseCase.ExecuteAsync(request, CancellationToken.None);
        var filedDocument = h.Messages[Pdf].Message.PromotedCaseDocumentId;
        Assert.NotNull(filedDocument);
        h.Add.Commands.Clear();
        // The first run claimed the lease once, between its two filings; the retry must claim none.
        var claimsBefore = h.Leases.Claims.Count;
        Assert.Equal(1, claimsBefore);

        var retry = await h.UseCase.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(0, retry.Linked);
        Assert.Equal(3, retry.AlreadyLinked);
        Assert.Equal(WhatsAppFilingStop.None, retry.Stop);
        Assert.Equal(
            [WhatsAppReadyFileState.AlreadyFiled, WhatsAppReadyFileState.AlreadyFiled, WhatsAppReadyFileState.NotOnOfficePc],
            retry.Files.Select(file => file.State).ToArray());
        Assert.Equal(filedDocument, retry.Files[0].CaseDocumentId);
        Assert.Empty(h.Add.Commands);
        Assert.Equal(claimsBefore, h.Leases.Claims.Count);
    }

    [Fact]
    public async Task WhenTheLeaseIsRefusedAtAWriteTheFilingsBeforeItStandAndTheRestAreNotTried()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        h.Hold(Photo, "image/jpeg", "blob-photo");
        h.Hold(Uncollected, "image/jpeg", "blob-photo");
        h.Add.FailuresOn[2] = new CaseEditLeaseExpiredException(CaseId, 8);

        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Pdf, Photo, Uncollected], null, "link-file-2", 7, Token), CancellationToken.None);

        Assert.Equal(3, result.Linked);
        Assert.Equal(WhatsAppFilingStop.EditSessionEnded, result.Stop);
        Assert.Equal(
            [WhatsAppReadyFileState.Filed, WhatsAppReadyFileState.NotTried, WhatsAppReadyFileState.NotTried],
            result.Files.Select(file => file.State).ToArray());
        Assert.NotNull(h.Messages[Pdf].Message.PromotedCaseDocumentId);
        Assert.Null(h.Messages[Photo].Message.PromotedCaseDocumentId);
        // The refused write recorded no add: the one before it stands alone.
        Assert.Single(h.Add.Commands);
    }

    [Fact]
    public async Task WhenTheLeaseCannotBeClaimedAgainTheNextFileIsNotTried()
    {
        var h = new Harness(versionAfterFirstWrite: 8, claimRefusal: new CaseEditLeaseConflictException(CaseId, 8));
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        h.Hold(Photo, "image/jpeg", "blob-photo");

        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Pdf, Photo], null, "link-file-3", 7, Token), CancellationToken.None);

        Assert.Equal(WhatsAppFilingStop.EditSessionEnded, result.Stop);
        Assert.Equal(
            [WhatsAppReadyFileState.Filed, WhatsAppReadyFileState.NotTried],
            result.Files.Select(file => file.State).ToArray());
        Assert.Single(h.Add.Commands);
    }

    [Theory]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false)]
    [InlineData(CaseLifecycleState.Review, true)]
    public async Task WhenTheCaseBecomesHeldClosedOrArchivedBetweenWritesTheEarlierFilingStandsAndLaterFilesAreNotTried(
        CaseLifecycleState stateAfterFirstWrite,
        bool archivedAfterFirstWrite)
    {
        var h = new Harness(
            versionAfterFirstWrite: 8,
            stateAfterFirstWrite: stateAfterFirstWrite,
            archivedAfterFirstWrite: archivedAfterFirstWrite);
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        h.Hold(Photo, "image/jpeg", "blob-photo");

        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Pdf, Photo], null, "link-file-transition", 7, Token), CancellationToken.None);

        Assert.Equal(WhatsAppFilingStop.EditSessionEnded, result.Stop);
        Assert.Equal(
            [WhatsAppReadyFileState.Filed, WhatsAppReadyFileState.NotTried],
            result.Files.Select(file => file.State).ToArray());
        Assert.Single(h.Add.Commands);
        Assert.Empty(h.Leases.Claims);
    }

    [Fact]
    public async Task AnAutomationLeaseStandsAcrossTheWritesSoNoneIsClaimedAgain()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        h.Hold(Photo, "image/jpeg", "blob-photo");

        var result = await h.UseCase.ExecuteAsync(
            new(ActionActor.Automation("grant-1"), CaseId, [Pdf, Photo], null, "link-file-4", 7, Token), CancellationToken.None);

        Assert.Equal(WhatsAppFilingStop.None, result.Stop);
        Assert.Equal(2, result.Files.Count(file => file.State == WhatsAppReadyFileState.Filed));
        Assert.Empty(h.Leases.Claims);
        Assert.Equal(Token, h.Add.Commands[1].EditLeaseToken);
        Assert.Equal(8, h.Add.Commands[1].ExpectedCaseVersion);
    }

    [Fact]
    public async Task AMessageOffTheCaseOrFiledBeforeIsReportedAndLeftAlone()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        var earlier = Guid.NewGuid();
        h.Hold(Pdf, "application/pdf", "blob-pdf");
        var filedBefore = h.Hold(FiledBefore, "image/jpeg", "blob-photo");
        filedBefore.Message = filedBefore.Message with { PromotedCaseDocumentId = earlier };

        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [OffCase, FiledBefore, Pdf], null, "link-file-5", 7, Token), CancellationToken.None);

        Assert.Collection(
            result.Files,
            off => Assert.Equal(WhatsAppReadyFileState.NotOnCase, off.State),
            filed =>
            {
                Assert.Equal(WhatsAppReadyFileState.AlreadyFiled, filed.State);
                Assert.Equal(earlier, filed.CaseDocumentId);
            },
            pdf => Assert.Equal(WhatsAppReadyFileState.Filed, pdf.State));
        Assert.Single(h.Add.Commands);
        Assert.Empty(h.Leases.Claims);
    }

    [Fact]
    public async Task WaitingMediaStatesAreDistinguishedFromTextOnlyRevokedAndUncollectibleMessages()
    {
        var waitingUpload = new Guid("00000000-0000-0000-0000-000000000201");
        var notOnOfficePc = new Guid("00000000-0000-0000-0000-000000000202");
        var textOnly = new Guid("00000000-0000-0000-0000-000000000203");
        var revoked = new Guid("00000000-0000-0000-0000-000000000204");
        var video = new Guid("00000000-0000-0000-0000-000000000205");
        var audio = new Guid("00000000-0000-0000-0000-000000000206");
        var sticker = new Guid("00000000-0000-0000-0000-000000000207");
        var oversized = new Guid("00000000-0000-0000-0000-000000000208");
        var parameterizedMime = new Guid("00000000-0000-0000-0000-000000000209");

        var h = new Harness(versionAfterFirstWrite: 8);
        h.Hold(waitingUpload, "image/jpeg", null, fileName: "waiting.jpg", cachedOnOfficePc: true);
        h.Hold(notOnOfficePc, "application/pdf", null, messageType: "document", fileName: "MA59BDY_osf.pdf", cachedOnOfficePc: false);
        h.HoldText(textOnly);
        h.Hold(revoked, "image/jpeg", "blob-revoked", fileName: "deleted.jpg", cachedOnOfficePc: true, revoked: true);
        h.Hold(video, "video/mp4", null, messageType: "video", fileName: "clip.mp4", cachedOnOfficePc: false);
        h.Hold(audio, "audio/ogg", null, messageType: "ptt", fileName: "voice.ogg", cachedOnOfficePc: false);
        h.Hold(sticker, "image/webp", null, messageType: "sticker", cachedOnOfficePc: true);
        h.Hold(oversized, "application/pdf", null, messageType: "document", fileName: "huge.pdf", fileSize: StageWhatsAppMedia.MaximumBytes + 1, cachedOnOfficePc: true);
        h.Hold(parameterizedMime, "application/pdf; x=1", null, messageType: "document", fileName: "param.pdf", cachedOnOfficePc: true);

        var result = await h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [waitingUpload, notOnOfficePc, textOnly, revoked, video, audio, sticker, oversized, parameterizedMime], null, "link-file-wait-1", 7, Token),
            CancellationToken.None);

        Assert.Equal(WhatsAppFilingStop.None, result.Stop);
        Assert.Equal(
            [
                WhatsAppReadyFileState.WaitingForUpload,
                WhatsAppReadyFileState.NotOnOfficePc,
                WhatsAppReadyFileState.NoReadyFile,
                WhatsAppReadyFileState.NoReadyFile,
                WhatsAppReadyFileState.NotCollectedVideo,
                WhatsAppReadyFileState.NotCollectedAudio,
                WhatsAppReadyFileState.NoReadyFile,
                WhatsAppReadyFileState.NotCollected,
                WhatsAppReadyFileState.NotCollected
            ],
            result.Files.Select(file => file.State).ToArray());
        Assert.Equal("MA59BDY_osf.pdf", result.Files[1].FileName);
        Assert.Equal("clip.mp4", result.Files[4].FileName);
        // Only collectible media awaiting bytes count as waiting; text-only, revoked and uncollectible do not inflate the count.
        Assert.Equal(2, result.Files.Count(file => file.IsWaitingForMedia));
        Assert.Empty(h.Add.Commands);
    }

    [Fact]
    public async Task TheActionNeedsCaseworkACaseOneToAHundredMessagesAKeyTheVersionAndTheLease()
    {
        var h = new Harness(versionAfterFirstWrite: 8);
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => h.UseCase.ExecuteAsync(
            new(ActionActor.Principal(Guid.NewGuid()), CaseId, [Pdf], null, "key", 1, Token), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => h.UseCase.ExecuteAsync(
            new(Staff(), Guid.Empty, [Pdf], null, "key", 1, Token), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [], null, "key", 1, Token), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToList(), null, "key", 1, Token), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Pdf], null, new string('k', 61), 1, Token), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => h.UseCase.ExecuteAsync(
            new(Staff(), CaseId, [Pdf], null, "key", 1, " "), CancellationToken.None));
        Assert.Empty(h.Store.Links);
        Assert.Empty(h.Add.Commands);
    }

    private sealed class Harness
    {
        public RecordingStore Store { get; } = new();
        public FakeLinks Links { get; } = new();
        public FakeAdd Add { get; } = new();
        public Dictionary<Guid, Held> Messages => Links.Messages;
        public FakeWorkflows Workflows { get; }
        public ScriptedCaseLeases Leases { get; }
        public LinkWhatsAppMessagesAndFileReadyMedia UseCase { get; }

        public Harness(
            long versionAfterFirstWrite,
            Exception? claimRefusal = null,
            CaseLifecycleState stateAfterFirstWrite = CaseLifecycleState.Review,
            bool archivedAfterFirstWrite = false)
        {
            Workflows = new FakeWorkflows(versionAfterFirstWrite, stateAfterFirstWrite, archivedAfterFirstWrite);
            Leases = new ScriptedCaseLeases { ClaimRefusal = claimRefusal };
            var time = new FixedTime(At);
            UseCase = new LinkWhatsAppMessagesAndFileReadyMedia(
                new LinkWhatsAppMessagesToCase(Store, time),
                Links,
                new FileWhatsAppMediaToCase(Links, new FakeStaging(), Add, time),
                Workflows,
                new CaseEditLeases(Leases, new RecordingCaseEditSignal()));
        }

        public Held Hold(
            Guid messageId,
            string? mimeType,
            string? blobKey,
            string messageType = "image",
            string? fileName = "file",
            string? fileHash = "hash",
            long? fileSize = null,
            bool cachedOnOfficePc = false,
            bool revoked = false)
        {
            var held = new Held(new WhatsAppLinkedMessage(
                Guid.NewGuid(), messageId, At, messageType, blobKey, fileName, mimeType, revoked, null, null, null, fileHash, fileSize, cachedOnOfficePc));
            Links.Messages[messageId] = held;
            return held;
        }

        public Held HoldText(Guid messageId) =>
            Hold(messageId, mimeType: null, blobKey: null, messageType: "chat", fileName: null, fileHash: null);
    }

    private sealed class Held(WhatsAppLinkedMessage message)
    {
        public WhatsAppLinkedMessage Message { get; set; } = message;
    }

    private sealed class FakeLinks : IWhatsAppCaseActionLinks
    {
        public Dictionary<Guid, Held> Messages { get; } = [];

        public Task<WhatsAppLinkedMessage?> ReadAsync(Guid caseId, Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Messages.TryGetValue(messageId, out var held) ? held.Message : null);

        public List<string> FiledKeys { get; } = [];

        public Task RecordFiledAsync(
            ActionActor actor, Guid caseId, Guid messageId, Guid documentOccurrenceId, string operationKey,
            DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Messages[messageId].Message = Messages[messageId].Message with { PromotedCaseDocumentId = documentOccurrenceId };
            FiledKeys.Add(operationKey);
            return Task.CompletedTask;
        }

    }

    private sealed class FakeStaging : IWhatsAppMediaStaging
    {
        public Task<string> StoreAsync(string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(new ReadOnlyMemory<byte>(Content));

        public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeAdd : IAddCaseDocument
    {
        public bool AlreadyHeld { get; set; }
        public int Calls { get; private set; }

        /// <summary>What the add throws on a call, by the call's number from one.</summary>
        public Dictionary<int, Exception> FailuresOn { get; } = new();

        public List<AddCaseDocumentCommand> Commands { get; } = [];

        Task<AddCaseDocumentResult?> IAddCaseDocument.FindReplayAsync(
            AddCaseDocumentCommand command, CancellationToken cancellationToken) =>
            Task.FromResult<AddCaseDocumentResult?>(null);

        public Task<AddCaseDocumentResult> ExecuteAsync(AddCaseDocumentCommand command, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (FailuresOn.TryGetValue(Calls, out var failure))
            {
                throw failure;
            }

            Commands.Add(command);
            if (AlreadyHeld)
            {
                return Task.FromResult(new AddCaseDocumentResult(null, null, false));
            }
            var version = new DocumentVersion(
                Guid.NewGuid(), Guid.NewGuid(), 1, command.FileName, command.MediaType, command.Content.Length,
                new string('A', 64), DocumentCustodyStatus.Confirmed, At, "staff", true, false, null);
            var occurrence = new DocumentOccurrence(
                Guid.NewGuid(), command.CaseId, version.DocumentId, version.Id, command.SemanticRole, command.Source,
                command.SourceOccurrenceIdentity, At, []);
            return Task.FromResult(new AddCaseDocumentResult(occurrence, version, false));
        }
    }

    /// <summary>The Case's workflow as read between writes: each read gives the version after the write before it.</summary>
    private sealed class FakeWorkflows(
        long versionAfterFirstWrite,
        CaseLifecycleState stateAfterFirstWrite = CaseLifecycleState.Review,
        bool archivedAfterFirstWrite = false) : ICaseWorkflowQueries
    {
        public int Reads { get; private set; }

        public Task<CaseWorkflowRecord?> GetAsync(Guid caseId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<CaseWorkflowRecord?>(
                CaseQueryRulesTests.Workflow(stateAfterFirstWrite, false, archivedAfterFirstWrite) with
                {
                    CaseId = caseId,
                    Version = versionAfterFirstWrite + Reads - 1
                });
        }

        public Task<IReadOnlyDictionary<Guid, Pegasus.Core.Workflow.CaseWorkflowRecord>> GetManyAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, Guid?>> GetAssignedEngineersAsync(
            IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HasOperationAsync(Guid caseId, string operationKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingStore : IWhatsAppCaseAssociationStore
    {
        public List<WhatsAppManualCaseLink> Links { get; } = [];

        public Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
            DateTimeOffset? sinceUtc, int maximum, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
            WhatsAppAssociationPosition? after, int maximum, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<WhatsAppMergePass> LinkMergedCorrespondenceAsync(
            IReadOnlyList<WhatsAppAssociationPosition> positions, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult(new WhatsAppMergePass(new HashSet<Guid>(), 0));

        public Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(Guid messageId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> LinkAutomaticallyAsync(
            Guid messageId, WhatsAppAssociationTarget target, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<WhatsAppLinkMessagesResult> LinkAsync(
            WhatsAppManualCaseLink request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            // The store replays a key it has linked under before: nothing new, every message already on the Case.
            var replay = Links.Any(link => link.OperationKey == request.OperationKey);
            Links.Add(request);
            var outcome = replay ? WhatsAppLinkMessageOutcome.AlreadyLinked : WhatsAppLinkMessageOutcome.Linked;
            return Task.FromResult(new WhatsAppLinkMessagesResult(
                replay ? 0 : request.MessageIds.Count,
                replay ? request.MessageIds.Count : 0,
                request.MessageIds.Select(id => new WhatsAppLinkMessageResult(id, outcome)).ToList()));
        }

        public Task<WhatsAppUnlinkResult> UnlinkAsync(
            WhatsAppManualCaseUnlink request, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
