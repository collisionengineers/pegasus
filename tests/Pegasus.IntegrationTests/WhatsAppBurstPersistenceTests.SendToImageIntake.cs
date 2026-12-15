using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.IntegrationTests;

/// <summary>Staff-chosen pictures become the durable burst claim the Worker files, against a real database.</summary>
public sealed partial class WhatsAppBurstPersistenceTests
{
    private static readonly Guid ChosenByStaff = new("00000000-0000-0000-0000-00000000c0de");
    private static readonly ActionActor ChosenBy = ActionActor.Staff(ChosenByStaff, [StaffRole.User]);

    [Fact]
    public async Task ChosenPicturesAreOneDurableClaimWhetherOrNotTheChatsFilesAreWanted()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("s-1", At), Image("s-2", At.AddMinutes(30)));
        await ReadyAsync(database, wanted: false);
        var chatId = await ChatIdAsync(database);
        var ids = new[] { await MessageIdAsync(database, "s-2"), await MessageIdAsync(database, "s-1") };

        var sent = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), chatId, ids, At.AddHours(1), CancellationToken.None);

        Assert.Equal(ids, sent.Select(item => item.MessageId));
        Assert.All(sent, item => Assert.Equal(new WhatsAppSentMessage(item.MessageId, WhatsAppSendOutcome.Sent, 1), item));
        var claim = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
        Assert.Null(claim.DeclaredCaseId);
        Assert.Equal(chatId, claim.ChatId);
        Assert.Equal(await MessageIdAsync(database, "s-1"), claim.FirstMessageId);
        Assert.Equal(WhatsAppBurstIntake.GroupToken(claim.FirstMessageId), claim.SubmissionToken);
        Assert.Equal(["s-1", "s-2"], await Task.WhenAll(claim.Members.Select(member => ProviderIdAsync(database, member.MessageId))));
        Assert.Equal(
            [WhatsAppBurstIntake.MemberToken(claim.FirstMessageId, 0), WhatsAppBurstIntake.MemberToken(claim.FirstMessageId, 1)],
            claim.Members.Select(member => member.MemberToken));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey LIKE N'wa-%'"));
        // The automatic route leaves the claimed pair alone.
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");
        Assert.Empty(await StoreOf(database).ListSettledAsync(At.AddHours(2), 10, CancellationToken.None));
    }

    [Fact]
    public async Task ASecondClickOrARetryFilesNothingTwice()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("r-1", At), Image("r-2", At.AddSeconds(5)));
        await ReadyAsync(database, wanted: false);
        var chatId = await ChatIdAsync(database);
        var ids = new[] { await MessageIdAsync(database, "r-1"), await MessageIdAsync(database, "r-2") };

        await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), chatId, ids, At, CancellationToken.None);
        var again = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), chatId, ids, At.AddMinutes(1), CancellationToken.None);

        Assert.All(again, item => Assert.Equal(WhatsAppSendOutcome.AlreadyInImageIntake, item.Outcome));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaimMembers"));
    }

    [Fact]
    public async Task TwoClicksAtOnceMakeOneClaimAndEachPictureIsSentOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("c-1", At), Image("c-2", At.AddSeconds(5)));
        await ReadyAsync(database, wanted: false);
        var chatId = await ChatIdAsync(database);
        var ids = new[] { await MessageIdAsync(database, "c-1"), await MessageIdAsync(database, "c-2") };

        var results = await Task.WhenAll(
            StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), chatId, ids, At, CancellationToken.None),
            StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), chatId, ids, At, CancellationToken.None));

        Assert.Equal(2, results.SelectMany(result => result).Count(item => item.Outcome == WhatsAppSendOutcome.Sent));
        Assert.Equal(2, results.SelectMany(result => result).Count(item => item.Outcome == WhatsAppSendOutcome.AlreadyInImageIntake));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaimMembers"));
    }

    [Fact]
    public async Task APictureThePcHoldsIsClaimedUnderTheKeyItsHashStagesUnderAndItsMessageIsNotPointedAtIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var hex = Convert.ToHexString(Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray());
        await ApplyAsync(
            database,
            Image("u-1", At) with { FileHash = Convert.ToBase64String(Convert.FromHexString(hex)), IsMediaLocallyCached = true });
        var chatId = await ChatIdAsync(database);

        var sent = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), 
            chatId, [await MessageIdAsync(database, "u-1")], At, CancellationToken.None);

        Assert.Equal(WhatsAppSendOutcome.Sent, Assert.Single(sent).Outcome);
        var claim = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
        Assert.Equal(WhatsAppMediaKeys.KeyOf(hex), Assert.Single(claim.Members).StagedBlobKey);
        Assert.Equal(
            0,
            await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE StagedBlobKey IS NOT NULL"));
    }

    [Fact]
    public async Task EachMessageThatIsNotSentIsLeftUnchangedAndAnEndedLinkDoesNotBlock()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("ok", At),
            Image("ended-link", At.AddSeconds(1)),
            Image("from-us", At.AddSeconds(2)),
            Image("revoked", At.AddSeconds(3)),
            Image("claimed", At.AddSeconds(4)),
            Image("receipted", At.AddSeconds(5)),
            Image("standing-link", At.AddSeconds(6)),
            Image("webp", At.AddSeconds(7)),
            Image("unheld", At.AddSeconds(8)));
        await ReadyAsync(database, wanted: false);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET IsCollisionEngineersSender = 1 WHERE ProviderMessageId = N'from-us'");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = SYSDATETIMEOFFSET() WHERE ProviderMessageId = N'revoked'");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'wa-1' WHERE ProviderMessageId = N'claimed'");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET MimeType = N'image/webp' WHERE ProviderMessageId = N'webp'");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = NULL WHERE ProviderMessageId = N'unheld'");
        var kase = await SeedCaseAsync(database, 81);
        await LinkAsync(database, kase, "standing-link");
        await LinkAsync(database, kase, "ended-link", ended: true);
        await ReceiptAsync(database, "receipted");
        var names = new[] { "ok", "ended-link", "from-us", "revoked", "claimed", "receipted", "standing-link", "webp", "unheld" };
        var ids = new List<Guid>();
        foreach (var name in names)
        {
            ids.Add(await MessageIdAsync(database, name));
        }

        var sent = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), 
            await ChatIdAsync(database), ids, At.AddHours(1), CancellationToken.None);

        Assert.Equal(
            [
                WhatsAppSendOutcome.Sent,
                WhatsAppSendOutcome.Sent,
                WhatsAppSendOutcome.FromCollisionEngineers,
                WhatsAppSendOutcome.Revoked,
                WhatsAppSendOutcome.AlreadyInImageIntake,
                WhatsAppSendOutcome.AlreadyInImageIntake,
                WhatsAppSendOutcome.StandsLinked,
                WhatsAppSendOutcome.NotAPicture,
                WhatsAppSendOutcome.FileNotAvailable
            ],
            sent.Select(item => item.Outcome));
        var claim = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
        Assert.Equal(["ok", "ended-link"], await Task.WhenAll(claim.Members.Select(member => ProviderIdAsync(database, member.MessageId))));
    }

    [Fact]
    public async Task AMessageOfAnotherChatOrNoChatIsNotFoundAndNothingIsClaimed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("n-1", At));
        await ReadyAsync(database, wanted: false);
        var id = await MessageIdAsync(database, "n-1");

        var wrongChat = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), [id], At, CancellationToken.None);
        var unknown = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-" + Guid.NewGuid().ToString("N"), await ChatIdAsync(database), [Guid.NewGuid()], At, CancellationToken.None);

        Assert.Equal(WhatsAppSendOutcome.NotFound, Assert.Single(wrongChat).Outcome);
        Assert.Equal(WhatsAppSendOutcome.NotFound, Assert.Single(unknown).Outcome);
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));
    }

    [Fact]
    public async Task ASetIsNotCutAtTwentyAndEachSentMessageIsOnRecordWithWhoSentIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var count = Pegasus.Core.Intake.IntakeEnvelopeLimits.MaximumWhatsAppBurstFileCount + 5;
        await ApplyAsync(
            database,
            [.. Enumerable.Range(0, count).Select(i => Image($"m-{i:00}", At.AddSeconds(i)))]);
        await ReadyAsync(database, wanted: false);
        var ids = new List<Guid>();
        foreach (var i in Enumerable.Range(0, count))
        {
            ids.Add(await MessageIdAsync(database, $"m-{i:00}"));
        }

        var sent = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "chosen-history", await ChatIdAsync(database), ids, At.AddHours(1), CancellationToken.None);

        Assert.All(sent, item => Assert.Equal(new WhatsAppSentMessage(item.MessageId, WhatsAppSendOutcome.Sent, 1), item));
        var claim = Assert.Single(await StoreOf(database).ListPendingClaimsAsync(10, null, CancellationToken.None));
        Assert.Equal(count, claim.Members.Count);
        Assert.Equal(
            count,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_message' AND EventKind = N'whatsapp_message_sent_to_vehicle_images' "
                + $"AND ActorSubjectId = N'{ChosenByStaff}' AND CorrelationId = N'chosen-history'"));
    }

    [Fact]
    public async Task AMessageLeftUnchangedOrSentTwiceWritesNoHistory()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("h-1", At), Image("h-2", At.AddSeconds(1)));
        await ReadyAsync(database, wanted: false);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = SYSDATETIMEOFFSET() WHERE ProviderMessageId = N'h-2'");
        var ids = new[] { await MessageIdAsync(database, "h-1"), await MessageIdAsync(database, "h-2") };

        await StoreOf(database).ClaimChosenAsync(ChosenBy, "h-a", await ChatIdAsync(database), ids, At, CancellationToken.None);
        await StoreOf(database).ClaimChosenAsync(ChosenBy, "h-b", await ChatIdAsync(database), ids, At, CancellationToken.None);

        Assert.Equal(
            1,
            await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_message_sent_to_vehicle_images'"));
    }

    private static async Task ReceiptAsync(LocalDbTestDatabase database, string providerMessageId)
    {
        await AddReceiptAsync(database, "whatsapp", "wa-chosen-receipt");
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET IntakeReceiptId = (SELECT TOP 1 Id FROM IntakeReceipts) WHERE ProviderMessageId = N'{providerMessageId}'");
    }
}
