using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class RetainedMailDismissalPersistenceTests
{
    private const string AggregateType = "retained_mail";

    [Fact]
    public async Task DismissAndRestoreRecordOneHistoryEntryEachAndAReplayReturnsTheCommittedState()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var messageId = await SeedMessageAsync(database);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var dismiss = new DismissRetainedMailRequest(messageId, actor, Guid.NewGuid().ToString("N"));

        var first = await DismissAsync(database, dismiss);
        Assert.NotNull(first);
        Assert.True(first.IsDismissed);
        Assert.False(first.IsReplay);

        var replay = await DismissAsync(database, dismiss);
        Assert.NotNull(replay);
        Assert.True(replay.IsReplay);
        Assert.True(replay.IsDismissed);
        Assert.Equal(first.DismissedAtUtc, replay.DismissedAtUtc);

        var restore = new RestoreRetainedMailRequest(messageId, actor, Guid.NewGuid().ToString("N"));
        var restored = await RestoreAsync(database, restore);
        Assert.NotNull(restored);
        Assert.False(restored.IsDismissed);
        Assert.False(restored.IsReplay);
        Assert.True((await RestoreAsync(database, restore))!.IsReplay);

        await using var context = await database.CreateContextAsync();
        Assert.Equal(2, await context.ActionHistory.CountAsync(item => item.AggregateType == AggregateType));
        var message = await context.Set<RetainedMailboxMessageEntity>().SingleAsync(item => item.Id == messageId);
        Assert.Null(message.DismissedAtUtc);
        Assert.Null(message.DismissedBySubjectId);
    }

    [Fact]
    public async Task AnUnknownMessageIsNotRetained()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        Assert.Null(await DismissAsync(
            database, new(Guid.NewGuid(), actor, Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public async Task ConcurrentReplaysAndConcurrentDismissalsOfOtherMessagesDoNotDeadlock()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var sameMessage = await SeedMessageAsync(database);
        var sameKey = new DismissRetainedMailRequest(sameMessage, actor, Guid.NewGuid().ToString("N"));
        var others = new List<DismissRetainedMailRequest>();
        for (var index = 0; index < 4; index++)
        {
            others.Add(new(await SeedMessageAsync(database), actor, Guid.NewGuid().ToString("N")));
        }

        var results = await Task.WhenAll(
            [
                DismissAsync(database, sameKey),
                DismissAsync(database, sameKey),
                DismissAsync(database, sameKey),
                .. others.Select(request => DismissAsync(database, request))
            ]);

        Assert.All(results, result => Assert.True(result!.IsDismissed));
        Assert.Equal(1, results.Take(3).Count(result => !result!.IsReplay));
        Assert.Equal(2, results.Take(3).Count(result => result!.IsReplay));
        await using var context = await database.CreateContextAsync();
        Assert.Equal(5, await context.ActionHistory.CountAsync(item => item.AggregateType == AggregateType));
    }

    [Fact]
    public async Task ARemovedTagIsNotSetAgainAndAReplayWritesOneHistoryEntry()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var messageId = await SeedMessageAsync(database);
        var automation = ActionActor.Automation("client");
        var mark = new MarkResponseNeededRequest(messageId, automation, "The sender chases.", "mcp:mark-1");

        var marked = await MarkAsync(database, mark);
        Assert.NotNull(marked);
        Assert.True(marked.IsMarked);
        Assert.False(marked.IsReplay);
        Assert.True((await MarkAsync(database, mark))!.IsReplay);
        // The same key with another reason, or in another case, is not that act.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => MarkAsync(database, mark with { Reason = "Something else." }));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => MarkAsync(database, mark with { OperationKey = "MCP:MARK-1" }));
        Assert.True((await MarkAsync(database, mark))!.IsReplay);
        Assert.False((await MarkAsync(database, mark with { OperationKey = "mcp:mark-2" }))!.IsReplay);

        var remove = new RemoveResponseNeededRequest(
            messageId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "remove-1");
        var removed = await RemoveAsync(database, remove);
        Assert.NotNull(removed);
        Assert.True(removed.IsRemoved);
        Assert.True((await RemoveAsync(database, remove))!.IsReplay);
        Assert.True((await RemoveAsync(database, remove with { OperationKey = "remove-2" }))!.IsRemoved);

        var again = await MarkAsync(database, mark with { OperationKey = "mcp:mark-3" });
        Assert.NotNull(again);
        Assert.True(again.IsRemoved);

        await using var context = await database.CreateContextAsync();
        Assert.Equal(2, await context.ActionHistory.CountAsync(item => item.AggregateType == AggregateType));
        var message = await context.Set<RetainedMailboxMessageEntity>().SingleAsync(item => item.Id == messageId);
        Assert.NotNull(message.ResponseNeededRemovedAtUtc);
    }

    [Fact]
    public async Task StaffAddTheTagAndAddItAgainAfterRemovingIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var messageId = await SeedMessageAsync(database);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var add = new MarkResponseNeededRequest(messageId, staff, null, "add-1");

        var added = await MarkAsync(database, add);
        Assert.True(added!.IsMarked);
        Assert.False(added.IsRemoved);
        Assert.True((await MarkAsync(database, add))!.IsReplay);
        // Already showing: a second press writes nothing.
        Assert.False((await MarkAsync(database, add with { OperationKey = "add-2" }))!.IsReplay);
        await RemoveAsync(database, new(messageId, staff, "remove-1"));

        var again = await MarkAsync(database, add with { OperationKey = "add-3" });
        Assert.True(again!.IsMarked);
        Assert.False(again.IsRemoved);

        await using var context = await database.CreateContextAsync();
        Assert.Equal(3, await context.ActionHistory.CountAsync(item => item.AggregateType == AggregateType));
        var message = await context.Set<RetainedMailboxMessageEntity>().SingleAsync(item => item.Id == messageId);
        Assert.NotNull(message.ResponseNeededAtUtc);
        Assert.Equal(staff.SubjectId, message.ResponseNeededBySubjectId);
        Assert.Null(message.ResponseNeededRemovedAtUtc);
        Assert.Null(message.ResponseNeededRemovedBySubjectId);
    }

    [Fact]
    public async Task AResponseTagActNoPageOffersWritesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var messageId = await SeedMessageAsync(database);
        var automation = ActionActor.Automation("client");
        var remove = new RemoveResponseNeededRequest(messageId, automation, "mcp:remove-untagged");

        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(() => RemoveAsync(database, remove));
        await using (var context = await database.CreateContextAsync())
        {
            var message = await context.Set<RetainedMailboxMessageEntity>().SingleAsync(item => item.Id == messageId);
            message.FolderScope = "sent";
            await context.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(
            () => MarkAsync(database, new(messageId, automation, "The sender chases.", "mcp:mark-sent")));
        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(
            () => RemoveAsync(database, remove with { OperationKey = "mcp:remove-sent" }));
        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(
            () => MarkAsync(database, new(
                messageId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), null, "add-sent")));

        await using var after = await database.CreateContextAsync();
        Assert.Equal(0, await after.ActionHistory.CountAsync(item => item.AggregateType == AggregateType));
        var kept = await after.Set<RetainedMailboxMessageEntity>().SingleAsync(item => item.Id == messageId);
        Assert.Null(kept.ResponseNeededAtUtc);
        Assert.Null(kept.ResponseNeededRemovedAtUtc);
    }

    private static async Task<RetainedMailResponseState?> MarkAsync(
        LocalDbTestDatabase database, MarkResponseNeededRequest request)
    {
        await using var scope = database.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRetainedMailResponseTagStore>()
            .MarkAsync(request, default);
    }

    private static async Task<RetainedMailResponseState?> RemoveAsync(
        LocalDbTestDatabase database, RemoveResponseNeededRequest request)
    {
        await using var scope = database.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRetainedMailResponseTagStore>()
            .RemoveAsync(request, default);
    }

    private static async Task<RetainedMailDismissal?> DismissAsync(
        LocalDbTestDatabase database, DismissRetainedMailRequest request)
    {
        await using var scope = database.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRetainedMailDismissalStore>()
            .DismissAsync(request, default);
    }

    private static async Task<RetainedMailDismissal?> RestoreAsync(
        LocalDbTestDatabase database, RestoreRetainedMailRequest request)
    {
        await using var scope = database.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRetainedMailDismissalStore>()
            .RestoreAsync(request, default);
    }

    private static async Task<Guid> SeedMessageAsync(LocalDbTestDatabase database)
    {
        var id = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        context.Set<RetainedMailboxMessageEntity>().Add(new()
        {
            Id = id,
            MailboxAddress = "mailbox@example.invalid",
            FolderScope = "inbox",
            FolderIdentity = "inbox",
            ImmutableMessageId = $"immutable-{id:N}",
            ExternalReceiptToken = $"retained:{id:N}",
            ToAddressesJson = "[]",
            CcAddressesJson = "[]",
            SourceLength = 1,
            SourceSha256 = new string('A', 64),
            ReceivedAtUtc = DateTimeOffset.UtcNow,
            RetainedAtUtc = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
        return id;
    }
}
