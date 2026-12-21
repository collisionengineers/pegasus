using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Mcp;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// How <c>pegasus_case_activity_get</c> names what stands behind a query and
/// behind a merged record's note, and where it holds an e-mail's subject back.
/// </summary>
public sealed class CaseActivityMappingTests
{
    [Fact]
    public void AMailQueryNamesTheRetainedMessageAndItsSubjectOnlyToACallerHoldingMail()
    {
        var retainedMessageId = Guid.NewGuid();
        var assignee = Guid.NewGuid();
        var item = new CaseQueryItem(
            Guid.NewGuid(),
            CaseQuerySource.Mail,
            null,
            "Who pays for the hire car?",
            new CaseCorrespondenceEmail(
                retainedMessageId, DateTimeOffset.UnixEpoch, null, null, "principal@example.test", "Re: RA6459024", null),
            DateTimeOffset.UnixEpoch,
            nameof(ActorKind.Staff),
            Guid.NewGuid().ToString("D"),
            null,
            null,
            null,
            null,
            CaseQueryCategoryType.ClientQuery,
            CaseQueryCategory.Pav)
        {
            AssigneeStaffId = assignee
        };

        var withMail = CaseActivityMcpTools.Map(item, mayReadMail: true);
        var withoutMail = CaseActivityMcpTools.Map(item, mayReadMail: false);

        Assert.Equal(retainedMessageId, withMail.RetainedMessageId);
        Assert.Equal("Re: RA6459024", withMail.MessageSubject);
        Assert.Null(withMail.WhatsAppMessageId);
        Assert.Equal(assignee, withMail.AssigneeStaffId);
        Assert.Equal("Mail", withMail.Source);
        Assert.Equal("Open", withMail.State);
        Assert.Equal(retainedMessageId, withoutMail.RetainedMessageId);
        Assert.Null(withoutMail.MessageSubject);
    }

    [Fact]
    public void AWhatsAppQueryNamesTheMessageThatRaisedIt()
    {
        var whatsappMessageId = Guid.NewGuid();
        var item = new CaseQueryItem(
            Guid.NewGuid(),
            CaseQuerySource.Staff,
            CaseQueryChannel.WhatsApp,
            "The garage asked for the reference.",
            null,
            DateTimeOffset.UnixEpoch,
            nameof(ActorKind.Staff),
            Guid.NewGuid().ToString("D"),
            null,
            null,
            null,
            null,
            CaseQueryCategoryType.Miscellaneous,
            null)
        {
            WhatsAppMessage = new CaseQueryWhatsAppMessage(
                whatsappMessageId, Guid.NewGuid(), "The garage", false, false, null, null, DateTimeOffset.UnixEpoch, "chat", null, null, null, false)
        };

        var mapped = CaseActivityMcpTools.Map(item, mayReadMail: false);

        Assert.Equal(whatsappMessageId, mapped.WhatsAppMessageId);
        Assert.Null(mapped.RetainedMessageId);
        Assert.Null(mapped.MessageSubject);
        Assert.Null(mapped.AssigneeStaffId);
        Assert.Equal("WhatsApp", mapped.Channel);
    }

    [Fact]
    public void AMergedRecordsNoteNamesTheRecordThatStillOwnsIt()
    {
        var imageIntakeId = Guid.NewGuid();
        var unidentifiedItemId = Guid.NewGuid();
        var own = Note("The claimant called.") with { BeforeVersion = 4, AfterVersion = 4 };
        var onImages = Note("Photographs supplied by the garage.") with
        {
            ImageIntakeId = imageIntakeId,
            ImageIntakeReference = "IMG-1"
        };
        var onItem = Note("The garage supplied the claim number.") with
        {
            UnidentifiedItemId = unidentifiedItemId,
            UnidentifiedReference = "U-1"
        };

        // The page keeps the Notes order it is given.
        var page = CaseActivityMcpTools.Page(new CaseTimelinePage([own, onImages, onItem], 3, 1), [own.EntryId]);

        Assert.Equal(
            [own.EntryId, onImages.EntryId, onItem.EntryId],
            page.Items.Select(item => item.EntryId).ToArray());
        Assert.True(page.Items[0].Pinned);
        Assert.Equal("The claimant called.", page.Items[0].Text);
        Assert.Null(page.Items[0].SourceReference);
        Assert.False(page.Items[1].Pinned);
        Assert.Equal(imageIntakeId, page.Items[1].SourceImageIntakeId);
        Assert.Equal("IMG-1", page.Items[1].SourceReference);
        Assert.Null(page.Items[1].SourceUnidentifiedItemId);
        Assert.Equal(unidentifiedItemId, page.Items[2].SourceUnidentifiedItemId);
        Assert.Equal("U-1", page.Items[2].SourceReference);
        Assert.Null(page.Items[2].SourceImageIntakeId);
        Assert.Equal((3, 1, 1), (page.Total, page.Page, page.PageCount));
    }

    private static CaseHistoryEntry Note(string text) =>
        new(
            AddCaseNote.EventType,
            Guid.NewGuid().ToString("D"),
            nameof(ActorKind.Staff),
            DateTimeOffset.UnixEpoch,
            text,
            0,
            0)
        {
            EntryId = Guid.NewGuid()
        };
}
