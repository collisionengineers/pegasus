using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A staff-chosen set is written by the Web process and filed by the Worker's
/// minute step: the first under the Web runtime role, the second over what it wrote.
/// </summary>
public sealed partial class WhatsAppBurstPersistenceTests
{
    [Fact]
    public async Task TheChosenClaimIsWrittenUnderTheWebRuntimeRoleAlone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("w-1", At), Image("w-2", At.AddSeconds(5)));
        await ReadyAsync(database, wanted: false);
        var chatId = await ChatIdAsync(database);
        var ids = new[] { await MessageIdAsync(database, "w-1"), await MessageIdAsync(database, "w-2") };
        await database.ExecuteAsync(
            "CREATE USER [chosen_claim_web] WITHOUT LOGIN; ALTER ROLE [pegasus_web_runtime_role] ADD MEMBER [chosen_claim_web];");

        var sent = await database.AsDatabaseUserAsync("chosen_claim_web", async connection =>
        {
            var store = new EfWhatsAppBurstStore(new ConnectedContextFactory(connection));
            return await store.ClaimChosenAsync(
                ChosenBy, "chosen-web-role", chatId, ids, At.AddHours(1), CancellationToken.None);
        });

        Assert.All(sent, item => Assert.Equal(new WhatsAppSentMessage(item.MessageId, WhatsAppSendOutcome.Sent, 1), item));
        Assert.Equal(ids, sent.Select(item => item.MessageId));
        var claim = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
        Assert.Null(claim.DeclaredCaseId);
        Assert.Equal(WhatsAppBurstIntake.GroupToken(claim.FirstMessageId), claim.SubmissionToken);
        Assert.Equal(2, claim.Members.Count);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaimMembers"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey LIKE N'wa-%'"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_message' AND EventKind = N'whatsapp_message_sent_to_image_intake' "
                + $"AND ActorSubjectId = N'{ChosenByStaff}' AND CorrelationId = N'chosen-web-role'"));
    }

    [Fact]
    public async Task TheWorkersMinuteStepFilesAWebWrittenSetOfTwentyFiveAsOneGroupAndEveryMessageGetsItsReceipt()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            const int count = 25;
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => artifactRoot);
            await ApplyAsync(
                database,
                [.. Enumerable.Range(0, count).Select(i => Image($"e-{i:00}", At.AddSeconds(i)))]);
            await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
            var staging = new InMemoryStaging();
            var ids = new List<Guid>();
            foreach (var i in Enumerable.Range(0, count))
            {
                byte[] content = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)i, 0x5A];
                await StageContentAsync(database, staging, "default", $"e-{i:00}", content, At.AddSeconds(i));
                ids.Add(await MessageIdAsync(database, $"e-{i:00}"));
            }

            var sent = await StoreOf(database).ClaimChosenAsync(
                ChosenBy, "chosen-minute-step", await ChatIdAsync(database), ids, At.AddMinutes(1), CancellationToken.None);

            Assert.All(sent, item => Assert.Equal(WhatsAppSendOutcome.Sent, item.Outcome));
            var claim = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
            Assert.Equal(count, claim.Members.Count);
            var tokens = claim.Members.Select(member => member.MemberToken).ToList();

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(10)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(count, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroups WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                count,
                await database.ScalarAsync<int>(
                    $"SELECT ExpectedMemberCount FROM IntakeSubmissionGroups WHERE SourceChannel = N'whatsapp' AND SubmissionToken = N'{claim.SubmissionToken}'"));
            Assert.Equal(count, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroupMembers"));
            Assert.Equal(count, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp' AND DeclaredCaseId IS NOT NULL"));
            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Submitted'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));

            // The processed receipts exist once the receipt step has run; the minute
            // step then keeps each on its message.
            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeReceipts"));
            foreach (var token in tokens)
            {
                await AddReceiptAsync(database, "whatsapp", token);
            }

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(11)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(0, summary.Bursts);
                Assert.Equal(count, summary.Receipts);
            }

            Assert.Equal(
                count,
                await database.ScalarAsync<int>(
                    """
                    SELECT COUNT(*)
                    FROM RetainedWhatsAppMessages m
                    JOIN IntakeReceipts r ON r.Id = m.IntakeReceiptId AND r.ExternalReceiptToken = m.MediaBurstKey
                    """));
            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IntakeReceiptId IS NULL"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    [Fact]
    public async Task AChosenPictureThePcHoldsStaysPendingUntilItsFileIsStagedAndTheReaderIsAskedForItByHash()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => artifactRoot);
            byte[] content = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x99];
            var digest = SHA256.HashData(content);
            var hex = Convert.ToHexString(digest);
            await ApplyAsync(
                database,
                Image("g-1", At) with { FileHash = Convert.ToBase64String(digest), IsMediaLocallyCached = true });
            await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
            var messageId = await MessageIdAsync(database, "g-1");
            var staging = new InMemoryStaging();
            Assert.Empty((await WhatsAppStoreOf(database, staging, new WhatsAppMediaRequestCursor())
                .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia);

            var sent = await StoreOf(database).ClaimChosenAsync(
                ChosenBy, "chosen-unheld", await ChatIdAsync(database), [messageId], At, CancellationToken.None);

            Assert.Equal(WhatsAppSendOutcome.Sent, Assert.Single(sent).Outcome);
            var claimed = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
            Assert.Equal(WhatsAppMediaKeys.KeyOf(hex), Assert.Single(claimed.Members).StagedBlobKey);

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(10)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(0, summary.Bursts);
                Assert.Equal(0, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            // Deferred, not abandoned: the claim and the message's key are kept, and
            // nothing was submitted.
            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending' AND LastAttemptedAtUtc IS NOT NULL"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey LIKE N'wa-%' AND MediaBurstKey <> N'wa-skipped'"));
            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroups"));

            // The reader is asked for that file, by the hash the claim froze.
            var requested = (await WhatsAppStoreOf(database, staging, new WhatsAppMediaRequestCursor())
                .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
            var asked = Assert.Single(requested);
            Assert.Equal("g-1", asked.ProviderMessageId);
            Assert.Equal(Convert.ToBase64String(digest), asked.FileHash);

            // Once the file is staged under that key the next pass files the claim.
            var key = await staging.StoreAsync(hex, content, "image/jpeg", CancellationToken.None);
            Assert.Equal(claimed.Members[0].StagedBlobKey, key);
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(11)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(1, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Submitted'"));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroupMembers"));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }
}
