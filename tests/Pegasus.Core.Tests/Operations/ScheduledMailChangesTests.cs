using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Operations;

public sealed class ScheduledMailChangesTests
{
    [Fact]
    public void AnUnmovedCaseDoesNotHold() =>
        Assert.False(ScheduledMailChanges.HoldsBooking(7, 7, []));

    [Fact]
    public void ChangesNoPersonMadeSinceTheBookingDoNotHold() =>
        Assert.False(ScheduledMailChanges.HoldsBooking(7, 10,
        [
            new(6, 7, ActorKind.Staff),
            new(7, 8, ActorKind.SystemWorker),
            new(8, 9, ActorKind.Automation),
            new(9, 10, ActorKind.Principal),
        ]));

    [Fact]
    public void ABackgroundStepOfTwoVersionsCoversBoth() =>
        Assert.False(ScheduledMailChanges.HoldsBooking(7, 9,
        [
            new(7, 9, ActorKind.SystemWorker),
            new(8, 9, ActorKind.Automation),
        ]));

    [Theory]
    [InlineData(ActorKind.Staff)]
    [InlineData(null)]
    public void AStepAPersonOrAnUnknownActorTookHolds(ActorKind? actor) =>
        Assert.True(ScheduledMailChanges.HoldsBooking(7, 9,
        [
            new(7, 8, ActorKind.SystemWorker),
            new(8, 9, actor),
        ]));

    [Fact]
    public void AVersionNoStepExplainsHolds() =>
        Assert.True(ScheduledMailChanges.HoldsBooking(7, 10,
        [
            new(7, 8, ActorKind.SystemWorker),
            new(9, 10, ActorKind.SystemWorker),
        ]));

    [Fact]
    public void BackgroundWorkThatStopsShortOfTheCurrentVersionHolds() =>
        Assert.True(ScheduledMailChanges.HoldsBooking(7, 9, [new(7, 8, ActorKind.SystemWorker)]));

    [Fact]
    public void AStepThatMovesNoVersionIsIgnored() =>
        Assert.False(ScheduledMailChanges.HoldsBooking(7, 8,
        [
            new(8, 8, ActorKind.Staff),
            new(7, 8, ActorKind.SystemWorker),
        ]));

    [Fact]
    public void ACaseVersionBelowTheBookingHolds() =>
        Assert.True(ScheduledMailChanges.HoldsBooking(7, 6, []));

    [Fact]
    public void WorkTheSentPollWritesInASendersNameDoesNotHold() =>
        Assert.False(ScheduledMailChanges.HoldsBooking(7, 10,
        [
            new(7, 8, ActorKind.SystemWorker, PollSentEvidence.AutoLinkOperationKeyPrefix + "ABC"),
            new(8, 9, ActorKind.Staff, PollSentEvidence.AutoLinkOperationKeyPrefix + "ABC:task:0"),
            new(9, 10, ActorKind.Staff, CaseQueryRules.ObservedReplyOperationKeyPrefix + "0123"),
        ]));

    [Fact]
    public void ATaskAPersonAddsHolds() =>
        Assert.True(ScheduledMailChanges.HoldsBooking(7, 8, [new(7, 8, ActorKind.Staff, "mcp:add-task")]));

    [Fact]
    public void ASentPollStepWhoseActorCannotBeReadHolds() =>
        Assert.True(ScheduledMailChanges.HoldsBooking(7, 8,
            [new(7, 8, null, $"{PollSentEvidence.AutoLinkOperationKeyPrefix}{new string('a', 64)}:task:0")]));
}
