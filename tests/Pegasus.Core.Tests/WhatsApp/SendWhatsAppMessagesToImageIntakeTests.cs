using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>Who may send chosen pictures to Image Intake, which are sent, and how a large choice is cut into sets.</summary>
public sealed class SendWhatsAppMessagesToImageIntakeTests
{
    private static readonly Guid Chat = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid First = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly string HashOfBytes = Convert.ToBase64String(new byte[32]);

    [Fact]
    public async Task OnlyCaseworkStaffSendAndAnyoneElseIsRefusedBeforeTheStoreIsAsked()
    {
        var store = new RecordingStore();
        var send = new SendWhatsAppMessagesToImageIntake(store, new FixedTime(Now));

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => send.ExecuteAsync(
            new(ActionActor.Principal(Guid.NewGuid()), Chat, [First], "key-1"), CancellationToken.None));
        Assert.Null(store.MessageIds);

        await send.ExecuteAsync(
            new(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Chat, [First], "  key-1  "), CancellationToken.None);
        Assert.Equal([First], store.MessageIds);
        Assert.Equal("key-1", store.OperationKey);
        Assert.Equal(Chat, store.ChatId);
        Assert.Equal(Now, store.At);
    }

    [Fact]
    public async Task TheRequestIsCheckedAndTidiedBeforeTheStoreSeesIt()
    {
        var store = new RecordingStore();
        var send = new SendWhatsAppMessagesToImageIntake(store, new FixedTime(Now));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var second = Guid.NewGuid();

        await send.ExecuteAsync(new(staff, Chat, [First, second, First], "key-2"), CancellationToken.None);
        Assert.Equal([First, second], store.MessageIds);

        foreach (var bad in new[]
        {
            new WhatsAppSendToImageIntake(staff, Chat, [], "key"),
            new WhatsAppSendToImageIntake(staff, Chat, [Guid.Empty], "key"),
            new WhatsAppSendToImageIntake(staff, Guid.Empty, [First], "key"),
            new WhatsAppSendToImageIntake(staff, Chat, [First], " "),
            new WhatsAppSendToImageIntake(staff, Chat, [First], new string('k', 101)),
            new WhatsAppSendToImageIntake(staff, Chat, [.. Enumerable.Range(0, 101).Select(_ => Guid.NewGuid())], "key")
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => send.ExecuteAsync(bad, CancellationToken.None));
        }
    }

    [Fact]
    public void ACleanReceivedPictureIsSentWhetherHeldOrOnlyCachedByTheReader()
    {
        Assert.Null(WhatsAppChosenImages.Classify(Message()));
        Assert.Null(WhatsAppChosenImages.Classify(Message() with { MimeType = "image/png" }));
        Assert.Null(WhatsAppChosenImages.Classify(Message() with { StagedBlobKey = null, FileHash = HashOfBytes, IsMediaLocallyCachedOnHost = true }));
    }

    [Fact]
    public void AnEndedLinkDoesNotBlockButAStandingOneDoes()
    {
        // The facts carry only standing links: an ended link is not a fact here.
        Assert.Null(WhatsAppChosenImages.Classify(Message() with { StandsLinked = false }));
        Assert.Equal(WhatsAppSendOutcome.StandsLinked, WhatsAppChosenImages.Classify(Message() with { StandsLinked = true }));
    }

    [Fact]
    public void EachMessageThatIsNotSentSaysWhy()
    {
        Assert.Equal(WhatsAppSendOutcome.Revoked, WhatsAppChosenImages.Classify(Message() with { Revoked = true }));
        Assert.Equal(WhatsAppSendOutcome.FromCollisionEngineers, WhatsAppChosenImages.Classify(Message() with { FromMe = true }));
        Assert.Equal(WhatsAppSendOutcome.FromCollisionEngineers, WhatsAppChosenImages.Classify(Message() with { IsCollisionEngineersSender = true }));
        Assert.Equal(WhatsAppSendOutcome.NotAPicture, WhatsAppChosenImages.Classify(Message() with { MimeType = "image/webp" }));
        Assert.Equal(WhatsAppSendOutcome.NotAPicture, WhatsAppChosenImages.Classify(Message() with { MimeType = "video/mp4" }));
        Assert.Equal(WhatsAppSendOutcome.NotAPicture, WhatsAppChosenImages.Classify(Message() with { MimeType = null }));
        Assert.Equal(WhatsAppSendOutcome.NotAPicture, WhatsAppChosenImages.Classify(Message() with { MessageType = "sticker" }));
        Assert.Equal(WhatsAppSendOutcome.AlreadyInImageIntake, WhatsAppChosenImages.Classify(Message() with { MediaBurstKey = "wa-1" }));
        Assert.Equal(WhatsAppSendOutcome.AlreadyInImageIntake, WhatsAppChosenImages.Classify(Message() with { IntakeReceiptId = Guid.NewGuid() }));
    }

    [Fact]
    public void APictureTheAutomaticRouteLeftAloneAsAlreadyHeldCanStillBeSentButAFileSetAsideCannot()
    {
        Assert.Null(WhatsAppChosenImages.Classify(Message() with { MediaBurstKey = WhatsAppBurstIntake.AlreadyHeldKey }));
        Assert.Equal(
            WhatsAppSendOutcome.AlreadyInImageIntake,
            WhatsAppChosenImages.Classify(Message() with { MediaBurstKey = WhatsAppBurstIntake.SkippedKey }));
        Assert.Equal(
            WhatsAppSendOutcome.AlreadyInImageIntake,
            WhatsAppChosenImages.Classify(
                Message() with { MediaBurstKey = WhatsAppBurstIntake.AlreadyHeldKey, IntakeReceiptId = Guid.NewGuid() }));
    }

    [Fact]
    public void AFileNeitherHeldNorCachedByTheReaderIsLeftUnchanged()
    {
        var unheld = Message() with { StagedBlobKey = null };
        Assert.Equal(WhatsAppSendOutcome.FileNotAvailable, WhatsAppChosenImages.Classify(unheld));
        Assert.Equal(WhatsAppSendOutcome.FileNotAvailable, WhatsAppChosenImages.Classify(unheld with { FileHash = HashOfBytes }));
        Assert.Equal(WhatsAppSendOutcome.FileNotAvailable, WhatsAppChosenImages.Classify(unheld with { IsMediaLocallyCachedOnHost = true }));
        Assert.Equal(
            WhatsAppSendOutcome.FileNotAvailable,
            WhatsAppChosenImages.Classify(unheld with { FileHash = "not a hash", IsMediaLocallyCachedOnHost = true }));
        Assert.Equal(
            WhatsAppSendOutcome.FileNotAvailable,
            WhatsAppChosenImages.Classify(Message() with { FileSize = StageWhatsAppMedia.MaximumBytes + 1 }));
    }

    [Fact]
    public void AnUnheldFileIsFrozenUnderTheKeyItsHashWillStageItUnder()
    {
        var hash = Enumerable.Range(0, 32).Select(i => (byte)(i * 7)).ToArray();
        var message = Message() with
        {
            StagedBlobKey = null,
            FileHash = Convert.ToBase64String(hash),
            IsMediaLocallyCachedOnHost = true
        };

        var key = WhatsAppChosenImages.FileKey(message);

        Assert.Equal(WhatsAppMediaKeys.KeyOf(Convert.ToHexString(hash)), key);
        Assert.True(WhatsAppMediaKeys.IsKey(key));
        Assert.Equal("whatsapp-staging/held", WhatsAppChosenImages.FileKey(Message()));
    }

    [Fact]
    public void ChosenPicturesAreOneSetInTimeOrderWhateverTheirNumber()
    {
        var count = 50;
        var messages = Enumerable.Range(0, count)
            .Select(i => Message() with { Id = Guid.NewGuid(), TimestampUtc = Now.AddSeconds(-i) })
            .ToList();

        var sets = WhatsAppChosenImages.Sets(messages);

        var set = Assert.Single(sets);
        Assert.Equal(messages.OrderBy(item => item.TimestampUtc).Select(item => item.Id), set.Select(item => item.Id));
        Assert.Empty(WhatsAppChosenImages.Sets([]));
    }

    [Fact]
    public void ASetStopsBeforeItsFilesPassWhatASubmissionMayHold()
    {
        var budget = IntakeEnvelopeLimits.MaximumBatchContentLength - IntakeEnvelopeLimits.MultipartOverhead;
        var big = budget / 2 + 1;
        var messages = Enumerable.Range(0, 3)
            .Select(i => Message() with { Id = Guid.NewGuid(), TimestampUtc = Now.AddSeconds(i), FileSize = big })
            .ToList();

        var sets = WhatsAppChosenImages.Sets(messages);

        Assert.Equal(3, sets.Count);
        Assert.All(sets, set => Assert.Single(set));
    }

    private static WhatsAppChosenMessage Message() => new(
        Id: First,
        TimestampUtc: Now,
        FromMe: false,
        IsCollisionEngineersSender: false,
        Revoked: false,
        MediaBurstKey: null,
        IntakeReceiptId: null,
        StandsLinked: false,
        MimeType: "image/jpeg",
        MessageType: "image",
        StagedBlobKey: "whatsapp-staging/held",
        FileHash: null,
        IsMediaLocallyCachedOnHost: false,
        FileSize: 1000);

    private sealed class RecordingStore : IWhatsAppChosenBurstStore
    {
        public Guid? ChatId { get; private set; }
        public string? OperationKey { get; private set; }
        public IReadOnlyList<Guid>? MessageIds { get; private set; }
        public DateTimeOffset? At { get; private set; }

        public Task<IReadOnlyList<WhatsAppSentMessage>> ClaimChosenAsync(
            ActionActor actor, string operationKey, Guid chatId, IReadOnlyList<Guid> messageIds, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            OperationKey = operationKey;
            ChatId = chatId;
            MessageIds = messageIds;
            At = nowUtc;
            return Task.FromResult<IReadOnlyList<WhatsAppSentMessage>>(
                [.. messageIds.Select(id => new WhatsAppSentMessage(id, WhatsAppSendOutcome.Sent, 1))]);
        }
    }

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
