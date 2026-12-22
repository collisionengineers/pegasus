using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// A staff message is a forward only when the approved mailbox it arrived in is
/// in its own To (operator, 21 December 2026); in Cc or Bcc only, it is our own
/// message copied to the mailbox.
/// </summary>
public sealed class StaffCopyTests
{
    private const string Mailbox = "instructions@collisionengineers.co.uk";
    private const string Desk = "desk@collisionengineers.co.uk";
    private const string Outside = "handler@qdosassist.co.uk";
    private const string QuotedBody =
        "Thanks, booked.\n\nFrom: Handler <handler@qdosassist.co.uk>\nSent: yesterday\nTo: desk@collisionengineers.co.uk\n"
        + "Subject: Request\n\nPlease inspect.";

    [Theory]
    [InlineData(Desk, Mailbox, Outside, true)]
    [InlineData(Desk, Mailbox, "", true)]
    [InlineData(Desk, Mailbox, "Instructions@CollisionEngineers.co.uk", false)]
    [InlineData(Desk, null, Outside, false)]
    [InlineData(Outside, Mailbox, "someone@example.test", false)]
    public void AStaffMessageIsOurCopyOnlyWhenTheArrivalMailboxIsNotInItsTo(
        string sender, string? arrivedIn, string to, bool copy)
    {
        IReadOnlyList<string> recipients = to.Length == 0 ? [] : [to];

        Assert.Equal(copy, PrincipalMailRoutePolicy.IsStaffCopy(sender, arrivedIn, recipients));
    }

    [Fact]
    public void TheProvisionalReadTakesNoOriginalFromACopyAndUnwrapsAForward()
    {
        Assert.Null(PrincipalMailRoutePolicy.ProvisionalEffectiveSender(Desk, QuotedBody, Mailbox, [Outside]));
        Assert.Equal(Outside, PrincipalMailRoutePolicy.ProvisionalEffectiveSender(Desk, QuotedBody, Mailbox, [Mailbox]));
    }

    [Fact]
    public void ACopyReadsNoOriginalSenderAndAForwardIsUnchanged()
    {
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [
                new(IntakeEvidenceSource.Sender, Desk),
                new(IntakeEvidenceSource.Sender, Outside, IntakeSenderIdentityKind.InlineForwardedOriginal),
                new(IntakeEvidenceSource.Sender, "other@example.test", IntakeSenderIdentityKind.AttachedOriginal)
            ],
            [],
            false,
            RootEmail: new(Desk, "Desk", [Outside], [Mailbox], [], "RE: Request", QuotedBody, [], null, null));

        var copy = PrincipalMailRoutePolicy.AsReceived(read, Mailbox);

        Assert.True(copy.IsStaffCopy);
        Assert.Equal(Desk, Assert.Single(copy.TransportEvidence).Value);
        var route = new PrincipalMailRoutePolicy().Evaluate(copy);
        Assert.Equal(MailRouteDisposition.NoMatch, route.Disposition);
        Assert.Equal(Desk, route.EffectiveSender?.Address);
        Assert.Empty(route.OriginalIdentities);
        Assert.DoesNotContain("forward", route.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Same(read, PrincipalMailRoutePolicy.AsReceived(read, null));
        Assert.Same(read, PrincipalMailRoutePolicy.AsReceived(read, Outside));
    }
}
