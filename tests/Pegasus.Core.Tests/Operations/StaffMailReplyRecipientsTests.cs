using Pegasus.Core.Intake;
using Pegasus.Core.Operations;

namespace Pegasus.Core.Tests.Operations;

public sealed class StaffMailReplyRecipientsTests
{
    private const string Desk = "desk@collisionengineers.co.uk";
    private const string Handler = "handler@principal.example";

    private static readonly string[] HandlerOnly = [Handler];
    private static readonly string[] CopyOnly = ["copy@principal.example"];

    private static readonly string[] ReplyToWithNoise =
        ["handler@principal.example; not an address", "HANDLER@principal.example", "second@principal.example"];

    private static readonly string[] ValidReplyTo = [Handler, "second@principal.example"];

    private static readonly string[] OrdinaryTo = [Desk, "Other@principal.example"];
    private static readonly string[] OrdinaryCc = ["other@principal.example", "HANDLER@principal.example", "copy@principal.example"];
    private static readonly string[] OrdinaryReplyAllTo = [Handler, "Other@principal.example"];

    private static readonly string[] SplitUnchecked = ["a@x.example", "not an address", "b@x.example"];
    private static readonly string[] SplitValid = ["a@x.example", "b@x.example"];

    [Fact]
    public void ReplyToAnOrdinaryMessageAnswersItsReplyToMailboxAddressesOnce()
    {
        var (to, cc) = StaffMailReplyRecipients.Reply(Message(Desk, Handler, replyTo: ReplyToWithNoise));

        Assert.Equal(ValidReplyTo, Addresses(to));
        Assert.Empty(cc);
    }

    [Fact]
    public void ReplyAllLeavesOutTheOwnAddressAndEachRepeat()
    {
        var detail = Message(Desk, Handler, replyTo: HandlerOnly, to: OrdinaryTo, cc: OrdinaryCc);

        var (to, cc) = StaffMailReplyRecipients.ReplyAll(detail, "DESK@collisionengineers.co.uk");

        Assert.Equal(OrdinaryReplyAllTo, Addresses(to));
        Assert.Equal(CopyOnly, Addresses(cc));
    }

    [Fact]
    public void TheTriageReplyAnswersTheReplyToMailboxAddresses() =>
        Assert.Equal(
            ValidReplyTo,
            Addresses(StaffMailReplyRecipients.TriageReply(Message(Desk, Handler, replyTo: ReplyToWithNoise))));

    [Fact]
    public void TheParserSplitsOnCommasSemicolonsAndLineBreaksWithoutCheckingAddresses()
    {
        const string value = "a@x.example, not an address;\nA@X.example\r\nb@x.example";

        Assert.Equal(SplitUnchecked, Addresses(StaffMailReplyRecipients.Parse(value)));
        Assert.Equal(SplitValid, Addresses(StaffMailReplyRecipients.ParseValid(value)));
        Assert.Empty(StaffMailReplyRecipients.Parse((string?)null));
    }

    [Theory]
    [InlineData("handler@principal.example", true)]
    [InlineData("Handler <handler@principal.example>", false)]
    [InlineData("not an address", false)]
    public void AMailboxAddressIsOnePlainAddress(string value, bool expected) =>
        Assert.Equal(expected, StaffMailReplyRecipients.IsMailboxAddress(value));

    private static string[] Addresses(IEnumerable<StaffMailRecipient> recipients) =>
        [.. recipients.Select(recipient => recipient.Address)];

    private static RetainedMailDetail Message(
        string mailbox,
        string sender,
        IReadOnlyList<string>? replyTo = null,
        IReadOnlyList<string>? to = null,
        IReadOnlyList<string>? cc = null) =>
        new(
            new RetainedMailSummary(
                Guid.NewGuid(), Guid.NewGuid(), mailbox, sender, null, null, "Subject", null,
                DateTimeOffset.UnixEpoch, false, 0, null, null, null, null),
            to ?? [],
            cc ?? [],
            replyTo,
            null,
            [],
            [],
            MailFolderScope.Inbox,
            null,
            null,
            "immutable-message",
            null,
            null);
}
