using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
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
        DocumentCustodyStatus status = DocumentCustodyStatus.Confirmed,
        string? pendingContentKey = null,
        bool workflow = true)
    {
        var caseId = await SeedCaseAsync(database, sequence);
        await using var context = await database.CreateContextAsync();
        var documentId = Guid.NewGuid();
        if (workflow)
        {
            // A Triage Case has no workflow row, and is held unless a workflow archived it.
            context.Add(new CaseWorkflowEntity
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
            });
        }

        context.AddRange(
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
                PendingContentStorageKey = pendingContentKey,
                CreatedAtUtc = At,
                CreatedBy = "test",
                IsCurrent = !removed,
                IsLogicallyRemoved = removed
            });
        await context.SaveChangesAsync();
        return caseId;
    }

    /// <summary>One picture of an open record: the hash of the file as staged, the hash of the retained photograph, and whether it registered on the record.</summary>
    private sealed record OpenPicture(string StagedHash, string AssetHash, bool Registered = true);

    private static async Task AddOpenRecordAsync(
        LocalDbTestDatabase database, string lifecycleState, bool grouped, params OpenPicture[] pictures)
    {
        var token = Guid.NewGuid().ToString("N");
        var groupId = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        if (grouped)
        {
            context.Add(new IntakeSubmissionGroupEntity
            {
                Id = groupId,
                SourceChannel = "whatsapp",
                SubmissionToken = token,
                ExpectedMemberCount = pictures.Length,
                Actor = "whatsapp-burst-settle",
                ReceivedAtUtc = At,
                Version = 1
            });
        }

        var origin = Guid.Empty;
        for (var ordinal = 0; ordinal < pictures.Length; ordinal++)
        {
            var picture = pictures[ordinal];
            var stagedId = Guid.NewGuid();
            var receiptId = Guid.NewGuid();
            var memberToken = $"{token}-{ordinal}";
            origin = ordinal == 0 ? receiptId : origin;
            // A single record's receipt hash is the file it arrived as, which is not
            // the photograph when an e-mail carried it.
            var receiptHash = picture.StagedHash;
            context.AddRange(
                new IntakeStagedReceiptEntity
                {
                    Id = stagedId,
                    SourceFileName = "held.jpg",
                    MediaType = "image/jpeg",
                    SourceLength = 4,
                    SourceHash = picture.StagedHash,
                    SourceChannel = "whatsapp",
                    ExternalReceiptToken = memberToken,
                    ReceivedAtUtc = At,
                    Actor = "whatsapp-burst-settle",
                    StorageKey = $"held/{memberToken}",
                    StagedAtUtc = At
                },
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "held.jpg",
                    MediaType = "image/jpeg",
                    SourceLength = 4,
                    SourceHash = receiptHash,
                    SourceChannel = "whatsapp",
                    ExternalReceiptToken = memberToken,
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
                },
                new IntakeAssetEntity
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptId,
                    SourceLabel = "held",
                    FileName = "held.jpg",
                    MediaType = "image/jpeg",
                    Kind = "attachment",
                    Disposition = "attachment",
                    ContentLength = 4,
                    ContentHash = picture.AssetHash,
                    StorageKey = $"held/{memberToken}"
                },
                new IntakeEvaluationEntity
                {
                    Id = Guid.NewGuid(),
                    StagedReceiptId = stagedId,
                    ProcessedReceiptId = receiptId,
                    Revision = 1,
                    EvaluatedAtUtc = At
                });
            if (grouped)
            {
                context.Add(new IntakeSubmissionGroupMemberEntity
                {
                    Id = Guid.NewGuid(),
                    GroupId = groupId,
                    Ordinal = ordinal,
                    StagedReceiptId = stagedId,
                    SourceFileName = "held.jpg",
                    SourceHash = picture.StagedHash,
                    AddedAtUtc = At
                });
            }

            if (picture.Registered)
            {
                context.Add(new IntakeMutationHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptId,
                    EventType = "image_intake_registered",
                    ActorKind = "SystemWorker",
                    ActorSubjectId = "image-intake-automation",
                    ActorRolesJson = "[]",
                    OperationKey = $"register:{memberToken}",
                    RequestFingerprint = "test",
                    OccurredAtUtc = At,
                    ExpectedIntakeVersion = 1,
                    BeforeIntakeVersion = 1,
                    AfterIntakeVersion = 2
                });
            }
        }

        context.ImageIntakes.Add(new ImageIntakeEntity
        {
            Id = Guid.NewGuid(),
            OriginReceiptId = origin,
            SourceChannel = "whatsapp",
            ExternalReceiptToken = token,
            SourceHash = pictures[0].StagedHash,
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
        string[] shas = [Sha(Picture(1)), Sha(Picture(2)), Sha(Picture(3)), Sha(Picture(4)), Sha(Picture(5)), Sha(Picture(6)), Sha(Picture(7)), Sha(Picture(8))];
        await HoldOnCaseAsync(database, 71, shas[0], state: "ReportSent");
        await HoldOnCaseAsync(database, 72, shas[1], archived: true);
        await HoldOnCaseAsync(database, 73, shas[2], removed: true);
        await HoldOnCaseAsync(database, 74, shas[3], status: DocumentCustodyStatus.Failed);
        await HoldOnCaseAsync(database, 75, shas[4], status: DocumentCustodyStatus.Pending, pendingContentKey: "pending/held-copy");
        await HoldOnCaseAsync(database, 77, shas[6], status: DocumentCustodyStatus.Pending);
        await HoldOnCaseAsync(database, 78, shas[7], workflow: false);

        var held = await StoreOf(database).FindHeldHashesAsync(
            [shas[0], shas[1], shas[2], shas[3], shas[4], shas[5].ToUpperInvariant(), shas[6], shas[7]], null, CancellationToken.None);

        // Held: a report-sent Case, a picture staff removed, a pending copy whose content is kept, a
        // Case with no workflow row (Triage). Not held: an archived Case, a failed version, a pending
        // row with no content kept, and a picture no Case has. The hash is matched as lowercase or
        // uppercase hex.
        Assert.Equal(new[] { shas[0], shas[2], shas[4], shas[7] }.Order().ToArray(), held.Order().ToArray());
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
    public async Task AnOpenVehicleImagesRecordHoldsThePicturesItShowsAndNothingElse()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        string[] shas = [Sha(Picture(11)), Sha(Picture(12)), Sha(Picture(13)), Sha(Picture(14)), Sha(Picture(15)), Sha(Picture(16))];
        var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var closed = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.StaffClosed);
        var emailHash = new string('e', 64);
        var otherHash = new string('d', 64);
        // Held: an awaiting group's registered member.
        await AddOpenRecordAsync(database, awaiting, grouped: true, new OpenPicture(shas[0], shas[0]));
        // Not held: the same kind of record once it is closed.
        await AddOpenRecordAsync(database, closed, grouped: true, new OpenPicture(shas[1], shas[1]));
        // Held: a photograph an e-mail carried is the record's photograph, not the e-mail's own hash.
        await AddOpenRecordAsync(database, awaiting, grouped: false, new OpenPicture(emailHash, shas[2]));
        // One registered member and a staged sibling that never registered: only the first is held.
        await AddOpenRecordAsync(
            database, awaiting, grouped: true, new OpenPicture(shas[3], shas[3]), new OpenPicture(shas[4], shas[4], Registered: false));
        // Not held: the hash of the file a single record arrived as is not one of its photographs.
        await AddOpenRecordAsync(database, awaiting, grouped: false, new OpenPicture(shas[5], otherHash));

        var held = await StoreOf(database).FindHeldHashesAsync([.. shas, emailHash], null, CancellationToken.None);

        Assert.Equal(new[] { shas[0], shas[2], shas[3] }.Order().ToArray(), held.Order().ToArray());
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
        string[] expectedHashes = [Sha(Picture(21)), Sha(Picture(22))];
        string[] listedHashes = [.. burst.Images.OrderBy(image => image.TimestampUtc).Select(image => image.Sha256!)];
        Assert.Equal(expectedHashes, listedHashes);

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
        Guid[] expectedMembers = [first, second];
        Guid[] claimedMembers = [.. claim.Members.Select(member => member.MessageId)];
        Assert.Equal(expectedMembers, claimedMembers);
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
        await AddOpenRecordAsync(
            database,
            EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction),
            grouped: true,
            new OpenPicture(Sha(Picture(32)), Sha(Picture(32))));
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

    [Fact]
    public async Task APictureLeftAloneAsAlreadyHeldIsNoLongerThePendingRulesToMarkOrLink()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("rf-held", At), Image("rf-skipped", At.AddSeconds(10)), Image("rf-pending", At.AddSeconds(20)));
        await EnableChatMediaAsync(database);
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.AlreadyHeldKey}' WHERE ProviderMessageId = N'rf-held'");
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.SkippedKey}' WHERE ProviderMessageId = N'rf-skipped'");
        var heldId = await MessageIdAsync(database, "rf-held");
        var skippedId = await MessageIdAsync(database, "rf-skipped");
        var pendingId = await MessageIdAsync(database, "rf-pending");
        var versions = new Dictionary<Guid, long>
        {
            [heldId] = await database.ScalarAsync<long>("SELECT Version FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rf-held'"),
            [skippedId] = await database.ScalarAsync<long>("SELECT Version FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rf-skipped'"),
            [pendingId] = await database.ScalarAsync<long>("SELECT Version FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rf-pending'")
        };

        var outcomes = await new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(
                ActionActor.Automation("grant-1"),
                [heldId, skippedId, pendingId],
                WhatsAppTriageDecision.NoCaseNeeded,
                null,
                "mcp:held-1",
                EligibleOnly: true,
                ExpectedVersions: versions),
            At.AddHours(3),
            CancellationToken.None);

        // A set the automatic route left alone is finished with, like a skipped file: staff may decide it.
        // A picture with no mark and no receipt is the rule's still.
        Assert.Equal(WhatsAppMarkOutcome.BurstPending, outcomes.Single(outcome => outcome.MessageId == pendingId).Outcome);
        Assert.NotEqual(WhatsAppMarkOutcome.BurstPending, outcomes.Single(outcome => outcome.MessageId == heldId).Outcome);
        Assert.Equal(
            outcomes.Single(outcome => outcome.MessageId == skippedId).Outcome,
            outcomes.Single(outcome => outcome.MessageId == heldId).Outcome);
    }

    [Fact]
    public async Task FreshBytesPublishedAfterTheMarkListTheMessageAgainAndTheSameBytesDoNot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (staging, held) = await StageTwoAsync(database, "rs");
        await HoldOnCaseAsync(database, 71, Sha(Picture(21)));
        await HoldOnCaseAsync(database, 72, Sha(Picture(22)));
        Assert.True(await StoreOf(database).MarkAlreadyHeldAsync(held, At.AddMinutes(11), CancellationToken.None));
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.SkippedKey}' WHERE ProviderMessageId = N'rs-1'");

        // The same bytes again (a retry) leave the mark; a skipped message keeps its own mark whatever is published.
        await StageContentAsync(database, staging, "default", "rs-0", Picture(21), At.AddMinutes(12));
        await StageContentAsync(database, staging, "default", "rs-1", Picture(24), At.AddMinutes(12));
        Assert.Equal(WhatsAppBurstIntake.AlreadyHeldKey, await database.ScalarAsync<string>(
            "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rs-0'"));
        Assert.Equal(WhatsAppBurstIntake.SkippedKey, await database.ScalarAsync<string>(
            "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rs-1'"));

        // Different bytes published for a message that was marked held: the mark described the old file.
        await StageContentAsync(database, staging, "default", "rs-0", Picture(25), At.AddMinutes(13));
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rs-0' AND MediaBurstKey IS NOT NULL"));
        Assert.Equal(Sha(Picture(25)), (await database.ScalarAsync<string>(
            "SELECT StagedBlobSha256 FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'rs-0'")).ToLowerInvariant());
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
