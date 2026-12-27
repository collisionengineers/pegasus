using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Split images on the pictures of one e-mail: each chosen picture leaves with
/// every copy of it, and the e-mail stays whole with the original.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class EmailImageSplitTests
{
    private const string Mailbox = "instructions@collisionengineers.co.uk";
    private const string Sender = "sender@example.invalid";
    private const string Subject = "Synthetic photographs";

    private static readonly byte[] Front = MultiFormatFixture.Photograph(1);
    private static readonly byte[] Side = MultiFormatFixture.Photograph(2);
    private static readonly byte[] Below = MultiFormatFixture.Photograph(3);

    /// <summary>
    /// An e-mail with two attached pictures, one of them twice, and one in its
    /// text became a record. A picture inside a document stays. The new record
    /// takes the files, the message still opens every attachment, and nothing
    /// counts the split pictures as e-mails.
    /// </summary>
    [Fact]
    public async Task PicturesOfAnEmailBecomeARecordAndTheEmailStaysOneEmail()
    {
        using var factory = Factory("AB12CDE");
        var (emailId, messageId) = await ReceiveAsync(factory);
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IImageIntakeStore>();
        var split = services.GetRequiredService<SplitImageIntake>();
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        db.IntakeAssets.Add(new()
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = emailId,
            SourceLabel = "photos.eml, attachment 9: scan.pdf, page 1, image 1",
            FileName = "inside.jpg",
            MediaType = "image/jpeg",
            Kind = "embedded_image",
            Disposition = "embedded",
            ContentLength = 1,
            ContentHash = new string('D', 64),
            StorageKey = "synthetic-inside",
            PageNumber = 1
        });
        await db.SaveChangesAsync();

        var detail = Assert.IsType<ImageIntakeDetail>(await store.GetByOriginReceiptAsync(emailId, default));
        var images = (await store.ListImagesAsync(detail.Record.Id, default)).ToDictionary(image => image.FileName, image => image.AssetId!.Value);
        Assert.Equal(["below.jpg", "front.jpg", "inside.jpg", "side.jpg"], images.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { images["below.jpg"], images["front.jpg"], images["side.jpg"] }.Order(),
            ImageIntakeSplitRules.SplittableImages(detail, await store.ListImagesAsync(detail.Record.Id, default)).Order());

        var lease = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.Record.LifecycleVersion, Staff(), "email-split-lease"), default);
        var request = new SplitImageIntakeRequest(
            IntakeRecord.VehicleImages(detail.Record.Id), [images["below.jpg"], images["side.jpg"]],
            "XY34ZZZ", Staff(), "email-split", "Another car.")
        {
            ExpectedVersion = detail.Record.LifecycleVersion,
            EditLeaseToken = lease.Token
        };
        Assert.Equal(ImageIntakeSplitRules.NotOffered,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => split.ExecuteAsync(
                request with { OperationKey = "email-split-inside", AssetIds = [images["inside.jpg"]] }, default))).Message);

        var made = (await split.ExecuteAsync(request, default)).Record;
        Assert.True((await split.ExecuteAsync(request, default)).IsReplay);

        Assert.Equal(["front.jpg", "inside.jpg"],
            (await store.ListImagesAsync(detail.Record.Id, default)).Select(image => image.FileName));
        // The repeated picture shows once; both copies moved.
        var moved = await store.ListImagesAsync(made.Id, default);
        Assert.Equal([images["side.jpg"], images["below.jpg"]], moved.Select(image => image.AssetId!.Value));
        Assert.Equal(2, moved.Select(image => image.ReceiptId).Distinct().Count());
        Assert.DoesNotContain(emailId, moved.Select(image => image.ReceiptId));
        var sideHash = Convert.ToHexString(SHA256.HashData(Side));
        var sideReceiptId = moved[0].ReceiptId;
        var copies = await db.IntakeAssets.AsNoTracking().Where(asset => asset.ContentHash == sideHash).ToListAsync();
        Assert.Equal(2, copies.Count);
        Assert.All(copies, copy => Assert.Equal(sideReceiptId, copy.IntakeReceiptId));
        var movedIds = moved.Select(image => image.AssetId!.Value).ToArray();
        var readings = await db.ImageVrmSuggestions.AsNoTracking()
            .Where(reading => movedIds.Contains(reading.IntakeAssetId)).ToListAsync();
        Assert.NotEmpty(readings);
        Assert.DoesNotContain(emailId, readings.Select(reading => reading.IntakeReceiptId));

        // The new record stands on the first picture, which now has no tick.
        var custodyId = await db.ExternalWorkItems.AsNoTracking()
            .Where(item => item.ImageIntakeId == made.Id && item.Kind == ExternalWorkKinds.CreateImageCaseCustody)
            .Select(item => item.Id).SingleAsync();
        await services.GetRequiredService<IProcessQueuedCustody>().ExecuteAsync(custodyId, default);
        var madeDetail = Assert.IsType<ImageIntakeDetail>(await store.GetByOriginReceiptAsync(sideReceiptId, default));
        Assert.Equal(images["below.jpg"], Assert.Single(
            ImageIntakeSplitRules.SplittableImages(madeDetail, await store.ListImagesAsync(made.Id, default))));
        var cases = Path.Combine(factory.ArtifactDirectory, "custody", "cases");
        string[] Stored(Guid recordId) =>
            [.. Directory.GetDirectories(Path.Combine(cases, recordId.ToString("N"), "images")).Select(path => path[^32..])];
        Assert.Equal(movedIds.Select(id => id.ToString("N")).Order(StringComparer.Ordinal), Stored(made.Id).Order(StringComparer.Ordinal));
        Assert.Empty(Stored(detail.Record.Id).Intersect(movedIds.Select(id => id.ToString("N"))));

        // The message shows what the e-mail carried, each file where it is now.
        var message = Assert.IsType<RetainedMailDetail>(
            await services.GetRequiredService<IRetainedMailQueries>().GetAsync(messageId, CancellationToken.None));
        Assert.Equal(["front.jpg", "side.jpg", "side2.jpg"], message.Attachments.Select(file => file.FileName));
        Assert.All(message.Attachments, file => Assert.NotNull(file.IntakeAssetId));
        Assert.Equal([emailId, sideReceiptId, sideReceiptId], message.Attachments.Select(file => file.IntakeReceiptId!.Value));

        // One e-mail was received, whatever was split off it.
        Assert.Equal(emailId, Assert.Single((await services.GetRequiredService<IIntakeLogQueries>()
            .ListAsync(new(), 1, 50, default)).Items).ReceiptId);
        Assert.Equal(emailId, Assert.Single((await services.GetRequiredService<IIntakeReceiptQueries>()
            .ListByCursorAsync(null, null, 50, default)).Items).Id);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        Assert.Equal(new WorkCentreActivityFigure(Today: 1, ThisWeek: 1),
            (await services.GetRequiredService<IWorkCentreActivityQueries>().GetAsync(now.AddDays(-1), now.AddDays(-2), default)).EmailsReceived);
    }

    /// <summary>
    /// A split picture still opens from the e-mail's conversation at the receipt
    /// that holds it now, not the e-mail's own receipt.
    /// </summary>
    [Fact]
    public async Task ASplitPictureInTheMessageLinksToTheReceiptThatHoldsIt()
    {
        using var factory = Factory("AB12CDE");
        var (emailId, messageId) = await ReceiveAsync(factory);
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IImageIntakeStore>();
        var split = services.GetRequiredService<SplitImageIntake>();
        var detail = Assert.IsType<ImageIntakeDetail>(await store.GetByOriginReceiptAsync(emailId, default));
        var images = (await store.ListImagesAsync(detail.Record.Id, default))
            .ToDictionary(image => image.FileName, image => image.AssetId!.Value);
        var lease = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.Record.LifecycleVersion, Staff(), "email-split-address-lease"), default);
        var request = new SplitImageIntakeRequest(
            IntakeRecord.VehicleImages(detail.Record.Id), [images["below.jpg"], images["side.jpg"]],
            "XY34ZZZ", Staff(), "email-split-address", "Another car.")
        {
            ExpectedVersion = detail.Record.LifecycleVersion,
            EditLeaseToken = lease.Token
        };
        var made = (await split.ExecuteAsync(request, default)).Record;
        var side = (await store.ListImagesAsync(made.Id, default))
            .Single(image => image.AssetId == images["side.jpg"]);
        var sideReceiptId = side.ReceiptId;
        var sideAssetId = images["side.jpg"];
        Assert.NotEqual(emailId, sideReceiptId);

        var message = Assert.IsType<RetainedMailDetail>(
            await services.GetRequiredService<IRetainedMailQueries>().GetAsync(messageId, CancellationToken.None));
        var sideFile = message.Attachments.Single(file => file.FileName == "side.jpg");
        Assert.Equal(sideReceiptId, sideFile.IntakeReceiptId!.Value);
        Assert.Equal(sideAssetId, sideFile.IntakeAssetId!.Value);

        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var row = Regex.Matches(
                html,
                "<div class=\"mail-file\" data-mail-file>.*?</div>",
                RegexOptions.Singleline | RegexOptions.CultureInvariant)
            .Cast<Match>()
            .Select(match => match.Value)
            .Single(value => value.Contains("side.jpg", StringComparison.Ordinal));
        var address = $"/Received/{sideReceiptId:D}/Asset/{sideAssetId:D}";
        Assert.Contains($"href=\"{address}?inline=true\"", row, StringComparison.Ordinal);
        Assert.Contains($"data-download-href=\"{address}\"", row, StringComparison.Ordinal);
        Assert.Contains($"href=\"{address}\" download", row, StringComparison.Ordinal);
        Assert.DoesNotContain($"/Received/{emailId:D}/", row, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same e-mail as one open Unidentified item, which has no group: the
    /// page ticks each picture and one must stay. Re-evaluating the e-mail
    /// afterwards does not bring the split picture back, and the picture has no
    /// evaluation of its own to repeat.
    /// </summary>
    [Fact]
    public async Task ReadingTheEmailAgainDoesNotBringASplitPictureBack()
    {
        using var factory = Factory(registration: null);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (emailId, _) = await ReceiveAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var items = services.GetRequiredService<IUnidentifiedStore>();
        var split = services.GetRequiredService<SplitImageIntake>();
        var item = Assert.IsType<UnidentifiedItem>(await items.GetByOriginAsync(UnidentifiedOrigin.Receipt(emailId), default));
        var edit = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{item.Id:D}");
        Assert.Equal(3, Regex.Count(edit.Html, "class=\"gallery-tick\""));

        var pictures = InstructionEvidenceImages.Select((await receipts.GetAsync(emailId, default))!.AssetRecords);
        Assert.Equal(["front.jpg", "side.jpg", "below.jpg"], pictures.Select(picture => picture.FileName));
        var request = new SplitImageIntakeRequest(
            IntakeRecord.Unidentified(item.Id), [.. pictures.Select(picture => picture.Id)],
            "XY34ZZZ", Staff(), "email-item-all", "Another car.")
        {
            EditLeaseToken = edit.Token
        };
        Assert.Equal(ImageIntakeSplitRules.NothingLeft,
            (await Assert.ThrowsAsync<ArgumentException>(() => split.ExecuteAsync(request, default))).Message);
        var made = (await split.ExecuteAsync(
            request with { OperationKey = "email-item-one", AssetIds = [pictures[1].Id] }, default)).Record;

        var email = await receipts.GetAsync(emailId, default);
        await services.GetRequiredService<IReevaluateIntake>().ExecuteAsync(
            new(emailId, email!.Version, Staff(), "email-reevaluate", "Read it again."), default);
        var stagedId = await services.GetRequiredService<IIntakeWorkStore>().FindStagedReceiptIdForReceiptAsync(emailId, default);
        var (status, _) = await IntakeWebDriver.DrainStagedToTerminalAsync(services, stagedId!.Value);
        Assert.Equal(QueuedIntakeStatusKind.Complete, status.Status);

        var again = await receipts.GetAsync(emailId, default);
        Assert.True(again!.Version > email.Version);
        Assert.Equal(["front.jpg", "below.jpg"],
            InstructionEvidenceImages.Select(again.AssetRecords).Select(picture => picture.FileName));
        var splitOff = await receipts.GetAsync(made.Origin.ReceiptId, default);
        Assert.Equal(["side.jpg", "side2.jpg"],
            splitOff!.AssetRecords.OrderBy(asset => asset.Kind).Select(asset => asset.FileName));
        Assert.Equal(UnidentifiedState.Open, (await items.GetAsync(item.Id, default))!.State);
        await Assert.ThrowsAsync<IntakeNeverEvaluatedException>(() => services.GetRequiredService<IReevaluateIntake>()
            .ExecuteAsync(new(splitOff.Id, splitOff.Version, Staff(), "picture-reevaluate", "Read it again."), default));
    }

    /// <summary>
    /// A submitter chooses its own token. One shaped like a split picture's is
    /// still a received file: listed, logged and open to Re-evaluate.
    /// </summary>
    [Fact]
    public async Task ASubmittedTokenShapedLikeASplitPicturesIsStillAReceivedFile()
    {
        using var factory = Factory(registration: null);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receiptId = await AllocationTestData.SubmitAndProcessAsync(
            services,
            new IntakeSource(
                "front.jpg", "image/jpeg", Front, services.GetRequiredService<TimeProvider>().GetUtcNow(), "automation",
                new(IntakeSourceChannel.Automation, $"email-image-split-{Guid.NewGuid():D}-{Guid.NewGuid():N}")),
            "submit-prefixed-token");

        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        Assert.Equal(receiptId, Assert.Single((await receipts.ListByCursorAsync(null, null, 50, default)).Items).Id);
        var log = services.GetRequiredService<IIntakeLogQueries>();
        Assert.Equal(receiptId, Assert.Single((await log.ListAsync(new(), 1, 50, default)).Items).ReceiptId);
        Assert.True((await log.GetAsync(receiptId, default))!.Actions.CanReevaluate);
        var receipt = await receipts.GetAsync(receiptId, default);
        await services.GetRequiredService<IReevaluateIntake>().ExecuteAsync(
            new(receiptId, receipt!.Version, Staff(), "prefixed-reevaluate", "Read it again."), default);
        Assert.True((await receipts.GetAsync(receiptId, default))!.Version > receipt.Version);
    }

    private static IntakeWebApplicationFactory Factory(string? registration) =>
        new("Development", true, recognitionEngine: new FakeVrmRecognitionEngine(registration));

    private static ActionActor Staff() =>
        ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

    /// <summary>The e-mail as the poll keeps it and intake then reads it.</summary>
    private static async Task<(Guid ReceiptId, Guid MessageId)> ReceiveAsync(IntakeWebApplicationFactory factory)
    {
        (string Name, byte[] Content)[] attached = [("front.jpg", Front), ("side.jpg", Side), ("side2.jpg", Side)];
        var body = new Multipart("mixed") { new TextPart("plain") { Text = "Photographs attached and below." } };
        foreach (var (name, bytes) in attached)
        {
            body.Add(Picture(name, ContentDisposition.Attachment, bytes));
        }
        body.Add(Picture("below.jpg", ContentDisposition.Inline, Below));
        var mail = new MimeMessage { Subject = Subject, Body = body };
        mail.From.Add(MailboxAddress.Parse(Sender));
        mail.To.Add(MailboxAddress.Parse(Mailbox));
        using var output = new MemoryStream();
        await mail.WriteToAsync(output);
        var content = output.ToArray();

        var token = $"36:{TestMailboxId.From("instructions"):D}rfc:{Guid.NewGuid():N}";
        var received = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
            new(
                TestMailboxId.From("instructions"),
                Mailbox,
                "immutable-" + token,
                token,
                received,
                content.Length,
                Convert.ToHexString(SHA256.HashData(content)),
                new(
                    "inbox",
                    "conversation-" + token,
                    $"<{token}@example.invalid>",
                    [],
                    Sender,
                    "A Sender",
                    [Mailbox],
                    [],
                    [],
                    Subject,
                    "Photographs attached and below.",
                    [.. attached.Select(file => new RetainedMailboxAttachment(file.Name, "image/jpeg", file.Content.Length))],
                    IsRead: false),
                received),
            CancellationToken.None);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            factory.Services, "photos.eml", "message/rfc822", content, token);
        var messageId = await scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>()
            .FindIdByExternalReceiptTokenAsync(token, CancellationToken.None);
        return (receiptId, Assert.IsType<Guid>(messageId));
    }

    private static MimePart Picture(string name, string disposition, byte[] bytes) => new("image", "jpeg")
    {
        FileName = name,
        ContentDisposition = new ContentDisposition(disposition),
        ContentTransferEncoding = ContentEncoding.Base64,
        Content = new MimeContent(new MemoryStream(bytes))
    };
}
