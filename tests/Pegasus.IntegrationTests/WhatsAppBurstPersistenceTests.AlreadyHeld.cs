using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A set whose pictures Pegasus already holds is marked and creates nothing, against a real database:
/// what counts as held, the mark under a claim's row conditions, and staff sending by hand.
/// </summary>
public sealed partial class WhatsAppBurstPersistenceTests
{
    private static string Sha(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static byte[] Picture(byte tag) => [0xFF, 0xD8, 0xFF, tag];

    private static async Task<Guid> HoldOnCaseAsync(
        LocalDbTestDatabase database,
        int sequence,
        string sha,
        bool archived = false,
        bool removed = false,
        string state = "NotReady",
        DocumentCustodyStatus status = DocumentCustodyStatus.Confirmed)
    {
        var caseId = await SeedCaseAsync(database, sequence);
        await using var context = await database.CreateContextAsync();
        var documentId = Guid.NewGuid();
        context.AddRange(
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = state,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid(),
                ArchivedAtUtc = archived ? At : null,
                ArchivedByKind = archived ? "Staff" : null,
                ArchivedBySubjectId = archived ? "staff:test" : null,
                ArchivedByRolesJson = archived ? "[]" : null,
                ArchiveReason = archived ? "test" : null
            },
            new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = 1,
                SourceOccurrenceIdentity = "held-picture"
            },
            new DocumentVersionEntity
            {
                Id = Guid.NewGuid(),
                DocumentId = documentId,
                Version = 1,
                FileName = "held.jpg",
                MediaType = "image/jpeg",
                ContentLength = 4,
                Sha256 = sha,
                CustodyStatus = status,
                CreatedAtUtc = At,
                CreatedBy = "test",
                IsCurrent = !removed,
                IsLogicallyRemoved = removed
            });
        await context.SaveChangesAsync();
        return caseId;
    }

    private static async Task AddOpenRecordAsync(LocalDbTestDatabase database, string sha, string lifecycleState, bool grouped)
    {
        var token = Guid.NewGuid().ToString("N");
        var stagedId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        context.AddRange(
            new IntakeStagedReceiptEntity
            {
                Id = stagedId,
                SourceFileName = "held.jpg",
                MediaType = "image/jpeg",
                SourceLength = 4,
                SourceHash = sha,
                SourceChannel = "whatsapp",
                ExternalReceiptToken = token,
                ReceivedAtUtc = At,
                Actor = "whatsapp-burst-settle",
                StorageKey = $"held/{token}",
                StagedAtUtc = At
            },
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "held.jpg",
                MediaType = "image/jpeg",
                SourceLength = 4,
                SourceHash = sha,
                SourceChannel = "whatsapp",
                ExternalReceiptToken = token,
                ReceivedAtUtc = At,
                ProcessedAtUtc = At,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Version = 1,
                Decision = "needs_sorting",
                DecisionReason = "test",
                EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
                FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
                OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
            });
        if (grouped)
        {
            context.AddRange(
                new IntakeSubmissionGroupEntity
                {
                    Id = groupId,
                    SourceChannel = "whatsapp",
                    SubmissionToken = token,
                    ExpectedMemberCount = 1,
                    Actor = "whatsapp-burst-settle",
                    ReceivedAtUtc = At,
                    Version = 1
                },
                new IntakeSubmissionGroupMemberEntity
                {
                    Id = Guid.NewGuid(),
                    GroupId = groupId,
                    Ordinal = 0,
                    StagedReceiptId = stagedId,
                    SourceFileName = "held.jpg",
                    SourceHash = sha,
                    AddedAtUtc = At
                });
        }

        context.ImageIntakes.Add(new ImageIntakeEntity
        {
            Id = Guid.NewGuid(),
            OriginReceiptId = receiptId,
            SourceChannel = "whatsapp",
            ExternalReceiptToken = token,
            // A group's record carries its first member's hash; it is the members that are asked.
            SourceHash = grouped ? new string('0', 64) : sha,
            EvaluationRevisionId = Guid.NewGuid(),
            SubmissionGroupId = grouped ? groupId : null,
            NormalizedVehicleRegistration = "ST34UVW",
            ImageIntakeReference = "ST34UVW-" + token[..6].ToUpperInvariant(),
            CreatedAtUtc = At,
            CreatedByActorKind = "SystemWorker",
            CreatedByActorSubjectId = "image-intake-automation",
            Reason = "Registered.",
            CreationOperationKey = $"image-intake-register:{token}",
            RequestFingerprint = new string('a', 64),
            LifecycleState = lifecycleState,
            LifecycleVersion = 1
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task AnyCaseNotArchivedHoldsItsPicturesWhateverItsStateOrCustodyAndTheOnesStaffTookOff()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        string[] shas = [Sha(Picture(1)), Sha(Picture(2)), Sha(Picture(3)), Sha(Picture(4)), Sha(Picture(5)), Sha(Picture(6))];
        await HoldOnCaseAsync(database, 71, shas[0], state: "ReportSent");
        await HoldOnCaseAsync(database, 72, shas[1], archived: true);
        await HoldOnCaseAsync(database, 73, shas[2], removed: true);
        await HoldOnCaseAsync(database, 74, shas[3], status: DocumentCustodyStatus.Failed);
        await HoldOnCaseAsync(database, 75, shas[4], status: DocumentCustodyStatus.Pending);

        var held = await StoreOf(database).FindHeldHashesAsync(
            [shas[0], shas[1], shas[2], shas[3], shas[4], shas[5].ToUpperInvariant()], null, CancellationToken.None);

        // Held: a report-sent Case, a picture staff removed, one still pending custody. Not held:
        // an archived Case, a failed version, and a picture no Case has. The hash is matched as
        // lowercase or uppercase hex.
        Assert.Equal(new[] { shas[0], shas[2], shas[4] }.Order().ToArray(), held.Order().ToArray());
    }

    [Fact]
    public async Task ADeclaredCaseIsJudgedAlone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var sha = Sha(Picture(7));
        var holder = await HoldOnCaseAsync(database, 71, sha);
        var other = await SeedCaseAsync(database, 72);

        Assert.Contains(sha, await StoreOf(database).FindHeldHashesAsync([sha], null, CancellationToken.None));
        Assert.Contains(sha, await StoreOf(database).FindHeldHashesAsync([sha], holder, CancellationToken.None));
        Assert.Empty(await StoreOf(database).FindHeldHashesAsync([sha], other, CancellationToken.None));
    }

    [Fact]
    public async Task AnOpenVehicleImagesRecordHoldsItsPicturesAndAClosedOneDoesNot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        string[] shas = [Sha(Picture(11)), Sha(Picture(12)), Sha(Picture(13)), Sha(Picture(14))];
        var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var closed = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.StaffClosed);
        await AddOpenRecordAsync(database, shas[0], awaiting, grouped: true);
        await AddOpenRecordAsync(database, shas[1], closed, grouped: true);
        await AddOpenRecordAsync(database, shas[2], awaiting, grouped: false);

        var held = await StoreOf(database).FindHeldHashesAsync([.. shas], null, CancellationToken.None);

        Assert.Equal(new[] { shas[0], shas[2] }.Order().ToArray(), held.Order().ToArray());
        // A set linked to a Case is judged on that Case alone, so a record elsewhere does not stop it.
        Assert.Empty(await StoreOf(database).FindHeldHashesAsync([.. shas], await SeedCaseAsync(database, 76), CancellationToken.None));
    }

    [Fact]
    public async Task AListedPictureCarriesItsHashInLowercaseAndTheMarkTakesTheSetOutOfTheList()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, held) = await StageTwoAsync(database, "mk");
        await HoldOnCaseAsync(database, 71, Sha(Picture(21)));
        await HoldOnCaseAsync(database, 72, Sha(Picture(22)));
        var store = StoreOf(database);

        var burst = Assert.Single(await store.ListSettledAsync(At.AddMinutes(10), 10, CancellationToken.None));
        Assert.Equal(
            [Sha(Picture(21)), Sha(Picture(22))],
            burst.Images.OrderBy(image => image.TimestampUtc).Select(image => image.Sha256).ToArray());

        Assert.True(await store.MarkAlreadyHeldAsync(held, At.AddMinutes(11), CancellationToken.None));

        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'{WhatsAppBurstIntake.AlreadyHeldKey}'"));
        Assert.Empty(await store.ListSettledAsync(At.AddMinutes(12), 10, CancellationToken.None));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));
    }

    [Theory]
    [InlineData("restaged")]
    [InlineData("claimed")]
    [InlineData("revoked")]
    [InlineData("linked")]
    [InlineData("archived")]
    public async Task AMarkIsRefusedWholeWhenAnythingChangedSinceTheSetWasJudged(string change)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, held) = await StageTwoAsync(database, "ch");
        var holder = await HoldOnCaseAsync(database, 71, Sha(Picture(21)));
        await HoldOnCaseAsync(database, 72, Sha(Picture(22)));
        var store = StoreOf(database);

        switch (change)
        {
            case "restaged":
                await database.ExecuteAsync(
                    "UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'e', 64) WHERE ProviderMessageId = N'ch-1'");
                break;
            case "claimed":
                await database.ExecuteAsync(
                    "UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'wa-claimed' WHERE ProviderMessageId = N'ch-1'");
                break;
            case "revoked":
                await database.ExecuteAsync(
                    "UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = SYSDATETIMEOFFSET() WHERE ProviderMessageId = N'ch-1'");
                break;
            case "linked":
                // Staff linked every picture to a Case since the set was judged: it now goes there.
                await LinkAsync(database, holder, "ch-0");
                await LinkAsync(database, holder, "ch-1");
                break;
            default:
                await database.ExecuteAsync(
                    "UPDATE CaseWorkflows SET ArchivedAtUtc = SYSDATETIMEOFFSET(), ArchivedByKind = N'Staff', ArchivedBySubjectId = N'staff', ArchivedByRolesJson = N'[]', ArchiveReason = N'Test archive'");
                break;
        }

        Assert.False(await store.MarkAlreadyHeldAsync(held, At.AddMinutes(11), CancellationToken.None));

        // Nothing was marked, not even the first picture that was still as judged.
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'{WhatsAppBurstIntake.AlreadyHeldKey}'"));
    }

    [Fact]
    public async Task AMarkedPictureIsNotClaimedAgainByTheAutomaticRouteButStaffCanSendItByHand()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, held) = await StageTwoAsync(database, "hd");
        await HoldOnCaseAsync(database, 71, Sha(Picture(21)));
        await HoldOnCaseAsync(database, 72, Sha(Picture(22)));
        var store = StoreOf(database);
        Assert.True(await store.MarkAlreadyHeldAsync(held, At.AddMinutes(11), CancellationToken.None));
        var chatId = await ChatIdAsync(database);
        var first = await MessageIdAsync(database, "hd-0");
        var second = await MessageIdAsync(database, "hd-1");

        // The automatic route cannot claim a marked message.
        Assert.Null(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                first, chatId, WhatsAppBurstIntake.GroupToken(first), null, At,
                [new(first, 0, WhatsAppBurstIntake.MemberToken(first, 0), At, held.Pictures[0].StagedBlobKey, "image/jpeg", "hd.jpg")]),
            At.AddMinutes(12),
            CancellationToken.None));

        // Staff choosing it is not stopped by the hold, though both pictures are held.
        var sent = await store.ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), chatId, [first, second], At.AddMinutes(13), CancellationToken.None);
        Assert.All(sent, item => Assert.Equal(WhatsAppSendOutcome.Sent, item.Outcome));
        var claim = Assert.Single(await store.ListPendingClaimsAsync(10, null, CancellationToken.None));
        Assert.Equal([first, second], claim.Members.Select(member => member.MessageId).ToArray());
    }

    [Fact]
    public async Task APictureSetAsideAsUnfileableIsStillNotSendable()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await StageTwoAsync(database, "sk");
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.SkippedKey}'");
        var chatId = await ChatIdAsync(database);

        var sent = await StoreOf(database).ClaimChosenAsync(
            ChosenBy,
            "chosen-" + Guid.NewGuid().ToString("N"),
            chatId,
            [await MessageIdAsync(database, "sk-0")],
            At.AddMinutes(13),
            CancellationToken.None);

        Assert.All(sent, item => Assert.Equal(WhatsAppSendOutcome.AlreadyInImageIntake, item.Outcome));
    }

    [Fact]
    public async Task AMixedSettledSetIsFiledWholeAndNothingIsMarked()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("mx-0", At), Image("mx-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "mx-0", Picture(21), At);
        await StageContentAsync(database, staging, "default", "mx-1", Picture(22), At.AddSeconds(10));
        await HoldOnCaseAsync(database, 71, Sha(Picture(21)));
        var submission = new CountingSubmission();

        var summary = await new SettleWhatsAppMediaBursts(StoreOf(database), staging, submission, new FixedTimeProvider(At.AddMinutes(10)))
            .ExecuteAsync(5, CancellationToken.None);

        // One of the two pictures is held: the set goes through whole, as today.
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(0, summary.AlreadyHeld);
        Assert.Equal(1, submission.Calls);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'{WhatsAppBurstIntake.AlreadyHeldKey}'"));
    }

    [Fact]
    public async Task ASettledSetWhoseEveryPictureIsHeldIsMarkedWithoutAClaimOrASubmission()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("all-0", At), Image("all-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "all-0", Picture(31), At);
        await StageContentAsync(database, staging, "default", "all-1", Picture(32), At.AddSeconds(10));
        await HoldOnCaseAsync(database, 71, Sha(Picture(31)));
        await AddOpenRecordAsync(database, Sha(Picture(32)), EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction), grouped: true);
        var submission = new CountingSubmission();

        var summary = await new SettleWhatsAppMediaBursts(StoreOf(database), staging, submission, new FixedTimeProvider(At.AddMinutes(10)))
            .ExecuteAsync(5, CancellationToken.None);

        Assert.Equal(0, summary.Bursts);
        Assert.Equal(2, summary.AlreadyHeld);
        Assert.Equal(0, submission.Calls);
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'{WhatsAppBurstIntake.AlreadyHeldKey}'"));
    }

    /// <summary>
    /// Two staged pictures (content tags 21 and 22) in the chat, settled, and the set judged held as the
    /// listing reports it.
    /// </summary>
    private static async Task<(InMemoryStaging Staging, WhatsAppAlreadyHeldSet Held)> StageTwoAsync(
        LocalDbTestDatabase database, string prefix)
    {
        await ApplyAsync(database, Image($"{prefix}-0", At), Image($"{prefix}-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", $"{prefix}-0", Picture(21), At);
        await StageContentAsync(database, staging, "default", $"{prefix}-1", Picture(22), At.AddSeconds(10));
        var burst = Assert.Single(await StoreOf(database).ListSettledAsync(At.AddMinutes(10), 10, CancellationToken.None));
        return (staging, new WhatsAppAlreadyHeldSet(
            [.. burst.Images.OrderBy(image => image.TimestampUtc)
                .Select(image => new WhatsAppHeldPicture(image.MessageId, image.StagedBlobKey, image.Sha256!))],
            null,
            null));
    }

    private sealed class CountingSubmission : IGroupedIntakeSubmission
    {
        public int Calls { get; private set; }

        public Task<GroupedIntakeSubmissionResult> ExecuteStreamedAsync(
            StreamedGroupedIntakeSubmissionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<GroupedIntakeSubmissionResult>(null!);
        }
    }
}
