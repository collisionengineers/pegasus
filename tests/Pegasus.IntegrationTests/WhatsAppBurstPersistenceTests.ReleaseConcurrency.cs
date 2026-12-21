using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    private static readonly byte[] RaceFirstBytes = [0xFF, 0xD8, 0xFF, 1];
    private static readonly byte[] RaceSecondBytes = [0xFF, 0xD8, 0xFF, 2];

    [Fact]
    public Task InterleavedReleaseBeforeGroupCreationRejectsStaleSenderAtTx1() =>
        ReleaseWhileSenderPausedAsync(beforeGroup: true);

    [Fact]
    public Task InterleavedReleaseBetweenGroupCreationAndFirstReceiptRejectsStaleSenderCleanly() =>
        ReleaseWhileSenderPausedAsync(beforeGroup: false);

    [Fact]
    public async Task GroupWithAStagedReceiptButNoGroupMemberIsNeverShortened()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => artifactRoot);
            await ApplyAsync(database, Image("partial-0", At), Image("partial-1", At.AddSeconds(1)));
            var staging = new InMemoryStaging();
            var firstBytes = RaceFirstBytes;
            await StageContentAsync(database, staging, "default", "partial-0", firstBytes, At);
            await StageContentAsync(database, staging, "default", "partial-1", RaceSecondBytes, At);
            var first = await MessageIdAsync(database, "partial-0");
            var second = await MessageIdAsync(database, "partial-1");
            var store = StoreOf(database);
            await store.ClaimChosenAsync(ChosenBy, "partial-claim", await ChatIdAsync(database), [first, second], At, CancellationToken.None);
            var claim = Assert.Single(await store.ListPendingClaimsAsync(10, null, CancellationToken.None));
            await using var scope = database.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var group = await services.GetRequiredService<IIntakeSubmissionGroupStore>().GetOrCreateAsync(
                Guid.NewGuid(), IntakeSourceChannel.WhatsApp, claim.SubmissionToken, 2, IntakeActorIdentity.WhatsAppBurst,
                At, null, claim.ClaimedAtUtc, CancellationToken.None);
            var source = new StreamedIntakeSource("partial.jpg", "image/jpeg", firstBytes.Length,
                _ => ValueTask.FromResult<Stream>(new MemoryStream(firstBytes, writable: false)), At,
                IntakeActorIdentity.WhatsAppBurst, new(IntakeSourceChannel.WhatsApp, claim.Members[0].MemberToken))
            { ExpectedSubmissionGroupId = group.Id, ExpectedSubmissionToken = claim.SubmissionToken };
            await services.GetRequiredService<IIntakeSubmission>().ReceiveStreamedAsync(source, "partial-receipt", CancellationToken.None);

            var result = await store.ReleaseUnheldMembersAsync(claim, [second], At.AddHours(1), CancellationToken.None);

            Assert.False(result.Released);
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroups"));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroupMembers"));
            Assert.Equal(2, Assert.Single(await store.ListPendingClaimsAsync(10, null, CancellationToken.None)).Members.Count);
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    private static async Task ReleaseWhileSenderPausedAsync(bool beforeGroup)
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => artifactRoot);
            await ApplyAsync(database, Image("race-0", At), Image("race-1", At.AddSeconds(1)));
            var staging = new InMemoryStaging();
            await StageContentAsync(database, staging, "default", "race-0", RaceFirstBytes, At);
            var secondKey = await StageContentAsync(database, staging, "default", "race-1", RaceSecondBytes, At);
            var first = await MessageIdAsync(database, "race-0");
            var second = await MessageIdAsync(database, "race-1");
            var store = StoreOf(database);
            var sent = await store.ClaimChosenAsync(ChosenBy, "race-claim", await ChatIdAsync(database),
                [first, second], At, CancellationToken.None);
            Assert.All(sent, item => Assert.Equal(WhatsAppSendOutcome.Sent, item.Outcome));
            var claim = Assert.Single(await store.ListPendingClaimsAsync(10, null, CancellationToken.None));
            await using var scope = database.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var groups = services.GetRequiredService<IIntakeSubmissionGroupStore>();
            var barrier = new PausingGroups(groups, beforeGroup);
            var submission = services.GetRequiredService<IIntakeSubmission>();
            var grouped = new SubmitGroupedIntake(submission, barrier, new FixedTimeProvider(At.AddHours(1)));
            var currentBarrier = new PausingGroups(groups, beforeGroup: false);
            var stale = new SettleWhatsAppMediaBursts(store, staging, grouped, new FixedTimeProvider(At.AddHours(1)))
                .ExecuteAsync(1, CancellationToken.None);
            try
            {
                await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await staging.DeleteAsync(secondKey, CancellationToken.None);
                await database.ExecuteAsync("CREATE USER [race_worker] WITHOUT LOGIN; ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [race_worker];");
                var released = await database.AsDatabaseUserAsync("race_worker", async connection =>
                    await new EfWhatsAppBurstStore(new ConnectedContextFactory(connection))
                        .ReleaseUnheldMembersAsync(claim, beforeGroup ? [first, second] : [second], At.AddHours(1), CancellationToken.None));
                Assert.True(released.Released);
                if (beforeGroup)
                {
                    Assert.Null(released.Remaining);
                    await StageContentAsync(database, staging, "default", "race-0", RaceFirstBytes, At.AddHours(1));
                    await StageContentAsync(database, staging, "default", "race-1", RaceSecondBytes, At.AddHours(1));
                    var resent = await store.ClaimChosenAsync(ChosenBy, "race-reselection", await ChatIdAsync(database),
                        [first, second], At.AddHours(1), CancellationToken.None);
                    Assert.All(resent, item => Assert.Equal(WhatsAppSendOutcome.Sent, item.Outcome));
                }
                else
                {
                    Assert.Single(Assert.IsType<WhatsAppBurstClaim>(released.Remaining).Members);
                }
                var currentSubmission = new SubmitGroupedIntake(submission, currentBarrier, new FixedTimeProvider(At.AddHours(1)));
                var current = new SettleWhatsAppMediaBursts(store, staging, currentSubmission, new FixedTimeProvider(At.AddHours(1)))
                    .ExecuteAsync(1, CancellationToken.None);
                await currentBarrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                barrier.Continue.TrySetResult();
                var oldResult = await stale;
                Assert.Equal(0, oldResult.Images);
                if (!beforeGroup)
                {
                    var artifacts = await services.GetRequiredService<IIntakeArtifactStore>()
                        .ListStagedAsync(10, null, CancellationToken.None);
                    Assert.Single(artifacts.Items);
                    Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
                }
                currentBarrier.Continue.TrySetResult();
                Assert.Equal(beforeGroup ? 2 : 1, (await current).Images);
            }
            finally
            {
                barrier.Continue.TrySetResult();
                currentBarrier.Continue.TrySetResult();
            }

            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Skipped'"));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroups WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(beforeGroup ? 2 : 1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(beforeGroup ? 2 : 1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroupMembers"));
            if (!beforeGroup)
            {
                Assert.NotNull(barrier.CreatedGroupId);
                var currentGroup = await database.ScalarAsync<Guid>("SELECT Id FROM IntakeSubmissionGroups WHERE SourceChannel = N'whatsapp'");
                Assert.NotEqual(barrier.CreatedGroupId, currentGroup);
            }
            Assert.Equal(beforeGroup ? 0 : 1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'race-1' AND MediaBurstKey IS NULL"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    private sealed class PausingGroups(IIntakeSubmissionGroupStore inner, bool beforeGroup) : IIntakeSubmissionGroupStore
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid? CreatedGroupId { get; private set; }

        public async Task<IntakeSubmissionGroup> GetOrCreateAsync(Guid groupId, IntakeSourceChannel channel,
            string submissionToken, int expectedMemberCount, string actor, DateTimeOffset receivedAtUtc,
            Guid? parentReceiptId, DateTimeOffset? expectedClaimedAtUtc = null, CancellationToken cancellationToken = default)
        {
            if (beforeGroup)
            {
                Entered.TrySetResult();
                await Continue.Task.WaitAsync(cancellationToken);
            }
            var group = await inner.GetOrCreateAsync(groupId, channel, submissionToken, expectedMemberCount,
                actor, receivedAtUtc, parentReceiptId, expectedClaimedAtUtc, cancellationToken);
            if (!beforeGroup)
            {
                CreatedGroupId = group.Id;
                Entered.TrySetResult();
                await Continue.Task.WaitAsync(cancellationToken);
            }
            return group;
        }

        public Task<IReadOnlyList<Guid>> ListPendingImageGroupReceiptsAsync(int maximumItems, CancellationToken cancellationToken = default) =>
            inner.ListPendingImageGroupReceiptsAsync(maximumItems, cancellationToken);
        public Task<IntakeSubmissionGroup?> GetAsync(Guid groupId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(groupId, cancellationToken);
        public Task<IntakeSubmissionGroup?> FindAsync(IntakeSourceChannel channel, string submissionToken, CancellationToken cancellationToken = default) =>
            inner.FindAsync(channel, submissionToken, cancellationToken);
        public Task<IntakeSubmissionGroupMember> AddMemberAsync(Guid groupId, int ordinal, ReceivedIntake received, CancellationToken cancellationToken = default) =>
            inner.AddMemberAsync(groupId, ordinal, received, cancellationToken);
        public Task<IReadOnlyList<IntakeSubmissionGroupMember>> ListMembersAsync(Guid groupId, CancellationToken cancellationToken = default) =>
            inner.ListMembersAsync(groupId, cancellationToken);
    }
}
