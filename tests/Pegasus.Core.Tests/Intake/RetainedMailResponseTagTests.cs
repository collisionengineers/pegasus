using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;

namespace Pegasus.Core.Tests.Intake;

public sealed class RetainedMailResponseTagTests
{
    private const string Writer = "handler@principal.example";
    private const string Garage = "garage@example.test";
    private const string Identity = "<question@principal.example>";
    private static readonly Guid MessageId = Guid.NewGuid();
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
    private static readonly ActionActor Automation = ActionActor.Automation("client");

    private static readonly RetainedMailReplyTarget Target =
        RetainedMailReplyTarget.For(Identity, [], Writer, Writer, []);

    [Fact]
    public void AReplyToTheSenderIsRepliedAndAForwardToSomeoneElseIsNot()
    {
        Assert.True(Replied(sentItems: [new([Identity], ["Handler@Principal.example"])]));
        Assert.False(Replied(sentItems: [new([Identity], [Garage])]));
        Assert.False(Replied(sentItems: [new(["<another@principal.example>"], [Writer])]));
    }

    [Fact]
    public void APegasusReportSendCountsWhoeverItIsAddressedToAndAnyOtherReplyMustReachTheWriter()
    {
        Assert.True(Replied(sentReplies: [new(StaffMailPurpose.CaseReport, ["reports@principal.example"])]));
        Assert.True(Replied(sentReplies: [new(StaffMailPurpose.GeneralCorrespondence, [Writer])]));
        Assert.False(Replied(sentReplies: [new(StaffMailPurpose.CaseChaser, [Garage])]));
    }

    [Fact]
    public void AReplyToAddressIsTheWriterToo()
    {
        var target = RetainedMailReplyTarget.For(
            Identity, [], "no-reply@principal.example", "no-reply@principal.example", [Writer]);

        Assert.True(RetainedMailResponseTagPolicy.IsReplied(target, [new([Identity], [Writer])], []));
    }

    [Fact]
    public void AStaffForwardIsAnsweredToItsOriginalSenderNamingTheMessageItForwarded()
    {
        const string forwarder = "desk@collisionengineers.co.uk";
        var target = RetainedMailReplyTarget.For(
            "<forward@collisionengineers.co.uk>", [Identity], forwarder, Writer, []);

        Assert.Equal(["<forward@collisionengineers.co.uk>", Identity], target.MessageIdentities);
        Assert.Equal([Writer], target.WriterAddresses);
        Assert.True(RetainedMailResponseTagPolicy.IsReplied(target, [new([Identity], [Writer])], []));
        // The forward itself names the original and goes to our own mailbox.
        Assert.False(RetainedMailResponseTagPolicy.IsReplied(target, [new([Identity], [forwarder])], []));
    }

    [Theory]
    [InlineData(false, true, false, false, RetainedMailResponseTag.ResponseNeeded)]
    [InlineData(false, false, true, false, RetainedMailResponseTag.ResponseNeeded)]
    [InlineData(false, true, true, true, RetainedMailResponseTag.None)]
    [InlineData(false, false, false, false, RetainedMailResponseTag.None)]
    [InlineData(true, true, false, false, RetainedMailResponseTag.Replied)]
    [InlineData(true, false, true, false, RetainedMailResponseTag.Replied)]
    [InlineData(true, false, false, false, RetainedMailResponseTag.None)]
    [InlineData(true, true, false, true, RetainedMailResponseTag.None)]
    public void RepliedShowsOnlyWhereResponseNeededWasAndWasNotRemoved(
        bool isReplied, bool template, bool marked, bool removed, RetainedMailResponseTag expected)
    {
        Assert.Equal(expected, RetainedMailResponseTagPolicy.Resolve(isReplied, new(template, marked, removed)));
    }

    [Fact]
    public async Task StaffMarkWithNoReasonAndTheAutomationActorGivesOne()
    {
        var store = new RecordingStore();
        var mark = new MarkResponseNeeded(store);

        var marked = await mark.ExecuteAsync(new(MessageId, Automation, " A chaser. ", " mcp:mark-1 "), default);

        Assert.True(marked!.IsMarked);
        Assert.Equal(["mcp:mark-1:A chaser."], store.Acts);
        await Assert.ThrowsAsync<ArgumentException>(
            () => mark.ExecuteAsync(new(MessageId, Automation, " ", "mcp:mark-3"), default));
        await Assert.ThrowsAsync<ArgumentException>(
            () => mark.ExecuteAsync(new(MessageId, Automation, null, "mcp:mark-none"), default));
        await Assert.ThrowsAsync<ArgumentException>(
            () => mark.ExecuteAsync(
                new(MessageId, Automation, new string('a', MarkResponseNeeded.MaximumReasonLength + 1), "mcp:mark-4"),
                default));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => mark.ExecuteAsync(new(MessageId, ActionActor.SystemWorker("worker"), null, "mark-5"), default));
        Assert.Single(store.Acts);

        // Staff give no reason, and one that arrives with their mark is not kept.
        await mark.ExecuteAsync(new(MessageId, Staff, null, "mark-2"), default);
        await mark.ExecuteAsync(new(MessageId, Staff, "A chaser.", "mark-6"), default);
        Assert.Collection(
            store.Acts.Skip(1),
            first => Assert.Equal("mark-2:", first),
            second => Assert.Equal("mark-6:", second));
    }

    [Theory]
    [InlineData(MailFolderScope.Inbox, false, RetainedMailResponseTag.None, true)]
    [InlineData(MailFolderScope.Inbox, true, RetainedMailResponseTag.None, false)]
    [InlineData(MailFolderScope.Inbox, false, RetainedMailResponseTag.ResponseNeeded, false)]
    [InlineData(MailFolderScope.Inbox, true, RetainedMailResponseTag.Replied, false)]
    [InlineData(MailFolderScope.Sent, false, RetainedMailResponseTag.None, false)]
    public void StaffAreOfferedTheTagOnAnUnansweredReceivedEmailThatShowsNone(
        MailFolderScope folder, bool isReplied, RetainedMailResponseTag shown, bool expected)
    {
        Assert.Equal(expected, RetainedMailResponseTagPolicy.CanAdd(folder, isReplied, shown));
    }

    [Fact]
    public async Task AnyCaseworkActorRemovesTheTag()
    {
        var store = new RecordingStore();
        var remove = new RemoveResponseNeeded(store);

        Assert.True((await remove.ExecuteAsync(new(MessageId, Staff, "remove-1"), default))!.IsRemoved);
        Assert.True((await remove.ExecuteAsync(new(MessageId, Automation, "mcp:remove-2"), default))!.IsRemoved);
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => remove.ExecuteAsync(new(MessageId, ActionActor.SystemWorker("worker"), "remove-3"), default));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => remove.ExecuteAsync(new(MessageId, ActionActor.Principal(Guid.NewGuid()), "remove-4"), default));
        Assert.Equal(["remove-1", "mcp:remove-2"], store.Acts);
    }

    private static bool Replied(
        RetainedMailSentItem[]? sentItems = null,
        RetainedMailSentReply[]? sentReplies = null) =>
        RetainedMailResponseTagPolicy.IsReplied(Target, sentItems ?? [], sentReplies ?? []);

    private sealed class RecordingStore : IRetainedMailResponseTagStore
    {
        public List<string> Acts { get; } = [];

        public Task<RetainedMailResponseState?> MarkAsync(MarkResponseNeededRequest request, CancellationToken cancellationToken)
        {
            Acts.Add($"{request.OperationKey}:{request.Reason}");
            return Task.FromResult<RetainedMailResponseState?>(new(request.MessageId, true, false, false));
        }

        public Task<RetainedMailResponseState?> RemoveAsync(RemoveResponseNeededRequest request, CancellationToken cancellationToken)
        {
            Acts.Add(request.OperationKey);
            return Task.FromResult<RetainedMailResponseState?>(new(request.MessageId, false, true, false));
        }
    }
}
