using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Caching.Memory;
using MimeKit;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The retained-mail read model against the real migration: what the poll writes,
/// what the workspace reads back, and the paging the list depends on. The class
/// shares one database (<see cref="RetainedMailDatabase"/>), handed to each test
/// as the template left it; the tests that need services or an interceptor of
/// their own make a database of their own.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class RetainedMailPersistenceTests(RetainedMailDatabase shared)
    : IClassFixture<RetainedMailDatabase>
{
    private const string MailboxId = "instructions";
    private const string MailboxAddress = "instructions@collisionengineers.co.uk";

    private static readonly DateTimeOffset ReceivedAtUtc =
        new(2031, 7, 8, 9, 10, 0, TimeSpan.Zero);

    [Fact]
    public async Task LocalEmailDisplayUsesStructuredReplyToInsteadOfOtherAddressHeaders()
    {
        var display = await ReadDisplayAsync(message =>
        {
            message.From.Add(new MailboxAddress("From", "from@example.invalid"));
            message.Sender = new MailboxAddress("Transport", "transport@example.invalid");
            message.ReplyTo.Add(new MailboxAddress("Replies", "replies@example.invalid"));
            message.To.Add(new MailboxAddress("To", "to@example.invalid"));
            message.Cc.Add(new MailboxAddress("Copy", "copy@example.invalid"));
        });

        Assert.Equal(["replies@example.invalid"], display.ReplyToAddresses);
    }

    [Fact]
    public async Task LocalEmailDisplayUsesActualFromMailboxesOnlyWhenReplyToIsAbsent()
    {
        var display = await ReadDisplayAsync(message =>
        {
            message.From.Add(new MailboxAddress("First", "first@example.invalid"));
            message.From.Add(new MailboxAddress("Second", "second@example.invalid"));
            message.Sender = new MailboxAddress("Transport", "transport@example.invalid");
            message.To.Add(new MailboxAddress("To", "to@example.invalid"));
        });

        Assert.Equal(
            ["first@example.invalid", "second@example.invalid"],
            display.ReplyToAddresses);
    }

    [Fact]
    public async Task LocalEmailDisplayPreservesMultipleReplyToMailboxOrder()
    {
        var display = await ReadDisplayAsync(message =>
        {
            message.From.Add(new MailboxAddress("From", "from@example.invalid"));
            message.ReplyTo.Add(new MailboxAddress("First reply", "first-reply@example.invalid"));
            message.ReplyTo.Add(new MailboxAddress("Second reply", "second-reply@example.invalid"));
        });

        Assert.Equal(
            ["first-reply@example.invalid", "second-reply@example.invalid"],
            display.ReplyToAddresses);
    }

    [Fact]
    public async Task PresentButUnusableReplyToDoesNotFallBackToFrom()
    {
        var display = await ReadDisplayAsync(message =>
        {
            message.From.Add(new MailboxAddress("From", "from@example.invalid"));
            message.Headers.Add(HeaderId.ReplyTo, string.Empty);
        });

        Assert.Empty(display.ReplyToAddresses);
    }

    /// <summary>
    /// The exact messages a reply answers are read from its In-Reply-To and
    /// References headers, In-Reply-To first, in the canonical comparison form,
    /// de-duplicated, and an identity outside the storage bound is dropped
    /// rather than kept (D13; the retained reply-identity column). The header
    /// values arrive without angle brackets — MimeKit strips them — and that is
    /// the form retained.
    /// </summary>
    [Fact]
    public async Task LocalEmailDisplayKeepsTheCanonicalDistinctReplyChainIdentities()
    {
        var oversized = $"<{new string('x', MailboxMessageIdentity.MaximumCanonicalLength)}@example.invalid>";
        var display = await ReadDisplayAsync(message =>
        {
            message.Headers.Add(
                HeaderId.References,
                $"<first@example.invalid> <second@example.invalid> {oversized}");
            message.Headers.Add(HeaderId.InReplyTo, "<Second@Example.Invalid>");
        });

        Assert.Equal(
            ["SECOND@EXAMPLE.INVALID", "FIRST@EXAMPLE.INVALID"],
            display.InReplyToIdentities ?? []);
    }

    /// <summary>
    /// The first identity is the message answered directly, which for a forward
    /// is the message forwarded: where a client sent no In-Reply-To it is
    /// the last of References, not the root of the thread.
    /// </summary>
    [Fact]
    public async Task WithoutInReplyToTheLastReferenceIsTheFirstReplyIdentity()
    {
        var display = await ReadDisplayAsync(message => message.Headers.Add(
            HeaderId.References,
            "<root@example.invalid> <middle@example.invalid> <answered@example.invalid>"));

        Assert.Equal(
            ["ANSWERED@EXAMPLE.INVALID", "ROOT@EXAMPLE.INVALID", "MIDDLE@EXAMPLE.INVALID"],
            display.InReplyToIdentities ?? []);
    }

    [Fact]
    public async Task NamelessAttachmentsKeepTheirOccurrenceSoLaterAttachmentIdentityDoesNotShift()
    {
        var message = new MimeMessage();
        message.From.Add(MimeKit.MailboxAddress.Parse("sender@example.invalid"));
        message.To.Add(MimeKit.MailboxAddress.Parse(MailboxAddress));
        message.Subject = "Nameless attachment occurrence";
        message.MessageId = "<nameless@example.invalid>";

        var nameless = new MimePart("application", "octet-stream")
        {
            Content = new MimeContent(new MemoryStream([1, 2, 3])),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentTransferEncoding = ContentEncoding.Base64
        };
        var named = new MimePart("application", "octet-stream")
        {
            Content = new MimeContent(new MemoryStream([4, 5, 6])),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentTransferEncoding = ContentEncoding.Base64,
            FileName = "named.bin"
        };
        var attachedText = new TextPart("plain")
        {
            Text = "Attached notes",
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            FileName = "notes.txt"
        };
        var contentIdImage = new MimePart("image", "png")
        {
            Content = new MimeContent(new MemoryStream(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2nXQAAAAASUVORK5CYII="))),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentId = "attached-image@example.invalid",
            FileName = "attached.png"
        };
        var searchablePdf = new MimePart("application", "pdf")
        {
            Content = new MimeContent(new MemoryStream(AudatexEstimateFixture.Build())),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentTransferEncoding = ContentEncoding.Base64,
            FileName = "searchable.pdf"
        };
        message.Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "Body" },
            nameless,
            attachedText,
            contentIdImage,
            searchablePdf,
            named
        };

        await using var stream = new MemoryStream();
        await message.WriteToAsync(stream);
        var bytes = stream.ToArray();
        await using var displayStream = new MemoryStream(bytes);
        var display = await LocalEmailDisplayReader.ReadAsync(displayStream, CancellationToken.None);
        var canonical = await new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System)
            .ReadAsync(
                new(
                    "message.eml",
                    "message/rfc822",
                    bytes,
                    ReceivedAtUtc,
                    "test",
                    new(IntakeSourceChannel.Mailbox, "mailbox:test")),
                CancellationToken.None);

        Assert.Collection(
            Assert.IsAssignableFrom<IReadOnlyList<RetainedMailboxAttachment>>(display.Attachments),
            first => Assert.Equal("Unnamed attachment 1", first.FileName),
            second => Assert.Equal("notes.txt", second.FileName),
            third => Assert.Equal("attached.png", third.FileName),
            fourth => Assert.Equal("searchable.pdf", fourth.FileName),
            fifth => Assert.Equal("named.bin", fifth.FileName));
        Assert.Collection(
            canonical.AttachmentRecords,
            first => Assert.Equal(0, first.Ordinal),
            second =>
            {
                Assert.Equal(1, second.Ordinal);
                Assert.Equal("notes.txt", second.FileName);
            },
            third =>
            {
                Assert.Equal(2, third.Ordinal);
                Assert.Equal("attached.png", third.FileName);
            },
            fourth =>
            {
                Assert.Equal(3, fourth.Ordinal);
                Assert.Equal("searchable.pdf", fourth.FileName);
            },
            fifth =>
            {
                Assert.Equal(4, fifth.Ordinal);
                Assert.Equal("named.bin", fifth.FileName);
            });
        Assert.Contains(
            IntakeSearchProjection.Create(canonical, routeDecision: null),
            document => document.AttachmentOrdinal == 3 && document.IsSearchable);

        // The source reader parses the message once and reuses the attachment
        // decodes it made, so the root email carries exactly the lengths the
        // display reader measures on its own.
        Assert.Equal(display.Attachments, canonical.RootEmail!.Attachments);
        Assert.Equal(display.Body, canonical.RootEmail.BodyPlainText);
        Assert.Equal(display.ThreadIdentity, canonical.RootEmail.ThreadIdentity);
    }

    [Fact]
    public async Task TheDisplayViewOfAParsedMessageMatchesReadingItFromBytes()
    {
        var message = new MimeMessage();
        message.From.Add(MimeKit.MailboxAddress.Parse("sender@example.invalid"));
        message.To.Add(MimeKit.MailboxAddress.Parse(MailboxAddress));
        message.Subject = "Parse once";
        message.MessageId = "<parse-once@example.invalid>";
        var attachment = new MimePart("application", "octet-stream")
        {
            Content = new MimeContent(new MemoryStream([1, 2, 3, 4, 5])),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentTransferEncoding = ContentEncoding.Base64,
            FileName = "five.bin"
        };
        message.Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "Body" },
            attachment
        };
        await using var stream = new MemoryStream();
        await message.WriteToAsync(stream);
        stream.Position = 0;
        var parsed = await MimeMessage.LoadAsync(stream);

        var fromBytes = await LocalEmailDisplayReader.ReadAsync(
            new MemoryStream(stream.ToArray()), CancellationToken.None);
        var fromMessage = LocalEmailDisplayReader.Read(parsed);

        Assert.Equal(fromBytes.Subject, fromMessage.Subject);
        Assert.Equal(fromBytes.Body, fromMessage.Body);
        Assert.Equal(fromBytes.ThreadIdentity, fromMessage.ThreadIdentity);
        Assert.Equal(fromBytes.Attachments, fromMessage.Attachments);
        var five = Assert.Single(fromMessage.Attachments!);
        Assert.Equal(5L, five.ContentLength);

        // A length the caller already measured for a part is used as given.
        var part = Assert.Single(parsed.Attachments);
        var reused = LocalEmailDisplayReader.Read(
            parsed, new Dictionary<MimeEntity, long> { [part] = 99 });
        Assert.Equal(99L, Assert.Single(reused.Attachments!).ContentLength);
    }

    [Fact]
    public async Task ARetainedMessageRoundTripsThroughTheMigration()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);

        await RetainAsync(database, Message("message-1"));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var page = await queries.ListAsync(
            new(null, MailFolderScope.Inbox),
            1,
            25,
            CancellationToken.None);

        var summary = Assert.Single(page.Items);
        Assert.Equal(MailboxAddress, summary.MailboxAddress);
        Assert.Equal("A Sender", summary.SenderDisplayName);
        Assert.Equal("sender@example.invalid", summary.SenderAddress);
        Assert.Equal("An instruction", summary.Subject);
        Assert.Equal("Please inspect the vehicle.", summary.BodyExcerpt);
        Assert.False(summary.IsRead);
        Assert.Equal(1, summary.AttachmentCount);
        Assert.Null(summary.ProcessingOutcome);
        Assert.False(page.HasUnretainedHistory);

        var detail = Assert.IsType<RetainedMailDetail>(
            await queries.GetAsync(summary.Id, CancellationToken.None));
        Assert.Equal("message-1", detail.ImmutableMessageId);
        Assert.Equal("<message-1@example.invalid>", detail.InternetMessageId);
        Assert.Equal("conversation-1", detail.ConversationId);
        Assert.Equal(["intake@collisionengineers.co.uk"], detail.ToAddresses);
        Assert.Equal(["copied@collisionengineers.co.uk"], detail.CcAddresses);
        Assert.Equal(["reply@example.invalid"], detail.ReplyToAddresses);
        Assert.Equal("Please inspect the vehicle.", detail.BodyPlainText);
        var attachment = Assert.Single(detail.Attachments);
        Assert.Equal("estimate.pdf", attachment.FileName);
        Assert.Equal(2048, attachment.ContentLength);
    }

    /// <summary>
    /// The Inbox preview pane is drawn from the list row plus what the row does
    /// not carry: the attachments, the current classification decision and the
    /// folder scope. The preview read returns the same facts the full message
    /// read returns for them, without the thread, the recommendation or the
    /// latest move, and reads the message's own summary only when none is given.
    /// </summary>
    [Fact]
    public async Task ThePreviewReadCarriesWhatThePaneRendersAndTheFullReadWould()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message("message-preview"));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var row = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items);
        var detail = Assert.IsType<RetainedMailDetail>(
            await queries.GetAsync(row.Id, CancellationToken.None));

        var withRow = Assert.IsType<RetainedMailPreview>(
            await queries.GetPreviewAsync(row.Id, row, CancellationToken.None));
        var withoutRow = Assert.IsType<RetainedMailPreview>(
            await queries.GetPreviewAsync(row.Id, null, CancellationToken.None));

        // A row the caller holds is kept as it is.
        Assert.Same(row, withRow.Summary);
        // Without one the store reads the summary the pane renders.
        foreach (var summary in new[] { withoutRow.Summary, row })
        {
            Assert.Equal(detail.Summary.Id, summary.Id);
            Assert.Equal(detail.Summary.Subject, summary.Subject);
            Assert.Equal(detail.Summary.BodyExcerpt, summary.BodyExcerpt);
            Assert.Equal(detail.Summary.ReceivedAtUtc, summary.ReceivedAtUtc);
            Assert.Equal(detail.Summary.MailboxAddress, summary.MailboxAddress);
            Assert.Equal(detail.Summary.SenderDisplayName, summary.SenderDisplayName);
            Assert.Equal(detail.Summary.EffectiveSenderAddress, summary.EffectiveSenderAddress);
            Assert.Equal(detail.Summary.CaseReference, summary.CaseReference);
            Assert.Equal(detail.Summary.ProcessingOutcome, summary.ProcessingOutcome);
            Assert.Equal(detail.Summary.ClassificationVersion, summary.ClassificationVersion);
        }
        foreach (var preview in new[] { withRow, withoutRow })
        {
            Assert.Equal(
                detail.Attachments.Select(item => (item.FileName, item.MediaType, item.ContentLength)),
                preview.Attachments.Select(item => (item.FileName, item.MediaType, item.ContentLength)));
            Assert.Equal(detail.Folder, preview.Folder);
            Assert.Equal(detail.Classification?.Current, preview.Classification);
        }

        Assert.Null(await queries.GetPreviewAsync(Guid.NewGuid(), null, CancellationToken.None));
    }

    /// <summary>
    /// The stored excerpt fills its 400-character column and never overflows
    /// it: the ellipsis counts against the limit. One character over fails the
    /// insert, and the poll would stop on that message. A line of exactly the
    /// column's length is kept whole; with more after it, or one character
    /// longer, it is cut at a word boundary.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task TheStoredExcerptNeverOverflowsItsColumn(int pastTheColumn, bool moreFollows)
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var line = new string('x', 5 + pastTheColumn) + string.Concat(Enumerable.Repeat(" word", 79));
        Assert.Equal(EfRetainedMailboxMessageStore.StoredExcerptLength + pastTheColumn, line.Length);
        var body = moreFollows ? line + "\nMore follows." : line;
        var message = Message("long-excerpt", bodyPlainText: body);

        await RetainAsync(database, message);

        var stored = await database.ScalarAsync<string>(
            $"SELECT BodyExcerpt FROM RetainedMailboxMessages WHERE ImmutableMessageId = '{message.ImmutableMessageId}';");
        Assert.True(stored.Length <= EfRetainedMailboxMessageStore.StoredExcerptLength);
        if (pastTheColumn == 0 && !moreFollows)
        {
            Assert.Equal(line, stored);
            return;
        }

        Assert.EndsWith("…", stored, StringComparison.Ordinal);
        var kept = stored[..^1];
        Assert.StartsWith(kept, line, StringComparison.Ordinal);
        Assert.Equal(' ', line[kept.Length]);
    }

    [Fact]
    public async Task AttachmentProjectionUsesOrdinalAndSourceLabelForDuplicateFileNamesIncludingUnsearchableFiles()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("duplicate-attachments") with
        {
            Metadata = Message("duplicate-attachments").Metadata with
            {
                Attachments =
                [
                    new("evidence.pdf", "application/pdf", 11),
                    new("evidence.pdf", "application/pdf", 22)
                ]
            }
        };
        await RetainAsync(database, message);
        var firstAssetId = Guid.NewGuid();
        var secondAssetId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var receipt = Receipt(Guid.NewGuid(), message.ExternalReceiptToken);
            receipt.SourceChannel = "mailbox";
            // Custody has confirmed the first file in Box; the second is not held yet.
            var held = AttachmentAsset(firstAssetId, receipt.Id, "message, attachment 1", "evidence.pdf", 11, "A");
            held.ConfirmCustody("box-file-1", "box-version-1", "box-folder-1");
            receipt.Assets.AddRange(
            [
                held,
                AttachmentAsset(secondAssetId, receipt.Id, "message, attachment 2", "evidence.pdf", 22, "B")
            ]);
            receipt.SearchDocuments.AddRange(
            [
                SearchDocument(receipt, 0, "message, attachment 1", "evidence.pdf", null, 0),
                SearchDocument(receipt, 1, "message, attachment 2", "evidence.pdf", "Readable evidence.", 1)
            ]);
            context.IntakeReceipts.Add(receipt);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(await RetainedIdAsync(database, message), CancellationToken.None));

        Assert.Collection(
            detail.Attachments,
            first =>
            {
                Assert.Equal("evidence.pdf", first.FileName);
                Assert.False(first.IsSearchable);
                Assert.Equal(firstAssetId, first.IntakeAssetId);
                Assert.True(first.IsHeldInBox);
            },
            second =>
            {
                Assert.Equal("evidence.pdf", second.FileName);
                Assert.True(second.IsSearchable);
                Assert.Equal(secondAssetId, second.IntakeAssetId);
                Assert.False(second.IsHeldInBox);
            });
    }

    [Fact]
    public async Task AttachmentProjectionWithholdsTheAssetIdWhenTheSourceLabelIsMissingOrAmbiguous()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("unresolved-attachments") with
        {
            Metadata = Message("unresolved-attachments").Metadata with
            {
                Attachments =
                [
                    new("missing.pdf", "application/pdf", 11),
                    new("ambiguous.pdf", "application/pdf", 22)
                ]
            }
        };
        await RetainAsync(database, message);
        await using (var context = await database.CreateContextAsync())
        {
            var receipt = Receipt(Guid.NewGuid(), message.ExternalReceiptToken);
            receipt.SourceChannel = "mailbox";
            receipt.Assets.AddRange(
            [
                AttachmentAsset(Guid.NewGuid(), receipt.Id, "message, attachment 2", "ambiguous.pdf", 22, "A"),
                AttachmentAsset(Guid.NewGuid(), receipt.Id, "message, attachment 2", "ambiguous.pdf", 22, "B")
            ]);
            receipt.SearchDocuments.AddRange(
            [
                SearchDocument(receipt, 0, "message, attachment 1", "missing.pdf", null, 0),
                SearchDocument(receipt, 1, "message, attachment 2", "ambiguous.pdf", null, 1)
            ]);
            context.IntakeReceipts.Add(receipt);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(await RetainedIdAsync(database, message), CancellationToken.None));

        Assert.All(detail.Attachments, attachment => Assert.Null(attachment.IntakeAssetId));
    }

    [Fact]
    public async Task AttachmentProjectionRefusesAmbiguousOrdinalLabelsAndCaseInsensitiveAssetMatches()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("ambiguous-ordinal-labels") with
        {
            Metadata = Message("ambiguous-ordinal-labels").Metadata with
            {
                Attachments =
                [
                    new("ambiguous-label.pdf", "application/pdf", 11),
                    new("case-sensitive.pdf", "application/pdf", 22)
                ]
            }
        };
        await RetainAsync(database, message);
        await using (var context = await database.CreateContextAsync())
        {
            var receipt = Receipt(Guid.NewGuid(), message.ExternalReceiptToken);
            receipt.SourceChannel = "mailbox";
            receipt.Assets.AddRange(
            [
                AttachmentAsset(Guid.NewGuid(), receipt.Id, "message, attachment 1a", "ambiguous-label.pdf", 11, "A"),
                AttachmentAsset(Guid.NewGuid(), receipt.Id, "message, attachment 2", "case-sensitive.pdf", 22, "B")
            ]);
            receipt.SearchDocuments.AddRange(
            [
                SearchDocument(receipt, 0, "message, attachment 1a", "ambiguous-label.pdf", null, 0),
                SearchDocument(receipt, 1, "message, attachment 1b", "ambiguous-label.pdf", null, 0),
                SearchDocument(receipt, 2, "MESSAGE, ATTACHMENT 2", "case-sensitive.pdf", null, 1)
            ]);
            context.IntakeReceipts.Add(receipt);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(await RetainedIdAsync(database, message), CancellationToken.None));

        Assert.All(detail.Attachments, attachment => Assert.Null(attachment.IntakeAssetId));
    }

    /// <summary>
    /// The attachment-text read takes the one attachment's row, cut in SQL at
    /// one character past the caller's cap; the body row and the other
    /// attachments' text are not read (#1917).
    /// </summary>
    [Fact]
    public async Task AttachmentTextReadsOnlyTheAskedAttachmentsRowCutAtTheCap()
    {
        const string wordMediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        const string secondText = "Second attachment text.";
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("attachment-text") with
        {
            Metadata = Message("attachment-text").Metadata with
            {
                Attachments =
                [
                    new("first.pdf", "application/pdf", 11),
                    new("second.docx", wordMediaType, 22),
                    new("third.pdf", "application/pdf", 33)
                ]
            }
        };
        await RetainAsync(database, message);
        await using (var context = await database.CreateContextAsync())
        {
            var receipt = Receipt(Guid.NewGuid(), message.ExternalReceiptToken);
            receipt.SourceChannel = "mailbox";
            receipt.SearchDocuments.AddRange(
            [
                new IntakeSearchDocumentEntity
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receipt.Id,
                    IntakeReceipt = receipt,
                    Ordinal = 0,
                    SourceLabel = "message body",
                    Text = "The body text."
                },
                SearchDocument(receipt, 1, "message, attachment 1", "first.pdf", "First attachment text.", 0),
                SearchDocument(receipt, 2, "message, attachment 2", "second.docx", secondText, 1),
                SearchDocument(receipt, 3, "message, attachment 3", "third.pdf", "Third attachment text.", 2)
            ]);
            context.IntakeReceipts.Add(receipt);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var messageId = await RetainedIdAsync(database, message);
        var automation = ActionActor.Automation("pegasus-automation");
        var attachmentText = scope.ServiceProvider.GetRequiredService<GetRetainedMailAttachmentText>();

        Assert.Equal(
            new RetainedMailAttachmentTextRead(3, "second.docx", wordMediaType, "Second "),
            await scope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .ReadAttachmentTextAsync(messageId, 1, 6, CancellationToken.None));
        Assert.Equal(
            new RetainedMailAttachmentText(1, "second.docx", wordMediaType, "Second", true),
            await attachmentText.ExecuteAsync(automation, messageId, 1, 6));
        // Exactly the cap is the whole text, not truncated.
        Assert.Equal(
            new RetainedMailAttachmentText(1, "second.docx", wordMediaType, secondText, false),
            await attachmentText.ExecuteAsync(automation, messageId, 1, secondText.Length));
        Assert.Equal(
            "Third attachment text.",
            (await attachmentText.ExecuteAsync(automation, messageId, 2))?.Text);
        Assert.Null(await attachmentText.ExecuteAsync(automation, Guid.NewGuid(), 0));
    }

    /// <summary>
    /// For a scanned attachment the read also names the content hash of
    /// intake's copy of it, paired with the search document by their shared
    /// label as custody pairs them, so its OCR reading can be found.
    /// Another attachment's copy is never named.
    /// </summary>
    [Fact]
    public async Task AttachmentTextReadNamesTheHashOfIntakesCopyOfThatAttachment()
    {
        var scanHash = new string('A', 64);
        var otherHash = new string('B', 64);
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("attachment-scan") with
        {
            Metadata = Message("attachment-scan").Metadata with
            {
                Attachments =
                [
                    new("scan.pdf", "application/pdf", 11),
                    new("letter.pdf", "application/pdf", 22)
                ]
            }
        };
        await RetainAsync(database, message);
        await using (var context = await database.CreateContextAsync())
        {
            var receipt = Receipt(Guid.NewGuid(), message.ExternalReceiptToken);
            receipt.SourceChannel = "mailbox";
            receipt.SearchDocuments.AddRange(
            [
                SearchDocument(receipt, 1, "message, attachment 1: scan.pdf", "scan.pdf", null, 0),
                SearchDocument(receipt, 2, "message, attachment 2: letter.pdf", "letter.pdf", "A letter.", 1)
            ]);
            receipt.Assets.AddRange(
            [
                AttachmentAsset(Guid.NewGuid(), receipt.Id, "message, attachment 1: scan.pdf", "scan.pdf", 11, "A"),
                AttachmentAsset(Guid.NewGuid(), receipt.Id, "message, attachment 2: letter.pdf", "letter.pdf", 22, "B")
            ]);
            context.IntakeReceipts.Add(receipt);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var messageId = await RetainedIdAsync(database, message);
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();

        Assert.Equal(
            new RetainedMailAttachmentTextRead(2, "scan.pdf", "application/pdf", null, scanHash),
            await queries.ReadAttachmentTextAsync(messageId, 0, 100, CancellationToken.None));
        Assert.Equal(
            otherHash,
            (await queries.ReadAttachmentTextAsync(messageId, 1, 100, CancellationToken.None))?.SourceSha256);
        // No OCR reading is held for the scan, so it has no text yet.
        Assert.Equal(
            new RetainedMailAttachmentText(0, "scan.pdf", "application/pdf", null, false),
            await scope.ServiceProvider.GetRequiredService<GetRetainedMailAttachmentText>()
                .ExecuteAsync(ActionActor.Automation("pegasus-automation"), messageId, 0));
    }

    [Fact]
    public async Task OriginMailboxReceiptResolvesItsExactRetainedMessage()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("origin-query");
        await RetainAsync(database, message);
        var receipt = await StoreClassifiedReceiptAsync(
            database,
            message,
            MailClassificationResult.Unclassified([], "Fixture.", "test", 1));

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetByOriginReceiptAsync(receipt.Id, CancellationToken.None));

        Assert.Equal("origin-query", detail.ImmutableMessageId);
        Assert.Equal(
            await database.ScalarAsync<Guid>(
                "SELECT Id FROM RetainedMailboxMessages WHERE ImmutableMessageId = 'origin-query';"),
            detail.Summary.Id);
    }

    [Fact]
    public async Task OriginReceiptLookupReturnsNullOutsideTheExactMailboxMapping()
    {
        var database = await shared.FreshAsync();
        var nonMailboxId = Guid.NewGuid();
        var missingTokenId = Guid.NewGuid();
        var unretainedId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var missingToken = Receipt(missingTokenId, "");
            missingToken.SourceChannel = "mailbox";
            var unretained = Receipt(unretainedId, "origin:unretained");
            unretained.SourceChannel = "mailbox";
            context.IntakeReceipts.AddRange(
                Receipt(nonMailboxId, "origin:non-mailbox"),
                missingToken,
                unretained);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        Assert.Null(await queries.GetByOriginReceiptAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Null(await queries.GetByOriginReceiptAsync(nonMailboxId, CancellationToken.None));
        Assert.Null(await queries.GetByOriginReceiptAsync(missingTokenId, CancellationToken.None));
        Assert.Null(await queries.GetByOriginReceiptAsync(unretainedId, CancellationToken.None));
    }

    [Fact]
    public async Task OriginReceiptLookupRefusesAnAmbiguousRetainedToken()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var first = Message("ambiguous-origin");
        var second = Message("ambiguous-origin-copy") with
        {
            ExternalReceiptToken = first.ExternalReceiptToken
        };
        await RetainAsync(database, first);
        await RetainAsync(database, second);
        var receipt = await StoreClassifiedReceiptAsync(
            database,
            first,
            MailClassificationResult.Unclassified([], "Fixture.", "test", 1));

        await using var scope = database.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetByOriginReceiptAsync(receipt.Id, CancellationToken.None));
    }

    [Fact]
    public async Task MissingStoredReplyToMetadataRemainsUnavailable()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message("message-without-reply-metadata"));

        await using (var context = await database.CreateContextAsync())
        {
            await context.RetainedMailboxMessages.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ReplyToAddressesJson, (string?)null));
        }

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(
                await database.ScalarAsync<Guid>(
                    "SELECT Id FROM RetainedMailboxMessages WHERE ImmutableMessageId = 'message-without-reply-metadata';"),
                CancellationToken.None));

        Assert.Null(detail.ReplyToAddresses);
    }

    /// <summary>
    /// All lists every message not dismissed, No Case Found mail included;
    /// No Case Found lists the unlinked mail.
    /// </summary>
    [Fact]
    public async Task AllListsEveryMessageAndNoCaseFoundListsUnlinkedMail()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var instruction = Message("all-instruction", subject: "Instruction");
        var triage = Message("all-triage", subject: "Triage");
        var undecided = Message("all-undecided", subject: "Undecided");
        var correspondence = Message("ncf-correspondence", subject: "Correspondence");
        var cancellation = Message("ncf-cancellation", subject: "Cancellation");
        await RetainAsync(database, instruction);
        await StoreClassifiedReceiptAsync(
            database, instruction, MailClassificationResult.Classified(
                MailCategory.NewInstruction, [], "fixture", "test", 1));
        await RetainAsync(database, triage);
        await StoreClassifiedReceiptAsync(
            database, triage, MailClassificationResult.Classified(
                MailCategory.TriageRequest, [], "fixture", "test", 1));
        await RetainAsync(database, undecided);
        await RetainAsync(database, correspondence);
        await StoreClassifiedReceiptAsync(
            database, correspondence, MailClassificationResult.Unclassified([], "fixture", "test", 1));
        await RetainAsync(database, cancellation);
        await StoreClassifiedReceiptAsync(
            database, cancellation, MailClassificationResult.Classified(
                MailCategory.Cancellation, [], "fixture", "test", 1));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var all = (await queries.ListAsync(
            new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items;
        Assert.Equal(
            ["Cancellation", "Correspondence", "Instruction", "Triage", "Undecided"],
            all.Select(item => item.Subject).Order(StringComparer.Ordinal));

        var noCaseFound = (await queries.ListAsync(
            new(null, MailFolderScope.Inbox, NoCaseFound: true),
            1,
            25,
            CancellationToken.None)).Items;
        Assert.Equal(
            ["Cancellation", "Correspondence", "Instruction", "Triage"],
            noCaseFound.Select(item => item.Subject).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A Pre-Pegasus case leaves No Case Found the moment it is set and is
    /// listed in All; correcting it back to correspondence returns it.
    /// The SQL proof of the scope clauses.
    /// </summary>
    [Fact]
    public async Task APrePegasusCaseCorrectionLeavesNoCaseFoundAndListsInAllAndCorrectingBackReturnsIt()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var correspondence = MailClassificationResult.Unclassified([], "fixture", "test", 1);
        var prePegasus = MailClassificationResult.Classified(
            MailCategory.PrePegasusCase, [], "fixture", "test", 1);
        var legacy = Message("legacy", subject: "Legacy chase");
        await RetainAsync(database, legacy);
        await StoreClassifiedReceiptAsync(database, legacy, correspondence);
        var instruction = Message("legacy-instruction", subject: "Instruction");
        await RetainAsync(database, instruction);
        await StoreClassifiedReceiptAsync(
            database, instruction, MailClassificationResult.Classified(
                MailCategory.NewInstruction, [], "fixture", "test", 1));
        var undecided = Message("legacy-undecided", subject: "Undecided");
        await RetainAsync(database, undecided);

        var all = new MailWorkspaceScope(null, MailFolderScope.Inbox);
        var noCaseFound = new MailWorkspaceScope(null, MailFolderScope.Inbox, NoCaseFound: true);
        Guid messageId;
        await using (var scope = database.CreateAsyncScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
            messageId = (await queries.ListAsync(noCaseFound, 1, 25, CancellationToken.None))
                .Items.Single(item => item.Subject == "Legacy chase").Id;
            Assert.Contains(
                (await queries.ListAsync(all, 1, 25, CancellationToken.None)).Items,
                item => item.Subject == "Legacy chase");
            await scope.ServiceProvider
                .GetRequiredService<IRetainedMailClassificationStore>()
                .AppendCorrectionAsync(
                    messageId,
                    1,
                    correspondence,
                    prePegasus,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                    "Pre-Pegasus case.",
                    ReceivedAtUtc.AddMinutes(20),
                    CancellationToken.None);
        }

        await using (var scope = database.CreateAsyncScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
            var waiting = (await queries.ListAsync(noCaseFound, 1, 25, CancellationToken.None)).Items;
            var listed = (await queries.ListAsync(all, 1, 25, CancellationToken.None)).Items;
            Assert.DoesNotContain(waiting, item => item.Subject == "Legacy chase");
            Assert.Contains(listed, item => item.Subject == "Legacy chase");
            // The controls keep their places: an unlinked New instruction is
            // in both scopes, an undecided receipt is in All.
            Assert.Contains(waiting, item => item.Subject == "Instruction");
            Assert.Contains(listed, item => item.Subject == "Instruction");
            Assert.Contains(listed, item => item.Subject == "Undecided");
            await scope.ServiceProvider
                .GetRequiredService<IRetainedMailClassificationStore>()
                .AppendCorrectionAsync(
                    messageId,
                    2,
                    prePegasus,
                    correspondence,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                    "Correspondence after all.",
                    ReceivedAtUtc.AddMinutes(30),
                    CancellationToken.None);
        }

        await using var last = database.CreateAsyncScope();
        var retained = last.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        Assert.Contains(
            (await retained.ListAsync(noCaseFound, 1, 25, CancellationToken.None)).Items,
            item => item.Subject == "Legacy chase");
        Assert.Contains(
            (await retained.ListAsync(all, 1, 25, CancellationToken.None)).Items,
            item => item.Subject == "Legacy chase");
    }

    [Fact]
    public async Task PrincipalFilterAndSummaryProjectionAreReadInOneBatch()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var qdos = Message("principal-qdos", subject: "Qdos mail");
        var other = Message("principal-other", subject: "Other mail");
        await RetainAsync(database, qdos);
        await RetainAsync(database, other);
        var qdosReceipt = await StoreClassifiedReceiptAsync(
            database,
            qdos,
            MailClassificationResult.Classified(MailCategory.NewInstruction, [], "fixture", "test", 1));
        await StoreClassifiedReceiptAsync(
            database,
            other,
            MailClassificationResult.Classified(MailCategory.NewInstruction, [], "fixture", "test", 1));
        var (caseId, _) = await SeedQueryCasesAsync(database);
        var queryId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var receipts = await context.IntakeReceipts
                .Where(item => item.Id == qdosReceipt.Id
                    || item.ExternalReceiptToken == other.ExternalReceiptToken)
                .ToListAsync();
            foreach (var receipt in receipts)
            {
                var code = receipt.Id == qdosReceipt.Id ? "QDOS" : "OTHER";
                context.Set<IntakeMailRouteDecisionEntity>().Add(new()
                {
                    IntakeReceiptId = receipt.Id,
                    Disposition = "Accepted",
                    PrincipalCode = code,
                    PredicatesJson = "[]",
                    Reason = "Fixture route.",
                    PolicyKey = "fixture",
                    PolicyVersion = 1,
                    TransportIdentitiesJson = "[]",
                    OriginalIdentitiesJson = "[]"
                });
                context.IntakeSearchDocuments.Add(new()
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receipt.Id,
                    Ordinal = 0,
                    SourceLabel = "message body",
                    Text = "Both messages say nearside."
                });
            }

            var linked = receipts.Single(item => item.Id == qdosReceipt.Id);
            AddAssociation(context, linked, caseId, true);
            context.Set<InstructionDraftEntity>().Add(new()
            {
                IntakeReceiptId = linked.Id,
                VehicleRegistration = "AB12CDE"
            });
            context.CaseQueries.Add(new()
            {
                Id = queryId,
                CaseId = caseId,
                Source = "Mail",
                IntakeReceiptId = linked.Id,
                CategoryType = nameof(Pegasus.Core.Workflow.CaseQueryCategoryType.ClientQuery),
                Category = nameof(Pegasus.Core.Workflow.CaseQueryCategory.Pav),
                RaisedAtUtc = ReceivedAtUtc,
                RaisedByKind = "SystemWorker",
                RaisedBySubjectId = "system-worker:query-criteria",
                RaisedOperationKey = "projection-query"
            });
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var filtered = await queries.ListAsync(
            new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS"),
            1,
            25,
            CancellationToken.None);
        var summary = Assert.Single(filtered.Items);
        Assert.Equal("Qdos mail", summary.Subject);
        Assert.Equal("QDOS", summary.PrincipalCode);
        Assert.Equal("AB12CDE", summary.VehicleSummary);
        Assert.Equal(CaseType.Inspection, summary.CaseType);
        Assert.Equal(queryId, summary.Query?.Id);
        Assert.True(summary.Query?.IsOpen);

        // A search narrows to the Principal too, in the list and in the counts,
        // whether the matches were read for that Principal or for every one.
        var found = await queries.FindSearchMatchesAsync("nearside", "QDOS", CancellationToken.None);
        Assert.Equal(summary.Id, Assert.Single(found.Hits).MessageId);
        var everyPrincipal = await queries.FindSearchMatchesAsync("nearside", null, CancellationToken.None);
        Assert.Equal(2, everyPrincipal.Hits.Count);
        var searched = new MailWorkspaceScope(null, MailFolderScope.Inbox, "nearside", "QDOS");
        foreach (var searchScope in new[]
            {
                searched,
                searched with { SearchMatches = found },
                searched with { SearchMatches = everyPrincipal }
            })
        {
            Assert.Equal(summary.Id, Assert.Single(
                (await queries.ListAsync(searchScope, 1, 25, CancellationToken.None)).Items).Id);
        }
        var counts = await queries.CountManyAsync(
            [searched, searched with { PrincipalCode = null }, searched with { PrincipalCode = "OTHER" }],
            CancellationToken.None);
        Assert.Equal("1,2,1", string.Join(',', counts));
    }

    [Fact]
    public async Task PrincipalSearchIncludesSentTextWhenItsReceiptIsAttributed()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("principal-sent", bodyPlainText: "Sent horizon text") with { Folder = MailFolderScope.Sent };
        await RetainAsync(database, message);
        await StoreClassifiedReceiptAsync(database, message, MailClassificationResult.Unclassified([], "fixture", "test", 1));
        await using (var context = await database.CreateContextAsync())
        {
            var receipt = await context.IntakeReceipts.SingleAsync(item => item.ExternalReceiptToken == message.ExternalReceiptToken);
            context.Set<IntakeMailRouteDecisionEntity>().Add(new()
            {
                IntakeReceiptId = receipt.Id,
                Disposition = "Accepted",
                PrincipalCode = "QDOS",
                PredicatesJson = "[]",
                Reason = "Fixture route.",
                PolicyKey = "fixture",
                PolicyVersion = 1,
                TransportIdentitiesJson = "[]",
                OriginalIdentitiesJson = "[]"
            });
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var found = await queries.FindSearchMatchesAsync("horizon", "QDOS", CancellationToken.None);
        Assert.Null(Assert.Single(found.Hits).Kind);
        var sent = await queries.ListAsync(
            new(null, MailFolderScope.Sent, "horizon", "QDOS") { SearchMatches = found },
            1, 25, CancellationToken.None);
        Assert.Single(sent.Items);
        Assert.Empty((await queries.ListAsync(
            new(null, MailFolderScope.Sent, "horizon", "NO-SUCH"),
            1, 25, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task PrincipalSearchAndScopeCountsCoverEveryAttributionPathAndNoCaseFound()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (caseId, otherCaseId) = await SeedQueryCasesAsync(database);

        var routeQdos = Message("attr-route", subject: "Route");
        var activeQdos = Message("attr-active", subject: "Active");
        var acceptedQdos = Message("attr-accepted", subject: "Accepted");
        var allocationQdos = Message("attr-allocation", subject: "Allocation");
        var triageQdos = Message("attr-triage", subject: "Triage");
        var prePegasusQdos = Message("attr-pre-pegasus", subject: "Pre-Pegasus");
        var dismissedQdos = Message("attr-dismissed", subject: "Dismissed");
        var reversedQdos = Message("attr-reversed", subject: "Reversed");
        var supersededAlloc = Message("attr-superseded", subject: "Superseded");
        var otherOnly = Message("attr-other", subject: "Other");

        var allMessages = new[]
        {
            routeQdos, activeQdos, acceptedQdos, allocationQdos, triageQdos,
            prePegasusQdos, dismissedQdos, reversedQdos, supersededAlloc, otherOnly
        };
        foreach (var message in allMessages)
        {
            await RetainAsync(database, message);
            var classification = message == prePegasusQdos
                ? MailClassificationResult.Classified(MailCategory.PrePegasusCase, [], "fixture", "test", 1)
                : MailClassificationResult.Unclassified([], "fixture", "test", 1);
            await StoreClassifiedReceiptAsync(database, message, classification);
        }

        await using (var context = await database.CreateContextAsync())
        {
            var receiptByToken = await context.IntakeReceipts
                .ToDictionaryAsync(item => item.ExternalReceiptToken, StringComparer.Ordinal);
            foreach (var message in allMessages)
            {
                context.IntakeSearchDocuments.Add(new()
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptByToken[message.ExternalReceiptToken].Id,
                    Ordinal = 0,
                    SourceLabel = "message body",
                    Text = "Every message mentions horizon."
                });
            }

            static IntakeMailRouteDecisionEntity RouteDecision(Guid receiptId, string code) => new()
            {
                IntakeReceiptId = receiptId,
                Disposition = "Accepted",
                PrincipalCode = code,
                PredicatesJson = "[]",
                Reason = "Fixture route.",
                PolicyKey = "fixture",
                PolicyVersion = 1,
                TransportIdentitiesJson = "[]",
                OriginalIdentitiesJson = "[]"
            };

            // Path 1: Mail route decision (also covers Pre-Pegasus and Dismissed exclusions).
            context.Set<IntakeMailRouteDecisionEntity>().AddRange(
                RouteDecision(receiptByToken[routeQdos.ExternalReceiptToken].Id, "QDOS"),
                RouteDecision(receiptByToken[prePegasusQdos.ExternalReceiptToken].Id, "QDOS"),
                RouteDecision(receiptByToken[dismissedQdos.ExternalReceiptToken].Id, "QDOS"),
                RouteDecision(receiptByToken[otherOnly.ExternalReceiptToken].Id, "OTHER"));

            var dismissedEntity = await context.RetainedMailboxMessages
                .SingleAsync(item => item.ImmutableMessageId == dismissedQdos.ImmutableMessageId);
            dismissedEntity.DismissedAtUtc = ReceivedAtUtc.AddMinutes(1);
            dismissedEntity.DismissedBySubjectId = "fixture-staff";

            // Path 2: Active manual association.
            AddAssociation(context, receiptByToken[activeQdos.ExternalReceiptToken], caseId, true);

            // Path 3: Accepted CaseIntakeLinks row with no manual association.
            var acceptedWorkId = Guid.NewGuid();
            context.ExternalWorkItems.Add(new()
            {
                Id = acceptedWorkId,
                CaseId = caseId,
                Kind = "create_case_custody",
                OperationKey = "attr-accepted-custody",
                State = "completed",
                AttemptCount = 1,
                DueAtUtc = ReceivedAtUtc
            });
            context.CaseIntakeLinks.Add(new()
            {
                IntakeReceiptId = receiptByToken[acceptedQdos.ExternalReceiptToken].Id,
                CaseId = caseId,
                CustodyWorkId = acceptedWorkId,
                LinkedAtUtc = ReceivedAtUtc,
                ActorKind = "Staff",
                ActorSubjectId = Guid.NewGuid().ToString("D"),
                ActorRolesJson = "[]",
                Reason = "Attribution test.",
                OperationKey = "attr-accepted-link"
            });

            // Reversed manual association suppresses both CaseIntakeLinks and IntakeAllocationAttempts.
            var reversedReceipt = receiptByToken[reversedQdos.ExternalReceiptToken];
            AddAssociation(context, reversedReceipt, otherCaseId, false);
            var reversedWorkId = Guid.NewGuid();
            context.ExternalWorkItems.Add(new()
            {
                Id = reversedWorkId,
                CaseId = otherCaseId,
                Kind = "create_case_custody",
                OperationKey = "attr-reversed-custody",
                State = "completed",
                AttemptCount = 1,
                DueAtUtc = ReceivedAtUtc
            });
            context.CaseIntakeLinks.Add(new()
            {
                IntakeReceiptId = reversedReceipt.Id,
                CaseId = otherCaseId,
                CustodyWorkId = reversedWorkId,
                LinkedAtUtc = ReceivedAtUtc,
                ActorKind = "Staff",
                ActorSubjectId = Guid.NewGuid().ToString("D"),
                ActorRolesJson = "[]",
                Reason = "Attribution test reversed.",
                OperationKey = "attr-reversed-link"
            });

            // Path 5: Triage origin.
            var triageReceipt = receiptByToken[triageQdos.ExternalReceiptToken];
            var principal = await SeededPrincipals.QdosAsync(context);
            var triageCaseId = Guid.NewGuid();
            var triageCase = Case(triageCaseId, principal.Id, principal.SequenceLineageId, triageReceipt.Id, 3);
            triageCase.Type = CaseTypeCodes.Triage;
            triageCase.InitialState = null;
            triageCase.Reference = "t.QDOS31003";
            context.AddRange(
                triageCase,
                new TriageEntity
                {
                    CaseId = triageCaseId,
                    OriginReceiptId = triageReceipt.Id,
                    SourceChannel = triageReceipt.SourceChannel,
                    ExternalReceiptToken = triageReceipt.ExternalReceiptToken,
                    SourceHash = triageReceipt.SourceHash,
                    EvaluationRevisionId = Guid.NewGuid(),
                    NormalizedVehicleRegistration = "CD34EFG",
                    State = "open",
                    CreatedAtUtc = ReceivedAtUtc,
                    CreationOperationKey = "attr-triage",
                    Version = 0,
                    ConcurrencyToken = Guid.NewGuid()
                });
            await context.SaveChangesAsync();

            // Path 4: Latest allocation attempt (attempt 2 wins over attempt 1).
            var allocationReceiptId = receiptByToken[allocationQdos.ExternalReceiptToken].Id;
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc) VALUES ({Guid.NewGuid()}, {allocationReceiptId}, {1L}, {"automatic"}, {"failed"}, {0L}, {"inspection"}, {"QDOS"}, {false}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"attr-alloc-1"}, {new string('A', 64)}, {"Earlier failed attempt."}, {ReceivedAtUtc}, {ReceivedAtUtc})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {allocationReceiptId}, {2L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"attr-alloc-2"}, {new string('B', 64)}, {"Latest succeeded attempt."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS31001"})");

            // Superseded allocation attempt (latest attempt has no CaseId, so not attributed and No Case Found).
            var supersededReceiptId = receiptByToken[supersededAlloc.ExternalReceiptToken].Id;
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {supersededReceiptId}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"attr-sup-1"}, {new string('C', 64)}, {"Superseded attempt."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS31001"})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc) VALUES ({Guid.NewGuid()}, {supersededReceiptId}, {2L}, {"automatic"}, {"failed"}, {0L}, {"inspection"}, {"QDOS"}, {false}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"attr-sup-2"}, {new string('D', 64)}, {"Latest attempt without Case."}, {ReceivedAtUtc}, {ReceivedAtUtc})");

            // Allocation attempt on the reversed receipt is suppressed by the inactive manual association.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {reversedReceipt.Id}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"attr-rev-alloc"}, {new string('E', 64)}, {"Reversed allocation."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {otherCaseId}, {"QDOS31002"})");
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();

        // 1. Search matches for QDOS, unfiltered, and unknown Principal.
        var foundQdos = await queries.FindSearchMatchesAsync("horizon", "QDOS", CancellationToken.None);
        Assert.Equal(7, foundQdos.Hits.Count);
        var everyPrincipal = await queries.FindSearchMatchesAsync("horizon", null, CancellationToken.None);
        Assert.Equal(10, everyPrincipal.Hits.Count);
        var emptyPrincipal = await queries.FindSearchMatchesAsync("horizon", "NO-SUCH", CancellationToken.None);
        Assert.Empty(emptyPrincipal.Hits);

        // 2. Composed no-search lists for Principal, No Case Found, combined, and empty Principal.
        var qdosList = await queries.ListAsync(
            new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS"), 1, 25, CancellationToken.None);
        Assert.Equal(
            ["Accepted", "Active", "Allocation", "Pre-Pegasus", "Route", "Triage"],
            qdosList.Items.Select(item => item.Subject).Order(StringComparer.Ordinal));

        var qdosNoCase = await queries.ListAsync(
            new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS", NoCaseFound: true), 1, 25, CancellationToken.None);
        Assert.Equal("Route", Assert.Single(qdosNoCase.Items).Subject);

        var allNoCase = await queries.ListAsync(
            new(null, MailFolderScope.Inbox, NoCaseFound: true), 1, 25, CancellationToken.None);
        Assert.Equal(
            ["Other", "Reversed", "Route", "Superseded"],
            allNoCase.Items.Select(item => item.Subject).Order(StringComparer.Ordinal));

        var noSuchList = await queries.ListAsync(
            new(null, MailFolderScope.Inbox, PrincipalCode: "NO-SUCH"), 1, 25, CancellationToken.None);
        Assert.Empty(noSuchList.Items);
        Assert.Equal(0, noSuchList.TotalCount);

        var cursorQdosNoCase = await queries.ListByCursorAsync(
            new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS", NoCaseFound: true), null, null, 25, CancellationToken.None);
        Assert.Equal("Route", Assert.Single(cursorQdosNoCase.Items).Subject);

        var cursorEmptySearch = await queries.ListByCursorAsync(
            new(null, MailFolderScope.Inbox, SearchTerm: "horizon", PrincipalCode: "NO-SUCH") { SearchMatches = emptyPrincipal },
            null, null, 25, CancellationToken.None);
        Assert.Empty(cursorEmptySearch.Items);

        // 3. Single-scan Inbox scope rail counts (All, No Case Found, Dismissed):
        //    no search, Principal search (fresh, pre-read, unfiltered-pre-read), unknown Principal, and unfiltered.
        static MailWorkspaceScope[] Rail(string? search, string? principal, RetainedMailSearchMatches? matches = null) =>
        [
            new(null, MailFolderScope.Inbox, search, principal) { SearchMatches = matches },
            new(null, MailFolderScope.Inbox, search, principal, NoCaseFound: true) { SearchMatches = matches },
            new(null, MailFolderScope.Inbox, search, principal, DismissedOnly: true) { SearchMatches = matches }
        ];

        Assert.Equal([6, 1, 1], await queries.CountManyAsync(Rail(null, "QDOS"), CancellationToken.None));
        Assert.Equal([6, 1, 1], await queries.CountManyAsync(Rail("horizon", "QDOS"), CancellationToken.None));
        Assert.Equal([6, 1, 1], await queries.CountManyAsync(Rail("horizon", "QDOS", foundQdos), CancellationToken.None));
        Assert.Equal([6, 1, 1], await queries.CountManyAsync(Rail("horizon", "QDOS", everyPrincipal), CancellationToken.None));
        Assert.Equal([0, 0, 0], await queries.CountManyAsync(Rail("horizon", "NO-SUCH", emptyPrincipal), CancellationToken.None));
        Assert.Equal([9, 4, 1], await queries.CountManyAsync(Rail("horizon", null, everyPrincipal), CancellationToken.None));
        Assert.Equal([9, 4, 1], await queries.CountManyAsync(Rail(null, null), CancellationToken.None));
        Assert.Equal([6, 1, 0], await queries.CountManyAsync(
            [new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS"),
             new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS", NoCaseFound: true),
             new(null, MailFolderScope.Sent, PrincipalCode: "QDOS")], CancellationToken.None));
        Assert.Equal([6, 1, 0], await queries.CountManyAsync(
            [new(null, MailFolderScope.Inbox, "horizon", "QDOS") { SearchMatches = foundQdos },
             new(null, MailFolderScope.Inbox, "horizon", "QDOS", NoCaseFound: true) { SearchMatches = foundQdos },
             new(null, MailFolderScope.Sent, "horizon", "QDOS") { SearchMatches = foundQdos }], CancellationToken.None));
    }

    [Fact]
    public async Task PrincipalAttributionHonoursActiveAssociationWhenOtherPathsNameAnotherCase()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (qdosCaseId, _) = await SeedQueryCasesAsync(database);
        var allocated = Message("attr-other-active-allocation", subject: "Allocation still stands");
        var accepted = Message("attr-other-active-link", subject: "Accepted link suppressed");
        foreach (var message in new[] { allocated, accepted })
        {
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(database, message, MailClassificationResult.Unclassified([], "fixture", "test", 1));
        }

        await using (var context = await database.CreateContextAsync())
        {
            var principalId = Guid.NewGuid();
            var organizationId = Guid.NewGuid();
            var lineageId = Guid.NewGuid();
            var originId = Guid.NewGuid();
            var otherCaseId = Guid.NewGuid();
            var otherCase = Case(otherCaseId, principalId, lineageId, originId, 4);
            otherCase.Reference = "OTHER31004";
            context.AddRange(
                new OrganizationEntity { Id = organizationId, Name = "Other principal", Role = "principal", Version = 0 },
                new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = ReceivedAtUtc },
                new PrincipalEntity { Id = principalId, OrganizationId = organizationId, SequenceLineageId = lineageId, Code = "OTHER", IsActive = true, Version = 0 },
                Receipt(originId, "origin:attr-other"), otherCase);
            var receipts = await context.IntakeReceipts.ToDictionaryAsync(item => item.ExternalReceiptToken);
            foreach (var message in new[] { allocated, accepted })
            {
                var receipt = receipts[message.ExternalReceiptToken];
                AddAssociation(context, receipt, otherCaseId, true);
                context.IntakeSearchDocuments.Add(new()
                {
                    Id = Guid.NewGuid(), IntakeReceiptId = receipt.Id, Ordinal = 0,
                    SourceLabel = "message body", Text = "Attribution horizon."
                });
            }

            var workId = Guid.NewGuid();
            context.ExternalWorkItems.Add(new()
            {
                Id = workId, CaseId = qdosCaseId, Kind = "create_case_custody",
                OperationKey = "attr-other-link-work", State = "completed", AttemptCount = 0, DueAtUtc = ReceivedAtUtc
            });
            context.CaseIntakeLinks.Add(new()
            {
                IntakeReceiptId = receipts[accepted.ExternalReceiptToken].Id, CaseId = qdosCaseId,
                CustodyWorkId = workId, LinkedAtUtc = ReceivedAtUtc, ActorKind = "Staff",
                ActorSubjectId = Guid.NewGuid().ToString("D"), ActorRolesJson = "[]",
                Reason = "Attribution test.", OperationKey = "attr-other-link"
            });
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {receipts[allocated.ExternalReceiptToken].Id}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"attr-other-allocation"}, {new string('F', 64)}, {"Attribution test."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {qdosCaseId}, {"QDOS31001"})");
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var found = await queries.FindSearchMatchesAsync("horizon", "QDOS", CancellationToken.None);
        Assert.Single(found.Hits);
        var list = await queries.ListAsync(new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS"), 1, 25, CancellationToken.None);
        Assert.Equal("Allocation still stands", Assert.Single(list.Items).Subject);
        var searched = await queries.ListAsync(new(null, MailFolderScope.Inbox, "horizon", "QDOS") { SearchMatches = found }, 1, 25, CancellationToken.None);
        Assert.Equal("Allocation still stands", Assert.Single(searched.Items).Subject);
        Assert.Equal([1, 0, 0], await queries.CountManyAsync(
            [new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS"),
             new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS", NoCaseFound: true),
             new(null, MailFolderScope.Sent, PrincipalCode: "QDOS")], CancellationToken.None));
        Assert.Equal([1, 0, 0], await queries.CountManyAsync(
            [new(null, MailFolderScope.Inbox, "horizon", "QDOS") { SearchMatches = found },
             new(null, MailFolderScope.Inbox, "horizon", "QDOS", NoCaseFound: true) { SearchMatches = found },
             new(null, MailFolderScope.Sent, "horizon", "QDOS") { SearchMatches = found }], CancellationToken.None));
    }

    [Fact]
    public async Task NoCaseFoundListsReceivedMailWhoseReceiptStandsLinkedToNoCase()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (caseId, otherCaseId) = await SeedQueryCasesAsync(database);
        var plain = Message("ncf-plain", subject: "Plain");
        var active = Message("ncf-active", subject: "Active link");
        var reversed = Message("ncf-reversed", subject: "Reversed link");
        var accepted = Message("ncf-accepted", subject: "Accepted link");
        var triage = Message("ncf-triage", subject: "Triage origin");
        var unreceipted = Message("ncf-unreceipted", subject: "No receipt");
        foreach (var message in new[] { plain, active, reversed, accepted, triage })
        {
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(
                database,
                message,
                MailClassificationResult.Unclassified([], "fixture", "test", 1));
        }
        await RetainAsync(database, unreceipted);

        await using (var context = await database.CreateContextAsync())
        {
            var receiptByToken = await context.IntakeReceipts
                .ToDictionaryAsync(item => item.ExternalReceiptToken, StringComparer.Ordinal);
            // An active staff link: the message has its Case.
            AddAssociation(context, receiptByToken[active.ExternalReceiptToken], caseId, true);
            // A reversed link: the Case its latest allocation created no
            // longer stands in, so the message has no Case again.
            var reversedReceipt = receiptByToken[reversed.ExternalReceiptToken];
            AddAssociation(context, reversedReceipt, caseId, false);
            // An accepted link with no association row: the message has its Case.
            var custodyWorkId = Guid.NewGuid();
            context.ExternalWorkItems.Add(new()
            {
                Id = custodyWorkId,
                CaseId = caseId,
                Kind = "create_case_custody",
                OperationKey = "ncf-accepted-custody",
                State = "completed",
                AttemptCount = 1,
                DueAtUtc = ReceivedAtUtc
            });
            context.CaseIntakeLinks.Add(new()
            {
                IntakeReceiptId = receiptByToken[accepted.ExternalReceiptToken].Id,
                CaseId = caseId,
                CustodyWorkId = custodyWorkId,
                LinkedAtUtc = ReceivedAtUtc,
                ActorKind = "Staff",
                ActorSubjectId = Guid.NewGuid().ToString("D"),
                ActorRolesJson = "[]",
                Reason = "No Case Found test.",
                OperationKey = "ncf-accepted-link"
            });
            // A Triage the message opened is its Case.
            var triageReceipt = receiptByToken[triage.ExternalReceiptToken];
            var principal = await SeededPrincipals.QdosAsync(context);
            var triageCaseId = Guid.NewGuid();
            var triageCase = Case(triageCaseId, principal.Id, principal.SequenceLineageId, triageReceipt.Id, 3);
            triageCase.Type = CaseTypeCodes.Triage;
            triageCase.InitialState = null;
            triageCase.Reference = "t.QDOS31003";
            context.AddRange(
                triageCase,
                new TriageEntity
                {
                    CaseId = triageCaseId,
                    OriginReceiptId = triageReceipt.Id,
                    SourceChannel = triageReceipt.SourceChannel,
                    ExternalReceiptToken = triageReceipt.ExternalReceiptToken,
                    SourceHash = triageReceipt.SourceHash,
                    EvaluationRevisionId = Guid.NewGuid(),
                    NormalizedVehicleRegistration = "AB12CDE",
                    State = "open",
                    CreatedAtUtc = ReceivedAtUtc,
                    CreationOperationKey = "ncf-triage",
                    Version = 0,
                    ConcurrencyToken = Guid.NewGuid()
                });
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {reversedReceipt.Id}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"ncf-reversed-allocation"}, {new string('B', 64)}, {"Automatic allocation fixture."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {otherCaseId}, {"QDOS31002"})");
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var noCaseFoundScope = new MailWorkspaceScope(null, MailFolderScope.Inbox, NoCaseFound: true);
        var noCaseFound = await queries.ListAsync(noCaseFoundScope, 1, 25, CancellationToken.None);

        Assert.Equal(
            ["Plain", "Reversed link"],
            noCaseFound.Items.Select(item => item.Subject).Order(StringComparer.Ordinal));
        Assert.Equal(2, Assert.Single(await queries.CountManyAsync([noCaseFoundScope], CancellationToken.None)));

        Assert.Null(Assert.Single(noCaseFound.Items, item => item.Subject == "Plain").CaseId);
        Assert.Null(Assert.Single(noCaseFound.Items, item => item.Subject == "Reversed link").CaseId);

        // All is every message, the No Case Found ones included.
        var allIncoming = (await queries.ListAsync(
            new(null, MailFolderScope.Inbox),
            1,
            25,
            CancellationToken.None)).Items;
        Assert.Equal(
            ["Accepted link", "Active link", "No receipt", "Plain", "Reversed link", "Triage origin"],
            allIncoming.Select(item => item.Subject).Order(StringComparer.Ordinal));
        Assert.Equal(caseId, Assert.Single(allIncoming, item => item.Subject == "Active link").CaseId);
        Assert.Equal(caseId, Assert.Single(allIncoming, item => item.Subject == "Accepted link").CaseId);
        Assert.NotNull(Assert.Single(allIncoming, item => item.Subject == "Triage origin").CaseId);
        Assert.Null(Assert.Single(allIncoming, item => item.Subject == "No receipt").IntakeReceiptId);
    }

    [Fact]
    public async Task ImageIntakeMailLeavesNoCaseFoundAcrossListCursorAndCountsAndFollowsCaseLinks()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (caseId, _) = await SeedQueryCasesAsync(database);

        var awaiting = Message("img-ncf-awaiting", subject: "Awaiting photos");
        var closed = Message("img-ncf-closed", subject: "Closed photos");
        var dismissed = Message("img-ncf-dismissed", subject: "Dismissed photos");
        var linkedBeforeMerge = Message("img-ncf-linked", subject: "Linked photos");
        var unidentifiedPhoto = Message("img-ncf-unidentified", subject: "Unidentified photos");
        var imageFreeForward = Message("img-ncf-plain", subject: "Image-free forward");

        RetainedMailboxMessage[] messages =
        [
            awaiting, closed, dismissed, linkedBeforeMerge, unidentifiedPhoto, imageFreeForward
        ];
        foreach (var message in messages)
        {
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(
                database,
                message,
                MailClassificationResult.Unclassified([], "fixture", "test", 1));
        }

        Guid awaitingIntakeId;
        Guid closedIntakeId;
        Guid linkedIntakeId;
        await using (var context = await database.CreateContextAsync())
        {
            var receiptByToken = await context.IntakeReceipts
                .ToDictionaryAsync(item => item.ExternalReceiptToken, StringComparer.Ordinal);
            foreach (var message in messages)
            {
                var receiptId = receiptByToken[message.ExternalReceiptToken].Id;
                context.IntakeSearchDocuments.Add(new()
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptId,
                    Ordinal = 0,
                    SourceLabel = "message body",
                    Text = "Every message mentions horizon."
                });
                context.Set<IntakeMailRouteDecisionEntity>().Add(new()
                {
                    IntakeReceiptId = receiptId,
                    Disposition = "Accepted",
                    PrincipalCode = "QDOS",
                    PredicatesJson = "[]",
                    Reason = "Fixture route.",
                    PolicyKey = "fixture",
                    PolicyVersion = 1,
                    TransportIdentitiesJson = "[]",
                    OriginalIdentitiesJson = "[]"
                });
            }

            static ImageIntakeEntity ImageIntakeRow(
                IntakeReceiptEntity receipt,
                string vrm,
                string reference,
                string lifecycleState,
                string? closureReason = null) => new()
            {
                Id = Guid.NewGuid(),
                OriginReceiptId = receipt.Id,
                SourceChannel = receipt.SourceChannel,
                ExternalReceiptToken = receipt.ExternalReceiptToken,
                SourceHash = receipt.SourceHash,
                EvaluationRevisionId = Guid.NewGuid(),
                NormalizedVehicleRegistration = vrm,
                ImageIntakeReference = reference,
                CreatedAtUtc = ReceivedAtUtc,
                CreatedByActorKind = nameof(ActorKind.SystemWorker),
                CreatedByActorSubjectId = "image-intake-fixture",
                Reason = "Registered in fixture.",
                CreationOperationKey = $"img-ncf:{reference}",
                RequestFingerprint = new string('A', 64),
                LifecycleState = lifecycleState,
                LifecycleVersion = 0,
                ClosureReason = closureReason,
                ClosedAtUtc = closureReason is null ? null : ReceivedAtUtc.AddMinutes(5)
            };

            var awaitingEntity = ImageIntakeRow(
                receiptByToken[awaiting.ExternalReceiptToken],
                "MX64RKN",
                "MX64RKN-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction));
            var closedEntity = ImageIntakeRow(
                receiptByToken[closed.ExternalReceiptToken],
                "P12GWB",
                "P12GWB-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.StaffClosed),
                "No Case needed.");
            var dismissedEntity = ImageIntakeRow(
                receiptByToken[dismissed.ExternalReceiptToken],
                "BX21UJE",
                "BX21UJE-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction));
            var linkedEntity = ImageIntakeRow(
                receiptByToken[linkedBeforeMerge.ExternalReceiptToken],
                "LX67FWH",
                "LX67FWH-01",
                EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction));
            awaitingIntakeId = awaitingEntity.Id;
            closedIntakeId = closedEntity.Id;
            linkedIntakeId = linkedEntity.Id;
            context.ImageIntakes.AddRange(awaitingEntity, closedEntity, dismissedEntity, linkedEntity);

            var dismissedMail = await context.RetainedMailboxMessages
                .SingleAsync(item => item.ImmutableMessageId == dismissed.ImmutableMessageId);
            dismissedMail.DismissedAtUtc = ReceivedAtUtc.AddMinutes(12);
            dismissedMail.DismissedBySubjectId = "fixture-staff";

            // Active link while merge waits on a lease.
            AddAssociation(context, receiptByToken[linkedBeforeMerge.ExternalReceiptToken], caseId, true);

            // Control: photo-only Unidentified mail with no Vehicle images record stays in No Case Found.
            var unidentifiedReceipt = receiptByToken[unidentifiedPhoto.ExternalReceiptToken];
            context.UnidentifiedItems.Add(new()
            {
                Id = Guid.NewGuid(),
                Sequence = 1,
                Reference = "U1",
                OriginKind = nameof(UnidentifiedOriginKind.Receipt),
                OriginId = unidentifiedReceipt.Id,
                ReasonCode = nameof(UnidentifiedReasonCode.NoUsableIdentification),
                SafeDetail = "No registration read.",
                State = nameof(UnidentifiedState.Open),
                CreatedAtUtc = ReceivedAtUtc,
                CreatedByActorKind = nameof(ActorKind.SystemWorker),
                CreatedByActorSubjectId = "unidentified-fixture",
                CreatedByActorRolesJson = "[]",
                RegistrationOperationKey = "img-ncf-u1",
                RegistrationFingerprint = new string('B', 64),
                Version = 0
            });

            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var foundQdos = await queries.FindSearchMatchesAsync("horizon", "QDOS", CancellationToken.None);

        // No Case Found holds only the two controls: Unidentified photo-only mail and image-free forward.
        var noCaseAll = await queries.ListAsync(new(null, MailFolderScope.Inbox, NoCaseFound: true), 1, 25, CancellationToken.None);
        Assert.Equal(2, noCaseAll.TotalCount);
        Assert.Contains(noCaseAll.Items, item => item.Subject == "Image-free forward");
        Assert.Contains(noCaseAll.Items, item => item.Subject == "Unidentified photos");

        var noCasePrincipalSearch = await queries.ListAsync(
            new(null, MailFolderScope.Inbox, "horizon", "QDOS", NoCaseFound: true) { SearchMatches = foundQdos },
            1, 25, CancellationToken.None);
        Assert.Equal(2, noCasePrincipalSearch.TotalCount);

        var cursorNoCase = await queries.ListByCursorAsync(
            new(null, MailFolderScope.Inbox, PrincipalCode: "QDOS", NoCaseFound: true), null, null, 25, CancellationToken.None);
        Assert.Equal(2, cursorNoCase.Items.Count);

        // Rail counts [All, No Case Found, Dismissed] = [5, 2, 1] across unfiltered, Principal and Principal+search.
        static MailWorkspaceScope[] Rail(string? search, string? principal, RetainedMailSearchMatches? matches = null) =>
        [
            new(null, MailFolderScope.Inbox, search, principal) { SearchMatches = matches },
            new(null, MailFolderScope.Inbox, search, principal, NoCaseFound: true) { SearchMatches = matches },
            new(null, MailFolderScope.Inbox, search, principal, DismissedOnly: true) { SearchMatches = matches }
        ];
        var unfilteredCounts = await queries.CountManyAsync(Rail(null, null), CancellationToken.None);
        var principalCounts = await queries.CountManyAsync(Rail(null, "QDOS"), CancellationToken.None);
        var searchCounts = await queries.CountManyAsync(Rail("horizon", "QDOS", foundQdos), CancellationToken.None);
        Assert.Equal(5, unfilteredCounts[0]);
        Assert.Equal(2, unfilteredCounts[1]);
        Assert.Equal(1, unfilteredCounts[2]);
        Assert.Equal(unfilteredCounts, principalCounts);
        Assert.Equal(unfilteredCounts, searchCounts);

        // Dismissed holds only the dismissed registered forward.
        var dismissedList = await queries.ListAsync(new(null, MailFolderScope.Inbox, DismissedOnly: true), 1, 25, CancellationToken.None);
        Assert.Equal("Dismissed photos", Assert.Single(dismissedList.Items).Subject);

        // Summaries in All carry ImageIntake identity & state, and linked-before-merge carries CaseId.
        var allItems = (await queries.ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items;
        var awaitingSummary = Assert.Single(allItems, item => item.Subject == "Awaiting photos");
        Assert.Null(awaitingSummary.CaseId);
        Assert.Equal(awaitingIntakeId, awaitingSummary.ImageIntakeId);
        Assert.Equal("MX64RKN-01", awaitingSummary.ImageIntakeReference);
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, awaitingSummary.ImageIntakeState);

        var closedSummary = Assert.Single(allItems, item => item.Subject == "Closed photos");
        Assert.Null(closedSummary.CaseId);
        Assert.Equal(closedIntakeId, closedSummary.ImageIntakeId);
        Assert.Equal("P12GWB-01", closedSummary.ImageIntakeReference);
        Assert.Equal(ImageInitiatedCaseState.StaffClosed, closedSummary.ImageIntakeState);

        var linkedSummary = Assert.Single(allItems, item => item.Subject == "Linked photos");
        Assert.Equal(caseId, linkedSummary.CaseId);
        Assert.Equal(linkedIntakeId, linkedSummary.ImageIntakeId);

        // Reversing the Case link clears CaseId while keeping the Vehicle images record and keeping it out of No Case Found.
        await using (var context = await database.CreateContextAsync())
        {
            var association = await context.IntakeManualAssociations
                .SingleAsync(item => item.IntakeReceipt.ExternalReceiptToken == linkedBeforeMerge.ExternalReceiptToken);
            association.IsActive = false;
            association.UnlinkedAtUtc = ReceivedAtUtc.AddMinutes(10);
            await context.SaveChangesAsync();
        }
        var afterUnlinkAll = (await queries.ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items;
        var unlinkedSummary = Assert.Single(afterUnlinkAll, item => item.Subject == "Linked photos");
        Assert.Null(unlinkedSummary.CaseId);
        Assert.Equal(linkedIntakeId, unlinkedSummary.ImageIntakeId);
        Assert.Equal(2, (await queries.ListAsync(new(null, MailFolderScope.Inbox, NoCaseFound: true), 1, 25, CancellationToken.None)).TotalCount);
    }

    [Fact]
    public async Task DismissedWindowUsesLatestDismissalAndSearchStillFindsOlderMail()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (caseId, _) = await SeedQueryCasesAsync(database);
        var names = new[] { "retention-recent", "retention-boundary", "retention-older" };
        foreach (var name in names)
        {
            var message = Message(name, subject: name);
            await RetainAsync(database, message);
            var receipt = await StoreClassifiedReceiptAsync(database, message,
                MailClassificationResult.Unclassified([], "fixture", "test", 1));
            await using var context = await database.CreateContextAsync();
            context.IntakeSearchDocuments.Add(new()
            {
                Id = Guid.NewGuid(), IntakeReceiptId = receipt.Id, Ordinal = 0,
                SourceLabel = "message body", Text = "retention search target"
            });
            if (name == "retention-older")
            {
                var entity = await context.IntakeReceipts.SingleAsync(item => item.Id == receipt.Id);
                AddAssociation(context, entity, caseId, true);
            }
            await context.SaveChangesAsync();
        }

        var now = ReceivedAtUtc.AddDays(45);
        var cutoff = now - RetainedMailDismissalPolicy.ListRetention;
        Guid olderId;
        await using (var context = await database.CreateContextAsync())
        {
            var rows = await context.RetainedMailboxMessages.Where(item => names.Contains(item.ImmutableMessageId)).ToArrayAsync();
            foreach (var row in rows)
            {
                row.DismissedAtUtc = row.ImmutableMessageId switch
                {
                    "retention-recent" => cutoff.AddTicks(1),
                    "retention-boundary" => cutoff,
                    _ => cutoff.AddTicks(-1)
                };
                row.DismissedBySubjectId = "staff";
            }
            olderId = rows.Single(item => item.ImmutableMessageId == "retention-older").Id;
            await context.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var clock = new RetentionClock { Now = now };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var queries = new EfRetainedMailboxMessageStore(factory, cache, clock);
        var dismissed = new MailWorkspaceScope(null, MailFolderScope.Inbox, DismissedOnly: true);
        var rail = new[] { new MailWorkspaceScope(null, MailFolderScope.Inbox), dismissed };
        var page = await queries.ListAsync(dismissed, 1, 25, CancellationToken.None);
        Assert.Equal("retention-recent", Assert.Single(page.Items).Subject);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal([0, 1], await queries.CountManyAsync(rail, CancellationToken.None));
        Assert.Equal([1, 0], await queries.CountManyAsync(
            [dismissed, new(null, MailFolderScope.Sent)], CancellationToken.None));
        Assert.Single((await queries.ListByCursorAsync(dismissed, null, null, 25, CancellationToken.None)).Items);

        var searched = dismissed with { SearchTerm = "retention search target" };
        var searchedPage = await queries.ListAsync(searched, 1, 25, CancellationToken.None);
        Assert.Equal(3, searchedPage.TotalCount);
        Assert.Contains(searchedPage.Items, item => item.Id == olderId);
        Assert.Equal([0, 3], await queries.CountManyAsync(
            [rail[0] with { SearchTerm = searched.SearchTerm }, searched], CancellationToken.None));
        await using (var context = await database.CreateContextAsync())
        {
            var correspondence = await EfCaseQueryStore.ReadCorrespondenceEmailsAsync(context, caseId, CancellationToken.None);
            Assert.Contains(correspondence, item => item.RetainedMessageId == olderId);
        }

        var dismissal = new EfRetainedMailDismissalStore(factory, clock);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await dismissal.RestoreAsync(new(olderId, actor, "retention-restore"), CancellationToken.None);
        Assert.Null((await queries.GetAsync(olderId, CancellationToken.None))!.Summary.DismissedAtUtc);
        await dismissal.DismissAsync(new(olderId, actor, "retention-dismiss-again"), CancellationToken.None);
        Assert.Contains((await queries.ListAsync(dismissed, 1, 25, CancellationToken.None)).Items, item => item.Id == olderId);
        Assert.Equal(2, (await queries.CountManyAsync([dismissed], CancellationToken.None))[0]);
    }

    /// <summary>
    /// A window of when Pegasus kept a message splits what it was received in
    /// order of: after is exclusive, until inclusive, in the Inbox and in
    /// Dismissed alike, and each row says when it was kept.
    /// </summary>
    [Fact]
    public async Task ARetainedWindowSplitsTheListByWhenPegasusKeptEachMessage()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var after = ReceivedAtUtc.AddHours(4);
        var until = ReceivedAtUtc.AddHours(5);
        // The one received first was kept last: its mailbox could not be read for a while.
        await RetainAsync(database, Message("kept-late", subject: "kept-late") with { RetainedAtUtc = until });
        await RetainAsync(
            database,
            Message("kept-at-after", subject: "kept-at-after", receivedAtUtc: ReceivedAtUtc.AddMinutes(1)) with { RetainedAtUtc = after });
        await RetainAsync(
            database,
            Message("kept-inside", subject: "kept-inside", receivedAtUtc: ReceivedAtUtc.AddMinutes(2)) with { RetainedAtUtc = after.AddTicks(1) });
        await RetainAsync(
            database,
            Message("kept-past", subject: "kept-past", receivedAtUtc: ReceivedAtUtc.AddMinutes(3)) with { RetainedAtUtc = until.AddTicks(1) });
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var queries = new EfRetainedMailboxMessageStore(
            factory, cache, new RetentionClock { Now = ReceivedAtUtc.AddDays(1) });
        var inbox = new MailWorkspaceScope(null, MailFolderScope.Inbox);

        async Task<string[]> SubjectsAsync(MailWorkspaceScope listed) =>
            [.. (await queries.ListByCursorAsync(listed, null, null, 25, CancellationToken.None)).Items
                .Select(item => item.Subject ?? string.Empty)];

        async Task AssertSplitAsync(MailWorkspaceScope listed)
        {
            var window = listed with { RetainedAfterUtc = after, RetainedUntilUtc = until };
            Assert.Equal(["kept-inside", "kept-late"], await SubjectsAsync(window));
            Assert.Equal(
                ["kept-past", "kept-inside", "kept-late"],
                await SubjectsAsync(listed with { RetainedAfterUtc = after }));
            Assert.Equal(
                ["kept-inside", "kept-at-after", "kept-late"],
                await SubjectsAsync(listed with { RetainedUntilUtc = until }));
            Assert.Equal([2], await queries.CountManyAsync([window], CancellationToken.None));
        }

        await AssertSplitAsync(inbox);
        var page = await queries.ListByCursorAsync(
            inbox with { RetainedAfterUtc = after, RetainedUntilUtc = until }, null, null, 1, CancellationToken.None);
        Assert.True(page.HasMore);
        var newest = Assert.Single(page.Items);
        Assert.Equal(after.AddTicks(1), newest.RetainedAtUtc);
        var next = await queries.ListByCursorAsync(
            inbox with { RetainedAfterUtc = after, RetainedUntilUtc = until },
            newest.ReceivedAtUtc,
            newest.Id,
            1,
            CancellationToken.None);
        Assert.False(next.HasMore);
        var late = Assert.Single(next.Items);
        Assert.Equal("kept-late", late.Subject);
        Assert.Equal(until, late.RetainedAtUtc);
        Assert.Equal(until, (await queries.GetAsync(late.Id, CancellationToken.None))!.Summary.RetainedAtUtc);

        await database.ExecuteAsync(
            $"UPDATE RetainedMailboxMessages SET DismissedAtUtc = '{ReceivedAtUtc.AddHours(6):O}', DismissedBySubjectId = N'staff';");
        Assert.Empty(await SubjectsAsync(inbox with { RetainedAfterUtc = after }));
        await AssertSplitAsync(inbox with { DismissedOnly = true });
    }

    private sealed class RetentionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task CountManyMatchesEachInboxRailScopeAndKeepsDuplicateAndEmptyScopePositions()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var fixtures = new[]
        {
            ("batch-receiving", MailClassificationResult.Classified(
                MailCategory.NewInstruction, [], "fixture", "test", 1)),
            ("batch-queries", MailClassificationResult.Classified(
                MailCategory.Cancellation, [], "fixture", "test", 1)),
            ("batch-triage", MailClassificationResult.Classified(
                MailCategory.TriageRequest, [], "fixture", "test", 1)),
            ("batch-unclassified", MailClassificationResult.Unclassified([], "fixture", "test", 1)),
            ("batch-dismissed", MailClassificationResult.Unclassified([], "fixture", "test", 1))
        };
        foreach (var (key, classification) in fixtures)
        {
            var message = Message(key, subject: key);
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(database, message, classification);
        }

        await using (var context = await database.CreateContextAsync())
        {
            var dismissed = await context.RetainedMailboxMessages.SingleAsync(item =>
                item.ImmutableMessageId == "batch-dismissed");
            dismissed.DismissedAtUtc = ReceivedAtUtc.AddMinutes(1);
            dismissed.DismissedBySubjectId = "fixture-staff";
            await context.SaveChangesAsync();
        }

        // All, No Case Found, Sent and Dismissed, then a duplicate and a
        // Principal that matches nothing, to pin CountMany's positional contract.
        // All holds every message not dismissed. Dismissed is only in Dismissed.
        IReadOnlyList<MailWorkspaceScope> scopes =
        [
            new(null, MailFolderScope.Inbox),
            new(null, MailFolderScope.Inbox, NoCaseFound: true),
            new(null, MailFolderScope.Sent),
            new(null, MailFolderScope.Inbox, DismissedOnly: true),
            new(null, MailFolderScope.Inbox, NoCaseFound: true),
            new(null, MailFolderScope.Inbox, PrincipalCode: "NO-SUCH")
        ];

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var batchCounts = await queries.CountManyAsync(scopes, CancellationToken.None);

        Assert.Equal([4, 4, 0, 1, 4, 0], batchCounts);
        Assert.Equal(batchCounts[1], batchCounts[4]);
        Assert.Equal(0, batchCounts[5]);
    }

    /// <summary>
    /// The count the classifier agent compares its scan with (#1892): Inbox
    /// mail the pipeline decided that is Unclassified or holds no Case, read
    /// outside the workspace scopes. A staff or Automation decision, a
    /// classified Case-linked message, a Sent item, a dismissed message and an
    /// unreceipted one are not counted; each step below removes one.
    /// </summary>
    [Fact]
    public async Task TheAwaitingDecisionCountIsPipelineDecidedInboxMailThatIsUnclassifiedOrHoldsNoCase()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (caseId, otherCaseId) = await SeedQueryCasesAsync(database);
        var unclassified = MailClassificationResult.Unclassified([], "fixture", "test", 1);
        var cancellation = MailClassificationResult.Classified(
            MailCategory.Cancellation, [], "fixture", "test", 1);
        var instruction = MailClassificationResult.Classified(
            MailCategory.NewInstruction, [], "fixture", "test", 1);
        var staffDecided = Message("awaiting-staff");
        var automationDecided = Message("awaiting-automation");
        var linkedClassified = Message("awaiting-linked");
        var linkedUnclassified = Message("awaiting-linked-unclassified");
        var dismissed = Message("awaiting-dismissed");
        (RetainedMailboxMessage Message, MailClassificationResult? Classification)[] fixtures =
        [
            (Message("awaiting-unclassified"), unclassified),
            (Message("awaiting-caseless"), cancellation),
            (staffDecided, unclassified),
            (automationDecided, unclassified),
            (linkedClassified, instruction),
            (linkedUnclassified, unclassified),
            (dismissed, unclassified),
            (Message("awaiting-sent") with { Folder = MailFolderScope.Sent }, unclassified),
            (Message("awaiting-unreceipted"), null)
        ];
        foreach (var (message, classification) in fixtures)
        {
            await RetainAsync(database, message);
            if (classification is not null)
            {
                await StoreClassifiedReceiptAsync(database, message, classification);
            }
        }

        async Task<int> AwaitingCountAsync()
        {
            await using var scope = database.CreateAsyncScope();
            return await scope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .CountAwaitingAutomationDecisionAsync(CancellationToken.None);
        }

        async Task CorrectAsync(RetainedMailboxMessage message, ActionActor actor)
        {
            await using var scope = database.CreateAsyncScope();
            await scope.ServiceProvider
                .GetRequiredService<IRetainedMailClassificationStore>()
                .AppendCorrectionAsync(
                    await RetainedIdAsync(database, message),
                    1,
                    unclassified,
                    cancellation,
                    actor,
                    "Decided outside the pipeline.",
                    ReceivedAtUtc.AddMinutes(10),
                    CancellationToken.None);
        }

        // Every Inbox message with a pipeline decision: not the Sent item, not
        // the unreceipted one.
        Assert.Equal(7, await AwaitingCountAsync());
        await CorrectAsync(staffDecided, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        Assert.Equal(6, await AwaitingCountAsync());
        await CorrectAsync(automationDecided, ActionActor.Automation("pegasus-automation"));
        Assert.Equal(5, await AwaitingCountAsync());

        // A Case-linked message leaves the count unless it is Unclassified.
        await using (var context = await database.CreateContextAsync())
        {
            var receipts = await context.IntakeReceipts
                .Where(item => item.SourceChannel == "mailbox")
                .ToDictionaryAsync(item => item.ExternalReceiptToken, StringComparer.Ordinal);
            AddAssociation(context, receipts[linkedClassified.ExternalReceiptToken], caseId, true);
            AddAssociation(context, receipts[linkedUnclassified.ExternalReceiptToken], otherCaseId, true);
            await context.SaveChangesAsync();
        }
        Assert.Equal(4, await AwaitingCountAsync());

        await using (var context = await database.CreateContextAsync())
        {
            var row = await context.RetainedMailboxMessages.SingleAsync(item =>
                item.ImmutableMessageId == dismissed.ImmutableMessageId);
            row.DismissedAtUtc = ReceivedAtUtc.AddMinutes(1);
            row.DismissedBySubjectId = "fixture-staff";
            await context.SaveChangesAsync();
        }
        // What stays: the Unclassified one, the classified one with no Case and
        // the Unclassified one with a Case.
        Assert.Equal(3, await AwaitingCountAsync());
    }

    [Fact]
    public async Task CaseQueryStoreProjectsEveryCurrentlyLinkedEmailNewestFirst()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var (caseId, otherCaseId) = await SeedQueryCasesAsync(database);
        // The instruction email a Case was created from is correspondence like
        // any other linked email, whatever its classification.
        var instruction = Message("case-instruction", "Instruction", ReceivedAtUtc.AddMinutes(-1));
        var query = Message("case-query", "Query", ReceivedAtUtc.AddMinutes(1));
        var dispute = Message("case-dispute", "Dispute", ReceivedAtUtc);
        var otherCase = Message("other-case-query", "Other case", ReceivedAtUtc.AddMinutes(8));
        var caseUpdate = Message("case-update", "Case update", ReceivedAtUtc.AddMinutes(7));
        var reversed = Message("reversed-query", "Reversed", ReceivedAtUtc.AddMinutes(6));
        var billing = Message("billing-query", "Billing query", ReceivedAtUtc.AddMinutes(5));
        var unassociated = Message("unassociated-query", "Unassociated", ReceivedAtUtc.AddMinutes(4));
        var sharedToken = Message("shared-token-query", "Shared first", ReceivedAtUtc.AddMinutes(3));
        // A query, a dispute, a Case update and billing are correspondence:
        // no category, and a query criterion where that was the point. Only a
        // genuine cancellation keeps Cancellation. The page frame's cancellation
        // read must skip the newer unlinked cancellations and name the shared
        // pair's newer row.
        MailClassificationResult Correspondence(bool opensQuery = false) =>
            MailClassificationResult.Unclassified(
                [],
                "Fixture classification.",
                "query-test",
                1,
                opensQuery,
                opensQuery ? Pegasus.Core.Workflow.CaseQueryCategoryType.ClientQuery : null,
                opensQuery ? Pegasus.Core.Workflow.CaseQueryCategory.Pav : null);
        MailClassificationResult Cancellation() =>
            MailClassificationResult.Classified(
                MailCategory.Cancellation,
                [],
                "Fixture classification.",
                "query-test",
                1);
        var fixtures = new[]
        {
            (instruction, MailClassificationResult.Classified(
                MailCategory.NewInstruction, [], "Fixture classification.", "query-test", 1)),
            (query, Correspondence(opensQuery: true)),
            (dispute, Correspondence(opensQuery: true)),
            (otherCase, Cancellation()),
            (caseUpdate, Correspondence()),
            (reversed, Cancellation()),
            (billing, Correspondence()),
            (unassociated, Cancellation()),
            (sharedToken, Cancellation())
        };
        foreach (var (message, classification) in fixtures)
        {
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(database, message, classification);
        }

        Guid instructionId;
        Guid caseUpdateId;
        Guid queryId;
        Guid disputeId;
        Guid billingId;
        Guid sharedFirstId;
        Guid sharedSecondId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var receiptByToken = await context.IntakeReceipts
                .ToDictionaryAsync(item => item.ExternalReceiptToken, StringComparer.Ordinal);
            AddAssociation(context, receiptByToken[instruction.ExternalReceiptToken], caseId, true);
            AddAssociation(context, receiptByToken[query.ExternalReceiptToken], caseId, true);
            AddAssociation(context, receiptByToken[dispute.ExternalReceiptToken], caseId, true);
            AddAssociation(context, receiptByToken[otherCase.ExternalReceiptToken], otherCaseId, true);
            AddAssociation(context, receiptByToken[caseUpdate.ExternalReceiptToken], caseId, true);
            AddAssociation(context, receiptByToken[reversed.ExternalReceiptToken], caseId, false);
            AddAssociation(context, receiptByToken[billing.ExternalReceiptToken], caseId, true);
            AddAssociation(context, receiptByToken[sharedToken.ExternalReceiptToken], caseId, true);

            var retained = await context.RetainedMailboxMessages.ToDictionaryAsync(
                item => item.ImmutableMessageId,
                StringComparer.Ordinal);
            instructionId = retained[instruction.ImmutableMessageId].Id;
            caseUpdateId = retained[caseUpdate.ImmutableMessageId].Id;
            queryId = retained[query.ImmutableMessageId].Id;
            disputeId = retained[dispute.ImmutableMessageId].Id;
            billingId = retained[billing.ImmutableMessageId].Id;
            var sharedFirst = retained[sharedToken.ImmutableMessageId];
            sharedFirstId = sharedFirst.Id;
            context.RetainedMailboxMessages.Add(new()
            {
                Id = sharedSecondId,
                MailboxId = sharedFirst.MailboxId,
                MailboxAddress = sharedFirst.MailboxAddress,
                FolderScope = sharedFirst.FolderScope,
                FolderIdentity = sharedFirst.FolderIdentity,
                ImmutableMessageId = "shared-token-query-second",
                ConversationIdentity = "conversation-2",
                InternetMessageIdentity = "<shared-token-query-second@example.invalid>",
                CanonicalInternetMessageIdentity = "shared-token-query-second@example.invalid",
                ExternalReceiptToken = sharedFirst.ExternalReceiptToken,
                SenderAddress = "second@example.invalid",
                SenderDisplayName = "Second Sender",
                ToAddressesJson = "[]",
                CcAddressesJson = "[]",
                Subject = "Shared second",
                BodyExcerpt = "Second retained row.",
                BodyPlainText = "Second retained row.",
                IsRead = false,
                SourceLength = 2,
                SourceSha256 = new string('D', 64),
                ReceivedAtUtc = ReceivedAtUtc.AddMinutes(2),
                RetainedAtUtc = ReceivedAtUtc.AddMinutes(2)
            });
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var details = Assert.IsType<CaseFilesSectionData>(await scope.ServiceProvider
            .GetRequiredService<ICaseQueryStore>()
            .GetFilesSectionAsync(caseId, includeDocuments: false, frame: null, CancellationToken.None));

        Assert.Equal(
            [caseUpdateId, billingId, sharedFirstId, sharedSecondId, queryId, disputeId, instructionId],
            details.CorrespondenceEmails.Select(item => item.RetainedMessageId));
        Assert.Equal(
            ["Case update", "Billing query", "Shared first", "Shared second", "Query", "Dispute", "Instruction"],
            details.CorrespondenceEmails.Select(item => item.Subject));
        Assert.Equal(ReceivedAtUtc.AddMinutes(5), details.CorrespondenceEmails[1].ReceivedAtUtc);
        Assert.Equal("sender@example.invalid", details.CorrespondenceEmails[1].SenderAddress);
        Assert.Null(details.CorrespondenceEmails[1].Classification);
        Assert.Equal("second@example.invalid", details.CorrespondenceEmails[3].SenderAddress);
        Assert.Equal(MailCategory.NewInstruction, details.CorrespondenceEmails[6].Classification);
        Assert.DoesNotContain(details.CorrespondenceEmails, item => item.Subject is
            "Other case" or "Reversed" or "Unassociated");

        // The page frame reads only the newest linked cancellation, for the
        // Next action: the shared pair's newer row, not the newer correspondence,
        // and not the newer cancellations on another Case, on a reversed
        // association or on no association.
        var frame = await scope.ServiceProvider
            .GetRequiredService<ICaseQueryStore>()
            .GetPageFrameAsync(caseId, CancellationToken.None);
        Assert.Equal(sharedFirstId, frame!.LinkedCancellationMessageId);
    }

    /// <summary>
    /// All counts and pages every message, whatever its type. Correcting
    /// correspondence to a New instruction links nothing, so the message stays
    /// in No Case Found as well as All.
    /// </summary>
    [Fact]
    public async Task AllCountsAndPagesEveryMessageAndACorrectionLinksNothing()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var instruction = MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [],
            "fixture",
            "test",
            1);
        var correspondence = MailClassificationResult.Unclassified([], "fixture", "test", 1);
        for (var index = 0; index < 6; index++)
        {
            var message = Message(
                $"instruction-{index}",
                subject: $"instruction-{index}",
                receivedAtUtc: ReceivedAtUtc.AddMinutes(index));
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(database, message, instruction);
        }
        var correctedMessage = Message(
            "corrected",
            subject: "corrected",
            receivedAtUtc: ReceivedAtUtc.AddMinutes(10));
        await RetainAsync(database, correctedMessage);
        await StoreClassifiedReceiptAsync(database, correctedMessage, correspondence);
        var unrelated = Message("unrelated", subject: "unrelated");
        await RetainAsync(database, unrelated);
        await StoreClassifiedReceiptAsync(database, unrelated, correspondence);

        var noCaseFound = new MailWorkspaceScope(null, MailFolderScope.Inbox, NoCaseFound: true);
        await using (var correctionScope = database.CreateAsyncScope())
        {
            var queries = correctionScope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
            var beforeAll = await queries.ListAsync(
                new(null, MailFolderScope.Inbox),
                1,
                25,
                CancellationToken.None);
            Assert.Contains(beforeAll.Items, item => item.Subject == "corrected");
            Assert.Contains(beforeAll.Items, item => item.Subject == "unrelated");
            var messageId = (await queries.ListAsync(noCaseFound, 1, 25, CancellationToken.None))
                .Items.Single(item => item.Subject == "corrected").Id;
            await correctionScope.ServiceProvider
                .GetRequiredService<IRetainedMailClassificationStore>()
                .AppendCorrectionAsync(
                    messageId,
                    1,
                    correspondence,
                    instruction,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                    "Corrected fixture.",
                    ReceivedAtUtc.AddMinutes(20),
                    CancellationToken.None);
        }

        await using var scope = database.CreateAsyncScope();
        var retained = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var first = await retained.ListAsync(
            new(null, MailFolderScope.Inbox),
            1,
            3,
            CancellationToken.None);
        var third = await retained.ListAsync(
            new(null, MailFolderScope.Inbox),
            3,
            3,
            CancellationToken.None);
        var waiting = await retained.ListAsync(noCaseFound, 1, 25, CancellationToken.None);

        // Six instructions, the corrected one and the unrelated one.
        Assert.Equal(8, first.TotalCount);
        Assert.Equal(3, first.TotalPages);
        Assert.Equal(3, first.Items.Count);
        Assert.Contains(first.Items, item => item.Subject == "corrected");
        Assert.Equal(2, third.Items.Count);
        // Unlinked mail of either type is in No Case Found. The correction did not link it.
        Assert.Contains(waiting.Items, item => item.Subject == "unrelated");
        Assert.Contains(waiting.Items, item => item.Subject == "corrected");
        Assert.Equal(8, waiting.TotalCount);
    }

    [Fact]
    public async Task SearchFiltersBeforePagingAndIdentifiesBodyFileNameAndProjectedContentMatches()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message(
            "message-search",
            bodyPlainText: "Canonical wrapper only. Please inspect the vehicle.");
        await RetainAsync(database, message);
        await database.StoreAsync(new(
            SourceFileName: "message-search.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: new string('D', 64),
            SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
            ReceivedAtUtc: ReceivedAtUtc,
            ProcessedAtUtc: ReceivedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: [],
            SearchDocuments:
            [
                new("message body", null, "Please inspect the vehicle."),
                new("message, attachment 1", "estimate.pdf", "Repair estimate for replacement wing", 0)
            ]));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();

        var body = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox, "inspect"), 1, 25, CancellationToken.None)).Items);
        Assert.Contains(body.Matches, match => match.Kind == MailSearchMatchKind.MessageBody);

        var fileName = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox, "estimate"), 1, 25, CancellationToken.None)).Items);
        Assert.Contains(fileName.Matches, match =>
            match.Kind == MailSearchMatchKind.AttachmentFileName
            && match.AttachmentFileName == "estimate.pdf");

        var content = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox, "replacement"), 1, 25, CancellationToken.None)).Items);
        Assert.Contains(content.Matches, match =>
            match.Kind == MailSearchMatchKind.AttachmentContent
            && match.AttachmentFileName == "estimate.pdf");
        // LIKE's own characters are searched for as they are written.
        foreach (var wildcard in new[] { "%", "est_mate", "[e]stimate", "\\" })
        {
            Assert.Empty((await queries.ListAsync(
                new(null, MailFolderScope.Inbox, wildcard), 1, 25, CancellationToken.None)).Items);
        }
        var counts = await queries.CountManyAsync(
            [
                new(null, MailFolderScope.Inbox, "replacement"),
                new(null, MailFolderScope.Sent, "replacement"),
                new(null, MailFolderScope.Inbox, "not present")
            ],
            CancellationToken.None);
        Assert.Equal("1,0,0", string.Join(',', counts));
        Assert.Empty((await queries.ListAsync(
            new(null, MailFolderScope.Inbox, "not present"), 1, 25, CancellationToken.None)).Items);
        Assert.Empty((await queries.ListAsync(
            new(null, MailFolderScope.Inbox, "Canonical wrapper only"), 1, 25, CancellationToken.None)).Items);

        var detail = Assert.IsType<RetainedMailDetail>(
            await queries.GetAsync(content.Id, CancellationToken.None, "inspect"));
        Assert.Equal("Please inspect the vehicle.", detail.BodyPlainText);
        Assert.Contains(detail.Summary.Matches, match => match.Kind == MailSearchMatchKind.MessageBody);
        Assert.True(Assert.Single(detail.Attachments).IsSearchable);
        Assert.Equal(2L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeSearchDocuments"));
    }

    /// <summary>
    /// A term matches whatever its case, in each kind and in a Sent item's own
    /// subject, sender and text, and LIKE's own characters match only
    /// themselves. The search narrowed to a Principal finds what the search of
    /// every message finds, and the message opened from it names the same match.
    /// </summary>
    [Fact]
    public async Task ASearchIgnoresCaseAndTakesEachCharacterAsWrittenWithAPrincipalOrWithout()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var received = Message("case-received");
        received = received with
        {
            Metadata = received.Metadata with { Attachments = [new("Scan FINAL_v2.PDF", "application/pdf", 2048)] }
        };
        var sent = Message(
            "case-sent",
            subject: "Loss ASSESSMENT",
            senderAddress: "Desk@Example.Invalid",
            bodyPlainText: "The Horizon figure is 90% [net].") with { Folder = MailFolderScope.Sent };
        foreach (var message in new[] { received, sent })
        {
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(
                database, message, MailClassificationResult.Unclassified([], "fixture", "test", 1));
        }
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var receipt in await context.IntakeReceipts.ToListAsync())
            {
                context.Set<IntakeMailRouteDecisionEntity>().Add(new()
                {
                    IntakeReceiptId = receipt.Id,
                    Disposition = "accepted",
                    PrincipalCode = "QDOS",
                    PredicatesJson = "[]",
                    Reason = "Fixture route.",
                    PolicyKey = "fixture",
                    PolicyVersion = 1,
                    TransportIdentitiesJson = "[]",
                    OriginalIdentitiesJson = "[]"
                });
                if (receipt.ExternalReceiptToken != received.ExternalReceiptToken)
                {
                    continue;
                }
                context.IntakeSearchDocuments.Add(new()
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receipt.Id,
                    Ordinal = 0,
                    SourceLabel = "message body",
                    Text = @"Please INSPECT 100% of item_7 [rear] on N:\Share."
                });
                context.IntakeSearchDocuments.Add(new()
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receipt.Id,
                    Ordinal = 1,
                    AttachmentOrdinal = 0,
                    SourceLabel = "message, attachment 1",
                    AttachmentFileName = "Scan FINAL_v2.PDF",
                    Text = "Replacement Wing, Maße"
                });
            }
            await context.SaveChangesAsync();
        }
        var receivedId = await RetainedIdAsync(database, received);
        var body = new RetainedMailSearchHit(receivedId, MailSearchMatchKind.MessageBody, null, null);
        var fileName = new RetainedMailSearchHit(
            receivedId, MailSearchMatchKind.AttachmentFileName, "Scan FINAL_v2.PDF", 0);
        var content = fileName with { Kind = MailSearchMatchKind.AttachmentContent };
        var sentItem = new RetainedMailSearchHit(await RetainedIdAsync(database, sent), null, null, null);
        var expectations = new (string Term, RetainedMailSearchHit? Found)[]
        {
            ("inspect", body),
            ("scan final", fileName),
            ("REPLACEMENT wing", content),
            ("loss assessment", sentItem),
            ("desk@EXAMPLE", sentItem),
            ("HORIZON", sentItem),
            ("100% OF", body),
            ("ITEM_7", body),
            ("[REAR]", body),
            (@"n:\share", body),
            ("final_V2", fileName),
            ("90% [NET]", sentItem),
            ("100%rear", null),
            ("ite__7", null),
            ("[r]ear", null),
            (@"n:\\share", null),
            ("masse", null)
        };

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        foreach (var (term, expected) in expectations)
        {
            foreach (var principal in new string?[] { null, "QDOS" })
            {
                var found = await queries.FindSearchMatchesAsync(term, principal, CancellationToken.None);
                Assert.Equal((term, principal, expected), (term, principal, found.Hits.SingleOrDefault()));
            }
            // The received message opened from the search names what the list names.
            var opened = Assert.IsType<RetainedMailDetail>(
                await queries.GetAsync(receivedId, CancellationToken.None, term));
            var named = expected is { Kind: { } kind }
                ? new RetainedMailSearchMatch(kind, expected.AttachmentFileName, expected.AttachmentOrdinal)
                : null;
            Assert.Equal((term, named), (term, opened.Summary.Matches.SingleOrDefault()));
            // Either message, opened, names what its own folder's list names:
            // nothing for a Sent item found by its own subject, sender or text.
            foreach (var (id, folder) in new[]
            {
                (receivedId, MailFolderScope.Inbox),
                (sentItem.MessageId, MailFolderScope.Sent)
            })
            {
                var listed = (await queries.ListAsync(new(null, folder, term), 1, 25, CancellationToken.None))
                    .Items.SingleOrDefault(item => item.Id == id);
                Assert.Equal((term, id, expected?.MessageId == id), (term, id, listed is not null));
                var detail = Assert.IsType<RetainedMailDetail>(
                    await queries.GetAsync(id, CancellationToken.None, term));
                Assert.Equal(listed?.Matches ?? [], detail.Summary.Matches);
            }
        }
    }

    [Fact]
    public async Task RedeliveryIsRefusedByTheUniqueIndexAndRetainIsANoOperation()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);

        await RetainAsync(database, Message("message-1"));
        // The same immutable identity with different display material: the row
        // that is already there wins, because a retained row records what
        // arrived and is never updated.
        await RetainAsync(database, Message("message-1", subject: "A different subject"));

        Assert.Equal(
            1L,
            await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));
        await using var scope = database.CreateAsyncScope();
        var page = await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);
        Assert.Equal("An instruction", Assert.Single(page.Items).Subject);
    }

    /// <summary>
    /// The poll asks the mailbox whether it holds a delta item by the item's immutable
    /// id and canonical Internet message id, so an item the wake already retained is
    /// not downloaded again. It is one point read on the unique identity index, scoped
    /// to the mailbox. Another item that reuses the Internet message id, or an id that
    /// differs only in case, is not the retained item.
    /// </summary>
    [Fact]
    public async Task TheMailboxAnswersWhetherItRetainedTheSameItemWithOnePointRead()
    {
        var statements = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message(
            "message-1", internetMessageIdentity: "<Wake@Example.Invalid>"));
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>();
        var mailbox = TestMailboxId.From(MailboxId);
        var canonical = MailboxMessageIdentity.CanonicalizeInternetMessageIdentity("<wake@example.invalid>");

        statements.Reset();
        Assert.True(await store.HasRetainedMessageAsync(mailbox, "message-1", canonical, CancellationToken.None));
        Assert.Equal(1, statements.Count);
        Assert.False(await store.HasRetainedMessageAsync(
            mailbox, "message-2", canonical, CancellationToken.None));
        Assert.False(await store.HasRetainedMessageAsync(
            mailbox, "MESSAGE-1", canonical, CancellationToken.None));
        Assert.False(await store.HasRetainedMessageAsync(
            mailbox,
            "message-1",
            MailboxMessageIdentity.CanonicalizeInternetMessageIdentity("<other@example.invalid>"),
            CancellationToken.None));
        Assert.False(await store.HasRetainedMessageAsync(
            Guid.NewGuid(), "message-1", canonical, CancellationToken.None));
    }

    /// <summary>
    /// A page that already holds a receipt's external token finds the retained message
    /// by that token with one read of the retained rows and no join to the receipts;
    /// an empty or unknown token finds none and sends nothing for the empty one.
    /// </summary>
    [Fact]
    public async Task TheRetainedMessageIsFoundByItsTokenWithoutJoiningTheReceipts()
    {
        var statements = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        await SeedPollStateAsync(database);
        var message = Message("message-token");
        await RetainAsync(database, message);
        var retainedId = await RetainedIdAsync(database, message);
        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();

        statements.Reset();
        Assert.Equal(
            retainedId,
            await queries.FindIdByExternalReceiptTokenAsync(
                message.ExternalReceiptToken, CancellationToken.None));
        Assert.Equal(1, statements.Count);
        Assert.Equal(0, statements.CountContaining("[IntakeReceipts]"));

        statements.Reset();
        Assert.Null(await queries.FindIdByExternalReceiptTokenAsync("", CancellationToken.None));
        Assert.Equal(0, statements.Count);
        Assert.Null(await queries.FindIdByExternalReceiptTokenAsync(
            "no-such-token", CancellationToken.None));
    }

    [Fact]
    public async Task ChangedProviderItemIdentityDoesNotDuplicateTheSameRfcMessage()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);

        await RetainAsync(database, Message("provider-item-before-move"));
        await RetainAsync(database, Message("provider-item-after-move",
            internetMessageIdentity: "<provider-item-before-move@example.invalid>"));

        Assert.Equal(
            1L,
            await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));
    }

    /// <summary>
    /// One row holds the incoming item's id and another its Message-ID in its
    /// folder: the item is already retained, and the row with its id is the
    /// one it is checked against.
    /// </summary>
    [Fact]
    public async Task AnItemThatMatchesTwoRetainedRowsIsTheRowWithItsOwnId()
    {
        const string sharedIdentity = "<shared@example.invalid>";
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message("item", internetMessageIdentity: sharedIdentity)
            with { Folder = MailFolderScope.Sent });
        await RetainAsync(database, Message("other-item", internetMessageIdentity: sharedIdentity));

        await RetainAsync(database, Message("item", internetMessageIdentity: sharedIdentity));

        Assert.Equal(
            2L,
            await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));

        // The row with the id is retained under another Message-ID: the same
        // contradiction as when it is the only row.
        await RetainAsync(database, Message("renamed-item"));
        await Assert.ThrowsAsync<InvalidDataException>(() => RetainAsync(
            database, Message("renamed-item", internetMessageIdentity: sharedIdentity)));
    }

    [Fact]
    public async Task EquivalentRfcRepresentationsReplayOnePollReceiptAndRetainedRow()
    {
        var source = new SequenceInboxSource(
            PolledMessage("provider-one", " <case@K.example> ", "cursor-1"),
            PolledMessage("provider-two", "<CASE@K.EXAMPLE>", "cursor-2"));
        await using var database = await PollDatabaseAsync(source);

        await using var scope = database.CreateAsyncScope();
        var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
        var actor = ActionActor.SystemWorker("approved-inbox-poller");
        Assert.Equal(1, await poll.ExecuteAsync(1, actor, CancellationToken.None));
        Assert.Equal(1, await poll.ExecuteAsync(1, actor, CancellationToken.None));

        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeWorkItems"));
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));
        await using var context = await database.CreateContextAsync();
        var retained = await context.RetainedMailboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(" <case@K.example> ", retained.InternetMessageIdentity);
        Assert.Equal("<CASE@K.EXAMPLE>", retained.CanonicalInternetMessageIdentity);
    }

    [Fact]
    public async Task DistinctCanonicalRfcIdentitiesRemainDistinctThroughTheRealPoll()
    {
        var source = new SequenceInboxSource(
            PolledMessage("provider-one", "<message-one@example.invalid>", "cursor-1"),
            PolledMessage("provider-two", "<message-two@example.invalid>", "cursor-2"));
        await using var database = await PollDatabaseAsync(source);

        await using var scope = database.CreateAsyncScope();
        var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
        var actor = ActionActor.SystemWorker("approved-inbox-poller");
        Assert.Equal(1, await poll.ExecuteAsync(1, actor, CancellationToken.None));
        Assert.Equal(1, await poll.ExecuteAsync(1, actor, CancellationToken.None));

        Assert.Equal(2L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
        Assert.Equal(2L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeWorkItems"));
        Assert.Equal(2L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));
    }

    /// <summary>
    /// Two Graph item ids in one mailbox can differ only by the case of one letter,
    /// and the database used to read them as one item (#2438). Each twin carries its
    /// own Message-ID and source hash, so neither is the other's redelivery, and both
    /// are kept under their own exact ids.
    /// </summary>
    [Fact]
    public async Task TwoInboxItemsWhoseIdsDifferOnlyByCaseAreBothRetained()
    {
        // One letter's case apart, as pairs of real ids in one mailbox have been.
        const string retainedIdentity = "AAMkADwbvgQwAA";
        const string twinIdentity = "AAMkADwbvgqwAA";
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var retained = Message(
            retainedIdentity,
            subject: "FW: (EREF10) RTA on 03/12/2026",
            internetMessageIdentity: "<rta-eref10@example.invalid>") with
        {
            SourceSha256 = new string('B', 64)
        };
        var twin = Message(
            twinIdentity,
            subject: "FW: New Instruction - David Oxley - RJP/81685",
            internetMessageIdentity: "<rjp-81685@example.invalid>") with
        {
            SourceSha256 = new string('C', 64)
        };

        await RetainAsync(database, retained);
        await RetainAsync(database, twin);

        await using var context = await database.CreateContextAsync();
        var stored = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Select(item => item.ImmutableMessageId)
            .ToListAsync();
        string[] expected = [retainedIdentity, twinIdentity];
        Assert.Equal(
            expected.Order(StringComparer.Ordinal).ToArray(),
            stored.Order(StringComparer.Ordinal).ToArray());

        // Each item is the one the wake asks the mailbox about by its own exact id,
        // and neither answers for its twin's id.
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>();
        var mailbox = TestMailboxId.From(MailboxId);
        var retainedRfc = MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(
            "<rta-eref10@example.invalid>");
        var twinRfc = MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(
            "<rjp-81685@example.invalid>");
        Assert.True(await store.HasRetainedMessageAsync(
            mailbox, retainedIdentity, retainedRfc, CancellationToken.None));
        Assert.True(await store.HasRetainedMessageAsync(
            mailbox, twinIdentity, twinRfc, CancellationToken.None));
        Assert.False(await store.HasRetainedMessageAsync(
            mailbox, twinIdentity, retainedRfc, CancellationToken.None));
        Assert.False(await store.HasRetainedMessageAsync(
            mailbox, retainedIdentity, twinRfc, CancellationToken.None));
    }

    [Fact]
    public async Task ContradictoryIdentityForAnImmutableItemFailsClosed()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);

        await RetainAsync(database, Message("provider-item"));

        await Assert.ThrowsAsync<InvalidDataException>(() => RetainAsync(
            database,
            Message("provider-item", internetMessageIdentity: "<different@example.invalid>")));
    }

    [Fact]
    public async Task AThreadNeverCrossesMailboxScope()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await SeedPollStateAsync(database, "desk", "desk@collisionengineers.co.uk");
        await RetainAsync(database, Message("instructions-item", subject: "instructions message"));
        await RetainAsync(database, Message(
            "desk-item",
            subject: "desk message",
            mailboxId: "desk",
            mailboxAddress: "desk@collisionengineers.co.uk"));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var page = await queries.ListAsync(
            new(TestMailboxId.From(MailboxId), MailFolderScope.Inbox),
            1,
            25,
            CancellationToken.None);
        var detail = Assert.IsType<RetainedMailDetail>(
            await queries.GetAsync(Assert.Single(page.Items).Id, CancellationToken.None));

        Assert.Single(detail.Thread);
        Assert.Equal("instructions message", detail.Thread[0].Subject);
    }

    /// <summary>
    /// The thread's scope is the mailbox, not the folder: the mailbox's Sent
    /// message of the conversation is in it beside the mail it answers, and
    /// each entry names its folder.
    /// </summary>
    [Fact]
    public async Task AThreadHoldsTheMailboxsSentMessagesOfTheConversation()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var received = Message("thread-received", subject: "Inspection");
        await RetainAsync(database, received);
        await RetainAsync(database, SentReply("thread-sent", "Booked for Thursday."));

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(await RetainedIdAsync(database, received), CancellationToken.None));

        Assert.Collection(
            detail.Thread,
            first =>
            {
                Assert.Equal("Inspection", first.Subject);
                Assert.Equal(MailFolderScope.Inbox, first.Folder);
            },
            second =>
            {
                Assert.Equal("RE: Inspection", second.Subject);
                Assert.Equal(MailFolderScope.Sent, second.Folder);
            });
        Assert.Null(detail.Conversation);
    }

    /// <summary>
    /// #2946: a reply sent from Outlook is a kept Sent item naming the e-mail
    /// it answers, without the angle brackets its Graph Message-ID is kept with, so an e-mail that needed a response reads Replied once that
    /// reply goes to its writer. One that never needed it shows no tag.
    /// </summary>
    [Fact]
    public async Task AnOutlookReplyFromTheHoldingMailboxShowsReplied()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var received = Message("reply-received", subject: "Inspection");
        await RetainAsync(database, received);
        await MarkAsync(database, received);
        var untagged = Message("reply-untagged", subject: "Invoice");
        await RetainAsync(database, untagged);
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));

        await RetainAsync(database, NamingReply(
            SentReply("reply-elsewhere", "Passed on."), "reply-received@example.invalid", "garage@example.invalid"));
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));

        await RetainAsync(database, NamingReply(
            SentReply("reply-sent", "Booked for Thursday."), "reply-received@example.invalid", "sender@example.invalid"));
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, received));

        await RetainAsync(database, NamingReply(
            SentReply("reply-invoice", "Paid."), "reply-untagged@example.invalid", "sender@example.invalid"));
        Assert.Equal(RetainedMailResponseTag.None, await ResponseTagAsync(database, untagged));

        // Replied has no x, and neither has an e-mail with no tag; a mark that
        // arrives after the answer is still taken.
        var automation = ActionActor.Automation("client");
        await using var scope = database.CreateAsyncScope();
        var tags = scope.ServiceProvider.GetRequiredService<IRetainedMailResponseTagStore>();
        var answeredId = await RetainedIdAsync(database, received);
        var untaggedId = await RetainedIdAsync(database, untagged);
        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(
            () => tags.RemoveAsync(new(answeredId, automation, "mcp:remove-replied"), default));
        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(
            () => tags.RemoveAsync(new(untaggedId, automation, "mcp:remove-none"), default));
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, received));
        // Staff are not offered the tag on an answered e-mail.
        var messages = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        Assert.False((await messages.GetAsync(untaggedId, CancellationToken.None))!.Summary.OffersResponseNeeded);
        await Assert.ThrowsAsync<RetainedMailResponseTagRefusedException>(
            () => tags.MarkAsync(
                new(untaggedId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), null, "add-answered"), default));
        await tags.MarkAsync(new(untaggedId, automation, "The sender chases.", "mcp:mark-late"), default);
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, untagged));
    }

    /// <summary>
    /// #3024: a template sets Response Needed with no mark stored. A member of
    /// staff's add on that e-mail writes nothing and answers marked.
    /// </summary>
    [Fact]
    public async Task StaffAddingATagATemplateSetAnswersMarkedAndWritesNothing()
    {
        var database = await shared.FreshAsync();
        var received = await RetainTemplateTaggedAsync(database);
        var id = await RetainedIdAsync(database, received);
        await using var scope = database.CreateAsyncScope();
        var tags = scope.ServiceProvider.GetRequiredService<IRetainedMailResponseTagStore>();

        var added = await tags.MarkAsync(
            new(id, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), null, "add-template"), default);

        Assert.True(added!.IsMarked);
        Assert.False(added.IsRemoved);
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));
        await using var context = await database.CreateContextAsync();
        var reference = id.ToString("D");
        Assert.False(await context.ActionHistory.AnyAsync(item => item.AggregateId == reference));
        Assert.Null((await context.RetainedMailboxMessages.SingleAsync(item => item.Id == id)).ResponseNeededAtUtc);
    }

    /// <summary>#3024: staff remove a template's tag and add it again.</summary>
    [Fact]
    public async Task StaffAddATagATemplateSetAgainAfterRemovingIt()
    {
        var database = await shared.FreshAsync();
        var received = await RetainTemplateTaggedAsync(database);
        var id = await RetainedIdAsync(database, received);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        await using var scope = database.CreateAsyncScope();
        var tags = scope.ServiceProvider.GetRequiredService<IRetainedMailResponseTagStore>();

        await tags.RemoveAsync(new(id, staff, "remove-template"), default);
        Assert.Equal(RetainedMailResponseTag.None, await ResponseTagAsync(database, received));
        var added = await tags.MarkAsync(new(id, staff, null, "add-removed"), default);

        Assert.True(added!.IsMarked);
        Assert.False(added.IsRemoved);
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));
        await using var context = await database.CreateContextAsync();
        var reference = id.ToString("D");
        Assert.Equal(2, await context.ActionHistory.CountAsync(item => item.AggregateId == reference));
        var retained = await context.RetainedMailboxMessages.SingleAsync(item => item.Id == id);
        Assert.Equal(staff.SubjectId, retained.ResponseNeededBySubjectId);
        Assert.Null(retained.ResponseNeededRemovedAtUtc);
    }

    /// <summary>
    /// #2993: a template's tag is answered like a stored mark. A kept Sent
    /// item that names the e-mail but goes to someone else is no answer; one
    /// that goes to its writer turns it Replied, and no mark is written.
    /// </summary>
    [Fact]
    public async Task ATemplatesResponseNeededShowsRepliedOnceTheMailboxAnswered()
    {
        var database = await shared.FreshAsync();
        var received = await RetainTemplateTaggedAsync(database);
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));

        await RetainAsync(database, NamingReply(
            SentReply("template-passed-on", "Passed on."), "template-tagged@example.invalid", "garage@example.invalid"));
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));

        await RetainAsync(database, NamingReply(
            SentReply("template-answered", "Booked for Thursday."), "template-tagged@example.invalid", "sender@example.invalid"));
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, received));
        await using var context = await database.CreateContextAsync();
        var retained = await context.RetainedMailboxMessages.SingleAsync(
            item => item.ImmutableMessageId == received.ImmutableMessageId);
        Assert.Null(retained.ResponseNeededAtUtc);
        Assert.Null(retained.ResponseNeededRemovedAtUtc);
    }

    /// <summary>A received e-mail whose tag comes from a template alone.</summary>
    private static async Task<RetainedMailboxMessage> RetainTemplateTaggedAsync(LocalDbTestDatabase database)
    {
        await SeedPollStateAsync(database);
        var received = Message("template-tagged", subject: "Inspection");
        await RetainAsync(database, received);
        await StoreClassifiedReceiptAsync(
            database, received, MailClassificationResult.Classified(
                MailCategory.NewInstruction, [], "fixture", "test", 1, needsResponse: true));
        return received;
    }

    /// <summary>
    /// #2946: an instruction forwarded in by staff is answered when the
    /// forwarding mailbox answered the original, and the forward itself, which
    /// names the original too, is no answer.
    /// </summary>
    [Fact]
    public async Task AForwardInInstructionsIsRepliedWhenTheForwardingMailboxAnsweredTheOriginal()
    {
        const string deskMailboxId = "desk-mailbox";
        const string deskAddress = "desk@collisionengineers.co.uk";
        const string original = "original@qdosassist.co.uk";
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await SeedPollStateAsync(database, deskMailboxId, deskAddress);
        var forward = Message("message-forwarded", senderAddress: deskAddress, senderDisplayName: "Desk");
        forward = forward with
        {
            Metadata = forward.Metadata with { InReplyToIdentities = [AsReplyHeader(original)] }
        };
        await RetainAsync(database, forward);
        await StoreForwardRouteAsync(database, forward, deskAddress, "original@qdosassist.co.uk");
        await MarkAsync(database, forward);

        var sentForward = Message(
            "forward-sent",
            senderAddress: deskAddress,
            internetMessageIdentity: "<message-forwarded@example.invalid>",
            mailboxId: deskMailboxId,
            mailboxAddress: deskAddress) with
        {
            Folder = MailFolderScope.Sent
        };
        sentForward = InConversation(sentForward, "desk-conversation");
        await RetainAsync(database, NamingReply(sentForward, original, "intake@collisionengineers.co.uk"));
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, forward));

        var answer = Message(
            "original-answer",
            senderAddress: deskAddress,
            mailboxId: deskMailboxId,
            mailboxAddress: deskAddress) with
        {
            Folder = MailFolderScope.Sent
        };
        await RetainAsync(database, NamingReply(
            InConversation(answer, "desk-conversation"), original, "original@qdosassist.co.uk"));
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, forward));
    }

    /// <summary>
    /// #2946: where no Sent copy of the forward is kept, the original the
    /// forwarding mailbox received, under its bracketed Graph Message-ID, leads
    /// to the conversation that answered it.
    /// </summary>
    [Fact]
    public async Task AForwardIsRepliedThroughTheOriginalItsForwarderReceived()
    {
        const string deskMailboxId = "desk-mailbox";
        const string deskAddress = "desk@collisionengineers.co.uk";
        const string original = "held-original@qdosassist.co.uk";
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await SeedPollStateAsync(database, deskMailboxId, deskAddress);
        var forward = Message("message-forwarded", senderAddress: deskAddress, senderDisplayName: "Desk");
        forward = forward with
        {
            Metadata = forward.Metadata with { InReplyToIdentities = [AsReplyHeader(original)] }
        };
        await RetainAsync(database, forward);
        await StoreForwardRouteAsync(database, forward, deskAddress, "original@qdosassist.co.uk");
        await MarkAsync(database, forward);
        await RetainAsync(database, InConversation(
            Message(
                "desk-original",
                senderAddress: "original@qdosassist.co.uk",
                internetMessageIdentity: $"<{original}>",
                mailboxId: deskMailboxId,
                mailboxAddress: deskAddress),
            "desk-conversation"));
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, forward));

        var answer = Message(
            "held-original-answer",
            senderAddress: deskAddress,
            mailboxId: deskMailboxId,
            mailboxAddress: deskAddress) with
        {
            Folder = MailFolderScope.Sent
        };
        await RetainAsync(database, NamingReply(
            InConversation(answer, "desk-conversation"), original, "original@qdosassist.co.uk"));
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, forward));
    }

    /// <summary>
    /// #2946: a Pegasus reply from another mailbox carries no reply header, so
    /// the send names the e-mail, and it counts only once observed Sent.
    /// </summary>
    [Fact]
    public async Task APegasusReplyFromAnotherMailboxShowsRepliedOnlyOnceSent()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var received = Message("pegasus-received");
        await RetainAsync(database, received);
        await MarkAsync(database, received);
        var receivedId = await RetainedIdAsync(database, received);

        var operationId = await SeedReplyOperationAsync(
            database, receivedId, StaffMailPurpose.GeneralCorrespondence, "sender@example.invalid",
            StaffMailState.Submitted);
        Assert.Equal(RetainedMailResponseTag.ResponseNeeded, await ResponseTagAsync(database, received));

        await using (var context = await database.CreateContextAsync())
        {
            var operation = await context.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operationId);
            operation.State = StaffMailState.Sent;
            await context.SaveChangesAsync();
        }
        Assert.Equal(RetainedMailResponseTag.Replied, await ResponseTagAsync(database, received));
    }

    [Theory]
    [InlineData(StaffMailPurpose.CaseReport, "reports@principal.example.invalid", RetainedMailResponseTag.Replied)]
    [InlineData(StaffMailPurpose.CaseChaser, "garage@example.invalid", RetainedMailResponseTag.ResponseNeeded)]
    [InlineData(StaffMailPurpose.CaseChaser, "sender@example.invalid", RetainedMailResponseTag.Replied)]
    public async Task APegasusReplyCountsByWhoItGoesToUnlessItSendsTheReport(
        StaffMailPurpose purpose, string recipient, RetainedMailResponseTag expected)
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var received = Message("purpose-received");
        await RetainAsync(database, received);
        await MarkAsync(database, received);
        await SeedReplyOperationAsync(
            database, await RetainedIdAsync(database, received), purpose, recipient, StaffMailState.Sent);

        Assert.Equal(expected, await ResponseTagAsync(database, received));
    }

    private static RetainedMailboxMessage NamingReply(
        RetainedMailboxMessage sent, string named, string recipient) => sent with
    {
        Metadata = sent.Metadata with { InReplyToIdentities = [AsReplyHeader(named)], ToAddresses = [recipient] }
    };

    /// <summary>
    /// A Message-ID as it is stored from a reply header: canonical, and given
    /// here without the angle brackets MimeKit strips.
    /// </summary>
    private static string AsReplyHeader(string identity) =>
        MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(identity);

    private static RetainedMailboxMessage InConversation(
        RetainedMailboxMessage message, string conversation) => message with
    {
        Metadata = message.Metadata with { ConversationIdentity = conversation }
    };

    private static async Task MarkAsync(LocalDbTestDatabase database, RetainedMailboxMessage message)
    {
        var id = await RetainedIdAsync(database, message);
        await using var context = await database.CreateContextAsync();
        var retained = await context.RetainedMailboxMessages.SingleAsync(item => item.Id == id);
        retained.ResponseNeededAtUtc = ReceivedAtUtc;
        retained.ResponseNeededBySubjectId = "automation";
        await context.SaveChangesAsync();
    }

    private static async Task<RetainedMailResponseTag> ResponseTagAsync(
        LocalDbTestDatabase database, RetainedMailboxMessage message)
    {
        var id = await RetainedIdAsync(database, message);
        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(id, CancellationToken.None));
        return detail.Summary.ResponseTag;
    }

    private static async Task<Guid> SeedReplyOperationAsync(
        LocalDbTestDatabase database,
        Guid retainedMessageId,
        StaffMailPurpose purpose,
        string recipient,
        StaffMailState state)
    {
        var operationId = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        context.Set<StaffMailSendOperationEntity>().Add(new()
        {
            Id = operationId,
            ActorKind = ActorKind.Staff,
            ActorSubjectId = Guid.NewGuid().ToString("D"),
            MailboxId = TestMailboxId.From(MailboxId),
            MailboxGeneration = 1,
            OperationKey = $"response-reply-{operationId:N}",
            PayloadHash = new string('d', 64),
            Purpose = purpose,
            ContextId = Guid.NewGuid(),
            ContextVersion = 1,
            ComposeMode = StaffMailComposeMode.Reply,
            OriginalRetainedMessageId = retainedMessageId,
            RecipientsJson = JsonSerializer.Serialize(new
            {
                To = new[] { new StaffMailRecipient(recipient, null) },
                Cc = Array.Empty<StaffMailRecipient>()
            }),
            Subject = "RE: An instruction",
            Body = "Booked for Thursday.",
            AttachmentsJson = "[]",
            State = state,
            CorrelationMarker = $"marker-{operationId:N}",
            CreatedAtUtc = ReceivedAtUtc.AddHours(1),
            RequestedAtUtc = ReceivedAtUtc.AddHours(1),
            Version = 1,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
        return operationId;
    }

    private static Task<IntakeReceipt> StoreForwardRouteAsync(
        LocalDbTestDatabase database,
        RetainedMailboxMessage message,
        string forwarder,
        string originalSender) => database.StoreAsync(new(
        SourceFileName: "message-forwarded.eml",
        MediaType: "message/rfc822",
        SourceLength: 1,
        SourceHash: new string('B', 64),
        SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
        ReceivedAtUtc: ReceivedAtUtc,
        ProcessedAtUtc: ReceivedAtUtc,
        Actor: "system-worker:approved-inbox-poller",
        Decision: IntakeDecision.NeedsSorting,
        DecisionReason: "Fixture evaluation.",
        Evidence: [],
        Fields: [],
        InstructionDraft: null,
        MissingFields: [],
        FailureCode: null,
        FailureReason: null,
        SourceReaderKey: "protocol_reader",
        SourceReaderVersion: "1",
        ExtractionPolicyKey: "protocol_policy",
        ExtractionPolicyVersion: 1,
        Assets: [],
        MailRouteDecision: new(
            MailRouteDisposition.Accepted,
            new("QDOS", MailRouteKind.DirectPrincipal, "QDOS"),
            [],
            "Fixture accepted route.",
            "qdos_mail_route",
            1,
            [new(forwarder, "transport")],
            [new(originalSender, "inline forward")],
            new(originalSender, "inline forward"))));

    /// <summary>
    /// Two conversation ids in one mailbox can differ only by the case of one letter,
    /// and the database used to read them as one conversation (#2438). The thread is
    /// the exact conversation of the message asked for, so each reads its own.
    /// </summary>
    [Fact]
    public async Task TwoConversationIdsDifferingOnlyByCaseDoNotReadAsOneThread()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var first = Message(
            "exact-thread-first",
            subject: "The first instruction",
            internetMessageIdentity: "<exact-thread-first@example.invalid>") with
        {
            SourceSha256 = new string('B', 64)
        };
        var second = Message(
            "exact-thread-second",
            subject: "The second instruction",
            internetMessageIdentity: "<exact-thread-second@example.invalid>") with
        {
            SourceSha256 = new string('C', 64)
        };
        // The helper keeps every message in "conversation-1"; this one's differs
        // from it by the case of its first letter only.
        second = second with
        {
            Metadata = second.Metadata with { ConversationIdentity = "Conversation-1" }
        };

        await RetainAsync(database, first);
        await RetainAsync(database, second);

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var firstDetail = Assert.IsType<RetainedMailDetail>(await queries.GetAsync(
            await RetainedIdAsync(database, first), CancellationToken.None));
        var secondDetail = Assert.IsType<RetainedMailDetail>(await queries.GetAsync(
            await RetainedIdAsync(database, second), CancellationToken.None));

        Assert.Equal("The first instruction", Assert.Single(firstDetail.Thread).Subject);
        Assert.Equal("The second instruction", Assert.Single(secondDetail.Thread).Subject);
    }

    /// <summary>
    /// Asked for, the conversation holds the received and the sent message
    /// oldest first, each with its own words and its attachments; the
    /// received message the reply quotes is not repeated.
    /// </summary>
    [Fact]
    public async Task TheConversationHoldsReceivedAndSentMessagesOldestFirst()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var received = Message(
            "conversation-received",
            subject: "Inspection",
            bodyPlainText: "Please inspect AB12CDE on Thursday.");
        await RetainAsync(database, received);
        var sent = SentReply("conversation-sent", "Booked for Thursday.");
        await RetainAsync(database, sent);
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        await SeedConversationReceiptAsync(database, received, receiptId, assetId, "Please inspect AB12CDE on Thursday.");

        await using var scope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(
                await RetainedIdAsync(database, received),
                CancellationToken.None,
                withConversation: true));

        Assert.Equal(2, detail.Thread.Count);
        var receivedId = await RetainedIdAsync(database, received);
        var sentId = await RetainedIdAsync(database, sent);
        Assert.Collection(
            Assert.IsAssignableFrom<IReadOnlyList<RetainedMailConversationMessage>>(detail.Conversation),
            first =>
            {
                Assert.Equal(receivedId, first.Id);
                Assert.Equal(RetainedMailDirection.Received, first.Direction);
                Assert.Equal("sender@example.invalid", first.SenderAddress);
                Assert.Equal("A Sender", first.SenderDisplayName);
                Assert.Equal((DateTimeOffset?)ReceivedAtUtc, first.ReceivedAtUtc);
                Assert.Equal("Please inspect AB12CDE on Thursday.", first.Text);
                Assert.Equal(receiptId, first.IntakeReceiptId);
                var attachment = Assert.Single(first.Attachments);
                Assert.Equal("estimate.pdf", attachment.FileName);
                Assert.True(attachment.IsSearchable);
                Assert.Equal(assetId, attachment.IntakeAssetId);
            },
            second =>
            {
                Assert.Equal(sentId, second.Id);
                Assert.Equal(RetainedMailDirection.Sent, second.Direction);
                Assert.Equal(MailboxAddress, second.SenderAddress);
                Assert.Equal("Booked for Thursday.", second.Text);
                Assert.Null(second.IntakeReceiptId);
                var attachment = Assert.Single(second.Attachments);
                Assert.Equal("estimate.pdf", attachment.FileName);
                Assert.Null(attachment.IntakeAssetId);
            });
    }

    /// <summary>
    /// Whether a kept message's original has HTML round-trips, null for a row
    /// kept before it was recorded. The original's facts are read without the
    /// body: the receipt on the message's channel, its folder and whether a
    /// member of staff forwarded it; and the conversation says which messages
    /// offer their view as sent.
    /// </summary>
    [Fact]
    public async Task TheOriginalOfAKeptMessageIsReadWithItsReceiptFolderAndFormatting()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var forwarded = Message(
            "original-forwarded",
            senderAddress: "desk@collisionengineers.co.uk",
            senderDisplayName: "Desk",
            toAddresses: [MailboxAddress]);
        forwarded = forwarded with { Metadata = forwarded.Metadata with { HasHtmlBody = true } };
        await RetainAsync(database, forwarded);
        var sent = SentReply("original-sent", "Booked for Thursday.");
        sent = sent with { Metadata = sent.Metadata with { HasHtmlBody = false } };
        await RetainAsync(database, sent);
        var older = Message("original-older", receivedAtUtc: ReceivedAtUtc.AddMinutes(5));
        await RetainAsync(database, older);
        // Rows are write-once: the same message polled again with the fact is
        // the row already kept, not a contradiction, and the row is unchanged.
        await RetainAsync(database, older with { Metadata = older.Metadata with { HasHtmlBody = true } });
        var receipt = await database.StoreAsync(ReceiptDraft(forwarded, null) with
        {
            MailRouteDecision = new(
                MailRouteDisposition.Accepted,
                new("QDOS", MailRouteKind.DirectPrincipal, "QDOS"),
                [],
                "Fixture accepted route.",
                "qdos_mail_route",
                1,
                [new("desk@collisionengineers.co.uk", "transport")],
                [new("original@qdosassist.co.uk", "inline forward")],
                new("original@qdosassist.co.uk", "inline forward"))
        });
        var forwardedId = await RetainedIdAsync(database, forwarded);
        var sentId = await RetainedIdAsync(database, sent);
        var olderId = await RetainedIdAsync(database, older);

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();

        Assert.Equal(
            new RetainedMailOriginal(receipt.Id, new string('A', 64), MailFolderScope.Inbox, true, true),
            await queries.GetOriginalAsync(forwardedId, CancellationToken.None));
        Assert.Equal(
            new RetainedMailOriginal(null, new string('A', 64), MailFolderScope.Sent, false, false),
            await queries.GetOriginalAsync(sentId, CancellationToken.None));
        Assert.Equal(
            new RetainedMailOriginal(null, new string('A', 64), MailFolderScope.Inbox, false, null),
            await queries.GetOriginalAsync(olderId, CancellationToken.None));
        Assert.Null(await queries.GetOriginalAsync(Guid.NewGuid(), CancellationToken.None));

        var detail = Assert.IsType<RetainedMailDetail>(
            await queries.GetAsync(forwardedId, CancellationToken.None, withConversation: true));
        var conversation = Assert.IsAssignableFrom<IReadOnlyList<RetainedMailConversationMessage>>(detail.Conversation);
        var forwardedRow = Assert.Single(conversation, row => row.Id == forwardedId);
        Assert.True(forwardedRow.OffersAsSent);
        Assert.Equal(new string('A', 64), forwardedRow.AsSentVersion);
        Assert.False(Assert.Single(conversation, row => row.Id == sentId).OffersAsSent);
        Assert.False(Assert.Single(conversation, row => row.Id == olderId).OffersAsSent);
        Assert.All(conversation.Where(row => row.Id is null), row => Assert.False(row.OffersAsSent));
    }

    /// <summary>
    /// The conversation is read in a fixed number of statements: six members
    /// send no more than three. The first read warms whatever the read keeps.
    /// </summary>
    [Fact]
    public async Task TheConversationReadSendsNoMoreStatementsForMoreMembers()
    {
        var statements = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        await SeedPollStateAsync(database);
        for (var member = 0; member < 3; member++)
        {
            await AddConversationMemberAsync(database, member);
        }

        var openedId = await database.ScalarAsync<Guid>(
            "SELECT Id FROM RetainedMailboxMessages WHERE ImmutableMessageId = 'growth-0';");
        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        await queries.GetAsync(openedId, CancellationToken.None, withConversation: true);

        statements.Reset();
        var three = await queries.GetAsync(openedId, CancellationToken.None, withConversation: true);
        var threeStatements = statements.Count;
        for (var member = 3; member < 6; member++)
        {
            await AddConversationMemberAsync(database, member);
        }

        statements.Reset();
        var six = await queries.GetAsync(openedId, CancellationToken.None, withConversation: true);

        Assert.Equal(3, three?.Conversation?.Count);
        Assert.Equal(6, six?.Conversation?.Count);
        Assert.Equal(threeStatements, statements.Count);
    }

    [Fact]
    public async Task PagingIsStableAndComplete()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        for (var index = 0; index < 6; index++)
        {
            await RetainAsync(
                database,
                Message($"message-{index}", receivedAtUtc: ReceivedAtUtc.AddMinutes(index)));
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var seen = new List<Guid>();
        for (var page = 1; page <= 3; page++)
        {
            var slice = await queries.ListAsync(
                new(null, MailFolderScope.Inbox),
                page,
                2,
                CancellationToken.None);
            Assert.Equal(6, slice.TotalCount);
            Assert.Equal(3, slice.TotalPages);
            Assert.Equal(2, slice.Items.Count);
            seen.AddRange(slice.Items.Select(item => item.Id));
        }

        // No overlap and no gap: every retained message is reachable exactly once.
        Assert.Equal(6, seen.Distinct().Count());
        var newest = await queries.ListAsync(
            new(null, MailFolderScope.Inbox),
            1,
            2,
            CancellationToken.None);
        Assert.Equal(ReceivedAtUtc.AddMinutes(5), newest.Items[0].ReceivedAtUtc);
    }

    [Fact]
    public async Task TheReceiptAndCaseJoinLightsUpWithoutTouchingTheRetainedRow()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("message-1");
        await RetainAsync(database, message);

        await database.StoreAsync(new(
            SourceFileName: "message-1.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: new string('A', 64),
            SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
            ReceivedAtUtc: ReceivedAtUtc,
            ProcessedAtUtc: ReceivedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: []));

        await using var scope = database.CreateAsyncScope();
        var page = await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);

        var summary = Assert.Single(page.Items);
        Assert.Equal(IntakeDecision.NeedsSorting, summary.ProcessingOutcome);
        Assert.NotNull(summary.IntakeReceiptId);
        Assert.Null(summary.CaseId);
    }

    /// <summary>
    /// MAIL-005: the automatic allocation route records its created case on the
    /// succeeded attempt and writes no CaseIntakeLinks row — the summary must
    /// still resolve the case, so the Inbox never shows an allocated message
    /// as waiting for allocation.
    /// </summary>
    [Fact]
    public async Task ASucceededAllocationAttemptResolvesTheCaseWithoutALinkRow()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("message-1");
        await RetainAsync(database, message);

        var stored = await database.StoreAsync(new(
            SourceFileName: "message-1.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: new string('A', 64),
            SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
            ReceivedAtUtc: ReceivedAtUtc,
            ProcessedAtUtc: ReceivedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.CaseCreated,
            DecisionReason: "Fixture allocation-eligible instruction.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: []));

        var caseId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {stored.Id}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {"mail-005-fixture"}, {new string('B', 64)}, {"Automatic allocation fixture."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS26099"})");
        }

        await using var scope = database.CreateAsyncScope();
        var page = await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);

        var summary = Assert.Single(page.Items);
        Assert.Equal(caseId, summary.CaseId);
        Assert.Equal("QDOS26099", summary.CaseReference);
        Assert.Equal("Case created", Pegasus.Web.Pages.Mail.MessageModel.OutcomeLabel(summary));
    }

    [Fact]
    public async Task CorrectionIsAtomicAppendOnlyAndProtectedFromAutomatedReevaluation()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("message-correction");
        await RetainAsync(database, message);
        var original = MailClassificationResult.Unclassified(
            [new("accepted-route", false, "No accepted route matched.")],
            "No supported category matched.",
            "shared-mail-policy",
            4);
        await StoreClassifiedReceiptAsync(database, message, original);

        Guid retainedId;
        await using (var readScope = database.CreateAsyncScope())
        {
            retainedId = Assert.Single((await readScope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .ListAsync(
                    new(null, MailFolderScope.Inbox, NoCaseFound: true),
                    1,
                    25,
                    CancellationToken.None)).Items).Id;
            var service = readScope.ServiceProvider.GetRequiredService<CorrectRetainedMailClassification>();
            // An acknowledgement is correspondence: no category.
            var corrected = await service.ExecuteAsync(
                ActionActor.Staff(Guid.Parse("11111111-1111-1111-1111-111111111111"), [StaffRole.User]),
                new(retainedId, 1, null, "The retained reply is an acknowledgement."));
            Assert.Equal(2, corrected!.Version);
            Assert.Equal(original.Predicates, corrected.Current.Predicates);
            Assert.Single(corrected.History);

            await Assert.ThrowsAsync<MailClassificationConcurrencyException>(() => service.ExecuteAsync(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                new(retainedId, 1, null, "Stale correction.")));
        }

        // A later processor replay must not erase an accepted human correction.
        await StoreClassifiedReceiptAsync(
            database,
            message,
            MailClassificationResult.Classified(
                MailCategory.NewInstruction,
                [],
                "Automated replay.",
                "shared-mail-policy",
                5));

        await using var finalScope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await finalScope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(retainedId, CancellationToken.None));
        Assert.Null(detail.Classification!.Current.Category);
        Assert.Equal(4, detail.Classification.Current.PolicyVersion);
        Assert.Single(detail.Classification.History);
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeMailClassificationHistory"));
    }

    [Fact]
    public async Task PreChangeCorrectionHistoryWithOpensQueryAndNoCategoryReadsCleanly()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("message-prechange-history");
        await RetainAsync(database, message);
        var original = MailClassificationResult.Unclassified(
            [new("pav-dispute", true, "Matched PAV dispute sentence.")],
            "Matched pre-accident-value query criterion.",
            "principal_mail_classification",
            4,
            opensQuery: true,
            queryCategoryType: Pegasus.Core.Workflow.CaseQueryCategoryType.ClientQuery,
            queryCategory: Pegasus.Core.Workflow.CaseQueryCategory.Pav);
        await StoreClassifiedReceiptAsync(database, message, original);

        Guid retainedId;
        await using (var scope = database.CreateAsyncScope())
        {
            retainedId = Assert.Single((await scope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .ListAsync(
                    new(null, MailFolderScope.Inbox, NoCaseFound: true),
                    1,
                    25,
                    CancellationToken.None)).Items).Id;
            var service = scope.ServiceProvider.GetRequiredService<CorrectRetainedMailClassification>();
            await service.ExecuteAsync(
                ActionActor.Staff(Guid.Parse("11111111-1111-1111-1111-111111111111"), [StaffRole.User]),
                new(retainedId, 1, null, "Corrected from the Inbox."));
        }

        // Simulate a historical correction snapshot written before query categories existed.
        const string preChangeBeforeJson =
            """{"outcome":1,"category":null,"isReplyContext":false,"predicates":[{"key":"pav-dispute","matched":true,"detail":"Matched PAV dispute sentence."}],"reason":"Matched pre-accident-value query criterion.","policyKey":"principal_mail_classification","policyVersion":4,"caseType":null,"standaloneAuditReport":null,"opensQuery":true}""";
        await using (var context = await database.CreateContextAsync())
        {
            var historyRow = await context.Set<IntakeMailClassificationHistoryEntity>().SingleAsync();
            historyRow.BeforeJson = preChangeBeforeJson;
            await context.SaveChangesAsync();
        }

        await using var readScope = database.CreateAsyncScope();
        var dossier = Assert.IsType<MailClassificationDossier>(await readScope.ServiceProvider
            .GetRequiredService<IRetainedMailClassificationStore>()
            .GetClassificationAsync(retainedId, CancellationToken.None));
        var historyEntry = Assert.Single(dossier.History);
        Assert.True(historyEntry.Before.OpensQuery);
        Assert.Null(historyEntry.Before.QueryCategoryType);
        Assert.Null(historyEntry.Before.QueryCategory);

        var detail = Assert.IsType<RetainedMailDetail>(await readScope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(retainedId, CancellationToken.None));
        var detailEntry = Assert.Single(detail.Classification!.History);
        Assert.True(detailEntry.Before.OpensQuery);
        Assert.Null(detailEntry.Before.QueryCategoryType);
        Assert.Null(detailEntry.Before.QueryCategory);
    }

    [Fact]
    public async Task ReevaluationNeverRemovesOrOverwritesACorrectedClassification()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("message-reevaluated-correction");
        await RetainAsync(database, message);
        await StoreClassifiedReceiptAsync(
            database,
            message,
            MailClassificationResult.Unclassified([], "No supported category matched.", "shared-mail-policy", 4));

        Guid retainedId;
        await using (var scope = database.CreateAsyncScope())
        {
            var listed = Assert.Single((await scope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .ListAsync(
                    new(null, MailFolderScope.Inbox, NoCaseFound: true),
                    1,
                    25,
                    CancellationToken.None)).Items);
            // The list row carries the version a correction from the list names.
            Assert.Equal(1, listed.ClassificationVersion);
            retainedId = listed.Id;
            await scope.ServiceProvider.GetRequiredService<CorrectRetainedMailClassification>().ExecuteAsync(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                new(retainedId, 1, null, "An acknowledgement."));
        }

        // A re-evaluation that classifies nothing, then one that classifies
        // differently: neither touches the correction or its history.
        foreach (var fresh in new MailClassificationResult?[]
        {
            null,
            MailClassificationResult.Classified(
                MailCategory.NewInstruction,
                [],
                "Automated re-evaluation.",
                "shared-mail-policy",
                5,
                CaseType.Inspection)
        })
        {
            await using var scope = database.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>()
                .ReplaceEvaluationAsync(ReceiptDraft(message, fresh), CancellationToken.None);
        }

        await using var finalScope = database.CreateAsyncScope();
        var detail = Assert.IsType<RetainedMailDetail>(await finalScope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .GetAsync(retainedId, CancellationToken.None));
        Assert.Equal(2, detail.Classification!.Version);
        Assert.Equal(2, detail.Summary.ClassificationVersion);
        Assert.Null(detail.Classification.Current.Category);
        Assert.Single(detail.Classification.History);
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeMailClassificationHistory"));
    }

    [Fact]
    public async Task CorrectingToAndFromTriageRequestKeepsTheReceiptsAcceptedMatchInStep()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message("message-triage-correction");
        await RetainAsync(database, message);
        var stored = await StoreClassifiedReceiptAsync(
            database,
            message,
            MailClassificationResult.Unclassified([], "No supported category matched.", "shared-mail-policy", 4));

        await using var scope = database.CreateAsyncScope();
        var retainedId = Assert.Single((await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .ListAsync(
                new(null, MailFolderScope.Inbox, NoCaseFound: true),
                1,
                25,
                CancellationToken.None)).Items).Id;
        var correct = scope.ServiceProvider.GetRequiredService<CorrectRetainedMailClassification>();
        var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        // To Triage request: the staff match joins the evidence and the receipt moves on.
        await correct.ExecuteAsync(
            actor,
            new(retainedId, 1, MailCategory.TriageRequest, "A Triage request."));
        var asTriage = (await receipts.GetAsync(stored.Id, CancellationToken.None))!;
        var match = Assert.Single(asTriage.Evidence, item => item.Finding == IntakeEvidenceFinding.AcceptedTriageMatch);
        Assert.Equal(IntakeEvidenceSource.StaffCorrection, match.Source);
        Assert.Equal("shared-mail-policy", match.MatcherKey);
        Assert.Equal(stored.Version + 1, asTriage.Version);
        Assert.True(ProcessIntake.IsTriageRequest(asTriage));

        // Away again: the match goes with it.
        await correct.ExecuteAsync(
            actor,
            new(retainedId, 2, null, "An autoreply after all."));
        var asAutoreply = (await receipts.GetAsync(stored.Id, CancellationToken.None))!;
        Assert.DoesNotContain(asAutoreply.Evidence, item => item.Finding == IntakeEvidenceFinding.AcceptedTriageMatch);
        Assert.Equal(stored.Version + 2, asAutoreply.Version);
        Assert.False(ProcessIntake.IsTriageRequest(asAutoreply));
    }

    [Fact]
    public async Task OneCorrectionPolicyAppliesIdenticallyAndIndependentlyAcrossMailboxes()
    {
        // engineers@collisionengineers.co.uk is one of the four documented
        // mailboxes ("Mailbox allowlist, activation and wipe"); the
        // second mailbox identity must never be a fabricated address.
        const string secondMailboxId = "engineers";
        const string secondMailboxAddress = "engineers@collisionengineers.co.uk";
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await SeedPollStateAsync(database, secondMailboxId, secondMailboxAddress);
        var messages = new[]
        {
            Message("message-shared-policy-a"),
            Message(
                "message-shared-policy-b",
                mailboxId: secondMailboxId,
                mailboxAddress: secondMailboxAddress)
        };

        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;

        // The registered policy decides the outcome, not a literal: a Triage
        // phrase in the body and an Audit notification title in an
        // attachment are two of the policy's real predicates, and they
        // legitimately match at once, so the registered QDOS policy itself
        // produces the Unclassified outcome (no winner invented) exercised below. If DI ever bound a
        // different policy, or the policy's predicate logic regressed, this
        // call -- not a fabricated result -- would change and the
        // assertions below would fail.
        var policy = Assert.Single(services.GetServices<IMailClassificationPolicy>(),
            candidate => candidate.PrincipalCode == "QDOS");
        var original = policy.Classify(new(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.EmailBody, "message body", "Triage Only Request. See attached."),
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "message, attachment 1, instructions.pdf",
                    "AUDIT REPORT NOTIFICATION\nOur Ref: 12345/1")
            ],
            [],
            [],
            false));
        Assert.Equal(MailClassificationOutcome.Unclassified, original.Outcome);
        Assert.Equal(PrincipalMailClassificationPolicy.Key, original.PolicyKey);
        Assert.Equal(PrincipalMailClassificationPolicy.Version, original.PolicyVersion);

        foreach (var message in messages)
        {
            await RetainAsync(database, message);
            await StoreClassifiedReceiptAsync(database, message, original);
        }

        var queries = services.GetRequiredService<IRetainedMailQueries>();
        var command = services.GetRequiredService<CorrectRetainedMailClassification>();
        var actor = ActionActor.Staff(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            [StaffRole.User]);
        var retained = (await queries.ListAsync(
                new(null, MailFolderScope.Inbox, NoCaseFound: true),
                1,
                25,
                CancellationToken.None))
            .Items
            .OrderBy(item => item.MailboxId)
            .ToArray();

        Assert.Equal(
            new[] { TestMailboxId.From(secondMailboxId), TestMailboxId.From(MailboxId) }.Order(),
            retained.Select(item => item.MailboxId));
        foreach (var item in retained)
        {
            var corrected = await command.ExecuteAsync(
                actor,
                new(
                    item.Id,
                    1,
                    null,
                    "The exact retained message is an acknowledgement."));

            Assert.Equal(2, corrected!.Version);
            Assert.Equal(policy.PolicyKey, corrected.Current.PolicyKey);
            Assert.Equal(policy.PolicyVersion, corrected.Current.PolicyVersion);
            Assert.Equal(original.Predicates, corrected.Current.Predicates);
            Assert.Single(corrected.History);
        }

        await Assert.ThrowsAsync<MailClassificationConcurrencyException>(() =>
            command.ExecuteAsync(
                actor,
                new(
                    retained[0].Id,
                    1,
                    null,
                    "A stale correction must not affect either mailbox.")));
        Assert.Null(await command.ExecuteAsync(
            actor,
            new(
                Guid.NewGuid(),
                1,
                null,
                "An unknown retained message must not create a decision.")));
        Assert.Equal(
            2L,
            await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeMailClassificationHistory"));
    }

    [Fact]
    public async Task AForwardedMessageUsesTheProvenOriginalSenderAndRetainsTheForwarder()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message(
            "message-forwarded",
            senderAddress: "desk@collisionengineers.co.uk",
            senderDisplayName: "Desk");
        await RetainAsync(database, message);

        await database.StoreAsync(new(
            SourceFileName: "message-forwarded.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: new string('B', 64),
            SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
            ReceivedAtUtc: ReceivedAtUtc,
            ProcessedAtUtc: ReceivedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: [],
            MailRouteDecision: new(
                MailRouteDisposition.Accepted,
                new("QDOS", MailRouteKind.DirectPrincipal, "QDOS"),
                [],
                "Fixture accepted route.",
                "qdos_mail_route",
                1,
                [new("desk@collisionengineers.co.uk", "transport")],
                [new("original@qdosassist.co.uk", "inline forward")],
                new("original@qdosassist.co.uk", "inline forward"))));

        await using var scope = database.CreateAsyncScope();
        var page = await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);
        var summary = Assert.Single(page.Items);

        Assert.Equal("original@qdosassist.co.uk", summary.EffectiveSenderAddress);
        Assert.Equal("desk@collisionengineers.co.uk", summary.SenderAddress);
        Assert.Equal("Desk", summary.SenderDisplayName);
    }

    /// <summary>
    /// #2920: a staff forward with no stored route decision reads one sender
    /// whichever way it is asked for. The forwarded header block starts well
    /// after the first 600 characters the list carries of each body, and the
    /// single message read it from the whole body, so the two disagreed.
    /// </summary>
    [Fact]
    public async Task AForwardWithNoRouteDecisionReadsTheSameOriginalSenderInTheListAndTheMessage()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message(
            "message-late-header",
            senderAddress: "desk@collisionengineers.co.uk",
            senderDisplayName: "Desk",
            toAddresses: [MailboxAddress],
            bodyPlainText: new string('x', 1500) + "\n\n"
                + "From: Original <original@qdosassist.co.uk>\n"
                + "Sent: 08 July 2031 09:10\n"
                + "To: intake@collisionengineers.co.uk\n"
                + "Subject: Instruction\n\n"
                + "Please inspect AB12CDE on Thursday.");
        await RetainAsync(database, message);

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var listed = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items);
        var detail = Assert.IsType<RetainedMailDetail>(await queries.GetAsync(listed.Id, CancellationToken.None));

        Assert.Equal("original@qdosassist.co.uk", detail.Summary.EffectiveSenderAddress);
        Assert.Equal(detail.Summary.EffectiveSenderAddress, listed.EffectiveSenderAddress);
    }

    /// <summary>
    /// Before intake has read it, the list and the message take the same
    /// sender from the message's own recipients: the quoted sender of a
    /// forward, and the staff sender of a copy.
    /// </summary>
    [Theory]
    [InlineData(true, "original@qdosassist.co.uk")]
    [InlineData(false, "desk@collisionengineers.co.uk")]
    public async Task AStaffMessageNotYetReadShowsOneSenderInTheListAndTheMessage(bool inTo, string expected)
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message(
            "message-not-yet-read",
            senderAddress: "desk@collisionengineers.co.uk",
            senderDisplayName: "Desk",
            bodyPlainText: "Noted.\n\n"
                + "From: Original <original@qdosassist.co.uk>\n"
                + "Sent: 08 July 2031 09:10\n"
                + "To: intake@collisionengineers.co.uk\n"
                + "Subject: Instruction\n\n"
                + "Please inspect AB12CDE on Thursday.",
            toAddresses: [inTo ? MailboxAddress : "handler@qdosassist.co.uk"]));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var listed = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items);
        var detail = Assert.IsType<RetainedMailDetail>(await queries.GetAsync(listed.Id, CancellationToken.None));

        // A pending copy shows no proved original; a copy's own sender is what stands.
        Assert.Equal(expected, listed.EffectiveSenderAddress ?? listed.SenderAddress);
        Assert.Equal(listed.EffectiveSenderAddress, detail.Summary.EffectiveSenderAddress);
    }

    /// <summary>
    /// A stored route decision is the whole answer, including "no one original
    /// sender proved": a forward carrying two originals that the route left for
    /// sorting reads no effective sender in the list and in the message, and the
    /// provisional unwrap (which would take the first header) is for a message
    /// with no decision yet.
    /// </summary>
    [Fact]
    public async Task AForwardWhoseRouteProvedNoSenderIsNotUnwrappedProvisionally()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        var message = Message(
            "message-two-originals",
            senderAddress: "desk@collisionengineers.co.uk",
            senderDisplayName: "Desk",
            toAddresses: [MailboxAddress],
            bodyPlainText:
                "From: Robin Anderson <randerson@qdosassist.co.uk>\n"
                + "Sent: 21 August 2026 11:18 PM\n"
                + "To: Desk <desk@collisionengineers.co.uk>\n"
                + "Subject: Engineer Triage\n\n"
                + "Forwarding the below.\n\n"
                + "From: Alex Bruce <abruce@qdosassist.co.uk>\n"
                + "Sent: 20 August 2026 09:00\n"
                + "To: Robin Anderson <randerson@qdosassist.co.uk>\n"
                + "Subject: Engineer Triage\n\n"
                + "Original request.");
        await RetainAsync(database, message);
        await database.StoreAsync(new(
            SourceFileName: "message-two-originals.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: new string('C', 64),
            SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
            ReceivedAtUtc: ReceivedAtUtc,
            ProcessedAtUtc: ReceivedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: [],
            MailRouteDecision: new(
                MailRouteDisposition.NeedsSorting,
                null,
                [],
                "Two matching forwarded senders remain ambiguous.",
                "qdos_mail_route",
                1,
                [new("desk@collisionengineers.co.uk", "transport")],
                [new("randerson@qdosassist.co.uk", "inline forward"), new("abruce@qdosassist.co.uk", "inline forward")],
                null)));

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var listed = Assert.Single((await queries.ListAsync(
            new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items);
        var detail = Assert.IsType<RetainedMailDetail>(await queries.GetAsync(listed.Id, CancellationToken.None));

        Assert.Null(listed.EffectiveSenderAddress);
        Assert.Null(detail.Summary.EffectiveSenderAddress);
    }

    [Fact]
    public async Task TheMailboxListIsKeptUntilAMailSettingsSaveEvictsIt()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message("message-1"));
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var queries = services.GetRequiredService<IRetainedMailQueries>();

        var first = Assert.Single(await queries.ListMailboxesAsync(CancellationToken.None));
        Assert.True(first.IsPolled);

        // A repeat list, from this scope or another, sends nothing.
        counter.Reset();
        Assert.Equal(first, Assert.Single(await queries.ListMailboxesAsync(CancellationToken.None)));
        await using (var other = database.CreateAsyncScope())
        {
            Assert.Equal(
                first,
                Assert.Single(await other.ServiceProvider.GetRequiredService<IRetainedMailQueries>()
                    .ListMailboxesAsync(CancellationToken.None)));
        }

        Assert.Equal(0, counter.Count);

        // A Mail settings save evicts it: the mailbox now reads as not polled.
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var approved = (await services.GetRequiredService<ListApprovedMailboxes>()
            .ExecuteAsync(actor, CancellationToken.None))
            .Single(item => item.Address == MailboxAddress);
        await services.GetRequiredService<UpdateApprovedMailbox>().ExecuteAsync(
            new UpdateApprovedMailboxRequest(
                approved.Id,
                approved.Address,
                [],
                approved.Version,
                actor,
                "mailbox-list-save",
                approved.MailboxIdentity,
                approved.InboxFolderIdentity,
                "sent-items"),
            CancellationToken.None);
        Assert.False(Assert.Single(await queries.ListMailboxesAsync(CancellationToken.None)).IsPolled);

        // The save's list is kept in turn.
        counter.Reset();
        Assert.Single(await queries.ListMailboxesAsync(CancellationToken.None));
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task AMailboxNoLongerReceivingKeepsItsMessagesAndReportsThatItIsNotPolled()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message("message-1"));

        await using (var context = await database.CreateContextAsync())
        {
            // The seed already has this address receiving, so this is the
            // administrator unticking a mailbox that has already collected mail.
            var mailbox = await context.ApprovedMailboxes
                .SingleAsync(item => item.Address == MailboxAddress);
            mailbox.AllowIncoming = false;
            mailbox.Version++;
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();
        var page = await queries.ListAsync(
            new(null, MailFolderScope.Inbox),
            1,
            25,
            CancellationToken.None);

        Assert.Single(page.Items);
        Assert.False(Assert.Single(await queries.ListMailboxesAsync(CancellationToken.None)).IsPolled);
    }

    [Fact]
    public async Task ASentRowListsUnderSentOnly()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);
        await RetainAsync(database, Message("message-1"));
        await RetainAsync(database, Message(
            "sent-1",
            subject: "Following up",
            senderAddress: MailboxAddress,
            senderDisplayName: null,
            internetMessageIdentity: "<2d08186697a64b43b4dd7295e3832298@pegasus.invalid>") with
        {
            Folder = MailFolderScope.Sent
        });

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IRetainedMailQueries>();

        var sent = await queries.ListAsync(new(null, MailFolderScope.Sent), 1, 25, CancellationToken.None);
        var row = Assert.Single(sent.Items);
        Assert.Equal("Following up", row.Subject);
        Assert.Equal(MailboxAddress, row.SenderAddress);
        Assert.False(sent.HasUnretainedHistory);
        Assert.Equal(1, Assert.Single(await queries.CountManyAsync([new(null, MailFolderScope.Sent)], CancellationToken.None)));

        var inbox = await queries.ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);
        Assert.Equal("message-1", Assert.Single(inbox.Items.Select(item => item.Id).Select(id =>
            sent.Items.Any(sentItem => sentItem.Id == id) ? "sent" : "message-1")));
        Assert.DoesNotContain(inbox.Items, item => item.Id == row.Id);

        var detail = await queries.GetAsync(row.Id, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal(MailFolderScope.Sent, detail!.Folder);
    }

    [Fact]
    public async Task AMailboxThatPolledBeforeRetentionReportsUnretainedHistory()
    {
        var database = await shared.FreshAsync();
        await SeedPollStateAsync(database);

        await using var scope = database.CreateAsyncScope();
        var page = await scope.ServiceProvider
            .GetRequiredService<IRetainedMailQueries>()
            .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.True(page.HasUnretainedHistory);
    }

    [Fact]
    public async Task ARealLocalPollRetainsOneRowFromAnEmlAndASecondRunRetainsNone()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.RetainedMailPersistenceTests",
            Guid.NewGuid().ToString("N"));
        var inboxRoot = Path.Combine(workingRoot, "approved-inbox");
        var inboxFolder = Path.Combine(inboxRoot, "inbox");
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        Directory.CreateDirectory(inboxFolder);
        await File.WriteAllBytesAsync(
            Path.Combine(inboxFolder, "0001-instruction.eml"),
            CreateMessageBytes());

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        inboxRoot));
                });
            await ActivateSeededMailboxAsync(database);

            await using (var scope = database.CreateAsyncScope())
            {
                var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
                Assert.Equal(0, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            Assert.Equal(
                1L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));
            await using var readScope = database.CreateAsyncScope();
            var page = await readScope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None);
            var summary = Assert.Single(page.Items);
            Assert.Equal("original@example.invalid", summary.SenderAddress);
            Assert.Equal("A genuine instruction", summary.Subject);
            Assert.Contains("inspect", summary.BodyExcerpt!, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    private static byte[] CreateMessageBytes()
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Original Sender", "original@example.invalid"));
        message.To.Add(new MailboxAddress("Pegasus", MailboxAddress));
        message.Subject = "A genuine instruction";
        message.Body = new TextPart("plain")
        {
            Text = "Please inspect the vehicle at the address below."
        };
        using var output = new MemoryStream();
        message.WriteTo(output);
        return output.ToArray();
    }

    private static async Task<LocalEmailDisplay> ReadDisplayAsync(Action<MimeMessage> configure)
    {
        var message = new MimeMessage
        {
            Subject = "Reply target fixture",
            Body = new TextPart("plain") { Text = "Body" }
        };
        configure(message);
        await using var stream = new MemoryStream();
        await message.WriteToAsync(stream);
        stream.Position = 0;
        return await LocalEmailDisplayReader.ReadAsync(stream, CancellationToken.None);
    }

    private static RetainedMailboxMessage Message(
        string immutableMessageId,
        string? subject = "An instruction",
        DateTimeOffset? receivedAtUtc = null,
        string? senderAddress = "sender@example.invalid",
        string? senderDisplayName = "A Sender",
        string? internetMessageIdentity = null,
        string mailboxId = MailboxId,
        string mailboxAddress = MailboxAddress,
        string? bodyPlainText = "Please inspect the vehicle.",
        IReadOnlyList<string>? toAddresses = null) => new(
        TestMailboxId.From(mailboxId),
        mailboxAddress,
        immutableMessageId,
        $"{mailboxId.Length}:{mailboxId}{immutableMessageId}",
        receivedAtUtc ?? ReceivedAtUtc,
        1024,
        new string('A', 64),
        new(
            "inbox",
            "conversation-1",
            internetMessageIdentity ?? $"<{immutableMessageId}@example.invalid>",
            [],
            senderAddress,
            senderDisplayName,
            toAddresses ?? ["intake@collisionengineers.co.uk"],
            ["copied@collisionengineers.co.uk"],
            ["reply@example.invalid"],
            subject,
            bodyPlainText,
            [new("estimate.pdf", "application/pdf", 2048)],
            IsRead: false),
        receivedAtUtc ?? ReceivedAtUtc);

    private static async Task RetainAsync(
        LocalDbTestDatabase database,
        RetainedMailboxMessage message)
    {
        await using var scope = database.CreateAsyncScope();
        await scope.ServiceProvider
            .GetRequiredService<EfRetainedMailboxMessageStore>()
            .RetainAsync(message, CancellationToken.None);
    }

    private static Task<Guid> RetainedIdAsync(
        LocalDbTestDatabase database,
        RetainedMailboxMessage message) => database.ScalarAsync<Guid>(
            $"SELECT Id FROM RetainedMailboxMessages WHERE ImmutableMessageId = '{message.ImmutableMessageId}';");

    /// <summary>A reply the mailbox sent in the test conversation, quoting the received instruction.</summary>
    private static RetainedMailboxMessage SentReply(string immutableMessageId, string text) => Message(
        immutableMessageId,
        subject: "RE: Inspection",
        receivedAtUtc: ReceivedAtUtc.AddHours(1),
        senderAddress: MailboxAddress,
        senderDisplayName: null,
        internetMessageIdentity: $"<{immutableMessageId}@pegasus.invalid>",
        bodyPlainText: text + "\n\n"
            + "From: A Sender <sender@example.invalid>\n"
            + "Sent: 08 July 2031 09:10\n"
            + "To: intake@collisionengineers.co.uk\n"
            + "Subject: Inspection\n\n"
            + "Please inspect AB12CDE on Thursday.") with
    {
        Folder = MailFolderScope.Sent
    };

    /// <summary>One received member of the conversation, with its receipt, body text and attachment.</summary>
    private static async Task AddConversationMemberAsync(LocalDbTestDatabase database, int member)
    {
        var text = $"Member {member} of the conversation.";
        var message = Message(
            $"growth-{member}",
            receivedAtUtc: ReceivedAtUtc.AddMinutes(member),
            bodyPlainText: text);
        await RetainAsync(database, message);
        await SeedConversationReceiptAsync(database, message, Guid.NewGuid(), Guid.NewGuid(), text);
    }

    /// <summary>
    /// The mailbox receipt of a retained message: its body search text and its
    /// one attachment, read and kept as an asset.
    /// </summary>
    private static async Task SeedConversationReceiptAsync(
        LocalDbTestDatabase database,
        RetainedMailboxMessage message,
        Guid receiptId,
        Guid assetId,
        string bodyText)
    {
        await using var context = await database.CreateContextAsync();
        var receipt = Receipt(receiptId, message.ExternalReceiptToken);
        receipt.SourceChannel = "mailbox";
        receipt.Assets.Add(AttachmentAsset(assetId, receipt.Id, "message, attachment 1", "estimate.pdf", 2048, "A"));
        receipt.SearchDocuments.AddRange(
        [
            new IntakeSearchDocumentEntity
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = receipt.Id,
                IntakeReceipt = receipt,
                Ordinal = 0,
                SourceLabel = "message body",
                Text = bodyText
            },
            SearchDocument(receipt, 1, "message, attachment 1", "estimate.pdf", "Estimate text.", 0)
        ]);
        context.IntakeReceipts.Add(receipt);
        await context.SaveChangesAsync();
    }

    private static IntakeAssetEntity AttachmentAsset(
        Guid id,
        Guid receiptId,
        string sourceLabel,
        string fileName,
        long contentLength,
        string hashCharacter) => new()
    {
        Id = id,
        IntakeReceiptId = receiptId,
        SourceLabel = sourceLabel,
        FileName = fileName,
        MediaType = "application/pdf",
        Kind = "attachment",
        Disposition = "unidentified",
        ContentLength = contentLength,
        ContentHash = new string(hashCharacter[0], 64),
        StorageKey = $"test:{id:N}"
    };

    private static IntakeSearchDocumentEntity SearchDocument(
        IntakeReceiptEntity receipt,
        int ordinal,
        string sourceLabel,
        string fileName,
        string? text,
        int attachmentOrdinal) => new()
    {
        Id = Guid.NewGuid(),
        IntakeReceiptId = receipt.Id,
        IntakeReceipt = receipt,
        Ordinal = ordinal,
        AttachmentOrdinal = attachmentOrdinal,
        SourceLabel = sourceLabel,
        AttachmentFileName = fileName,
        Text = text
    };

    private static Task<IntakeReceipt> StoreClassifiedReceiptAsync(
        LocalDbTestDatabase database,
        RetainedMailboxMessage message,
        MailClassificationResult classification) => database.StoreAsync(ReceiptDraft(message, classification));

    private static IntakeReceiptDraft ReceiptDraft(
        RetainedMailboxMessage message,
        MailClassificationResult? classification) => new(
            SourceFileName: "message-correction.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: new string('C', 64),
            SourceIdentity: new(IntakeSourceChannel.Mailbox, message.ExternalReceiptToken),
            ReceivedAtUtc: ReceivedAtUtc,
            ProcessedAtUtc: ReceivedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets:
            [
                new(
                    // Stable per message, so a re-evaluation meets the stored asset.
                    new Guid(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(message.ExternalReceiptToken)).AsSpan(0, 16)),
                    "retained source",
                    "message-correction.eml",
                    "message/rfc822",
                    IntakeAssetKind.Source,
                    IntakeAssetDisposition.Source,
                    1,
                    new string('C', 64),
                    $"message-correction-source:{message.ExternalReceiptToken}",
                    null,
                    null,
                    null,
                    null)
            ],
            MailClassificationDecision: classification);

    private static async Task<(Guid CaseId, Guid OtherCaseId)> SeedQueryCasesAsync(
        LocalDbTestDatabase database)
    {
        var originId = Guid.NewGuid();
        var otherOriginId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var otherCaseId = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        context.AddRange(
            Receipt(originId, "origin:query-test"),
            Receipt(otherOriginId, "origin:query-test-other"),
            Case(caseId, principal.Id, principal.SequenceLineageId, originId, 1),
            Case(otherCaseId, principal.Id, principal.SequenceLineageId, otherOriginId, 2),
            Workflow(caseId),
            Workflow(otherCaseId));
        await context.SaveChangesAsync();
        return (caseId, otherCaseId);
    }

    private static IntakeReceiptEntity Receipt(Guid id, string token) => new()
    {
        Id = id,
        SourceFileName = "origin.pdf",
        MediaType = "application/pdf",
        SourceLength = 1,
        SourceHash = new string('0', 64),
        SourceChannel = "manual_upload",
        ExternalReceiptToken = token,
        ReceivedAtUtc = ReceivedAtUtc,
        ProcessedAtUtc = ReceivedAtUtc,
        SourceReaderKey = "query-test",
        SourceReaderVersion = "1",
        Version = 0,
        Decision = "case_created",
        DecisionReason = "Query test.",
        EvidenceJson = "[]",
        FieldsJson = "[]",
        OcrCandidatesJson = "[]"
    };

    private static CaseEntity Case(
        Guid id,
        Guid principalId,
        Guid lineageId,
        Guid originId,
        int sequence) => new()
    {
        Id = id,
        PrincipalId = principalId,
        SequenceLineageId = lineageId,
        Year = 2031,
        Sequence = sequence,
        Reference = $"QDOS3100{sequence}",
        Type = "inspection",
        InitialState = "Review",
        CustodyState = "pending",
        OriginIntakeReceiptId = originId,
        CreatedAtUtc = ReceivedAtUtc,
        Version = 1,
        ConcurrencyToken = Guid.NewGuid()
    };

    private static CaseWorkflowEntity Workflow(Guid caseId) => new()
    {
        CaseId = caseId,
        State = "Review",
        Version = 1,
        ConcurrencyToken = Guid.NewGuid()
    };

    private static void AddAssociation(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        Guid caseId,
        bool active)
    {
        receipt.ManualAssociation = new()
        {
            IntakeReceiptId = receipt.Id,
            CaseId = caseId,
            IsActive = active,
            Version = 0,
            LinkedAtUtc = ReceivedAtUtc,
            UnlinkedAtUtc = active ? null : ReceivedAtUtc.AddMinutes(1),
            ActorKind = "Staff",
            ActorSubjectId = Guid.NewGuid().ToString("D"),
            ActorRolesJson = "[]",
            Reason = "Query test.",
            LastOperationKey = $"query-association:{receipt.Id:N}"
        };
    }

    private static ApprovedInboxMessage PolledMessage(
        string providerIdentity,
        string internetMessageIdentity,
        string cursor) => new(
            providerIdentity,
            $"{providerIdentity}.eml",
            "From: sender@example.invalid\r\nMessage-ID: <stable@example.invalid>\r\n\r\nBody"u8.ToArray(),
            ReceivedAtUtc,
            cursor)
        {
            RetainedMetadata = new(
                "inbox",
                "conversation-1",
                internetMessageIdentity,
                [],
                "sender@example.invalid",
                "Sender",
                [MailboxAddress],
                [],
                ["sender@example.invalid"],
                "Subject",
                "Body",
                [],
                IsRead: false)
        };

    private static async Task<LocalDbTestDatabase> PollDatabaseAsync(IApprovedInboxSource source)
    {
        var artifactRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.RetainedMailIdentityTests",
            Guid.NewGuid().ToString("N"));
        var database = await LocalDbTestDatabase.CreateAsync(
            localArtifactRootFactory: _ => artifactRoot,
            configureServices: services =>
        {
            services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
            services.AddScoped<ReceiveIntake>();
            services.AddLocalApprovedInbox(_ => new(
                LocalApprovedInboxOptions.RequiredRuntimeProfile,
                Path.GetTempPath()));
            services.AddSingleton(source);
        });
        await ActivateSeededMailboxAsync(database);
        return database;
    }

    private static Task ActivateSeededMailboxAsync(LocalDbTestDatabase database) =>
        database.ExecuteAsync(
            $"""
            UPDATE ApprovedMailboxes
            SET MailboxIdentity = '{MailboxId}', InboxFolderIdentity = 'inbox',
                ActivatedAtUtc = '1970-01-01T00:00:00+00:00'
            WHERE Id = '{TestMailboxId.From(MailboxId):D}';
            """);

    /// <summary>
    /// The per-mailbox cursor row a retained message hangs off. The poll makes it
    /// on the way past; a test that writes retained rows directly has to make it
    /// itself, which is the foreign key doing its job.
    /// </summary>
    private static async Task SeedPollStateAsync(
        LocalDbTestDatabase database,
        string mailboxId = MailboxId,
        string mailboxAddress = MailboxAddress)
    {
        await using var context = await database.CreateContextAsync();
        var approvedMailboxId = TestMailboxId.From(mailboxId);
        var approvedMailbox = await context.ApprovedMailboxes.FindAsync(approvedMailboxId);
        if (approvedMailbox is null)
        {
            context.ApprovedMailboxes.Add(new()
            {
                Id = approvedMailboxId,
                Address = mailboxAddress,
                AllowIncoming = true,
                MailboxIdentity = mailboxId,
                InboxFolderIdentity = "inbox",
                ActivatedAtUtc = ReceivedAtUtc.AddDays(-1),
                Version = 1
            });
        }
        else
        {
            approvedMailbox.MailboxIdentity = mailboxId;
            approvedMailbox.InboxFolderIdentity = "inbox";
            approvedMailbox.ActivatedAtUtc = ReceivedAtUtc.AddDays(-1);
        }
        context.ApprovedInboxPollStates.Add(new()
        {
            ApprovedMailboxId = approvedMailboxId,
            MailboxAddress = mailboxAddress,
            ScopeFingerprint = new string('A', 64),
            ActivatedAtUtc = ReceivedAtUtc.AddDays(-1),
            DueAtUtc = ReceivedAtUtc,
            LastCompletedAtUtc = ReceivedAtUtc
        });
        await context.SaveChangesAsync();
    }

    private sealed class SequenceInboxSource(params ApprovedInboxMessage[] messages)
        : IApprovedInboxSource
    {
        private readonly Queue<ApprovedInboxMessage> remaining = new(messages);

        public Task<ApprovedInboxPage> ReadAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            CancellationToken cancellationToken)
        {
            if (remaining.Count == 0)
            {
                return Task.FromResult(new ApprovedInboxPage([], lease.Cursor ?? "complete"));
            }

            var message = remaining.Dequeue();
            return Task.FromResult(new ApprovedInboxPage([message], message.NextCursor));
        }
    }
}

/// <summary>
/// The one database a class of retained-mail tests shares: restored and migrated
/// once. These tests list the whole inbox and count whole tables, so a test cannot
/// keep rows of its own beside another's; <see cref="FreshAsync"/> hands each test
/// the database as the template left it, by emptying every table the template left
/// empty and putting the approved mailboxes back. A test that needs services or an
/// interceptor of its own makes a database of its own instead.
/// </summary>
public sealed class RetainedMailDatabase : IAsyncLifetime
{
    /// <summary>The most tables one existence probe names, so no statement grows without bound.</summary>
    private const int ProbeTables = 50;

    private const int ForeignKeyViolation = 547;

    private LocalDbTestDatabase? database;
    private string[] emptyTables = [];
    private ApprovedMailboxEntity[] approvedMailboxes = [];
    private bool handedOut;

    private LocalDbTestDatabase Database =>
        database ?? throw new InvalidOperationException("The database has not been created.");

    public async Task InitializeAsync()
    {
        database = await LocalDbTestDatabase.CreateAsync();
        var tables = await ReadStringsAsync(
            """
            SELECT QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name)
            FROM sys.tables
            WHERE is_ms_shipped = 0
            """);
        var seeded = await NonEmptyAsync(tables);
        emptyTables = [.. tables.Except(seeded, StringComparer.Ordinal)];
        await using var context = await database.CreateContextAsync();
        approvedMailboxes = await context.ApprovedMailboxes.AsNoTracking().ToArrayAsync();
    }

    public async Task DisposeAsync()
    {
        if (database is not null)
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>The database as the template left it. One test uses it at a time, because a class's tests run one after another.</summary>
    internal async Task<LocalDbTestDatabase> FreshAsync()
    {
        var current = Database;
        if (handedOut)
        {
            await ResetAsync(current);
        }

        handedOut = true;
        return current;
    }

    private async Task ResetAsync(LocalDbTestDatabase current)
    {
        // A foreign key refuses a parent while a child still names it, so a pass
        // empties what it can and the next pass empties what was refused.
        var pending = await NonEmptyAsync(emptyTables);
        while (pending.Count > 0)
        {
            var refused = new List<string>();
            foreach (var table in pending)
            {
                try
                {
                    await current.ExecuteAsync($"DELETE FROM {table};");
                }
                catch (SqlException exception) when (exception.Number == ForeignKeyViolation)
                {
                    refused.Add(table);
                }
            }

            if (refused.Count == pending.Count)
            {
                throw new InvalidOperationException(
                    $"These tables could not be emptied: {string.Join(", ", refused)}.");
            }

            pending = refused;
        }

        // The template approves the mailboxes; a test activates, adds or disables them.
        await using var context = await current.CreateContextAsync();
        var live = await context.ApprovedMailboxes.ToListAsync();
        foreach (var row in live)
        {
            var template = approvedMailboxes.SingleOrDefault(item => item.Id == row.Id);
            if (template is null)
            {
                context.ApprovedMailboxes.Remove(row);
            }
            else
            {
                context.Entry(row).CurrentValues.SetValues(template);
            }
        }

        foreach (var template in approvedMailboxes.Where(item => live.All(row => row.Id != item.Id)))
        {
            var restored = new ApprovedMailboxEntity { Address = template.Address };
            context.ApprovedMailboxes.Add(restored);
            context.Entry(restored).CurrentValues.SetValues(template);
        }

        await context.SaveChangesAsync();
    }

    /// <summary>The tables, of those named, that hold a row now. Asked of the rows themselves, not of the catalogue's counts.</summary>
    private async Task<List<string>> NonEmptyAsync(IEnumerable<string> tables)
    {
        var found = new List<string>();
        foreach (var chunk in tables.Chunk(ProbeTables))
        {
            found.AddRange(await ReadStringsAsync(string.Join(
                " UNION ALL ",
                chunk.Select(table =>
                    $"SELECT N'{table.Replace("'", "''", StringComparison.Ordinal)}' WHERE EXISTS (SELECT 1 FROM {table})"))));
        }

        return found;
    }

    private async Task<List<string>> ReadStringsAsync(string commandText)
    {
        var values = new List<string>();
        await using var connection = Database.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
