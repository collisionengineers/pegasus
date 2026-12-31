using System.Data.Common;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.IntegrationTests.Support;

namespace Pegasus.IntegrationTests;

public sealed class CaseArtifactCustodyRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MovingPendingMailFilesTheOldestLinkedDuplicateEvenAfterItsPlanCompleted(bool tracked)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, withSnapshot: true);
        var elsewhere = await SeedCaseAsync(database, sequence: 2);
        var request = await AssociatedEvidenceRequestAsync(database, caseId, ActorKind.Staff, 0, "picture"u8.ToArray());
        await using var content = request.Content;
        var receipt = request.IntakeReceiptId!.Value;
        var asset = Guid.ParseExact(request.OccurrenceIdentity, "N");
        var now = DateTimeOffset.UtcNow;
        await using var db = await database.CreateContextAsync();
        var owner = new CaseImageCandidate(request.OperationKey, DocumentSemanticRole.Image,
            "image/jpeg", request.Sha256, asset);

        var versionId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        await using (var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None))
        {
            if (tracked)
            {
                var decisions = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
                    db, caseId, [owner], now, CancellationToken.None);
                decisions[owner.OperationKey].VersionId = versionId;
            }
            db.AddRange(
                new CaseDocumentEntity
                {
                    Id = documentId, CaseId = caseId, Ordinal = 2, SourceOccurrenceIdentity = request.OccurrenceIdentity
                },
                new DocumentVersionEntity
                {
                    Id = versionId, DocumentId = documentId, Version = 1, FileName = "picture.jpg",
                    MediaType = "image/jpeg", ContentLength = request.ContentLength, Sha256 = request.Sha256,
                    CustodyStatus = DocumentCustodyStatus.Pending, PendingContentStorageKey = "retained",
                    IsCurrent = true, CreatedAtUtc = now, CreatedBy = "test"
                },
                new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = caseId, DocumentId = documentId, VersionId = versionId,
                    Ordinal = 2, SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.Intake,
                    OperationKey = request.OperationKey, SourceOccurrenceIdentity = request.OccurrenceIdentity,
                    RecordedAtUtc = now
                });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // A real preparation records each second arrival and closes its plan.
        // Neither is offered to the normal receipt sweep again.
        var factory = InterceptedFactory(database);
        var bytes = "picture"u8.ToArray();
        async Task<Guid> ArriveAsync(DateTimeOffset at)
        {
            var plans = new EfIntakeMutationStore(factory, new FixedClock(at));
            var next = await AssociatedEvidenceRequestAsync(database, caseId, ActorKind.Staff, 0, bytes);
            await using var stream = next.Content;
            var nextId = next.IntakeReceiptId!.Value;
            var file = Guid.ParseExact(next.OccurrenceIdentity, "N");
            await db.IntakeAssets.Where(row => row.Id == file).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.MediaType, "image/jpeg").SetProperty(row => row.FileName, "photo.jpg"));
            await db.IntakeReceipts.Where(row => row.Id == nextId).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.SourceChannel, "mailbox"));
            var preparation = await plans.PrepareAsync(new(nextId, caseId, [file], true), default);
            Assert.Equal(file, Assert.Single(preparation.SkippedAssetIds!));
            Assert.True(await db.IntakeMutationHistory.AnyAsync(row => row.IntakeReceiptId == nextId
                && row.EventType == EfCaseFilingReplayStore.PromotionCompletedEventType));
            return file;
        }
        // An earlier link recorded a skip, then ran out of attempts
        // before it could prepare a plan. It cannot accept the handover.
        var expired = await AssociatedEvidenceRequestAsync(database, caseId, ActorKind.Staff, 0, bytes);
        await using var expiredContent = expired.Content;
        var ended = expired.IntakeReceiptId!.Value;
        await using (var transaction = await db.Database.BeginReadCommittedAsync(default))
        {
            await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId,
                [new(expired.OperationKey, DocumentSemanticRole.Image, "image/jpeg", expired.Sha256,
                    Guid.ParseExact(expired.OccurrenceIdentity, "N"))], now.AddSeconds(1), default, existingOnly: true);
            await transaction.CommitAsync();
        }
        await new EfCaseFilingReplayStore(factory, new UnavailableCaseCustody()).RecordAsync(new(
            new(ended, caseId, now, 1, 0, 4, now, 0, 0, 0), CaseFilingReplayEvent.Exhausted,
            5, "intake_processing_failure", now.AddSeconds(2)), default);
        var first = await ArriveAsync(now.AddSeconds(3));
        var second = await ArriveAsync(now.AddSeconds(4));
        await using (var transaction = await db.Database.BeginReadCommittedAsync(default))
        {
            var association = await db.IntakeManualAssociations.SingleAsync(item => item.IntakeReceiptId == receipt);
            await EfDocumentCustodyStore.ReleaseReceiptAsync(db, caseId, receipt, now.AddSeconds(5), default,
                withdrawing: true);
            association.CaseId = elsewhere;
            association.Version++;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        var decisionsAfter = await db.Set<CaseImageFilingEntity>().AsNoTracking().ToListAsync();
        var replacement = Assert.Single(decisionsAfter, row => row.OwnsHash);
        Assert.Equal(first, replacement.IntakeAssetId);
        Assert.NotNull(replacement.VersionId);
        Assert.Null(decisionsAfter.Single(row => row.IntakeAssetId == second).ReleasedAtUtc);
        var store = new IdentifiedContentStore();
        var clock = new FixedClock(now.AddMinutes(1) + PendingCustodyRetryPolicy.InlineFilingGrace);
        var sweep = new ReconcilePendingArtifactCustody(factory, store, new CountingArtifactStore(bytes), clock);
        Assert.Equal(1, (await sweep.ExecuteAsync(10, default)).Confirmed);
        Assert.Equal(0, (await sweep.ExecuteAsync(10, default)).Confirmed);
        Assert.Equal(1, store.WriteCount);
        Assert.Equal(replacement.VersionId, await db.Set<DocumentVersionEntity>().AsNoTracking()
            .Where(row => row.CustodyStatus == DocumentCustodyStatus.Confirmed).Select(row => row.Id).SingleAsync());
        Assert.True(await db.CaseWorkflowEvents.AnyAsync(row => row.CaseId == caseId
            && row.EventType == EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind));
    }

    /// <summary>
    /// Pictures passed over for other arrivals' pending copies are filed
    /// again when those arrivals leave the Case. One of them removed before
    /// Box has it is nothing left to file (operator, 31 December 2026,
    /// #3145): the other still completes the Case's images. The removal
    /// itself completes nothing while Box still owes the other.
    /// </summary>
    [Fact]
    public async Task AReopenedPictureRemovedBeforeBoxHasItDoesNotHoldBackTheImages()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();

        await RemoveFileAsync(database, reopened.CaseId, reopened.FirstKey);
        Assert.False(await db.Cases.Where(item => item.Id == reopened.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        Assert.Empty(await ImagesLinesAsync(db, reopened.CaseId));

        Assert.Equal((2, 0), await reopened.SweepAsync(10));
        Assert.True(await db.Cases.Where(item => item.Id == reopened.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        Assert.Equal(EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind,
            Assert.Single(await ImagesLinesAsync(db, reopened.CaseId)).EventType);
        Assert.Equal(1, await db.IntakeMutationHistory.CountAsync(item => item.OperationKey == reopened.CompletionKey));
    }

    /// <summary>
    /// The other order (operator, 31 December 2026, #3165): Box confirms one
    /// reopened picture and staff then remove the one it still owes. Every
    /// picture left is confirmed, so the removal completes the Case's images,
    /// with the line Box's confirmation would have written. Box taking the
    /// removed picture later adds nothing.
    /// </summary>
    [Fact]
    public async Task RemovingTheLastReopenedPictureBoxOwesCompletesTheImagesOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();
        // Oldest first: the two copies that left with their arrivals, which
        // the sweep retains, then the first reopened picture.
        Assert.Equal((1, 0), await reopened.SweepAsync(3));
        Assert.False(await db.Cases.Where(item => item.Id == reopened.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        var owedKey = await (
            from occurrence in db.Set<DocumentOccurrenceEntity>()
            join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
            where (occurrence.OperationKey == reopened.FirstKey || occurrence.OperationKey == reopened.SecondKey)
                && version.CustodyStatus == DocumentCustodyStatus.Pending
            select occurrence.OperationKey).SingleAsync();

        await RemoveFileAsync(database, reopened.CaseId, owedKey);

        Assert.True(await db.Cases.Where(item => item.Id == reopened.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        var line = Assert.Single(await ImagesLinesAsync(db, reopened.CaseId));
        Assert.Equal(EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind, line.EventType);
        Assert.Equal("Confirmed image addition completed the Case's images.", line.Reason);
        Assert.Equal((nameof(ActorKind.SystemWorker), "intake-processing"), (line.ActorKind, line.ActorSubjectId));

        Assert.Equal((1, 0), await reopened.SweepAsync(10));
        Assert.Single(await ImagesLinesAsync(db, reopened.CaseId));
        Assert.Equal(1, await db.IntakeMutationHistory.CountAsync(item => item.OperationKey == reopened.CompletionKey));
    }

    /// <summary>With every reopened picture removed there is no photograph to complete the Case's images.</summary>
    [Fact]
    public async Task RemovingEveryReopenedPictureCompletesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();

        await RemoveFileAsync(database, reopened.CaseId, reopened.FirstKey);
        await RemoveFileAsync(database, reopened.CaseId, reopened.SecondKey);

        Assert.False(await db.Cases.Where(item => item.Id == reopened.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        Assert.Empty(await ImagesLinesAsync(db, reopened.CaseId));
    }

    /// <summary>
    /// Box confirms one reopened picture and staff change the type of the one
    /// it still owes to Other (operator, 31 December 2026, #3171). It no
    /// longer counts towards the Case's images, so the change completes them
    /// on the picture left, once, for the system. Box taking the retyped file
    /// later adds nothing.
    /// </summary>
    [Fact]
    public async Task RetypingTheLastReopenedPictureBoxOwesCompletesTheImagesOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();
        // Oldest first: the two copies that left with their arrivals, which
        // the sweep retains, then the first reopened picture.
        Assert.Equal((1, 0), await reopened.SweepAsync(3));
        Assert.False(await ImagesCompleteAsync(db, reopened.CaseId));

        await RetypeFileAsync(database, reopened.CaseId, reopened.SecondKey, DocumentSemanticRole.Other);

        Assert.True(await ImagesCompleteAsync(db, reopened.CaseId));
        var line = Assert.Single(await ImagesLinesAsync(db, reopened.CaseId));
        Assert.Equal(EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind, line.EventType);
        Assert.Equal("Confirmed image addition completed the Case's images.", line.Reason);
        Assert.Equal((nameof(ActorKind.SystemWorker), "intake-processing"), (line.ActorKind, line.ActorSubjectId));

        Assert.Equal((1, 0), await reopened.SweepAsync(10));
        Assert.Single(await ImagesLinesAsync(db, reopened.CaseId));
        Assert.Equal(1, await db.IntakeMutationHistory.CountAsync(item => item.OperationKey == reopened.CompletionKey));
    }

    /// <summary>
    /// One of two reopened pictures is retyped while Box owes both (operator,
    /// 31 December 2026, #3171). The change completes nothing, and the
    /// retyped file neither completes the Case's images nor holds them back,
    /// whichever file Box confirms first: they complete with the other
    /// picture, once.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARetypedReopenedPictureNeitherCompletesNorHoldsBackTheImages(bool boxConfirmsTheRetypedFirst)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();

        await RetypeFileAsync(database, reopened.CaseId,
            boxConfirmsTheRetypedFirst ? reopened.FirstKey : reopened.SecondKey, DocumentSemanticRole.Other);
        Assert.False(await ImagesCompleteAsync(db, reopened.CaseId));

        // The two copies that left with their arrivals, then the first
        // reopened picture.
        Assert.Equal((1, 0), await reopened.SweepAsync(3));
        Assert.Equal(!boxConfirmsTheRetypedFirst, await ImagesCompleteAsync(db, reopened.CaseId));

        Assert.Equal((1, 0), await reopened.SweepAsync(10));
        Assert.True(await ImagesCompleteAsync(db, reopened.CaseId));
        Assert.Single(await ImagesLinesAsync(db, reopened.CaseId));
        Assert.Equal(1, await db.IntakeMutationHistory.CountAsync(item => item.OperationKey == reopened.CompletionKey));
    }

    /// <summary>With every reopened picture retyped there is no photograph to complete the Case's images, at the change or when Box confirms them.</summary>
    [Fact]
    public async Task RetypingEveryReopenedPictureCompletesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();

        await RetypeFileAsync(database, reopened.CaseId, reopened.FirstKey, DocumentSemanticRole.Other);
        await RetypeFileAsync(database, reopened.CaseId, reopened.SecondKey, DocumentSemanticRole.Other);
        Assert.False(await ImagesCompleteAsync(db, reopened.CaseId));

        Assert.Equal((2, 0), await reopened.SweepAsync(10));
        Assert.False(await ImagesCompleteAsync(db, reopened.CaseId));
        Assert.Empty(await ImagesLinesAsync(db, reopened.CaseId));
    }

    /// <summary>
    /// A picture whose change of type completed the images can be typed back
    /// to Image before Box has it. If the images are incomplete again by
    /// then, Box's confirmation completes them again under a line of its own.
    /// </summary>
    [Fact]
    public async Task AReopenedPictureTypedBackToImageCanCompleteTheImagesAgain()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var reopened = await ReopenTwoPicturesAsync(database);
        await using var db = await database.CreateContextAsync();
        Assert.Equal((1, 0), await reopened.SweepAsync(3));
        await RetypeFileAsync(database, reopened.CaseId, reopened.SecondKey, DocumentSemanticRole.Other);
        Assert.Single(await ImagesLinesAsync(db, reopened.CaseId));

        // As removing the last image of a Case in Review leaves them.
        await db.Cases.Where(item => item.Id == reopened.CaseId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.ImagesComplete, false));
        await RetypeFileAsync(database, reopened.CaseId, reopened.SecondKey, DocumentSemanticRole.Image);
        Assert.False(await ImagesCompleteAsync(db, reopened.CaseId));

        Assert.Equal((1, 0), await reopened.SweepAsync(10));
        Assert.True(await ImagesCompleteAsync(db, reopened.CaseId));
        Assert.Equal(2, (await ImagesLinesAsync(db, reopened.CaseId)).Count);
    }

    /// <summary>
    /// A receipt's filing and an Override on Upload complete the Case's
    /// images once between them, whichever Box confirms first (operator,
    /// 31 December 2026, #3163). The receipt plans two pictures, one is
    /// removed while both wait for Box, and staff add the removed picture
    /// again with Override. The receipt settles either way.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReceiptsFilingAndAnOverrideCompleteTheImagesOnceBetweenThem(bool overrideFirst)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        // One receipt plans both pictures and leaves them for the sweep.
        var filing = await OpenFilingAsync(database, ActorKind.Staff, keptIsInBox: false);
        var caseId = filing.CaseId;
        await using var db = await database.CreateContextAsync();
        await RemoveFileAsync(database, caseId, filing.Owed.OperationKey);

        // The removed picture is uploaded again and left out as a duplicate.
        var upload = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, 0, "first file"u8.ToArray(), photograph: true);
        var uploadReceiptId = upload.IntakeReceiptId!.Value;
        var uploadAsset = Guid.ParseExact(upload.OccurrenceIdentity, "N");
        await db.IntakeAssets.Where(asset => asset.Id == uploadAsset).ExecuteUpdateAsync(update => update
            .SetProperty(asset => asset.StorageKey, filing.OwedStorageKey));
        var stagedId = await AddCompletedWorkAsync(db, upload, filing.OwedStorageKey);
        var repeated = await new EfIntakeMutationStore(filing.Factory).PrepareAsync(
            new(uploadReceiptId, caseId, [uploadAsset], HasSelectedPhotographs: true), default);
        Assert.Equal(uploadAsset, Assert.Single(repeated.SkippedAssetIds!));

        async Task OverrideAsync()
        {
            var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var review = new EfUploadImageReview(filing.Factory, filing.Artifacts, filing.Custody);
            var offer = Assert.Single(await review.ListAsync(stagedId, false, staff, default));
            await using var scope = database.CreateAsyncScope();
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                .ClaimAsync(new(caseId, offer.CaseVersion, staff, "override-lease"), default);
            await review.OverrideAsync(
                new(stagedId, false, offer.FilingId, lease.Token), caseId, lease.Version, staff, default);
        }

        if (overrideFirst)
        {
            await OverrideAsync();
            Assert.Equal((2, 0), await filing.SweepAsync(10));
        }
        else
        {
            Assert.Equal((2, 0), await filing.SweepAsync(10));
            await OverrideAsync();
        }

        Assert.True(await db.Cases.Where(item => item.Id == caseId).Select(item => item.ImagesComplete).SingleAsync());
        var line = Assert.Single(await ImagesLinesAsync(db, caseId));
        Assert.Equal(overrideFirst
            ? EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind
            : "case_images_completed_from_automatic_intake_evidence", line.EventType);
        Assert.Equal(overrideFirst ? nameof(ActorKind.Staff) : nameof(ActorKind.SystemWorker), line.ActorKind);
        var completion = Assert.Single(await filing.CompletionsAsync(db));
        Assert.Equal("All planned retained receipt evidence has confirmed Case custody.", completion.Reason);
        Assert.Equal(overrideFirst, completion.BeforeCaseVersion == completion.AfterCaseVersion);
    }

    /// <summary>
    /// Box confirms one planned file of an e-mail the pipeline linked, and
    /// staff then remove the other, a photograph or a document, before Box
    /// has it (operator, 31 December 2026, #3168). The removal completes the
    /// filing and the Case's images, for the system, also after the two hours
    /// in which the replay lists the link. Inside them the replay then finds
    /// nothing to do, and Box taking the removed file later adds nothing.
    /// </summary>
    [Theory]
    [InlineData(3, true)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    public async Task RemovingTheLastFileBoxOwesCompletesTheFilingOnce(int linkedHoursAgo, bool owedIsPhotograph)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var filing = await OpenFilingAsync(
            database, ActorKind.SystemWorker, TimeSpan.FromHours(linkedHoursAgo), owedIsPhotograph);
        await using var db = await database.CreateContextAsync();
        await AddCompletedWorkAsync(db, filing.Owed, filing.OwedStorageKey);
        var replay = new EfCaseFilingReplayStore(filing.Factory, new UnavailableCaseCustody());
        Task<IReadOnlyList<CaseFilingReplayCandidate>> ListedAsync() => replay.ListDueAsync(
            null, IntakeEscapeWindow.LatestClosedStart(DateTimeOffset.UtcNow), 10, default);
        Assert.Equal(linkedHoursAgo == 0, (await ListedAsync()).Count != 0);
        Assert.Empty(await filing.CompletionsAsync(db));

        await RemoveFileAsync(database, filing.CaseId, filing.Owed.OperationKey);

        Assert.Equal("All planned retained receipt evidence has confirmed Case custody.",
            Assert.Single(await filing.CompletionsAsync(db)).Reason);
        Assert.True(await db.Cases.Where(item => item.Id == filing.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        var line = Assert.Single(await ImagesLinesAsync(db, filing.CaseId));
        Assert.Equal("case_images_completed_from_automatic_intake_evidence", line.EventType);
        Assert.Equal((nameof(ActorKind.SystemWorker), "intake-processing"), (line.ActorKind, line.ActorSubjectId));
        Assert.Empty(await ListedAsync());

        Assert.Equal((1, 0), await filing.SweepAsync(10));
        Assert.Single(await filing.CompletionsAsync(db));
        Assert.Single(await ImagesLinesAsync(db, filing.CaseId));
    }

    /// <summary>While Box still owes another planned file, a removal completes nothing; Box's confirmation of that file does.</summary>
    [Fact]
    public async Task RemovingOneOfTwoOwedFilesLeavesTheFilingOpenForTheOther()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var filing = await OpenFilingAsync(
            database, ActorKind.SystemWorker, TimeSpan.FromHours(3), keptIsInBox: false);
        await using var db = await database.CreateContextAsync();

        await RemoveFileAsync(database, filing.CaseId, filing.Owed.OperationKey);
        Assert.Empty(await filing.CompletionsAsync(db));
        Assert.Empty(await ImagesLinesAsync(db, filing.CaseId));

        // The removed file and the one still on the Case.
        Assert.Equal((2, 0), await filing.SweepAsync(10));
        Assert.Single(await filing.CompletionsAsync(db));
        Assert.Single(await ImagesLinesAsync(db, filing.CaseId));
    }

    /// <summary>With every planned file removed the filing completes with nothing filed, and no photograph completes the images.</summary>
    [Fact]
    public async Task RemovingEveryOwedFileCompletesTheFilingWithNothingFiled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var filing = await OpenFilingAsync(
            database, ActorKind.SystemWorker, TimeSpan.FromHours(3), keptIsInBox: false);
        await using var db = await database.CreateContextAsync();

        await RemoveFileAsync(database, filing.CaseId, filing.Owed.OperationKey);
        await RemoveFileAsync(database, filing.CaseId, filing.Kept.OperationKey);

        Assert.Equal("Nothing was left to file: the planned retained receipt evidence was removed from the Case.",
            Assert.Single(await filing.CompletionsAsync(db)).Reason);
        Assert.False(await db.Cases.Where(item => item.Id == filing.CaseId)
            .Select(item => item.ImagesComplete).SingleAsync());
        Assert.Empty(await ImagesLinesAsync(db, filing.CaseId));
    }

    /// <summary>
    /// The filing of a Failed e-mail a member of staff linked completes only
    /// with the Box proofs of its files, which the removal does not have. The
    /// replay's filing step still completes it on the file that is left.
    /// </summary>
    [Fact]
    public async Task RemovingTheLastOwedFileOfALinkedFailedMailLeavesTheCompletionToTheReplay()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var filing = await OpenFilingAsync(database, ActorKind.Staff, associationVersion: 1);
        await using var db = await database.CreateContextAsync();

        await RemoveFileAsync(database, filing.CaseId, filing.Owed.OperationKey);
        Assert.Empty(await filing.CompletionsAsync(db));
        Assert.Empty(await ImagesLinesAsync(db, filing.CaseId));

        await using var content = new MemoryStream("second picture"u8.ToArray(), writable: false);
        var proved = await filing.Custody.RetainAsync(
            filing.Kept with { CompletionProofs = [], Content = content }, default);
        Assert.False(proved.FilingIncomplete);
        Assert.Single(await filing.CompletionsAsync(db));
        Assert.Single(await ImagesLinesAsync(db, filing.CaseId));
    }

    /// <summary>
    /// A planned photograph retyped before Box has it is still a file of its
    /// receipt's filing (operator, 31 December 2026, #3171): the change
    /// completes nothing, and Box's confirmation of that file completes the
    /// filing, and the images on the photograph that is left, once.
    /// </summary>
    [Fact]
    public async Task RetypingThePhotographAnOpenFilingWaitsForLeavesTheCompletionToBox()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var filing = await OpenFilingAsync(database, ActorKind.SystemWorker);
        await using var db = await database.CreateContextAsync();

        await RetypeFileAsync(database, filing.CaseId, filing.Owed.OperationKey, DocumentSemanticRole.Other);
        Assert.Empty(await filing.CompletionsAsync(db));
        Assert.False(await ImagesCompleteAsync(db, filing.CaseId));

        Assert.Equal((1, 0), await filing.SweepAsync(10));
        Assert.Single(await filing.CompletionsAsync(db));
        Assert.True(await ImagesCompleteAsync(db, filing.CaseId));
        Assert.Equal("case_images_completed_from_automatic_intake_evidence",
            Assert.Single(await ImagesLinesAsync(db, filing.CaseId)).EventType);
    }

    /// <summary>
    /// A receipt's only photograph is retyped, so its filing completes with
    /// no photograph and leaves the Case's images incomplete (operator,
    /// 31 December 2026, #3171), whether Box confirms the document it still
    /// owes or staff remove that document.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFilingWhoseOnlyPhotographWasRetypedCompletesNoImages(bool owedIsRemoved)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var filing = await OpenFilingAsync(database, ActorKind.SystemWorker, owedIsPhotograph: false);
        await using var db = await database.CreateContextAsync();
        await RetypeFileAsync(database, filing.CaseId, filing.Kept.OperationKey, DocumentSemanticRole.Other);
        Assert.Empty(await filing.CompletionsAsync(db));

        if (owedIsRemoved)
        {
            await RemoveFileAsync(database, filing.CaseId, filing.Owed.OperationKey);
        }
        else
        {
            Assert.Equal((1, 0), await filing.SweepAsync(10));
        }

        Assert.Equal(
            "All planned retained receipt evidence has confirmed Case custody; no selected photographs were present.",
            Assert.Single(await filing.CompletionsAsync(db)).Reason);
        Assert.False(await ImagesCompleteAsync(db, filing.CaseId));
        Assert.Empty(await ImagesLinesAsync(db, filing.CaseId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentDirectAndRetainedFilingWriteOnceAndWhatsAppOmitsSilently(bool directFirst)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, withSnapshot: true);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var contexts = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var remote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = new SuccessfulContentStore(async () =>
        {
            remote.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(20));
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var documents = new EfDocumentCustodyStore(contexts, content, TimeProvider.System, cache);
        var custody = new EfCaseArtifactCustody(contexts, content, new MemoryArtifactStore(), TimeProvider.System);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var lease = await services.GetRequiredService<ILeaseCaseForEdit>()
            .ClaimAsync(new(caseId, 0, staff, "whatsapp-lease"), CancellationToken.None);
        var photo = "synthetic picture"u8.ToArray();
        var direct = new AddCaseDocumentCommand(caseId, "chat.jpg", "image/jpeg", photo, DocumentSemanticRole.Image,
            DocumentSource.StaffUpload, "whatsapp:picture", staff, "hand-file", lease.Version, lease.Token, FromWhatsApp: true);
        async Task<CaseArtifactCustodyResult> RetainAsync()
        {
            await using var stream = new MemoryStream(photo);
            return await custody.RetainAsync(new(ActionActor.SystemWorker("intake-processing"), caseId, null,
                "received", "burst", "received.jpg", "image/jpeg", photo.Length,
                EfDocumentCustodyStore.ComputeSha256(photo), stream, DocumentSemanticRole.Image, DocumentSource.Intake),
                CancellationToken.None);
        }

        if (directFirst)
        {
            Assert.False((await documents.ExecuteAsync(direct)).AlreadyHeld);
            Assert.Equal(CaseArtifactCustodyDisposition.AlreadyHeld, (await RetainAsync()).Disposition);
        }
        else
        {
            var receiving = RetainAsync();
            await remote.Task.WaitAsync(TimeSpan.FromSeconds(20));
            try
            {
                // Pending with verified retained bytes is already held.
                Assert.True((await documents.ExecuteAsync(direct)).AlreadyHeld);
            }
            finally
            {
                resume.TrySetResult();
            }
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, (await receiving).Disposition);
            Assert.True((await documents.ExecuteAsync(direct)).AlreadyHeld);
            Assert.True((await documents.ExecuteAsync(direct)).IsReplay);
        }

        Assert.Equal(1, content.WriteCount);
        await using var db = await database.CreateContextAsync();
        Assert.Single(await db.Set<DocumentOccurrenceEntity>().ToListAsync());
        Assert.False(await db.CaseWorkflowEvents.AnyAsync(row => row.EventType == CaseImageFiling.DuplicateEvent));
    }

    [Fact]
    public async Task HoldingCustodyResolvesTheIntakeAssetByItsNFormatGuidAndConfirmsOneBoxFile()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var bytes = "holding photo bytes"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "images.pdf",
                MediaType = "application/pdf",
                SourceLength = bytes.Length,
                SourceHash = hash,
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"holding:{Guid.NewGuid():N}",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ProcessedAtUtc = DateTimeOffset.UtcNow,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Decision = "needs_sorting",
                DecisionReason = "Test.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            db.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "uploaded images.pdf, page 1, image 1",
                FileName = "page-1-image-1.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = bytes.Length,
                ContentHash = hash,
                StorageKey = "test/holding-photo"
            });
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var box = new HoldingBox();
        var client = new BoxContentClient(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                HoldingBox.RootId,
                "test", "test", "test", "test", "test", "test", HoldingBox.HoldingFolderId),
            new HttpClient(new HoldingBoxHandler(box)),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        var publisher = new RecordingCachePublisher();
        var custody = new EfCaseArtifactCustody(
            factory,
            new BoxDocumentContentStore(client),
            new MemoryArtifactStore(),
            TimeProvider.System,
            client,
            HoldingBox.HoldingFolderId,
            publisher);
        var request = new CaseArtifactCustodyRequest(
            ActionActor.SystemWorker("intake-processing"),
            null,
            receiptId,
            assetId.ToString("N"),
            $"intake:{receiptId:N}:{assetId:N}",
            "page-1-image-1.jpg",
            "image/jpeg",
            bytes.Length,
            hash,
            new MemoryStream(bytes, writable: false));

        var confirmed = await custody.RetainAsync(request, CancellationToken.None);
        var replay = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) },
            CancellationToken.None);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, confirmed.Disposition);
        Assert.Equal(("holding-file", "holding-version"),
            (confirmed.BoxFileId, confirmed.BoxVersionId));
        Assert.Equal(1, box.UploadCount);
        Assert.Equal(confirmed.BoxFileId, replay.BoxFileId);

        // The staged bytes were still in hand when Box confirmed the file, so the
        // asset's read-cache copy was published then, once, under the asset. The
        // replay uploaded nothing and published nothing.
        var published = Assert.Single(publisher.Published);
        Assert.Equal(DocumentContentCacheKey.ForIntakeAsset(assetId), published.Key);
        Assert.Equal(bytes, published.Bytes);
        Assert.Equal(hash.ToLowerInvariant(), published.Sha256);
        Assert.Equal(bytes.LongLength, published.ContentLength);
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<IntakeAssetEntity>().SingleAsync(item => item.Id == assetId);
        Assert.Equal("confirmed", stored.CustodyStatus);
        Assert.Equal(confirmed.BoxFileId, stored.BoxFileId);
        Assert.Equal(confirmed.BoxVersionId, stored.BoxVersionId);
        Assert.Equal(HoldingBox.HoldingFolderId, stored.BoxParentFolderId);

        var wrongReceipt = request with
        {
            IntakeReceiptId = Guid.NewGuid(),
            Content = new MemoryStream(bytes, writable: false)
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => custody.RetainAsync(wrongReceipt, CancellationToken.None));
        var changedMetadata = request with
        {
            FileName = "different.jpg",
            Content = new MemoryStream(bytes, writable: false)
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => custody.RetainAsync(changedMetadata, CancellationToken.None));
    }

    /// <summary>
    /// One receipt's holding retention is one batch: the holding folder is
    /// proved once, nothing lists the holding folder, and each created file is
    /// confirmed from the SHA-1 in Box's answer to its upload, so nothing is
    /// downloaded.
    /// </summary>
    [Fact]
    public async Task HoldingCustodyInABatchProvesTheFolderOnceAndDownloadsNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var first = (Id: Guid.NewGuid(), Bytes: "first holding photo"u8.ToArray());
        var second = (Id: Guid.NewGuid(), Bytes: "second holding photo"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, first, second);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox();
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var results = new List<CaseArtifactCustodyResult>();
        await using (custody.BeginDocumentBatch())
        {
            results.Add(await custody.RetainAsync(
                HoldingRequest(receiptId, first.Id, first.Bytes, "page-1-image-1.jpg"), CancellationToken.None));
            results.Add(await custody.RetainAsync(
                HoldingRequest(receiptId, second.Id, second.Bytes, "page-1-image-2.jpg"), CancellationToken.None));
        }

        Assert.All(results, result => Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition));
        Assert.Equal(
            [
                $"GET /2.0/folders/{HoldingBox.HoldingFolderId}",
                "POST /api/2.0/files/content",
                "POST /api/2.0/files/content"
            ],
            box.Requests.ToArray());
    }

    /// <summary>
    /// Inside a batch the read-cache publish of a filed file runs beside the
    /// next file's retention, the staged bytes it reads outlive the retention
    /// that staged them, and the batch ends only when the publish has: outside
    /// a batch the call waits for it, as before.
    /// </summary>
    [Fact]
    public async Task ABatchesFilingPublishesRunBesideTheNextRetentionAndTheBatchWaitsForThem()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var first = (Id: Guid.NewGuid(), Bytes: "first held publish photo"u8.ToArray());
        var second = (Id: Guid.NewGuid(), Bytes: "second held publish photo"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, first, second);
        await using var scope = database.CreateAsyncScope();
        var publisher = new HeldCachePublisher();
        var custody = HoldingCustody(scope.ServiceProvider, new HoldingBox(), publisher);

        var batch = custody.BeginDocumentBatch();
        try
        {
            var retainedFirst = await custody.RetainAsync(
                HoldingRequest(receiptId, first.Id, first.Bytes, "page-1-image-1.jpg"), CancellationToken.None);
            await publisher.FirstStarted.WaitAsync(TimeSpan.FromSeconds(30));
            var retainedSecond = await custody.RetainAsync(
                HoldingRequest(receiptId, second.Id, second.Bytes, "page-1-image-2.jpg"), CancellationToken.None);

            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, retainedFirst.Disposition);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, retainedSecond.Disposition);
            Assert.Empty(publisher.Published);
            var ending = batch.DisposeAsync().AsTask();
            Assert.False(ending.IsCompleted);

            publisher.Release();
            await ending.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            publisher.Release();
            await batch.DisposeAsync();
        }

        byte[][] expected = [first.Bytes, second.Bytes];
        Assert.Equal(expected, publisher.Published.OrderBy(copy => copy.Length).ToArray());
    }

    /// <summary>
    /// Box's own answer settles a holding upload: a name already holding the
    /// same bytes (409) is confirmed from that file once its bytes are read
    /// back, and a throttled upload (429) is tried again and confirmed.
    /// </summary>
    [Theory]
    [InlineData("conflict")]
    [InlineData("throttled")]
    public async Task HoldingCustodyIsConfirmedFromBoxsOwnAnswer(string answer)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding photo Box answered"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox
        {
            NameAlreadyInUse = answer == "conflict",
            ThrottledUploads = answer == "throttled" ? 1 : 0
        };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var result = await custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(("holding-file", "holding-version"), (result.BoxFileId, result.BoxVersionId));
        Assert.Equal(
            answer == "throttled" ? 2 : 1,
            box.Requests.Count(request => request.StartsWith("POST ", StringComparison.Ordinal)));
        // Only the conflict looks the name up, to find the file Box says holds it.
        Assert.Equal(
            answer == "conflict",
            box.Requests.Contains($"GET /2.0/folders/{HoldingBox.HoldingFolderId}/items"));
        // Only the conflict downloads: it reads the file Box says holds the name.
        Assert.Equal(answer == "conflict", box.Requests.Contains("GET /2.0/files/holding-file/content"));
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<IntakeAssetEntity>().SingleAsync(item => item.Id == asset.Id);
        Assert.Equal("confirmed", stored.CustodyStatus);
        Assert.Equal("holding-file", stored.BoxFileId);
    }

    /// <summary>
    /// A created holding file is confirmed only on Box's own SHA-1 of the
    /// bytes: one that differs from the staged bytes' (<c>differs</c>), or none
    /// at all (<c>omitted</c>), fails custody. The asset stays unconfirmed,
    /// nothing is published to the read cache, and Box is asked for no
    /// download to settle it.
    /// </summary>
    [Theory]
    [InlineData("differs")]
    [InlineData("omitted")]
    public async Task HoldingCustodyIsNotConfirmedWithoutBoxsMatchingSha1(string answer)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding photo Box summed wrongly"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox
        {
            ReportsAWrongSha1 = answer == "differs",
            OmitsSha1 = answer == "omitted"
        };
        var publisher = new RecordingCachePublisher();
        var custody = HoldingCustody(scope.ServiceProvider, box, publisher);

        await Assert.ThrowsAsync<InvalidDataException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));

        Assert.Equal(
            [$"GET /2.0/folders/{HoldingBox.HoldingFolderId}", "POST /api/2.0/files/content"],
            box.Requests.ToArray());
        Assert.Empty(publisher.Published);
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<IntakeAssetEntity>().SingleAsync(item => item.Id == asset.Id);
        Assert.NotEqual("confirmed", stored.CustodyStatus);
    }

    [Fact]
    public async Task GeneratedContentMustPassQuarantineReadBackBeforeFiling()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var quarantine = new MemoryArtifactStore { RefuseVerification = true };
        var destination = new SuccessfulContentStore();
        var custody = new EfCaseArtifactCustody(factory, destination, quarantine, TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var request = ArtifactRequest(actor, caseId, "generated report"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() => custody.RetainAsync(request, default));

        Assert.Equal(1, quarantine.StagedStoreCount);
        Assert.Equal(0, destination.WriteCount);
        await using var db = await database.CreateContextAsync();
        Assert.False(await db.Set<DocumentOccurrenceEntity>().AnyAsync(row => row.OperationKey == request.OperationKey));
    }

    /// <summary>
    /// Bytes read from the intake store's own content-addressed copy keep that
    /// copy as the pending copy, so the quarantine store is not written again;
    /// any other key is stored as before.
    /// </summary>
    [Fact]
    public async Task AnAdoptedStorageKeySkipsTheQuarantineStore()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var quarantine = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), quarantine, TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var adopted = ArtifactRequest(actor, caseId, "read from the intake store"u8.ToArray());

        var result = await custody.RetainAsync(
            adopted with { RetainedStorageKey = $"test/{adopted.Sha256}" }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(0, quarantine.StoreCount);

        var elsewhere = ArtifactRequest(actor, caseId, "read from somewhere else"u8.ToArray());
        await custody.RetainAsync(elsewhere with { RetainedStorageKey = "elsewhere/copy" }, default);
        Assert.Equal(1, quarantine.StoreCount);
    }

    /// <summary>One needs-sorting receipt holding the given photographs, named page-1-image-1.jpg onwards.</summary>
    private static async Task SeedHoldingReceiptAsync(
        LocalDbTestDatabase database,
        Guid receiptId,
        params (Guid Id, byte[] Bytes)[] assets)
    {
        await using var db = await database.CreateContextAsync();
        db.Add(new IntakeReceiptEntity
        {
            Id = receiptId,
            SourceFileName = "images.pdf",
            MediaType = "application/pdf",
            SourceLength = 1,
            SourceHash = new string('0', 64),
            SourceChannel = "manual_upload",
            ExternalReceiptToken = $"holding:{Guid.NewGuid():N}",
            ReceivedAtUtc = DateTimeOffset.UtcNow,
            ProcessedAtUtc = DateTimeOffset.UtcNow,
            SourceReaderKey = "test",
            SourceReaderVersion = "1",
            Decision = "needs_sorting",
            DecisionReason = "Test.",
            EvidenceJson = "[]",
            FieldsJson = "[]",
            OcrCandidatesJson = "[]"
        });
        for (var index = 0; index < assets.Length; index++)
        {
            db.Add(new IntakeAssetEntity
            {
                Id = assets[index].Id,
                IntakeReceiptId = receiptId,
                SourceLabel = $"uploaded images.pdf, page 1, image {index + 1}",
                FileName = $"page-1-image-{index + 1}.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = assets[index].Bytes.Length,
                ContentHash = Convert.ToHexString(SHA256.HashData(assets[index].Bytes)),
                StorageKey = $"test/holding-photo-{index + 1}"
            });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// A holding folder that Box says is not there is logged at the identity
    /// check with its HTTP status, and the original exception still reaches
    /// the caller, which turns it into an unconfirmed hand-over.
    /// </summary>
    [Fact]
    public async Task AMissingHoldingFolderIsLoggedAndClassifiedWithItsOriginalBoxAnswer()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding bytes for a missing folder"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { FolderMissing = true };
        var logger = new DiagnosticLogCapture<EfCaseArtifactCustody>();
        var custody = HoldingCustody(scope.ServiceProvider, box, logger: logger);

        var thrown = await Assert.ThrowsAsync<HoldingFolderNotFoundException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));

        var original = Assert.IsType<HttpRequestException>(thrown.InnerException);
        Assert.Equal(HttpStatusCode.NotFound, original.StatusCode);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(original.Message, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(original.Message, entry.Fields, StringComparison.Ordinal);
        Assert.Contains(HoldingBox.HoldingFolderId, entry.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP status 404", entry.Message, StringComparison.Ordinal);
        Assert.Equal(0, box.UploadCount);
    }

    [Fact]
    public async Task OneMissingFolderProofIsSharedAcrossMoreThanFourSiblingRetentions()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var assets = Enumerable.Range(0, 6)
            .Select(index => (Id: Guid.NewGuid(), Bytes: System.Text.Encoding.UTF8.GetBytes($"missing folder asset {index}")))
            .ToArray();
        await SeedHoldingReceiptAsync(database, receiptId, assets);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { FolderMissing = true };
        var custody = HoldingCustody(scope.ServiceProvider, box);
        await using var batch = custody.BeginDocumentBatch();

        var results = await Task.WhenAll(assets.Select(async (asset, index) =>
            await Assert.ThrowsAsync<HoldingFolderNotFoundException>(() => custody.RetainAsync(
                HoldingRequest(receiptId, asset.Id, asset.Bytes, $"page-1-image-{index + 1}.jpg"),
                CancellationToken.None))));

        Assert.Equal(assets.Length, results.Length);
        Assert.Equal(1, box.Requests.Count(request =>
            request == $"GET /2.0/folders/{HoldingBox.HoldingFolderId}"));
        Assert.Equal(0, box.UploadCount);
    }

    [Fact]
    public async Task FailedHoldingUploadInvalidatesOnlyItsProofAndLaterSiblingsShareTheNegative()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var assets = Enumerable.Range(0, 4)
            .Select(i => (Id: Guid.NewGuid(), Bytes: Encoding.UTF8.GetBytes($"proof asset {i}")))
            .ToArray();
        await SeedHoldingReceiptAsync(database, receiptId, assets);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { MissingAfterFailedUpload = true };
        var custody = HoldingCustody(scope.ServiceProvider, box);
        await using var batch = custody.BeginDocumentBatch();

        var uploadFailure = await Assert.ThrowsAsync<HttpRequestException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, assets[0].Id, assets[0].Bytes, "page-1-image-1.jpg"), CancellationToken.None));
        Assert.Equal(HttpStatusCode.NotFound, uploadFailure.StatusCode);
        for (var index = 1; index < assets.Length; index++)
        {
            var asset = assets[index];
            await Assert.ThrowsAsync<HoldingFolderNotFoundException>(() => custody.RetainAsync(
                HoldingRequest(receiptId, asset.Id, asset.Bytes, $"page-1-image-{index + 1}.jpg"), CancellationToken.None));
        }
        Assert.Equal(2, box.Requests.Count(request => request == $"GET /2.0/folders/{HoldingBox.HoldingFolderId}"));
        Assert.Equal(1, box.UploadCount);
    }

    [Fact]
    public async Task MissingFolderHeadersAreEnoughWhenTheResponseBodyIsBroken()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "broken response body"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { FolderMissing = true, BrokenMissingBody = true };
        var logger = new DiagnosticLogCapture<EfCaseArtifactCustody>();
        var custody = HoldingCustody(scope.ServiceProvider, box, logger: logger);
        var thrown = await Assert.ThrowsAsync<HoldingFolderNotFoundException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));
        var original = Assert.IsType<HttpRequestException>(thrown.InnerException);
        Assert.Equal(HttpStatusCode.NotFound, original.StatusCode);
        Assert.Equal("holding-request", original.Data["BoxRequestId"]);
        Assert.Contains(HoldingBox.HoldingFolderId, Assert.Single(logger.Entries).Message, StringComparison.Ordinal);
        Assert.Equal(HoldingFolderCheck.NotFound, await custody.CheckConfiguredHoldingFolderAsync(CancellationToken.None));
        Assert.Equal(0, box.BrokenBodyReads);
    }

    [Fact]
    public async Task AMissingParentFolderIsNotClassifiedAsAMissingHoldingFolder()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding bytes with a missing parent"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { ParentFolderMissing = true };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));

        Assert.Equal(HttpStatusCode.NotFound, thrown.StatusCode);
        Assert.Contains($"GET /2.0/folders/{HoldingBox.ParentFolderId}", box.Requests);
        Assert.Equal(0, box.UploadCount);
    }

    [Theory]
    [InlineData(false, HoldingFolderCheck.Present)]
    [InlineData(true, HoldingFolderCheck.NotFound)]
    public async Task ConfiguredHoldingFolderCheckIsReadOnlyAndReportsOnlyItsOwn404(
        bool missing,
        HoldingFolderCheck expected)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { FolderMissing = missing };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var result = await custody.CheckConfiguredHoldingFolderAsync(CancellationToken.None);

        Assert.Equal(expected, result);
        Assert.Contains($"GET /2.0/folders/{HoldingBox.HoldingFolderId}", box.Requests);
        Assert.DoesNotContain(box.Requests, request => request.StartsWith("POST ", StringComparison.Ordinal));
        Assert.Equal(0, box.UploadCount);
    }

    [Fact]
    public async Task ConfiguredHoldingFolderCheckTreatsAMissingParentAsInconclusive()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { ParentFolderMissing = true };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        Assert.Equal(
            HoldingFolderCheck.Inconclusive,
            await custody.CheckConfiguredHoldingFolderAsync(CancellationToken.None));
        Assert.Contains($"GET /2.0/folders/{HoldingBox.ParentFolderId}", box.Requests);
        Assert.DoesNotContain(box.Requests, request => request.StartsWith("POST ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Authorization404IsInconclusiveAndDoesNotIssueAFolderGet()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox();
        var custody = HoldingCustody(
            scope.ServiceProvider,
            box,
            authorizationHeaderProvider: new NotFoundAuthorizationHeaderProvider());

        Assert.Equal(
            HoldingFolderCheck.Inconclusive,
            await custody.CheckConfiguredHoldingFolderAsync(CancellationToken.None));
        Assert.Empty(box.Requests);
    }

    [Fact]
    public async Task OrdinaryFolder404IsEvictedAndCanRecoverInTheSameBatch()
    {
        var box = new HoldingBox { CaseFolderMissing = true };
        var store = new BoxDocumentContentStore(HoldingBoxClient(box));
        using var batch = store.BeginFolderProofBatch();

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            store.ProveFolderAsync(HoldingBox.CaseFolderId, cancellationToken: CancellationToken.None));
        box.CaseFolderMissing = false;

        await store.ProveFolderAsync(HoldingBox.CaseFolderId, cancellationToken: CancellationToken.None);

        Assert.Equal(2, box.Requests.Count(request =>
            request == $"GET /2.0/folders/{HoldingBox.CaseFolderId}"));
    }

    [Fact]
    public async Task ProviderTimeoutIsInconclusiveWhenTheCallerIsStillActive()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox();
        var custody = HoldingCustody(
            scope.ServiceProvider,
            box,
            authorizationHeaderProvider: new TimedOutAuthorizationHeaderProvider());

        Assert.Equal(
            HoldingFolderCheck.Inconclusive,
            await custody.CheckConfiguredHoldingFolderAsync(CancellationToken.None));
        Assert.Empty(box.Requests);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task HoldingFolder429Or5xxIsInconclusiveRatherThanMissing(int statusCode)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox { FolderIdentityFailureStatus = (HttpStatusCode)statusCode };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        Assert.Equal(
            HoldingFolderCheck.Inconclusive,
            await custody.CheckConfiguredHoldingFolderAsync(CancellationToken.None));
        Assert.Equal(1, box.Requests.Count(request =>
            request == $"GET /2.0/folders/{HoldingBox.HoldingFolderId}"));
        Assert.Equal(0, box.UploadCount);
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("file-identity")]
    public async Task AFileOrUpload404IsNotClassifiedAsAMissingHoldingFolder(string failure)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "file or upload 404"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox
        {
            NameAlreadyInUse = failure == "file-identity",
            UploadFailureStatus = failure == "upload" ? HttpStatusCode.NotFound : null,
            FileIdentityMissing = failure == "file-identity"
        };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));

        Assert.Equal(HttpStatusCode.NotFound, thrown.StatusCode);
        Assert.Equal(1, box.Requests.Count(request =>
            request.StartsWith("POST /api/2.0/files/content", StringComparison.Ordinal)));
        Assert.Equal(1, box.Requests.Count(request =>
            request == $"GET /2.0/folders/{HoldingBox.HoldingFolderId}"));
    }

    [Fact]
    public async Task AThrowingLoggerDoesNotReplaceTheHoldingFolderFailure()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding bytes for a failing logger"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var logger = new DiagnosticLogCapture<EfCaseArtifactCustody> { Throws = true };
        var custody = HoldingCustody(scope.ServiceProvider, new HoldingBox { FolderMissing = true }, logger: logger);

        var thrown = await Assert.ThrowsAsync<HoldingFolderNotFoundException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));

        Assert.Equal(HttpStatusCode.NotFound, Assert.IsType<HttpRequestException>(thrown.InnerException).StatusCode);
    }

    internal static EfCaseArtifactCustody HoldingCustody(
        IServiceProvider services,
        HoldingBox box,
        IDocumentContentCachePublisher? publisher = null,
        ILogger<EfCaseArtifactCustody>? logger = null,
        IBoxAuthorizationHeaderProvider? authorizationHeaderProvider = null,
        IIntakeQuarantineArtifactStore? quarantineArtifactStore = null)
    {
        var client = HoldingBoxClient(box, authorizationHeaderProvider);
        return new EfCaseArtifactCustody(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            new BoxDocumentContentStore(client),
            quarantineArtifactStore ?? new MemoryArtifactStore(),
            TimeProvider.System,
            client,
            HoldingBox.HoldingFolderId,
            publisher,
            logger);
    }

    private static BoxContentClient HoldingBoxClient(
        HoldingBox box,
        IBoxAuthorizationHeaderProvider? authorizationHeaderProvider = null) => new(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                HoldingBox.RootId,
                "test", "test", "test", "test", "test", "test", HoldingBox.HoldingFolderId),
            new HttpClient(new HoldingBoxHandler(box)),
            authorizationHeaderProvider ?? new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));

    private static CaseArtifactCustodyRequest HoldingRequest(
        Guid receiptId, Guid assetId, byte[] bytes, string fileName) => new(
        ActionActor.SystemWorker("intake-processing"),
        null,
        receiptId,
        assetId.ToString("N"),
        $"intake:{receiptId:N}:{assetId:N}",
        fileName,
        "image/jpeg",
        bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)),
        new MemoryStream(bytes, writable: false));

    [Fact]
    public async Task IntakeAssetRetentionClaimsOnceAndKeepsConfirmedContentIdentity()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var failedAssetId = Guid.NewGuid();
        var bytes = "intake image bytes"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var operationKey = IncomingArtifactOperationKey.ForIntake(receiptId, assetId);
        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "images.pdf",
                MediaType = "application/pdf",
                SourceLength = bytes.Length,
                SourceHash = hash,
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"holding:{Guid.NewGuid():N}",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ProcessedAtUtc = DateTimeOffset.UtcNow,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Decision = "needs_sorting",
                DecisionReason = "Test.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            db.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "uploaded images.pdf, page 1, image 1",
                FileName = "page-1-image-1.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = bytes.Length,
                ContentHash = hash,
                StorageKey = "test/holding-photo"
            });
            db.Add(new IntakeAssetEntity
            {
                Id = failedAssetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "uploaded images.pdf, page 1, image 2",
                FileName = "page-1-image-2.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = bytes.Length,
                ContentHash = hash,
                StorageKey = "test/holding-photo-2"
            });
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var winner = new EfIncomingArtifactRetentionStore(contextFactory);
        var contender = new EfIncomingArtifactRetentionStore(contextFactory);
        var wrongReceiptKey = IncomingArtifactOperationKey.ForIntake(Guid.NewGuid(), assetId);

        Assert.Null(await winner.FindAsync(wrongReceiptKey, CancellationToken.None));
        Assert.False(await winner.TryClaimHandOverAsync(wrongReceiptKey, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => winner.FindAsync($"public-upload:{receiptId:N}:{assetId:N}", CancellationToken.None));

        var claims = await Task.WhenAll(
            winner.TryClaimHandOverAsync(operationKey, CancellationToken.None),
            contender.TryClaimHandOverAsync(operationKey, CancellationToken.None));
        Assert.Equal(1, claims.Count(claim => claim));
        Assert.Equal(1, claims.Count(claim => !claim));

        var claimed = await winner.FindAsync(operationKey, CancellationToken.None);
        Assert.NotNull(claimed);
        Assert.Equal(IncomingArtifactCustodyState.Unknown, claimed.State);
        Assert.Equal(hash, claimed.Sha256);
        Assert.Equal(bytes.Length, claimed.ContentLength);

        await winner.RecordAsync(new(
            assetId,
            operationKey,
            IncomingArtifactCustodyState.Pending,
            Sha256: hash,
            ContentLength: bytes.Length), CancellationToken.None);
        var pending = await winner.FindAsync(operationKey, CancellationToken.None);
        Assert.NotNull(pending);
        Assert.Equal(IncomingArtifactCustodyState.Pending, pending.State);

        await winner.RecordAsync(new(
            assetId,
            operationKey,
            IncomingArtifactCustodyState.Confirmed,
            BoxFileId: "intake-file",
            BoxVersionId: "intake-version",
            Sha256: hash,
            ContentLength: bytes.Length), CancellationToken.None);
        await contender.RecordAsync(new(
            assetId,
            operationKey,
            IncomingArtifactCustodyState.Pending,
            BoxFileId: "late-file",
            BoxVersionId: "late-version",
            Sha256: new string('f', 64),
            ContentLength: bytes.Length + 1), CancellationToken.None);

        var confirmed = await winner.FindAsync(operationKey, CancellationToken.None);
        Assert.NotNull(confirmed);
        Assert.True(confirmed.IsConfirmed);
        Assert.Equal("intake-file", confirmed.BoxFileId);
        Assert.Equal("intake-version", confirmed.BoxVersionId);
        Assert.Equal(hash, confirmed.Sha256);
        Assert.Equal(bytes.Length, confirmed.ContentLength);

        var failedKey = IncomingArtifactOperationKey.ForIntake(receiptId, failedAssetId);
        await winner.RecordAsync(new(
            failedAssetId,
            failedKey,
            IncomingArtifactCustodyState.Failed,
            Sha256: hash,
            ContentLength: bytes.Length), CancellationToken.None);
        var failed = await winner.FindAsync(failedKey, CancellationToken.None);
        Assert.NotNull(failed);
        Assert.Equal(IncomingArtifactCustodyState.Failed, failed.State);
        Assert.Null(failed.BoxFileId);
        Assert.Null(failed.BoxVersionId);
    }

    [Fact]
    public async Task LocalLogicalReaderRejectsWrongReceiptCaseHashAndLengthBeforeReadingContent()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        Guid receiptId;
        var assetId = Guid.NewGuid();
        await using (var db = await database.CreateContextAsync())
        {
            receiptId = await db.Cases.Where(value => value.Id == caseId)
                .Select(value => value.OriginIntakeReceiptId)
                .SingleAsync()
                ?? throw new InvalidOperationException("The seeded Case has no origin receipt.");
            db.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "source",
                FileName = "source.eml",
                MediaType = "message/rfc822",
                Kind = "source",
                Disposition = "source",
                ContentLength = 3,
                ContentHash = Convert.ToHexString(SHA256.HashData("abc"u8)).ToLowerInvariant(),
                StorageKey = "not-read"
            });
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore("abc"u8.ToArray());
        var reader = new LocalLogicalDocumentVersionReader(
            factory,
            new FailFirstContentStore(),
            artifacts);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var hash = Convert.ToHexString(SHA256.HashData("abc"u8)).ToLowerInvariant();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, Guid.NewGuid(), receiptId, hash, 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, caseId, Guid.NewGuid(), hash, 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, caseId, receiptId, new string('a', 64), 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, caseId, receiptId, hash, 4),
            CancellationToken.None));

        Assert.Equal(0, artifacts.ReadCount);

        var worker = ActionActor.SystemWorker("intake-processing");
        await using (var content = await reader.OpenAsync(
            new(worker, null, null, assetId, caseId, receiptId, hash, 3),
            CancellationToken.None))
        {
            var bytes = new byte[3];
            await content.Content.ReadExactlyAsync(bytes);
            Assert.Equal("abc"u8.ToArray(), bytes);
        }
        Assert.Equal(1, artifacts.ReadCount);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenAsync(
            new(worker, null, null, assetId, Guid.NewGuid(), receiptId, hash, 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => reader.OpenAsync(
            new(ActionActor.Principal(Guid.NewGuid()), null, null, assetId, caseId, receiptId, hash, 3),
            CancellationToken.None));
        Assert.Equal(1, artifacts.ReadCount);
    }

    [Fact]
    public async Task FailedWriteLeavesOnePendingIntentAndReplayUsesTheSameVersionIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactRecovery", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var content = "generated report bytes"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            var store = new FailFirstContentStore();
            var custody = new EfCaseArtifactCustody(
                factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var request = new CaseArtifactCustodyRequest(
                actor,
                caseId,
                null,
                "report-generation:17",
                "artifact-operation:17",
                "report.pdf",
                "application/pdf",
                content.LongLength,
                hash,
                new MemoryStream(content, writable: false));

            await Assert.ThrowsAsync<IOException>(
                () => custody.RetainAsync(request, CancellationToken.None));
            Guid pendingDocumentId;
            Guid pendingVersionId;
            Guid pendingOccurrenceId;
            await using (var db = await database.CreateContextAsync())
            {
                var pending = await db.Set<DocumentVersionEntity>().SingleAsync();
                pendingDocumentId = pending.DocumentId;
                pendingVersionId = pending.Id;
                Assert.Equal(DocumentCustodyStatus.Pending, pending.CustodyStatus);
                pendingOccurrenceId = (await db.Set<DocumentOccurrenceEntity>().SingleAsync()).Id;
                Assert.Equal(0, (await db.CaseWorkflows.SingleAsync()).Version);
            }

            // The provider result was lost, but the accepted Pending intent is
            // discoverable by the caller's original key without re-offering bytes.
            var recoveredPending = await custody.FindByOperationKeyAsync(
                actor, caseId, request.OperationKey, CancellationToken.None);
            Assert.NotNull(recoveredPending);
            Assert.Equal(CaseArtifactCustodyDisposition.Pending, recoveredPending!.Disposition);
            Assert.Equal(pendingVersionId, recoveredPending.VersionId);
            Assert.Equal(pendingDocumentId, recoveredPending.DocumentId);
            Assert.Equal(pendingOccurrenceId, recoveredPending.OccurrenceId);
            Assert.Equal(hash, recoveredPending.Sha256, ignoreCase: true);
            Assert.Equal(content.LongLength, recoveredPending.ContentLength);

            var restarted = new ReconcilePendingArtifactCustody(factory, store, intake, PastInlineFilingGrace());
            var replay = await restarted.ExecuteAsync(10, CancellationToken.None);

            Assert.Equal(1, replay.Confirmed);
            Assert.Equal(2, store.Addresses.Count);
            Assert.All(store.Addresses, address => Assert.Equal(pendingVersionId, address.VersionId));
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Single(await db.Set<DocumentVersionEntity>().ToArrayAsync());
                Assert.Single(await db.Set<DocumentOccurrenceEntity>().ToArrayAsync());
                Assert.Equal(
                    DocumentCustodyStatus.Confirmed,
                    (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
                Assert.Null((await db.Set<DocumentVersionEntity>().SingleAsync()).PendingContentStorageKey);
                // Custody confirms source evidence without consuming a staff edit.
                Assert.Equal(0, (await db.CaseWorkflows.SingleAsync()).Version);
                var confirmed = await db.Set<DocumentVersionEntity>().SingleAsync();
                confirmed.IsLogicallyRemoved = true;
                await db.SaveChangesAsync();
                await Assert.ThrowsAsync<FileNotFoundException>(() => custody.GetAsync(
                    actor, caseId, confirmed.DocumentId, confirmed.Id, pendingOccurrenceId, default));
            }
            await Assert.ThrowsAsync<CaseArtifactRemovedException>(() => custody.RetainAsync(
                request with { Content = new MemoryStream(content, writable: false) }, default));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A regenerated document names its series, and custody files it into the
    /// Box file of the newest filed document of that series in the Case, inline
    /// and on reconciliation alike. Another series, or none, is a file of its
    /// own, and a version filed late never becomes the current version over a
    /// newer one of its series (operator, 4 November 2026).
    /// </summary>
    [Fact]
    public async Task ARegeneratedDocumentIsFiledIntoItsSeriesBoxFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            const string Series = "case-report:work:AssessmentReport";
            CaseArtifactCustodyRequest Request(string key, string? series)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false), SeriesIdentity: series);
            }

            var first = await custody.RetainAsync(Request("first", Series), default);
            var second = await custody.RetainAsync(Request("second", Series), default);
            await custody.RetainAsync(Request("fee-note", "case-report:work:FeeNote"), default);
            await custody.RetainAsync(Request("unrelated", null), default);

            Assert.Null(store.Addresses[0].SeriesBoxFileId);
            Assert.Equal(first.BoxFileId, store.Addresses[1].SeriesBoxFileId);
            Assert.Equal(first.BoxFileId, second.BoxFileId);
            Assert.NotEqual(first.BoxVersionId, second.BoxVersionId);
            Assert.Null(store.Addresses[2].SeriesBoxFileId);
            Assert.Null(store.Addresses[3].SeriesBoxFileId);

            // Box is unreachable for the third; the fourth files at once; the
            // third is then filed by reconciliation as a file of its own.
            store.FailNext = 1;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("third", Series), default));
            var fourth = await custody.RetainAsync(Request("fourth", Series), default);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            Assert.Equal(first.BoxFileId, fourth.BoxFileId);

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Null(store.Addresses[^1].SeriesBoxFileId);

            // A pending filing whose series has no newer filed version goes
            // into the series file when reconciliation files it.
            store.FailNext = 1;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("fifth", Series), default));
            reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using var db = await database.CreateContextAsync();
            Assert.Equal(
                5,
                await db.Set<CaseDocumentEntity>().CountAsync(document => document.SeriesIdentity == Series));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Two versions of a series that both wait for the Worker are filed onto
    /// the series' one Box file, the older first, so the newer ends current.
    /// </summary>
    [Fact]
    public async Task TwoWaitingVersionsOfASeriesAreFiledOntoItsBoxFileInOrder()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            const string Series = "case-report:work:AssessmentReport";
            CaseArtifactCustodyRequest Request(string key)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false), SeriesIdentity: Series);
            }
            var first = await custody.RetainAsync(Request("first"), default);
            // Box is unreachable for the next two, so both stay pending.
            store.FailNext = 2;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("second"), default));
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("third"), default));
            Assert.All(store.Addresses.Skip(1), address => Assert.Equal(first.BoxFileId, address.SeriesBoxFileId));
            Guid second, third;
            await using (var db = await database.CreateContextAsync())
            {
                var versions = await db.Set<DocumentOccurrenceEntity>()
                    .Where(value => value.OperationKey == "operation:second" || value.OperationKey == "operation:third")
                    .ToDictionaryAsync(value => value.OperationKey, value => value.VersionId);
                (second, third) = (versions["operation:second"], versions["operation:third"]);
            }
            var inline = store.Addresses.Count;

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(2, reconciled.Confirmed);
            Assert.Collection(
                store.Addresses.Skip(inline),
                address => Assert.Equal((second, first.BoxFileId), (address.VersionId, address.SeriesBoxFileId)),
                address => Assert.Equal((third, first.BoxFileId), (address.VersionId, address.SeriesBoxFileId)));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A version left to the Worker goes onto the series' Box file past a
    /// newer one that is left to the Worker too. While the request that
    /// recorded the newer one may still be filing it, the older is filed as a
    /// file of its own, so it cannot land over it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingVersionJoinsTheSeriesFileOnlyWhenTheNewerOneWaitsForTheWorkerToo(bool newerWaits)
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            CaseArtifactCustodyRequest Request(string key, bool fileInline)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false),
                    SeriesIdentity: "case-report:work:AssessmentReport", FileInline: fileInline);
            }
            var first = await custody.RetainAsync(Request("first", fileInline: true), default);
            var second = await custody.RetainAsync(Request("second", fileInline: false), default);
            if (newerWaits)
            {
                await custody.RetainAsync(Request("third", fileInline: false), default);
            }
            else
            {
                store.FailNext = 1;
                await Assert.ThrowsAsync<IOException>(
                    () => custody.RetainAsync(Request("third", fileInline: true), default));
            }
            var inline = store.Addresses.Count;

            // The Worker's next run, inside the inline-filing grace.
            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, TimeProvider.System).ExecuteAsync(10, default);

            Assert.Equal(newerWaits ? 2 : 1, reconciled.Confirmed);
            var older = store.Addresses[inline];
            Assert.Equal(second.VersionId, older.VersionId);
            Assert.Equal(newerWaits ? first.BoxFileId : null, older.SeriesBoxFileId);
            if (newerWaits)
            {
                Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A sweep that takes the newer version first, because the older one failed
    /// before, and loses Box's answer leaves the newer pending though Box holds
    /// it. The older is then a file of its own, not a version over the newer.
    /// </summary>
    [Fact]
    public async Task AVersionIsNotFiledOverANewerOneWhoseFailedAttemptBoxMayHaveTaken()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            CaseArtifactCustodyRequest Request(string key, bool fileInline)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false),
                    SeriesIdentity: "case-report:work:AssessmentReport", FileInline: fileInline);
            }
            var first = await custody.RetainAsync(Request("first", fileInline: true), default);
            var second = await custody.RetainAsync(Request("second", fileInline: false), default);
            store.FailNext = 1;
            var failed = await new ReconcilePendingArtifactCustody(
                factory, store, intake, TimeProvider.System).ExecuteAsync(10, default);
            Assert.Equal((0, 1), (failed.Confirmed, failed.Failures));
            var third = await custody.RetainAsync(Request("third", fileInline: false), default);
            var before = store.Addresses.Count;
            store.LoseNextAnswer = true;

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal((1, 1), (reconciled.Confirmed, reconciled.Failures));
            Assert.Collection(
                store.Addresses.Skip(before),
                address =>
                {
                    Assert.Equal(third.VersionId!.Value, address.VersionId);
                    Assert.Equal(first.BoxFileId, address.SeriesBoxFileId);
                },
                address =>
                {
                    Assert.Equal(second.VersionId!.Value, address.VersionId);
                    Assert.Null(address.SeriesBoxFileId);
                });
            Assert.Equal(third.VersionId!.Value, store.CurrentVersions[first.BoxFileId!]);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A series file that took another version during the upload twice over
    /// files nothing: the member of staff is answered Pending and the version
    /// stays pending with its pending copy. A sweep that meets the same
    /// leaves it pending and says why; a later sweep files it into the series
    /// file.
    /// </summary>
    [Fact]
    public async Task ASeriesFileTakenTwiceDuringTheUploadLeavesTheVersionPendingUntilASweepFilesIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            const string Series = "case-report:work:AssessmentReport";
            CaseArtifactCustodyRequest Request(string key)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false), SeriesIdentity: Series);
            }
            var first = await custody.RetainAsync(Request("first"), default);
            store.DeferNext = 1;
            var channel = new ProductionCompositionTests.RecordingTelemetryChannel();
            using var telemetryConfiguration = Microsoft.ApplicationInsights.Extensibility.TelemetryConfiguration.CreateDefault();
            telemetryConfiguration.TelemetryChannel = channel;
            using var bridge = new Pegasus.Web.DocumentReadTelemetryBridge(new Microsoft.ApplicationInsights.TelemetryClient(telemetryConfiguration));
            using var requestActivity = new System.Diagnostics.Activity("deferred.request")
                .SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C).Start();
            CaseArtifactCustodyResult deferred;
            using (DocumentReadTelemetry.StartReportArtifact("AssessmentReport"))
            {
                deferred = await custody.RetainAsync(Request("second"), default);
            }
            var boxTiming = Assert.Single(
                channel.Sent.OfType<Microsoft.ApplicationInsights.DataContracts.DependencyTelemetry>()
                    .Where(item => item.Context.Operation.Id == requestActivity.TraceId.ToHexString()),
                item => item.Name == "report.custody.box");
            Assert.False(boxTiming.Success);

            Assert.Equal(CaseArtifactCustodyDisposition.Pending, deferred.Disposition);
            Assert.Equal("case_custody_pending", deferred.FailureCode);
            Assert.Null(deferred.BoxFileId);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            var versionId = deferred.VersionId!.Value;
            await using (var db = await database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == versionId);
                Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
                Assert.NotNull(version.PendingContentStorageKey);
                Assert.Equal(deferred.PendingContentStorageKey, version.PendingContentStorageKey);
                Assert.Null(version.BoxFileId);
            }

            store.DeferNext = 1;
            var contended = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal((0, 1, 0), (contended.Confirmed, contended.Retained, contended.Failures));
            var aggregateId = versionId.ToString();
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Equal(
                    DocumentCustodyStatus.Pending,
                    (await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == versionId)).CustodyStatus);
                var attempt = await db.ActionHistory.SingleAsync(value =>
                    value.EventKind == "ArtifactCustodyReconciliationAttempt" && value.AggregateId == aggregateId);
                Assert.Equal("Retained", attempt.Outcome);
                Assert.Equal("SeriesFileContended", attempt.Reason);
            }

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using (var db = await database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == versionId);
                Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
                Assert.Equal(first.BoxFileId, version.BoxFileId);
                Assert.Null(version.PendingContentStorageKey);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A content store that answers every write with Box identities: the
    /// series file when the address names one, otherwise a file of the
    /// version's own. <see cref="FailNext"/> writes fail first, and
    /// <see cref="DeferNext"/> writes are answered Deferred with nothing filed.
    /// </summary>
    private sealed class SeriesRecordingContentStore : IDocumentContentStore
    {
        public List<ManagedDocumentContentAddress> Addresses { get; } = [];

        public int FailNext { get; set; }

        public int DeferNext { get; set; }

        /// <summary>When set, the next write is stored but its answer is lost.</summary>
        public bool LoseNextAnswer { get; set; }

        /// <summary>The version each file holds as its current one.</summary>
        public Dictionary<string, Guid> CurrentVersions { get; } = [];

        private DocumentContentWriteResult Write(ManagedDocumentContentAddress address)
        {
            Addresses.Add(address);
            if (FailNext > 0)
            {
                FailNext--;
                throw new IOException("Injected write failure.");
            }
            if (DeferNext > 0)
            {
                DeferNext--;
                return new(DocumentContentWriteDisposition.Deferred, null, null);
            }
            var fileId = address.SeriesBoxFileId ?? $"box-file-{address.VersionId:N}";
            CurrentVersions[fileId] = address.VersionId;
            if (LoseNextAnswer)
            {
                LoseNextAnswer = false;
                throw new IOException("Injected lost answer.");
            }
            return new(
                DocumentContentWriteDisposition.Created,
                fileId,
                $"box-version-{address.VersionId:N}");
        }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(Write(address));

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(Write(address));

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Only an automatic intake promotion has a transport fault named for Core's
    /// retry. A member of staff's write sees the raw fault, and its version is
    /// recorded Pending all the same.
    /// </summary>
    [Fact]
    public async Task AStaffWriteThatFailsOverHttpRaisesTheRawFaultAndLeavesOnePendingVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new FailFirstContentStore(
            new HttpRequestException("Box returned 503.", null, HttpStatusCode.ServiceUnavailable));
        var custody = new EfCaseArtifactCustody(factory, store, new MemoryArtifactStore(), TimeProvider.System);

        await Assert.ThrowsAsync<HttpRequestException>(() => custody.RetainAsync(
            ArtifactRequest(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                caseId,
                "filed while Box is down"u8.ToArray()),
            default));

        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Pending,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticCustodyPreservesLiveCaseAuthority(bool recover)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var lease = await new CaseEditLeases(new EfCaseWorkflowStore(factory, TimeProvider.System), new InProcessCaseEditSignal())
            .ClaimAsync(new(caseId, 0, actor, "lease-custody"), default);
        IDocumentContentStore content = recover ? new FailFirstContentStore() : new SuccessfulContentStore();
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        var bytes = "request evidence"u8.ToArray();
        var request = ArtifactRequest(actor, caseId, bytes);
        if (recover)
        {
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(request, default));
            var result = await new ReconcilePendingArtifactCustody(factory, content, artifacts, PastInlineFilingGrace())
                .ExecuteAsync(10, default);
            Assert.Equal(1, result.Confirmed);
        }
        else
        {
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed,
                (await custody.RetainAsync(request, default)).Disposition);
        }
        var retained = await custody.FindByOperationKeyAsync(actor, caseId, request.OperationKey, default);
        var replay = await custody.RetainAsync(request with
        {
            Content = new MemoryStream(bytes, writable: false)
        }, default);
        Assert.NotNull(retained);
        Assert.Equal(retained.DocumentId, replay.DocumentId);
        Assert.Equal(retained.VersionId, replay.VersionId);
        Assert.Equal(retained.OccurrenceId, replay.OccurrenceId);
        await using var context = await factory.CreateDbContextAsync();
        Assert.Single(await context.Set<DocumentVersionEntity>().ToArrayAsync());
        Assert.Single(await context.Set<DocumentOccurrenceEntity>().ToArrayAsync());
        var workflow = await context.CaseWorkflows.SingleAsync();
        Assert.Equal(0, workflow.Version);
        Assert.Equal(lease.ExpiresAtUtc, workflow.EditLeaseExpiresAtUtc);
        CaseMutationGuard.Require(workflow, actor, 0, lease.Token, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// A guide valuation's report is filed while the Engineer who pressed Get
    /// valuation still holds the Case open with the figures unsaved:
    /// it must leave their version and lease standing so their Save still
    /// lands, and a second filing of the same report files nothing new.
    /// </summary>
    [Fact]
    public async Task AGuideValuationReportIsFiledWithoutTouchingTheOpenEditSession()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var lease = await new CaseEditLeases(new EfCaseWorkflowStore(factory, TimeProvider.System), new InProcessCaseEditSignal())
            .ClaimAsync(new(caseId, 0, actor, "lease-valuation"), default);
        var filing = new FileGuideValuationReport(
            new EfCaseArtifactCustody(factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System),
            new PdfPigPageTextExtractor());
        var request = new FileGuideValuationReportRequest(
            actor, caseId, ValuationSource.Glasses, "AB12CDE", new DateOnly(2031, 4, 1), new PdfReport());

        var filed = await filing.ExecuteAsync(request, default);
        var again = await filing.ExecuteAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        Assert.Equal(filed.VersionId, again.VersionId);
        await using var context = await factory.CreateDbContextAsync();
        var version = Assert.Single(await context.Set<DocumentVersionEntity>().ToArrayAsync());
        Assert.Equal("Glass's valuation AB12CDE 2031-04.pdf", version.FileName);
        Assert.Equal("application/pdf", version.MediaType);
        var occurrence = Assert.Single(await context.Set<DocumentOccurrenceEntity>().ToArrayAsync());
        Assert.Equal(DocumentSemanticRole.ValuationEvidence, occurrence.SemanticRole);
        Assert.Equal("guide-valuation-report:Glasses:glass-stock:33636950", occurrence.OperationKey);
        var workflow = await context.CaseWorkflows.SingleAsync();
        Assert.Equal(0, workflow.Version);
        Assert.Equal(lease.ExpiresAtUtc, workflow.EditLeaseExpiresAtUtc);
        CaseMutationGuard.Require(workflow, actor, 0, lease.Token, DateTimeOffset.UtcNow);
    }

    private sealed class PdfReport : IGuideValuationReport
    {
        // Built once: a second fetch of the same report must answer the same
        // bytes, as the provider's file does, or the replay is a different file.
        private readonly byte[] _content = IntakeTestEvidence.CreatePdf("Vehicle Valuation Report - AB12CDE");

        public string Identity => "glass-stock:33636950";

        public Task<byte[]> FetchPdfAsync(CancellationToken cancellationToken) => Task.FromResult(_content);
    }

    /// <summary>
    /// The Worker's sweep can file a version while the request that recorded
    /// it is still writing the same bytes. The request's own confirmation then
    /// changes nothing, and it answers with what the stored row says.
    /// </summary>
    [Fact]
    public async Task AVersionFiledByReconciliationDuringTheWriteIsReturnedAsConfirmed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new MemoryArtifactStore();
        var content = new ReconcilingContentStore(factory, artifacts);
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var request = ArtifactRequest(actor, caseId, "generated report bytes"u8.ToArray());

        var result = await custody.RetainAsync(request, default);

        Assert.NotNull(content.Reconciled);
        Assert.Equal(1, content.Reconciled!.Confirmed);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        // The identities are the ones reconciliation stored, not the request's.
        Assert.Equal(ReconcilingContentStore.ReconciledFileId, result.BoxFileId);
        Assert.Equal(ReconcilingContentStore.ReconciledVersionId, result.BoxVersionId);
        Assert.Null(result.FailureCode);
        Assert.Null(result.PendingContentStorageKey);
        await using var db = await database.CreateContextAsync();
        var version = await db.Set<DocumentVersionEntity>().SingleAsync();
        Assert.Equal(version.Id, result.VersionId);
        Assert.Equal(version.DocumentId, result.DocumentId);
        Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
        Assert.Equal(ReconcilingContentStore.ReconciledFileId, version.BoxFileId);
        Assert.Null(version.PendingContentStorageKey);
        Assert.Equal(
            result.OccurrenceId,
            (await db.Set<DocumentOccurrenceEntity>().SingleAsync()).Id);
    }

    /// <summary>
    /// A sibling's filing, or any other Case mutation, can raise the Case
    /// version while this filing writes its bytes. The confirmation rechecks
    /// the association, state and lease, not the version, so the
    /// version is confirmed rather than stranded Pending (#1462, #1502;
    /// before PR 1465 the version had to match and this version stayed
    /// Pending). The completion row records the version the filing was
    /// planned against.
    /// </summary>
    [Fact]
    public async Task ASiblingBumpingTheCaseVersionMidFilingDoesNotStrandAPendingVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            "sibling evidence"u8.ToArray(), planned: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new SuccessfulContentStore(async () =>
        {
            await using var sibling = await database.CreateContextAsync();
            await sibling.CaseWorkflows
                .Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version + 1));
        });
        var custody = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);

        var result = await custody.RetainAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Confirmed,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.Equal(1, (await db.CaseWorkflows.SingleAsync()).Version);
        var completionKey = $"case-intake-promotion-complete:{request.IntakeReceiptId!.Value:N}";
        var completed = await db.IntakeMutationHistory.SingleAsync(item => item.OperationKey == completionKey);
        Assert.Equal(
            ((long?)0, (long?)0, (long?)0),
            (completed.ExpectedCaseVersion, completed.BeforeCaseVersion, completed.AfterCaseVersion));
    }

    [Fact]
    public async Task HeldCaseDoesNotVerifyOrCompleteAConfirmedAssociatedReplay()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var bytes = "associated evidence"u8.ToArray();
        var request = await AssociatedEvidenceRequestAsync(database, caseId, ActorKind.Staff, 0, bytes);
        var receiptId = request.IntakeReceiptId!.Value;
        var assetId = Guid.ParseExact(request.OccurrenceIdentity, "N");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new MemoryArtifactStore();
        var initial = new EfCaseArtifactCustody(factory, new IdentifiedContentStore(), artifacts, TimeProvider.System);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, (await initial.RetainAsync(request, default)).Disposition);
        var preparation = await new EfIntakeMutationStore(factory).PrepareAsync(
            new(receiptId, caseId, [assetId], false, AssociationVersion: 1), default);
        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, preparation.Disposition);
        var handler = new ProductionBoxCustodyTests.DelegateHandler(_ => throw new InvalidOperationException("Box must not be read while held."));
        var client = ProductionBoxCustodyTests.CreateClient(handler);
        var hold = new EfCaseFolderHold(factory, () => new FolderHoldCustody(), TimeProvider.System,
            NullLogger<EfCaseFolderHold>.Instance);
        Assert.True(await hold.HoldAsync(caseId, "case-root", default));
        var replay = new EfCaseArtifactCustody(factory, new BoxDocumentContentStore(client, hold), artifacts, TimeProvider.System);
        await Assert.ThrowsAsync<IntakeDependencyUnavailableException>(() => replay.RetainAsync(request with
        {
            ExpectedAssociationVersion = 1,
            CompletionProofs = [],
            Content = new MemoryStream(bytes, writable: false)
        }, default));
        Assert.Empty(handler.Uris);
        await using var db = await database.CreateContextAsync();
        var verified = AutomaticCaseEvidencePromotionOperationKey.Verified(receiptId, 1, assetId);
        var completed = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, 1);
        Assert.False(await db.IntakeMutationHistory.AnyAsync(item => item.OperationKey == verified || item.OperationKey == completed));
    }

    [Fact]
    public async Task ANewAssociationGenerationKeepsTheEarlierPlanAndCompletesItsOwnPlan()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0,
            "associated evidence"u8.ToArray(), planned: true);
        var receiptId = request.IntakeReceiptId!.Value;
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var preparation = await new EfIntakeMutationStore(factory).PrepareAsync(
            new(receiptId, caseId, [Guid.ParseExact(request.OccurrenceIdentity, "N")], false,
                AssociationVersion: 1), default);

        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System);
        var result = await custody.RetainAsync(request with { ExpectedAssociationVersion = 1 }, default);
        await custody.RetainAsync(request with
        {
            ExpectedAssociationVersion = 1,
            CompletionProofs = [],
            Content = new MemoryStream("associated evidence"u8.ToArray(), writable: false)
        }, default);

        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, preparation.Disposition);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await using var db = await database.CreateContextAsync();
        var oldPlan = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId);
        var oldCompletion = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, null);
        Assert.True(await db.IntakeMutationHistory.AnyAsync(item => item.OperationKey == oldPlan));
        var currentPlan = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, 1);
        var currentCompletion = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, 1);
        Assert.True(await db.IntakeMutationHistory.AnyAsync(item => item.OperationKey == currentPlan));
        Assert.True(await db.IntakeMutationHistory.AnyAsync(item => item.OperationKey == currentCompletion));
        Assert.False(await db.IntakeMutationHistory.AnyAsync(item => item.OperationKey == oldCompletion));
    }

    /// <summary>
    /// A receipt's plan made before #2656 (the receipt's one key) or since
    /// (its key on the Case), partly or wholly filed, is resumed when the
    /// receipt is linked to the same Case again: its occurrence, version and
    /// stored identity are reused, no second plan is made, a pending file is
    /// filed by reconciliation (a retain leaves it pending), and it completes
    /// under its own plan's completion key. A changed request still
    /// conflicts. A completion an earlier build recorded on another Case does
    /// not complete the new Case's filing.
    /// </summary>
    [Theory]
    [InlineData("old", "partial-retain")]
    [InlineData("old", "partial-reconcile")]
    [InlineData("old", "complete")]
    [InlineData("new", "partial-retain")]
    [InlineData("new", "partial-reconcile")]
    [InlineData("new", "complete")]
    [InlineData("old", "completed-on-another-case")]
    public async Task OldAndCaseScopedPlansReplayOnTheSameCase(string plan, string state)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var content = "same case evidence"u8.ToArray();
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0, content);
        var receiptId = request.IntakeReceiptId!.Value;
        var assetId = Guid.ParseExact(request.OccurrenceIdentity, "N");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var plans = new EfIntakeMutationStore(factory);
        var partial = state.StartsWith("partial", StringComparison.Ordinal);
        var store = new IdentifiedContentStore(failures: partial ? 1 : 0);
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, store, artifacts, TimeProvider.System);

        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready,
            (await plans.PrepareAsync(new(receiptId, caseId, [assetId], false), default)).Disposition);
        if (partial)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => custody.RetainAsync(
                request with { Content = new MemoryStream(content, writable: false) }, default));
        }
        else
        {
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, (await custody.RetainAsync(
                request with { Content = new MemoryStream(content, writable: false) }, default)).Disposition);
        }
        if (plan == "old")
        {
            await RecordAsPreChangePlanAsync(database, receiptId, caseId);
        }
        var planKey = plan == "old"
            ? AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId)
            : AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseId);
        var completionKey = plan == "old"
            ? AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, null)
            : AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseId);

        if (state == "completed-on-another-case")
        {
            await AssertAnotherCasesCompletionCannotCompleteAsync(
                database, plans, store, artifacts, request, content, caseId);
            return;
        }

        DocumentVersionEntity before;
        Guid occurrenceId;
        await using (var db = await database.CreateContextAsync())
        {
            before = await db.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync();
            occurrenceId = (await db.Set<DocumentOccurrenceEntity>().AsNoTracking().SingleAsync()).Id;
            Assert.Equal(partial ? DocumentCustodyStatus.Pending : DocumentCustodyStatus.Confirmed, before.CustodyStatus);
            // The same Case again, as a new association generation.
            await db.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version + 2));
        }
        var writesBefore = store.WriteCount;

        var again = await plans.PrepareAsync(new(receiptId, caseId, [assetId], false), default);
        if (state != "partial-reconcile")
        {
            // The resumed plan retains its file again. A file already filed
            // answers Confirmed; one left pending answers Pending and writes
            // nothing, leaving its upload to reconciliation.
            var retained = await custody.RetainAsync(
                request with { Content = new MemoryStream(content, writable: false) }, default);
            Assert.Equal(
                partial ? CaseArtifactCustodyDisposition.Pending : CaseArtifactCustodyDisposition.Confirmed,
                retained.Disposition);
            Assert.Equal(writesBefore, store.WriteCount);
        }
        if (partial)
        {
            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, artifacts, PastInlineFilingGrace()).ExecuteAsync(10, default);
            Assert.Equal(1, reconciled.Confirmed);
        }

        Assert.Equal(
            partial
                ? AutomaticCaseEvidencePromotionPreparationDisposition.Ready
                : AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable,
            again.Disposition);
        Assert.Equal(writesBefore + (partial ? 1 : 0), store.WriteCount);
        await using (var db = await database.CreateContextAsync())
        {
            var after = await db.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(before.Id, after.Id);
            Assert.Equal(occurrenceId, (await db.Set<DocumentOccurrenceEntity>().AsNoTracking().SingleAsync()).Id);
            Assert.Equal(DocumentCustodyStatus.Confirmed, after.CustodyStatus);
            if (!partial)
            {
                Assert.Equal((before.BoxFileId, before.BoxVersionId), (after.BoxFileId, after.BoxVersionId));
            }
            var started = Assert.Single(await db.IntakeMutationHistory.AsNoTracking()
                .Where(item => item.IntakeReceiptId == receiptId
                    && item.EventType == "intake_case_evidence_promotion_started")
                .ToArrayAsync());
            Assert.Equal(planKey, started.OperationKey);
            var completed = Assert.Single(await db.IntakeMutationHistory.AsNoTracking()
                .Where(item => item.IntakeReceiptId == receiptId
                    && item.EventType == "intake_case_evidence_promotion_completed")
                .ToArrayAsync());
            Assert.Equal((completionKey, (Guid?)caseId), (completed.OperationKey, completed.CaseId));
        }

        await Assert.ThrowsAsync<IntakeOperationConflictException>(
            () => plans.PrepareAsync(new(receiptId, caseId, [assetId], true), default));
    }

    /// <summary>
    /// The receipt's filing completed on Case A under the receipt's one key,
    /// as before #2656, and the receipt is now linked to Case B: B is planned
    /// and filed afresh and completes under its own key; A's plan and
    /// completion stay as they were.
    /// </summary>
    private static async Task AssertAnotherCasesCompletionCannotCompleteAsync(
        LocalDbTestDatabase database,
        EfIntakeMutationStore plans,
        IdentifiedContentStore store,
        MemoryArtifactStore artifacts,
        CaseArtifactCustodyRequest request,
        byte[] content,
        Guid caseA)
    {
        var receiptId = request.IntakeReceiptId!.Value;
        var assetId = Guid.ParseExact(request.OccurrenceIdentity, "N");
        var caseB = await SeedCaseAsync(database, sequence: 2);
        await RelinkAsync(database, receiptId, caseB);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        var preparation = await plans.PrepareAsync(new(receiptId, caseB, [assetId], false), default);
        var filed = await new EfCaseArtifactCustody(factory, store, artifacts, TimeProvider.System).RetainAsync(
            request with
            {
                CaseId = caseB,
                OperationKey = AutomaticCaseEvidencePromotionOperationKey.For(caseB, receiptId, assetId),
                Content = new MemoryStream(content, writable: false)
            },
            default);

        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, preparation.Disposition);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(1, await db.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseB));
        var rows = await db.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId
                && (item.EventType == "intake_case_evidence_promotion_started"
                    || item.EventType == "intake_case_evidence_promotion_completed"))
            .Select(item => new { item.OperationKey, item.CaseId })
            .ToArrayAsync();
        Assert.Equal(
            new[]
            {
                (AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId), (Guid?)caseA),
                (AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, null), (Guid?)caseA),
                (AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseB), (Guid?)caseB),
                (AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseB), (Guid?)caseB)
            }.Order(),
            rows.Select(row => (row.OperationKey, row.CaseId)).Order());
    }

    /// <summary>
    /// A file left pending on Case A under the receipt's one plan key, as
    /// before #2656, is not filed on A once the receipt is linked to Case B:
    /// reconciliation keeps it pending with the target-changed reason and
    /// writes nothing, and B's own filing still goes ahead.
    /// </summary>
    [Fact]
    public async Task RelinkLeavesOldPendingVersionsRetained()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseA = await SeedCaseAsync(database);
        var caseB = await SeedCaseAsync(database, sequence: 2);
        var content = "relinked evidence"u8.ToArray();
        var request = await AssociatedEvidenceRequestAsync(
            database, caseA, ActorKind.Staff, expectedCaseVersion: 0, content);
        var receiptId = request.IntakeReceiptId!.Value;
        var assetId = Guid.ParseExact(request.OccurrenceIdentity, "N");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var plans = new EfIntakeMutationStore(factory);
        var store = new IdentifiedContentStore(failures: 1);
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, store, artifacts, TimeProvider.System);
        await plans.PrepareAsync(new(receiptId, caseA, [assetId], false), default);
        await Assert.ThrowsAnyAsync<Exception>(() => custody.RetainAsync(
            request with { Content = new MemoryStream(content, writable: false) }, default));
        await RecordAsPreChangePlanAsync(database, receiptId, caseA);
        Guid pendingVersionId;
        await using (var db = await database.CreateContextAsync())
        {
            var pending = await db.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(DocumentCustodyStatus.Pending, pending.CustodyStatus);
            pendingVersionId = pending.Id;
        }
        await RelinkAsync(database, receiptId, caseB);
        var writesBefore = store.WriteCount;

        var reconciled = await new ReconcilePendingArtifactCustody(
            factory, store, artifacts, PastInlineFilingGrace()).ExecuteAsync(10, default);

        Assert.Equal((0, 1), (reconciled.Confirmed, reconciled.Retained));
        Assert.Equal(writesBefore, store.WriteCount);
        // The next sweep leaves it alone: the one row below stays the only one.
        var again = await new ReconcilePendingArtifactCustody(
            factory, store, artifacts, PastInlineFilingGrace()).ExecuteAsync(10, default);
        Assert.Equal((0, 0), (again.Candidates, again.Retained));
        Assert.Equal(writesBefore, store.WriteCount);
        await using (var db = await database.CreateContextAsync())
        {
            Assert.Equal(DocumentCustodyStatus.Pending, await db.Set<DocumentVersionEntity>()
                .Where(item => item.Id == pendingVersionId).Select(item => item.CustodyStatus).SingleAsync());
            Assert.Equal("AutomaticPromotionTargetChanged", await db.Set<ActionHistoryEntity>()
                .Where(item => item.AggregateType == nameof(DocumentVersionEntity)
                    && item.AggregateId == pendingVersionId.ToString()
                    && item.EventKind == "ArtifactCustodyReconciliationAttempt")
                .Select(item => item.Reason)
                .SingleAsync());
        }

        var preparation = await plans.PrepareAsync(new(receiptId, caseB, [assetId], false), default);
        var filed = await custody.RetainAsync(request with
        {
            CaseId = caseB,
            OperationKey = AutomaticCaseEvidencePromotionOperationKey.For(caseB, receiptId, assetId),
            Content = new MemoryStream(content, writable: false)
        }, default);

        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, preparation.Disposition);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        await using var verify = await database.CreateContextAsync();
        Assert.Equal(DocumentCustodyStatus.Pending, await verify.Set<DocumentVersionEntity>()
            .Where(item => item.Id == pendingVersionId).Select(item => item.CustodyStatus).SingleAsync());
        var completionKey = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseB);
        Assert.Equal(caseB, (await verify.IntakeMutationHistory.AsNoTracking()
            .SingleAsync(item => item.OperationKey == completionKey)).CaseId);
    }

    /// <summary>
    /// The receipt's plan, and any completion, written as a build before
    /// #2656 wrote them: under the receipt's one key, whatever its Case. The
    /// rows are otherwise exactly as this build writes them.
    /// </summary>
    private static async Task RecordAsPreChangePlanAsync(LocalDbTestDatabase database, Guid receiptId, Guid caseId)
    {
        var planKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseId);
        var oldPlanKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId);
        var completionKey = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseId);
        var oldCompletionKey = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, null);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(1, await db.IntakeMutationHistory.Where(item => item.OperationKey == planKey)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.OperationKey, oldPlanKey)));
        await db.IntakeMutationHistory.Where(item => item.OperationKey == completionKey)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.OperationKey, oldCompletionKey));
    }

    /// <summary>The receipt's one association moved to another Case, as a new generation.</summary>
    private static async Task RelinkAsync(LocalDbTestDatabase database, Guid receiptId, Guid caseId)
    {
        await using var db = await database.CreateContextAsync();
        await db.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.CaseId, caseId)
                .SetProperty(item => item.Version, item => item.Version + 1)
                .SetProperty(item => item.LastOperationKey, $"relink:{receiptId:N}:{caseId:N}"));
    }

    [Fact]
    public async Task ReturningToTheSameCaseDuringUploadCannotConfirmTheEarlierGeneration()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0, "stale evidence"u8.ToArray());
        var receiptId = request.IntakeReceiptId!.Value;
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await new EfIntakeMutationStore(factory).PrepareAsync(
            new(receiptId, caseId, [Guid.ParseExact(request.OccurrenceIdentity, "N")], false,
                AssociationVersion: 1), default);
        var content = new SuccessfulContentStore(async () =>
        {
            await using var changed = await database.CreateContextAsync();
            await changed.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version + 2));
        });

        var result = await new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System)
            .RetainAsync(request with { ExpectedAssociationVersion = 1 }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Pending, result.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(DocumentCustodyStatus.Pending, (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.False(await db.IntakeMutationHistory.AnyAsync(item =>
            item.IntakeReceiptId == receiptId && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    /// <summary>
    /// A member of staff who takes the Case's edit lease while an automatic
    /// filing writes its bytes does not hold it back: the version is
    /// confirmed in the same call and the lease stands.
    /// </summary>
    [Fact]
    public async Task ALeaseTakenMidFilingDoesNotHoldItBack()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            "leased evidence"u8.ToArray(), planned: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new SuccessfulContentStore(async () =>
        {
            await using var editor = await database.CreateContextAsync();
            await editor.CaseWorkflows
                .Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.EditLeaseHolder, "staff:test")
                    .SetProperty(item => item.EditLeaseHolderKind, nameof(ActorKind.Staff))
                    .SetProperty(item => item.EditLeaseTokenHash, new string('A', 64))
                    .SetProperty(item => item.EditLeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddHours(1)));
        });
        var custody = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);

        var filed = await custody.RetainAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Confirmed,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.Equal(
            "staff:test",
            await db.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.EditLeaseHolder).SingleAsync());
    }

    /// <summary>
    /// A photo link's photographs complete the Case's images when its capture
    /// settles, never as the first one files: the filing plan keeps
    /// the hold-back its request asked for, so the confirmed photograph
    /// leaves the images incomplete. The same filing without the hold-back
    /// completes them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheStoredPlanKeepsAPhotoLinksHoldBackOnTheCasesImages(bool defers)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, withSnapshot: true);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            "photo link evidence"u8.ToArray(), photograph: true);
        var receiptId = request.IntakeReceiptId!.Value;
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        var preparation = await new EfIntakeMutationStore(factory).PrepareAsync(
            new(
                receiptId,
                caseId,
                [Guid.ParseExact(request.OccurrenceIdentity, "N")],
                HasSelectedPhotographs: true,
                DefersCaseImageCompletion: defers),
            default);
        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, preparation.Disposition);
        var reservation = Assert.Single(preparation.Reservations!);
        Assert.Equal(Guid.ParseExact(request.OccurrenceIdentity, "N"), reservation.Key);
        var filed = await new EfCaseArtifactCustody(
                factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System)
            .RetainAsync(request with { ImageReservationId = reservation.Value }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        await using var db = await database.CreateContextAsync();
        var plan = JsonSerializer.Deserialize<AutomaticCaseEvidencePromotionPlan>(
            (await db.IntakeMutationHistory.AsNoTracking()
                .SingleAsync(item => item.OperationKey == AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseId)))
            .AfterJson!);
        Assert.Equal(defers, plan!.DefersCaseImageCompletion);
        Assert.True(plan.HasSelectedPhotographs);
        Assert.True(await db.IntakeMutationHistory.AnyAsync(
            item => item.OperationKey == AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseId)));
        Assert.Equal(
            !defers,
            await db.Cases.Where(item => item.Id == caseId).Select(item => item.ImagesComplete).SingleAsync());
    }

    /// <summary>
    /// A deadlock in either custody step is retried by
    /// <c>StoreConcurrencyRetry</c> on a context of its own: the filing is
    /// confirmed, the bytes are written once, and the step that failed asked
    /// for one more context than the two steps need (#1502). A separate
    /// context checks the active Case association immediately before upload.
    /// </summary>
    [Theory]
    [InlineData("record", "INSERT INTO [CaseDocuments]")]
    [InlineData("confirm", "UPDATE |[BoxVersionId]")]
    public async Task ADeadlockInEitherCustodyStepIsRetriedOnAFreshContext(string step, string statement)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            Encoding.UTF8.GetBytes($"{step} evidence"));
        var deadlock = new DeadlockOnceInterceptor(statement);
        var factory = new CountingContextFactory(InterceptedFactory(database, deadlock));
        var content = new SuccessfulContentStore();
        var custody = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);

        var result = await custody.RetainAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(1, deadlock.Thrown);
        Assert.Equal(4, factory.Created); // Record, pre-upload target check, confirm and one deadlock retry.
        Assert.Equal(1, content.WriteCount);
        await using var db = await database.CreateContextAsync();
        var version = Assert.Single(await db.Set<DocumentVersionEntity>().ToArrayAsync());
        Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
    }

    /// <summary>
    /// Only an automatic filing takes the Case lock while it records its
    /// version; a member of staff's write takes only the confirmation's, which
    /// the report freeze shares. On a Triage Case, which has no workflow row,
    /// each lock is one command naming both rows (#1501).
    /// </summary>
    [Fact]
    public async Task OnlyTheAutomaticPathTakesTheLockAndATriageLockIsOneCommand()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var caseId = await SeedCaseAsync(database, triage: true);
        var bytes = "triage evidence"u8.ToArray();
        var automatic = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0, bytes);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System);
        const string workflowLock = "[CaseWorkflows] WITH (UPDLOCK, HOLDLOCK)";
        const string triageLock = "[Triage] WITH (UPDLOCK, HOLDLOCK)";

        counter.Reset();
        var staff = await custody.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes), default);
        var staffLocks = counter.CountContaining(workflowLock);
        counter.Reset();
        var filed = await custody.RetainAsync(automatic, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, staff.Disposition);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        Assert.Equal(1, staffLocks);
        Assert.Equal(2, counter.CountContaining(triageLock));
        Assert.Equal(2, counter.CountContaining(workflowLock, triageLock));
    }

    /// <summary>
    /// A filing on a Triage Case serializes on its Triage row, since it has no
    /// workflow row. A held Triage lock stands in for the first filing; the
    /// second, sent with no lock wait, is refused at once (SQL 1222) instead
    /// of filing beside it, and once the lock is released the same filing is
    /// confirmed (#1501).
    /// </summary>
    [Fact]
    public async Task TwoFilingsOnATriageCaseSerialize()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, triage: true);
        var bytes = "linked evidence"u8.ToArray();
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0, bytes);
        var custody = new EfCaseArtifactCustody(
            InterceptedFactory(database, new NoLockWaitInterceptor()),
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System);

        await using (var holder = await database.CreateContextAsync())
        {
            await using var held = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM [Triage] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId}");

            var refused = await Assert.ThrowsAnyAsync<Exception>(() => custody.RetainAsync(request, default));

            Assert.Equal(1222, SqlErrorNumber(refused));
        }
        var filed = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
    }

    /// <summary>
    /// Two member-of-staff writes to one Case take no lock while recording, so
    /// both can read the same next document ordinal. The unique ordinal index
    /// refuses the second insert (SQL 2627) and the record step is retried on
    /// a fresh context, so both are filed, on the next two ordinals (#1501).
    /// </summary>
    [Fact]
    public async Task TwoStaffWritesRacingOnAnOrdinalBothFile()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var barrier = new DocumentInsertBarrier(writers: 2);
        var custody = new EfCaseArtifactCustody(
            InterceptedFactory(database, barrier),
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

        var results = await Task.WhenAll(
            Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "first report"u8.ToArray()), default)),
            Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "second report"u8.ToArray()), default)));

        Assert.All(results, result => Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition));
        Assert.Equal(3, barrier.Inserts);
        await using var db = await database.CreateContextAsync();
        Assert.Collection(
            await db.Set<CaseDocumentEntity>()
                .Where(item => item.CaseId == caseId)
                .OrderBy(item => item.Ordinal)
                .Select(item => item.Ordinal)
                .ToArrayAsync(),
            ordinal => Assert.Equal(2, ordinal),
            ordinal => Assert.Equal(3, ordinal));
    }

    /// <summary>
    /// Inside one batch the documents a flow files together take turns at the
    /// record step: each reads the Case's next document ordinal after the one
    /// before it has inserted, so three filed at once take three ordinals with
    /// one insert each and no lost race to retry.
    /// </summary>
    [Fact]
    public async Task DocumentsFiledTogetherInABatchTakeDistinctOrdinalsWithoutARetry()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var log = new OrdinalStepLog();
        var custody = new EfCaseArtifactCustody(
            InterceptedFactory(database, log),
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

        CaseArtifactCustodyResult[] results;
        await using (custody.BeginDocumentBatch())
        {
            results = await Task.WhenAll(
                Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "batch report"u8.ToArray()), default)),
                Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "batch fee note"u8.ToArray()), default)),
                Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "batch invoice"u8.ToArray()), default)));
        }

        Assert.All(results, result => Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition));
        // Each ordinal read is followed by its own insert before the next read.
        Assert.Equal(["next", "insert", "next", "insert", "next", "insert"], log.Steps);
        await using var db = await database.CreateContextAsync();
        Assert.Collection(
            await db.Set<CaseDocumentEntity>()
                .Where(item => item.CaseId == caseId)
                .OrderBy(item => item.Ordinal)
                .Select(item => item.Ordinal)
                .ToArrayAsync(),
            ordinal => Assert.Equal(2, ordinal),
            ordinal => Assert.Equal(3, ordinal),
            ordinal => Assert.Equal(4, ordinal));
    }

    [Fact]
    public async Task StatusPreservesDispositionAndSelectsExactOccurrenceWhenVersionIsShared()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var firstOccurrenceId = Guid.NewGuid();
        var secondOccurrenceId = Guid.NewGuid();
        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = 1,
                SourceOccurrenceIdentity = "failed-custody"
            });
            db.Add(new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "failed.pdf",
                MediaType = "application/pdf",
                ContentLength = 0,
                Sha256 = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant(),
                CustodyStatus = DocumentCustodyStatus.Failed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = "test",
                IsCurrent = true
            });
            db.AddRange(new DocumentOccurrenceEntity
            {
                Id = firstOccurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 1,
                SemanticRole = DocumentSemanticRole.OriginalSource,
                Source = DocumentSource.Generated,
                SourceOccurrenceIdentity = "failed-custody",
                RecordedAtUtc = DateTimeOffset.UtcNow,
                OperationKey = "failed-custody"
            }, new DocumentOccurrenceEntity
            {
                Id = secondOccurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 2,
                SemanticRole = DocumentSemanticRole.OriginalSource,
                Source = DocumentSource.Generated,
                SourceOccurrenceIdentity = "failed-custody-repeated",
                RecordedAtUtc = DateTimeOffset.UtcNow,
                OperationKey = "failed-custody-repeated"
            });
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new EfCaseArtifactCustody(
            factory,
            new FailFirstContentStore(),
            new CountingArtifactStore(),
            TimeProvider.System);

        var result = await custody.GetAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            caseId,
            documentId,
            versionId,
            firstOccurrenceId,
            default);

        Assert.Equal(CaseArtifactCustodyDisposition.Failed, result.Disposition);
        Assert.Equal(firstOccurrenceId, result.OccurrenceId);
        Assert.Equal("case_custody_failed", result.FailureCode);
        var repeated = await custody.GetAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            caseId,
            documentId,
            versionId,
            secondOccurrenceId,
            default);
        Assert.Equal(secondOccurrenceId, repeated.OccurrenceId);
        await Assert.ThrowsAsync<FileNotFoundException>(() => custody.GetAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            caseId,
            documentId,
            versionId,
            Guid.NewGuid(),
            default));
    }

    [Fact]
    public async Task ReconciliationRotatesRetainedRowsSoLaterPendingWorkIsSelected()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var db = await database.CreateContextAsync())
        {
            var caseEntity = await db.Cases.SingleAsync(value => value.Id == caseId);
            caseEntity.CustodyRootRemoteId = null;
            for (var ordinal = 1; ordinal <= 2; ordinal++)
            {
                AddPendingVersion(db, caseId, ordinal);
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var reconciler = new ReconcilePendingArtifactCustody(
            factory,
            new FailFirstContentStore(),
            new CountingArtifactStore());

        Assert.Equal(1, (await reconciler.ExecuteAsync(1, default)).Retained);
        Assert.Equal(1, (await reconciler.ExecuteAsync(1, default)).Retained);

        await using var verify = await database.CreateContextAsync();
        var attempts = await verify.ActionHistory
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt")
            .Select(value => value.AggregateId)
            .Distinct()
            .ToArrayAsync();
        Assert.Equal(2, attempts.Length);
    }

    /// <summary>
    /// A version whose filing failed waits 1, 2, 4 and 8 minutes after its first
    /// four consecutive failures, then 10 minutes, and is not offered to the sweep
    /// until the wait has passed.
    /// </summary>
    [Theory]
    [InlineData(1, 30, false)]
    [InlineData(1, 120, true)]
    [InlineData(2, 90, false)]
    [InlineData(2, 150, true)]
    [InlineData(3, 200, false)]
    [InlineData(3, 250, true)]
    [InlineData(4, 420, false)]
    [InlineData(4, 540, true)]
    [InlineData(5, 540, false)]
    [InlineData(5, 660, true)]
    [InlineData(30, 540, false)]
    [InlineData(30, 660, true)]
    public async Task AFailedCandidateIsOfferedAgainOnlyOnceItsWaitHasPassed(
        int consecutiveFailures, int lastFailedSecondsAgo, bool triedAgain)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            for (var failure = 0; failure < consecutiveFailures; failure++)
            {
                AddAttempt(db, versionId, "Failed",
                    clock.GetUtcNow().AddSeconds(-lastFailedSecondsAgo).AddMinutes(-15 * failure));
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(triedAgain ? 1 : 0, result.Candidates);
        Assert.Equal(triedAgain ? 1 : 0, artifacts.ReadCount);
    }

    /// <summary>
    /// A retained outcome that is not "its Case has no Box root" is not a
    /// failure. It never delays the version, whether it is the only attempt or
    /// newer than the failures before it.
    /// </summary>
    [Fact]
    public async Task ARetainedCandidateIsNeverSkipped()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var retainedOnly = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, retainedOnly, "Retained", clock.GetUtcNow().AddSeconds(-1));
            var retainedAfterFailures = AddPendingVersion(db, caseId, 2);
            AddAttempt(db, retainedAfterFailures, "Failed", clock.GetUtcNow().AddSeconds(-40));
            AddAttempt(db, retainedAfterFailures, "Failed", clock.GetUtcNow().AddSeconds(-30));
            AddAttempt(db, retainedAfterFailures, "Retained", clock.GetUtcNow().AddSeconds(-5));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(2, result.Candidates);
        Assert.Equal(2, artifacts.ReadCount);
    }

    /// <summary>
    /// A version whose Case has no Box root is retained, and waits as a failed
    /// filing does (1, 2, 4, 8, then 10 minutes by consecutive attempts), so a
    /// Case that stays without a root costs one row per wait, not one per sweep.
    /// </summary>
    [Theory]
    [InlineData(1, 30, false)]
    [InlineData(1, 61, true)]
    [InlineData(2, 90, false)]
    [InlineData(2, 121, true)]
    [InlineData(5, 599, false)]
    [InlineData(5, 601, true)]
    public async Task AVersionWhoseCaseHasNoRootWaitsLikeAFailedFiling(
        int consecutiveAttempts, int lastAttemptSecondsAgo, bool triedAgain)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            for (var attempt = 0; attempt < consecutiveAttempts; attempt++)
            {
                AddAttempt(db, versionId, "Retained",
                    clock.GetUtcNow().AddSeconds(-lastAttemptSecondsAgo).AddMinutes(-15 * attempt),
                    retainedReason: "CaseRootUnavailable");
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(triedAgain ? 1 : 0, result.Candidates);
        Assert.Equal(triedAgain ? 1 : 0, artifacts.ReadCount);
    }

    /// <summary>
    /// On a Case with no root the sweeps in a minute add one row for the
    /// version, not one each; the next sweep after the wait adds the second.
    /// </summary>
    [Fact]
    public async Task SweepsInsideTheWaitAddNoRowForAVersionOnACaseWithNoRoot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var start = new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var db = await database.CreateContextAsync())
        {
            var caseEntity = await db.Cases.SingleAsync(value => value.Id == caseId);
            caseEntity.CustodyRootRemoteId = null;
            AddPendingVersion(db, caseId, 1);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        async Task<int> SweepAtAsync(TimeSpan after) =>
            (await new ReconcilePendingArtifactCustody(
                factory, new SuccessfulContentStore(), artifacts, new FixedClock(start + after))
                .ExecuteAsync(50, default)).Retained;

        async Task<int> RowsAsync()
        {
            await using var verify = await database.CreateContextAsync();
            return await verify.ActionHistory.CountAsync(
                value => value.EventKind == "ArtifactCustodyReconciliationAttempt");
        }

        Assert.Equal(1, await SweepAtAsync(TimeSpan.Zero));
        Assert.Equal(0, await SweepAtAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(0, await SweepAtAsync(TimeSpan.FromSeconds(50)));
        Assert.Equal(1, await RowsAsync());
        Assert.Equal(1, await SweepAtAsync(TimeSpan.FromSeconds(61)));
        Assert.Equal(2, await RowsAsync());
        Assert.Equal(0, await SweepAtAsync(TimeSpan.FromSeconds(100)));
        Assert.Equal(2, await RowsAsync());
        Assert.Equal(0, artifacts.ReadCount);
    }

    /// <summary>
    /// Another retained outcome ends the count: the wait after the Case's root
    /// went missing does not carry past it.
    /// </summary>
    [Fact]
    public async Task AnotherRetainedOutcomeEndsTheNoRootWait()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, versionId, "Retained", clock.GetUtcNow().AddSeconds(-30),
                retainedReason: "CaseRootUnavailable");
            AddAttempt(db, versionId, "Retained", clock.GetUtcNow().AddSeconds(-10));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(1, result.Candidates);
    }

    /// <summary>
    /// A version recorded moments ago belongs to the request that recorded it,
    /// which is filing it in Box under its fixed name. The sweep leaves it alone
    /// until the inline-filing grace has passed, so the two never upload the
    /// same name together (a.QDOS26101's Glass's return, 9 October 2026).
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(119, false)]
    [InlineData(120, true)]
    [InlineData(600, true)]
    public async Task ANewlyRecordedVersionIsLeftToItsRequestUntilTheGraceHasPassed(
        int recordedSecondsAgo, bool offered)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            db.Set<DocumentVersionEntity>().Local.Single(value => value.Id == versionId).CreatedAtUtc =
                clock.GetUtcNow().AddSeconds(-recordedSecondsAgo);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(offered ? 1 : 0, result.Candidates);
        Assert.Equal(offered ? 1 : 0, artifacts.ReadCount);
    }

    /// <summary>
    /// A retention that leaves the filing to the Worker records its version
    /// Pending with its pending copy, marked for the next sweep, and uploads
    /// nothing; that sweep, inside the inline-filing grace, reads the copy and
    /// files it. A holding retention cannot be left to the Worker.
    /// </summary>
    [Fact]
    public async Task ARetentionLeavingTheFilingToTheWorkerRecordsItsVersionAndTheNextSweepFilesIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var recordedAt = new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new MemoryArtifactStore();
        var content = new SuccessfulContentStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, new FixedClock(recordedAt));
        var bytes = "a report the Worker files"u8.ToArray();
        var request = ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes);

        var recorded = await custody.RetainAsync(request with { FileInline = false }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Pending, recorded.Disposition);
        Assert.Equal("case_custody_pending", recorded.FailureCode);
        Assert.NotNull(recorded.DocumentId);
        Assert.NotNull(recorded.VersionId);
        Assert.Equal(1, artifacts.StagedStoreCount);
        Assert.Equal(0, content.WriteCount);
        await using (var verify = await database.CreateContextAsync())
        {
            var version = await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(recorded.VersionId!.Value, version.Id);
            Assert.Equal(recorded.PendingContentStorageKey, version.PendingContentStorageKey);
            Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
            Assert.Equal(recordedAt, version.CreatedAtUtc);
            Assert.True(version.CanFileBeforeInlineGrace);
        }

        // Thirty seconds on, inside the inline-filing grace, the sweep files it.
        var swept = await new ReconcilePendingArtifactCustody(
            factory, content, artifacts, new FixedClock(recordedAt.AddSeconds(30))).ExecuteAsync(10, default);
        Assert.Equal((1, 1, 0, 0), (swept.Candidates, swept.Confirmed, swept.Retained, swept.Failures));
        Assert.Equal(1, content.WriteCount);
        await using (var filed = await database.CreateContextAsync())
        {
            var version = await filed.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
            Assert.Null(version.PendingContentStorageKey);
            Assert.False(version.CanFileBeforeInlineGrace);
        }

        // A replay answers the filed version and uploads nothing again.
        var replay = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) }, default);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, replay.Disposition);
        Assert.Equal(recorded.VersionId, replay.VersionId);
        Assert.Equal(1, content.WriteCount);

        // A holding retention cannot be left to the Worker.
        await Assert.ThrowsAsync<ArgumentException>(() => custody.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes)
                with { CaseId = null, IntakeReceiptId = Guid.NewGuid(), FileInline = false },
            default));
    }

    [Theory]
    [InlineData(119, "early", true)]
    [InlineData(119, "deferred", false)]
    [InlineData(119, "null", false)]
    [InlineData(120, "deferred", true)]
    [InlineData(120, "null", true)]
    public async Task EarlyFilingProofRespectsGraceAndExcludesNullAndPostCallDeferred(
        int recordedSecondsAgo, string proofKind, bool offered)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            var version = db.Set<DocumentVersionEntity>().Local.Single(value => value.Id == versionId);
            version.CreatedAtUtc = clock.GetUtcNow().AddSeconds(-recordedSecondsAgo);
            version.CanFileBeforeInlineGrace = proofKind switch
            {
                "early" => true,
                "deferred" => false,
                _ => null
            };
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore(ReadOnlyMemory<byte>.Empty);

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(offered ? 1 : 0, result.Candidates);
        Assert.Equal(offered ? 1 : 0, artifacts.ReadCount);
    }

    [Fact]
    public async Task EarlyFilingSelectionHonorsRootBeforeTakeAndSkipsNonOrdinaryFolders()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var missingRootCaseId = await SeedCaseAsync(database, sequence: 1);
        var readyRootCaseId = await SeedCaseAsync(database, sequence: 2);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid readyVersionId;
        await using (var db = await database.CreateContextAsync())
        {
            var missingCase = await db.Cases.SingleAsync(value => value.Id == missingRootCaseId);
            missingCase.CustodyRootRemoteId = null;
            AddPendingVersion(db, missingRootCaseId, 1);
            var auditVersionId = AddPendingVersion(db, readyRootCaseId, 2);
            var marketResearchVersionId = AddPendingVersion(db, readyRootCaseId, 3);
            readyVersionId = AddPendingVersion(db, readyRootCaseId, 4);

            foreach (var doc in db.Set<CaseDocumentEntity>().Local)
            {
                if (doc.Id == db.Set<DocumentVersionEntity>().Local.Single(v => v.Id == auditVersionId).DocumentId)
                {
                    doc.CustodyFolder = CaseCustodyFolders.Audit;
                }
                else if (doc.Id == db.Set<DocumentVersionEntity>().Local.Single(v => v.Id == marketResearchVersionId).DocumentId)
                {
                    doc.CustodySubfolder = CaseCustodyFolders.MarketResearch;
                }
            }

            foreach (var version in db.Set<DocumentVersionEntity>().Local)
            {
                version.CreatedAtUtc = clock.GetUtcNow().AddSeconds(-30);
                version.CanFileBeforeInlineGrace = true;
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore(ReadOnlyMemory<byte>.Empty);

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(1, default);

        Assert.Equal((1, 1, 0, 0), (result.Candidates, result.Confirmed, result.Retained, result.Failures));
        await using var verify = await database.CreateContextAsync();
        Assert.Equal(DocumentCustodyStatus.Confirmed,
            (await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync(v => v.Id == readyVersionId)).CustodyStatus);
        Assert.Equal(1, await verify.Set<DocumentVersionEntity>().AsNoTracking()
            .CountAsync(v => v.CustodyStatus == DocumentCustodyStatus.Confirmed));
    }

    /// <summary>
    /// An Audit document recorded for the Worker, for the <c>a.</c> folder, is
    /// offered by the next sweep inside the inline-filing grace once that
    /// folder exists, and not before.
    /// </summary>
    [Fact]
    public async Task AnAuditDocumentRecordedForTheWorkerIsOfferedOnceItsFolderExists()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1);
            var version = db.Set<DocumentVersionEntity>().Local.Single(value => value.Id == versionId);
            version.CreatedAtUtc = clock.GetUtcNow().AddSeconds(-30);
            version.CanFileBeforeInlineGrace = true;
            db.Set<CaseDocumentEntity>().Local.Single().CustodyFolder = CaseCustodyFolders.Audit;
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore(ReadOnlyMemory<byte>.Empty);
        var contentStore = new SuccessfulContentStore();
        var sweep = new ReconcilePendingArtifactCustody(factory, contentStore, artifacts, clock);

        // The Case has its folder and the Audit has none: nothing is offered.
        Assert.Equal(0, (await sweep.ExecuteAsync(10, default)).Candidates);
        Assert.Equal(0, contentStore.WriteCount);

        await using (var db = await database.CreateContextAsync())
        {
            await db.Cases.Where(value => value.Id == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(value => value.AuditCustodyRemoteId, "audit-root"));
        }

        var result = await sweep.ExecuteAsync(10, default);
        Assert.Equal((1, 1, 0, 0), (result.Candidates, result.Confirmed, result.Retained, result.Failures));
        Assert.Equal(1, contentStore.WriteCount);
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync(value => value.Id == versionId);
        Assert.Equal(DocumentCustodyStatus.Confirmed, stored.CustodyStatus);
        Assert.False(stored.CanFileBeforeInlineGrace);
    }

    [Fact]
    public async Task ConcurrentEarlySweepsConsumeOnceAndUploadOnlyOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1);
            var version = db.Set<DocumentVersionEntity>().Local.Single(v => v.Id == versionId);
            version.CreatedAtUtc = clock.GetUtcNow().AddSeconds(-30);
            version.CanFileBeforeInlineGrace = true;
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var contentStore = new IdentifiedContentStore();
        var secondSweepRan = false;
        PendingArtifactCustodyReconciliationResult? secondResult = null;
        CountingArtifactStore? artifacts = null;
        artifacts = new CountingArtifactStore(
            ReadOnlyMemory<byte>.Empty,
            duringRead: async () =>
            {
                if (!secondSweepRan)
                {
                    secondSweepRan = true;
                    secondResult = await new ReconcilePendingArtifactCustody(
                        factory, contentStore, artifacts!, clock).ExecuteAsync(10, default);
                }
            });

        var firstResult = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, clock).ExecuteAsync(10, default);

        Assert.True(secondSweepRan);
        Assert.Equal((1, 0, 1, 0), (firstResult.Candidates, firstResult.Confirmed, firstResult.Retained, firstResult.Failures));
        Assert.Equal((1, 1, 0, 0),
            (secondResult!.Candidates, secondResult.Confirmed, secondResult.Retained, secondResult.Failures));
        Assert.Equal(1, contentStore.WriteCount);
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync(v => v.Id == versionId);
        Assert.Equal(DocumentCustodyStatus.Confirmed, stored.CustodyStatus);
        Assert.False(stored.CanFileBeforeInlineGrace);
    }

    [Fact]
    public async Task EarlySweepFailureConsumesFlagAndWaitsForGraceAndBackoff()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var recordedAt = new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero);
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1);
            var version = db.Set<DocumentVersionEntity>().Local.Single(v => v.Id == versionId);
            version.CreatedAtUtc = recordedAt;
            version.CanFileBeforeInlineGrace = true;
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore(ReadOnlyMemory<byte>.Empty);
        var contentStore = new FailFirstContentStore();

        var first = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, new FixedClock(recordedAt.AddSeconds(30))).ExecuteAsync(10, default);
        Assert.Equal((1, 0, 1), (first.Candidates, first.Confirmed, first.Failures));
        Assert.Single(contentStore.Addresses);
        await using (var verify = await database.CreateContextAsync())
        {
            var version = await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync(v => v.Id == versionId);
            Assert.False(version.CanFileBeforeInlineGrace);
        }

        // Past the 1-minute failure backoff (at 100s) but still inside 2-minute grace: not re-tried early.
        var insideGrace = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, new FixedClock(recordedAt.AddSeconds(100))).ExecuteAsync(10, default);
        Assert.Equal(0, insideGrace.Candidates);
        Assert.Single(contentStore.Addresses);

        // Past both the 2-minute grace and 1-minute failure backoff: confirmed on ordinary recovery.
        var afterGrace = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, new FixedClock(recordedAt.AddSeconds(125))).ExecuteAsync(10, default);
        Assert.Equal((1, 1, 0), (afterGrace.Candidates, afterGrace.Confirmed, afterGrace.Failures));
        Assert.Equal(2, contentStore.Addresses.Count);
    }

    [Fact]
    public async Task InterruptedEarlyConfirmationLeavesFlagConsumedAndPendingUntilPostGrace()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var recordedAt = new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero);
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1);
            var version = db.Set<DocumentVersionEntity>().Local.Single(v => v.Id == versionId);
            version.CreatedAtUtc = recordedAt;
            version.CanFileBeforeInlineGrace = true;
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore(ReadOnlyMemory<byte>.Empty);
        var interrupted = false;
        var contentStore = new IdentifiedContentStore
        {
            DuringWrite = async _ =>
            {
                if (!interrupted)
                {
                    interrupted = true;
                    // Move the Case root during the upload so confirmation's root check leaves it Pending.
                    await using var writer = await factory.CreateDbContextAsync();
                    await writer.Cases.Where(c => c.Id == caseId)
                        .ExecuteUpdateAsync(u => u.SetProperty(c => c.CustodyRootRemoteId, "moved-root"));
                }
            }
        };

        var first = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, new FixedClock(recordedAt.AddSeconds(30))).ExecuteAsync(10, default);
        Assert.Equal((1, 0, 1, 0), (first.Candidates, first.Confirmed, first.Retained, first.Failures));
        Assert.Equal(1, contentStore.WriteCount);
        await using (var verify = await database.CreateContextAsync())
        {
            var version = await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync(v => v.Id == versionId);
            Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
            Assert.False(version.CanFileBeforeInlineGrace);
        }

        // Still inside grace: not re-tried early even with the new root present.
        var insideGrace = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, new FixedClock(recordedAt.AddSeconds(90))).ExecuteAsync(10, default);
        Assert.Equal(0, insideGrace.Candidates);
        Assert.Equal(1, contentStore.WriteCount);

        // Past grace: confirms once on ordinary recovery.
        var afterGrace = await new ReconcilePendingArtifactCustody(
            factory, contentStore, artifacts, new FixedClock(recordedAt.AddSeconds(125))).ExecuteAsync(10, default);
        Assert.Equal((1, 1, 0, 0), (afterGrace.Candidates, afterGrace.Confirmed, afterGrace.Retained, afterGrace.Failures));
        Assert.Equal(2, contentStore.WriteCount);
    }

    [Fact]
    public async Task EarlyFilingHonorsMovedMailHoldsAndRecordingGates()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var movedCaseId = await SeedCaseAsync(database, sequence: 1);
        var heldCaseId = await SeedCaseAsync(database, sequence: 2);
        var mailboxMissingRootCaseId = await SeedCaseAsync(database, sequence: 3, withSnapshot: true);
        var manualUploadMissingRootCaseId = await SeedCaseAsync(database, sequence: 4, withSnapshot: true);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid heldVersionId;
        await using (var db = await database.CreateContextAsync())
        {
            var movedId = AddPendingVersion(db, movedCaseId, 1, MailFiledElsewhereKey(movedCaseId));
            heldVersionId = AddPendingVersion(db, heldCaseId, 2);
            foreach (var version in db.Set<DocumentVersionEntity>().Local.Where(v => v.Id == movedId || v.Id == heldVersionId))
            {
                version.CreatedAtUtc = clock.GetUtcNow().AddSeconds(-30);
                version.CanFileBeforeInlineGrace = true;
            }
            db.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(),
                WorkId = heldCaseId,
                Kind = ExternalWorkKinds.CaseFolderHold,
                OperationKey = EfCaseFolderHold.OperationKey(heldCaseId),
                State = "pending",
                DueAtUtc = clock.GetUtcNow().AddMinutes(10),
                ExternalReceipt = "case-root"
            });
            await db.Cases.Where(c => c.Id == mailboxMissingRootCaseId || c.Id == manualUploadMissingRootCaseId)
                .ExecuteUpdateAsync(update => update.SetProperty(c => c.CustodyRootRemoteId, (string?)null));
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore(ReadOnlyMemory<byte>.Empty);
        var contentStore = new SuccessfulContentStore();
        var reconciler = new ReconcilePendingArtifactCustody(factory, contentStore, artifacts, clock);

        var firstSweep = await reconciler.ExecuteAsync(10, default);
        var secondSweep = await reconciler.ExecuteAsync(10, default);
        Assert.Equal((1, 0, 1, 0), (firstSweep.Candidates, firstSweep.Confirmed, firstSweep.Retained, firstSweep.Failures));
        Assert.Equal(0, secondSweep.Candidates);
        Assert.Equal(0, artifacts.ReadCount);

        // Recording gate: Mailbox automatic promotion with missing root arms early proof; ManualUpload does not.
        var bytes = "channel gate"u8.ToArray();
        var mailboxRequest = await AssociatedEvidenceRequestAsync(
            database, mailboxMissingRootCaseId, ActorKind.SystemWorker, expectedCaseVersion: 0, bytes);
        var manualRequest = await AssociatedEvidenceRequestAsync(
            database, manualUploadMissingRootCaseId, ActorKind.SystemWorker, expectedCaseVersion: 0, bytes);
        await using var _1 = mailboxRequest.Content;
        await using var _2 = manualRequest.Content;
        var quarantine = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, contentStore, quarantine, clock);
        await custody.RetainAsync(
            mailboxRequest with
            {
                Content = new MemoryStream(bytes, writable: false),
                PromotionSourceChannel = IntakeSourceChannel.Mailbox
            },
            default);
        await custody.RetainAsync(
            manualRequest with
            {
                Content = new MemoryStream(bytes, writable: false),
                PromotionSourceChannel = IntakeSourceChannel.ManualUpload
            },
            default);

        Guid mailboxVersionId;
        await using (var verify = await database.CreateContextAsync())
        {
            var mailboxVersion = await (from o in verify.Set<DocumentOccurrenceEntity>().AsNoTracking()
                                        join v in verify.Set<DocumentVersionEntity>().AsNoTracking() on o.VersionId equals v.Id
                                        where o.CaseId == mailboxMissingRootCaseId
                                        select v).SingleAsync();
            var manualVersion = await (from o in verify.Set<DocumentOccurrenceEntity>().AsNoTracking()
                                       join v in verify.Set<DocumentVersionEntity>().AsNoTracking() on o.VersionId equals v.Id
                                       where o.CaseId == manualUploadMissingRootCaseId
                                       select v).SingleAsync();
            Assert.True(mailboxVersion.CanFileBeforeInlineGrace);
            Assert.Null(manualVersion.CanFileBeforeInlineGrace);
            mailboxVersionId = mailboxVersion.Id;

            // Consumed early proof is never re-armed on Pending replay.
            await verify.Set<DocumentVersionEntity>().Where(v => v.Id == mailboxVersionId)
                .ExecuteUpdateAsync(u => u.SetProperty(v => v.CanFileBeforeInlineGrace, false));
        }

        await custody.RetainAsync(
            mailboxRequest with
            {
                Content = new MemoryStream(bytes, writable: false),
                PromotionSourceChannel = IntakeSourceChannel.Mailbox
            },
            default);
        await using (var verifyReplay = await database.CreateContextAsync())
        {
            Assert.False((await verifyReplay.Set<DocumentVersionEntity>().AsNoTracking()
                .SingleAsync(v => v.Id == mailboxVersionId)).CanFileBeforeInlineGrace);

            // Post-call Deferred on direct add (after StoreVersionAsync was called) leaves early proof null.
            var workflow = await verifyReplay.CaseWorkflows.Include(w => w.Case)
                .SingleAsync(w => w.CaseId == movedCaseId);
            var directCommand = new AddCaseDocumentCommand(
                movedCaseId, "deferred.txt", "text/plain", bytes,
                DocumentSemanticRole.Correspondence, DocumentSource.StaffUpload,
                "post-call-deferred", ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                "op-post-call-deferred", workflow.Version, string.Empty);
            var pendingDirect = await EfDocumentCustodyStore.PrepareAddAsync(
                verifyReplay,
                new PostCallDeferredContentStore(),
                workflow,
                directCommand,
                Convert.ToHexStringLower(SHA256.HashData(bytes)),
                clock.GetUtcNow(),
                default,
                quarantine,
                factory);
            await verifyReplay.SaveChangesAsync();
            Assert.Null(pendingDirect.Version.CanFileBeforeInlineGrace);
        }
    }

    private sealed class PostCallDeferredContentStore : IDocumentContentStore
    {
        public bool RequiresCaseRootFolder => true;
        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(new DocumentContentWriteResult(DocumentContentWriteDisposition.Deferred, null, null));
        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(new DocumentContentWriteResult(DocumentContentWriteDisposition.Deferred, null, null));
        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// The wait counts the failures after the last retained outcome. Two failures
    /// in all would wait 2 minutes; the one after the retained outcome waits 1.
    /// </summary>
    [Fact]
    public async Task OnlyFailuresAfterTheLastRetainedOutcomeSetTheWait()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, versionId, "Failed", clock.GetUtcNow().AddMinutes(-9));
            AddAttempt(db, versionId, "Retained", clock.GetUtcNow().AddMinutes(-8));
            AddAttempt(db, versionId, "Failed", clock.GetUtcNow().AddSeconds(-90));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, artifacts.ReadCount);
    }

    /// <summary>
    /// A version waits only on a delaying attempt inside the longest wait,
    /// counted with the delays before it back to the last other retained
    /// outcome however old: three failures, two of them long past, wait 4
    /// minutes where the newest alone would wait 1. A retained outcome at the
    /// same moment as the newest failure, or one with no reason, ends the
    /// count (#2674).
    /// </summary>
    [Fact]
    public async Task OlderFailuresCountAcrossTheCutoffAndAResetOnTheSameMomentWins()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid counted;
        Guid tied;
        Guid unreasoned;
        await using (var db = await database.CreateContextAsync())
        {
            counted = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, counted, "Failed", clock.GetUtcNow().AddMinutes(-25));
            AddAttempt(db, counted, "Failed", clock.GetUtcNow().AddMinutes(-12));
            AddAttempt(db, counted, "Failed", clock.GetUtcNow().AddSeconds(-90));
            tied = AddPendingVersion(db, caseId, 2);
            AddAttempt(db, tied, "Failed", clock.GetUtcNow().AddSeconds(-30));
            AddAttempt(db, tied, "Retained", clock.GetUtcNow().AddSeconds(-30));
            unreasoned = AddPendingVersion(db, caseId, 3);
            AddAttempt(db, unreasoned, "Failed", clock.GetUtcNow().AddSeconds(-30));
            AddAttempt(db, unreasoned, "Retained", clock.GetUtcNow().AddSeconds(-10));
            db.ChangeTracker.Entries<ActionHistoryEntity>()
                .Single(entry => entry.Entity.AggregateId == unreasoned.ToString() && entry.Entity.Outcome == "Retained")
                .Entity.Reason = null;
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(2, result.Candidates);
        Assert.Equal(2, artifacts.ReadCount);
        await using var verify = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Pending,
            await verify.Set<DocumentVersionEntity>().Where(value => value.Id == counted)
                .Select(value => value.CustodyStatus).SingleAsync());
        Assert.Equal(3, await verify.ActionHistory.CountAsync(value => value.AggregateId == counted.ToString()));
    }

    /// <summary>
    /// With no delaying attempt inside the longest wait, the waiting read is
    /// one read of the recent attempts and no pending version's history is
    /// read for it, however many versions are pending (#2674).
    /// </summary>
    [Fact]
    public async Task ASweepWithNoRecentDelayReadsNoVersionsHistoryForTheWait()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, versionId, "Failed", clock.GetUtcNow().AddMinutes(-20));
            AddPendingVersion(db, caseId, 2);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        counter.Reset();
        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), new CountingArtifactStore(), clock).ExecuteAsync(50, default);

        Assert.Equal(2, result.Candidates);
        var waitRead = Assert.Single(counter.Statements, text => text.Contains("CaseRootUnavailable", StringComparison.Ordinal));
        Assert.DoesNotContain("[DocumentVersions]", waitRead, StringComparison.Ordinal);
    }

    /// <summary>
    /// The version that is still waiting sorts ahead of the fresh one, so it would
    /// take the only slot if the wait were decided after Take.
    /// </summary>
    [Fact]
    public async Task AWaitingCandidateDoesNotUseUpASlot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid waitingId;
        Guid freshId;
        await using (var db = await database.CreateContextAsync())
        {
            waitingId = AddPendingVersion(db, caseId, 1);
            for (var failure = 0; failure < 5; failure++)
            {
                AddAttempt(db, waitingId, "Failed",
                    clock.GetUtcNow().AddMinutes(-9).AddMinutes(-15 * failure));
            }
            freshId = AddPendingVersion(db, caseId, 2);
            AddAttempt(db, freshId, "Retained", clock.GetUtcNow().AddMinutes(-1));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(1, default);

        Assert.Equal(1, result.Candidates);
        await using var verify = await database.CreateContextAsync();
        var attempts = await verify.ActionHistory
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt")
            .ToArrayAsync();
        Assert.Equal(5, attempts.Count(value => value.AggregateId == waitingId.ToString()));
        Assert.Equal(2, attempts.Count(value => value.AggregateId == freshId.ToString()));
    }

    /// <summary>
    /// A file whose mail no longer belongs to its Case is recorded once as
    /// retained with the target-changed reason. Every later sweep leaves it
    /// pending and untouched: nothing is read, nothing more is recorded, and
    /// it is not one of the run's candidates (#2678).
    /// </summary>
    [Fact]
    public async Task AFileWhoseMailLeftItsCaseIsRecordedOnceAndThenLeftAlone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1, MailFiledElsewhereKey(caseId));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();
        var reconciler = new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock);

        var first = await reconciler.ExecuteAsync(50, default);
        var second = await reconciler.ExecuteAsync(50, default);
        var third = await reconciler.ExecuteAsync(50, default);

        Assert.Equal((1, 0, 1, 0), (first.Candidates, first.Confirmed, first.Retained, first.Failures));
        Assert.Equal((0, 0, 0, 0), (second.Candidates, second.Confirmed, second.Retained, second.Failures));
        Assert.Equal((0, 0, 0, 0), (third.Candidates, third.Confirmed, third.Retained, third.Failures));
        Assert.Equal(0, artifacts.ReadCount);
        await using var verify = await database.CreateContextAsync();
        var version = await verify.Set<DocumentVersionEntity>().AsNoTracking().SingleAsync(item => item.Id == versionId);
        Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
        Assert.Equal("pending-1", version.PendingContentStorageKey);
        var attempt = await verify.ActionHistory.AsNoTracking()
            .SingleAsync(value => value.EventKind == "ArtifactCustodyReconciliationAttempt");
        Assert.Equal("Retained", attempt.Outcome);
        Assert.Equal("AutomaticPromotionTargetChanged", attempt.Reason);
        Assert.Equal(versionId.ToString(), attempt.AggregateId);
    }

    /// <summary>
    /// A left-alone file is not one of the sweep's candidates. Its last
    /// attempt is the older of the two here, so it would take the only slot
    /// if it were ordered with the rest.
    /// </summary>
    [Fact]
    public async Task ALeftAloneFileDoesNotUseUpASlot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid leftAloneId;
        Guid otherId;
        await using (var db = await database.CreateContextAsync())
        {
            leftAloneId = AddPendingVersion(db, caseId, 1, MailFiledElsewhereKey(caseId));
            AddAttempt(db, leftAloneId, "Retained", clock.GetUtcNow().AddMinutes(-30),
                retainedReason: "AutomaticPromotionTargetChanged");
            otherId = AddPendingVersion(db, caseId, 2);
            AddAttempt(db, otherId, "Retained", clock.GetUtcNow().AddMinutes(-1));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(1, default);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, artifacts.ReadCount);
        await using var verify = await database.CreateContextAsync();
        var attempts = await verify.ActionHistory
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt")
            .ToArrayAsync();
        Assert.Equal(1, attempts.Count(value => value.AggregateId == leftAloneId.ToString()));
        Assert.Equal(2, attempts.Count(value => value.AggregateId == otherId.ToString()));
    }

    /// <summary>
    /// A file left alone is filed once its mail is back on its Case, even
    /// with a batch of one and an earlier file whose mail stays away. The
    /// files left alone are judged outside the batch limit, so the earlier
    /// one neither takes the only slot nor gets another row.
    /// </summary>
    [Fact]
    public async Task AFileWhoseMailComesBackIsFiledPastOnesThatStayAway()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseA = await SeedCaseAsync(database);
        var caseB = await SeedCaseAsync(database, sequence: 2);
        var content = "returned evidence"u8.ToArray();
        var request = await AssociatedEvidenceRequestAsync(
            database, caseA, ActorKind.Staff, expectedCaseVersion: 0, content);
        var receiptId = request.IntakeReceiptId!.Value;
        var assetId = Guid.ParseExact(request.OccurrenceIdentity, "N");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var plans = new EfIntakeMutationStore(factory);
        var store = new IdentifiedContentStore(failures: 1);
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, store, artifacts, TimeProvider.System);
        await plans.PrepareAsync(new(receiptId, caseA, [assetId], false), default);
        await Assert.ThrowsAnyAsync<Exception>(() => custody.RetainAsync(
            request with { Content = new MemoryStream(content, writable: false) }, default));
        Guid returningId;
        Guid stayingId;
        await using (var db = await database.CreateContextAsync())
        {
            returningId = await db.Set<DocumentVersionEntity>().AsNoTracking().Select(item => item.Id).SingleAsync();
            // Its last attempt is the older of the two, so it would be reached first.
            stayingId = AddPendingVersion(db, caseA, 50, MailFiledElsewhereKey(caseA));
            AddAttempt(db, stayingId, "Retained", DateTimeOffset.UtcNow.AddHours(-1),
                retainedReason: "AutomaticPromotionTargetChanged");
            await db.SaveChangesAsync();
        }
        await RelinkAsync(database, receiptId, caseB);
        var away = await new ReconcilePendingArtifactCustody(
            factory, store, artifacts, PastInlineFilingGrace()).ExecuteAsync(1, default);
        Assert.Equal((1, 0, 1), (away.Candidates, away.Confirmed, away.Retained));
        await RelinkAsync(database, receiptId, caseA);
        await plans.PrepareAsync(new(receiptId, caseA, [assetId], false), default);
        var writesBefore = store.WriteCount;

        var back = await new ReconcilePendingArtifactCustody(
            factory, store, artifacts, PastInlineFilingGrace()).ExecuteAsync(1, default);

        Assert.Equal((1, 1, 0, 0), (back.Candidates, back.Confirmed, back.Retained, back.Failures));
        Assert.Equal(writesBefore + 1, store.WriteCount);
        await using var verify = await database.CreateContextAsync();
        var returned = await verify.Set<DocumentVersionEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == returningId);
        Assert.Equal(DocumentCustodyStatus.Confirmed, returned.CustodyStatus);
        Assert.Null(returned.PendingContentStorageKey);
        Assert.Equal(DocumentCustodyStatus.Pending, await verify.Set<DocumentVersionEntity>().AsNoTracking()
            .Where(item => item.Id == stayingId).Select(item => item.CustodyStatus).SingleAsync());
        var attempts = await verify.ActionHistory.AsNoTracking()
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt")
            .ToArrayAsync();
        Assert.Equal(1, attempts.Count(value => value.AggregateId == stayingId.ToString()));
        Assert.Equal(1, attempts.Count(value => value.AggregateId == returningId.ToString()));
    }

    /// <summary>
    /// The sweep swallows a failed candidate, so its log line is the only place
    /// that says why: the exception type and message, once, at Warning, and the
    /// type is returned for the Worker's count line.
    /// </summary>
    [Fact]
    public async Task AFailedAttemptLogsItsCauseOnceAtWarning()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var logger = new RecordingLogger();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), new CountingArtifactStore(), TimeProvider.System, logger: logger)
            .ExecuteAsync(50, default);

        Assert.Equal(1, result.Failures);
        Assert.Equal(nameof(FileNotFoundException), result.FirstFailure);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(nameof(FileNotFoundException), entry.Message);
        Assert.Contains("Pending artifact content is unavailable.", entry.Message);
        Assert.Contains(versionId.ToString(), entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(entry.Exception);
    }

    /// <summary>
    /// The attempt row is bookkeeping. When it cannot be written the item still
    /// counts as failed, the failure is named in the log, and the next candidate
    /// is still tried.
    /// </summary>
    [Fact]
    public async Task AnAttemptThatCannotBeRecordedFailsOneItemAndTheSweepContinues()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var db = await database.CreateContextAsync())
        {
            AddPendingVersion(db, caseId, 1);
            AddPendingVersion(db, caseId, 2);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var inner = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        // Call 1 reads the candidates; call 2 is the first candidate's attempt record.
        var factory = new ThrowingContextFactory(inner, throwOnCall: 2);
        var artifacts = new CountingArtifactStore();
        var logger = new RecordingLogger();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, TimeProvider.System, logger: logger)
            .ExecuteAsync(50, default);

        Assert.Equal(2, result.Candidates);
        Assert.Equal(2, result.Failures);
        Assert.Equal(2, artifacts.ReadCount);
        await using var verify = await database.CreateContextAsync();
        Assert.Equal(1, await verify.ActionHistory.CountAsync(
            value => value.EventKind == "ArtifactCustodyReconciliationAttempt"));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be recorded", StringComparison.Ordinal));
    }

    /// <summary>
    /// A save failure when the attempt row is written logs the inner SQL
    /// error's number and message once, with no exception object.
    /// </summary>
    [Fact]
    public async Task AnAttemptRecordSaveFailureLogsTheInnerSqlErrorOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var db = await database.CreateContextAsync())
        {
            AddPendingVersion(db, caseId, 1);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var inner = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var failure = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            Sql(2627));
        var factory = new ThrowingContextFactory(inner, throwOnCall: 2, exception: failure);
        var artifacts = new CountingArtifactStore();
        var logger = new RecordingLogger();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, TimeProvider.System, logger: logger)
            .ExecuteAsync(50, default);

        Assert.Equal(1, result.Failures);
        var entry = Assert.Single(logger.Entries, item =>
            item.Message.Contains("could not be recorded", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("SQL error 2627: sample error", entry.Message, StringComparison.Ordinal);
        Assert.Equal(1, entry.Message.Split("sample error").Length - 1);
        Assert.Null(entry.Exception);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconciliationCompletesImagesAndEndsGarageWaitForPendingDirectAdditions(
        bool retypeDuringWrite)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var clock = new FixedClock(new DateTimeOffset(2031, 6, 3, 12, 0, 0, TimeSpan.Zero));
        var artifacts = new MemoryArtifactStore();

        var imageCaseId = await SeedCaseAsync(database, sequence: 1);
        var garageCaseId = await SeedCaseAsync(database, sequence: 2);
        var imageBytes = "pending-image-bytes"u8.ToArray();
        var imageHash = Convert.ToHexStringLower(SHA256.HashData(imageBytes));
        var imageStorageKey = await artifacts.StoreAsync(imageHash, imageBytes, CancellationToken.None);
        var invoiceBytes = "pending-invoice-bytes"u8.ToArray();
        var invoiceHash = Convert.ToHexStringLower(SHA256.HashData(invoiceBytes));
        var invoiceStorageKey = await artifacts.StoreAsync(invoiceHash, invoiceBytes, CancellationToken.None);

        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new CaseDataSnapshotEntity
            {
                WorkId = imageCaseId,
                CompletenessPolicyKey = "case_completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false,
                AcceptedAtUtc = clock.GetUtcNow().AddMinutes(-10)
            });
            var imageDocId = Guid.NewGuid();
            var imageVersionId = Guid.NewGuid();
            db.Add(new CaseDocumentEntity
            {
                Id = imageDocId,
                CaseId = imageCaseId,
                Ordinal = 2,
                SourceOccurrenceIdentity = "automation:reconcile-image"
            });
            db.Add(new DocumentVersionEntity
            {
                Id = imageVersionId,
                DocumentId = imageDocId,
                Version = 1,
                FileName = "damage.jpg",
                MediaType = "image/jpeg",
                ContentLength = imageBytes.Length,
                Sha256 = imageHash,
                PendingContentStorageKey = imageStorageKey,
                CustodyStatus = DocumentCustodyStatus.Pending,
                CreatedAtUtc = clock.GetUtcNow().AddMinutes(-5),
                CreatedBy = "Automation:pegasus-automation",
                IsCurrent = true
            });
            db.Add(new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CaseId = imageCaseId,
                DocumentId = imageDocId,
                VersionId = imageVersionId,
                Ordinal = 2,
                SemanticRole = retypeDuringWrite ? DocumentSemanticRole.Other : DocumentSemanticRole.Image,
                Source = DocumentSource.Automation,
                SourceOccurrenceIdentity = "automation:reconcile-image",
                RecordedAtUtc = clock.GetUtcNow().AddMinutes(-5),
                OperationKey = "mcp:reconcile-image"
            });

            var heldAt = clock.GetUtcNow().AddMinutes(-10);
            var garageCase = await db.Cases.SingleAsync(value => value.Id == garageCaseId);
            garageCase.Type = CaseTypeCodes.Audit;
            garageCase.AuditWorkflow = PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode;
            garageCase.ImagesComplete = true;
            var garageWorkflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == garageCaseId);
            // Held by its initial report's send, as the hold leaves it.
            garageWorkflow.State = nameof(CaseLifecycleState.Held);
            garageWorkflow.PreHoldState = nameof(CaseLifecycleState.ReportPreparation);
            garageWorkflow.HeldAtUtc = heldAt;
            garageWorkflow.HoldReason = GarageAuthorisationPolicy.AwaitingRepairInvoice;
            garageWorkflow.HoldAwaitsRepairInvoice = true;
            garageWorkflow.StateEnteredAtUtc = heldAt;
            garageWorkflow.GarageAuthorisedAtUtc = heldAt;

            var invoiceDocId = Guid.NewGuid();
            var invoiceVersionId = Guid.NewGuid();
            db.Add(new CaseDocumentEntity
            {
                Id = invoiceDocId,
                CaseId = garageCaseId,
                Ordinal = 2,
                SourceOccurrenceIdentity = "automation:reconcile-invoice"
            });
            db.Add(new DocumentVersionEntity
            {
                Id = invoiceVersionId,
                DocumentId = invoiceDocId,
                Version = 1,
                FileName = "repair-invoice.pdf",
                MediaType = "application/pdf",
                ContentLength = invoiceBytes.Length,
                Sha256 = invoiceHash,
                PendingContentStorageKey = invoiceStorageKey,
                CustodyStatus = DocumentCustodyStatus.Pending,
                CreatedAtUtc = clock.GetUtcNow().AddMinutes(-5),
                CreatedBy = "Automation:pegasus-automation",
                IsCurrent = true
            });
            db.Add(new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CaseId = garageCaseId,
                DocumentId = invoiceDocId,
                VersionId = invoiceVersionId,
                Ordinal = 2,
                SemanticRole = retypeDuringWrite ? DocumentSemanticRole.Other : DocumentSemanticRole.RepairInvoice,
                Source = DocumentSource.Automation,
                SourceOccurrenceIdentity = "automation:reconcile-invoice",
                RecordedAtUtc = clock.GetUtcNow().AddMinutes(-5),
                OperationKey = "mcp:reconcile-invoice"
            });
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        // The candidate is already loaded. Commit the type change through a
        // separate context before the Box write returns its identities.
        async Task RetypeAsync(ManagedDocumentContentAddress address)
        {
            await using var edit = await database.CreateContextAsync();
            var occurrence = await edit.Set<DocumentOccurrenceEntity>()
                .SingleAsync(item => item.Id == address.OccurrenceId);
            occurrence.SemanticRole = address.CaseId == imageCaseId
                ? DocumentSemanticRole.Image
                : DocumentSemanticRole.RepairInvoice;
            await edit.SaveChangesAsync();
        }

        var store = new IdentifiedContentStore { DuringWrite = retypeDuringWrite ? RetypeAsync : null };
        var reconciler = new ReconcilePendingArtifactCustody(factory, store, artifacts, clock);

        var result = await reconciler.ExecuteAsync(10, CancellationToken.None);
        Assert.Equal(2, result.Confirmed);
        Assert.Equal(0, result.Failures);

        await using var verify = await database.CreateContextAsync();
        var confirmedImageCase = await verify.Cases.AsNoTracking().SingleAsync(value => value.Id == imageCaseId);
        Assert.True(confirmedImageCase.ImagesComplete);
        var confirmedImageWorkflow = await verify.CaseWorkflows.AsNoTracking().SingleAsync(value => value.CaseId == imageCaseId);
        Assert.Equal(1, confirmedImageWorkflow.Version);
        Assert.Equal(1, await verify.CaseWorkflowEvents.CountAsync(
            value => value.CaseId == imageCaseId
                && value.EventType == EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind));

        var releasedGarageWorkflow = await verify.CaseWorkflows.AsNoTracking().SingleAsync(value => value.CaseId == garageCaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), releasedGarageWorkflow.State);
        Assert.False(releasedGarageWorkflow.HoldAwaitsRepairInvoice);
        Assert.Equal(1, releasedGarageWorkflow.Version);
    }

    private static Guid AddPendingVersion(
        PegasusDbContext db, Guid caseId, int ordinal, string? operationKey = null)
    {
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        db.Add(new CaseDocumentEntity
        {
            Id = documentId,
            CaseId = caseId,
            Ordinal = ordinal,
            SourceOccurrenceIdentity = $"pending-{ordinal}"
        });
        db.Add(new DocumentVersionEntity
        {
            Id = versionId,
            DocumentId = documentId,
            Version = 1,
            FileName = $"pending-{ordinal}.pdf",
            MediaType = "application/pdf",
            ContentLength = 0,
            Sha256 = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant(),
            PendingContentStorageKey = $"pending-{ordinal}",
            CustodyStatus = DocumentCustodyStatus.Pending,
            CreatedAtUtc = DateTimeOffset.UnixEpoch.AddMinutes(ordinal),
            CreatedBy = "test",
            IsCurrent = true
        });
        db.Add(new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            DocumentId = documentId,
            VersionId = versionId,
            Ordinal = ordinal,
            SemanticRole = DocumentSemanticRole.OriginalSource,
            Source = DocumentSource.Generated,
            SourceOccurrenceIdentity = $"pending-{ordinal}",
            RecordedAtUtc = DateTimeOffset.UnixEpoch.AddMinutes(ordinal),
            OperationKey = operationKey ?? $"pending-{ordinal}"
        });
        return versionId;
    }

    /// <summary>
    /// The filing key of a mail's file on this Case when the mail has no
    /// active association to it, as after the mail was linked to another Case.
    /// </summary>
    private static string MailFiledElsewhereKey(Guid caseId) =>
        AutomaticCaseEvidencePromotionOperationKey.For(caseId, Guid.NewGuid(), Guid.NewGuid());

    /// <summary>
    /// A retained attempt defaults to a reason that does not delay the version
    /// (a contended series file); pass <c>CaseRootUnavailable</c> for the one that does.
    /// </summary>
    private static void AddAttempt(
        PegasusDbContext db,
        Guid versionId,
        string outcome,
        DateTimeOffset occurredAtUtc,
        string? retainedReason = null) =>
        db.Add(new ActionHistoryEntity
        {
            Id = Guid.NewGuid(),
            AggregateType = nameof(DocumentVersionEntity),
            AggregateId = versionId.ToString(),
            EventKind = "ArtifactCustodyReconciliationAttempt",
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "artifact-custody-reconciliation",
            ActorRolesJson = "[]",
            OccurredAtUtc = occurredAtUtc,
            Outcome = outcome,
            CorrelationId = versionId.ToString(),
            Reason = outcome == "Failed" ? "IOException" : retainedReason ?? "SeriesFileContended"
        });

    [Fact]
    public async Task SystemWorkerMayRetainCaseArtifactThroughExecuteSystemWorkRight()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System);
        var bytes = "worker evidence"u8.ToArray();

        var result = await custody.RetainAsync(
            ArtifactRequest(ActionActor.SystemWorker("custody-reconciler"), caseId, bytes), default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => custody.RetainAsync(
            ArtifactRequest(ActionActor.Principal(Guid.NewGuid()), caseId, bytes), default));
    }

    /// <summary>
    /// A file custody confirms on a Case is published to the read cache while
    /// its staged bytes are still in hand, under its version, and only once the
    /// version is confirmed and committed: the cache row refers to the version
    /// row, so an earlier publish could not even be recorded. A replay files
    /// nothing and publishes nothing.
    /// </summary>
    [Fact]
    public async Task AConfirmedCaseArtifactIsPublishedToTheReadCacheOnceItsVersionHasCommitted()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var statusWhenPublished = new List<DocumentCustodyStatus>();
        var publisher = new RecordingCachePublisher(async key =>
        {
            await using var db = await factory.CreateDbContextAsync();
            statusWhenPublished.Add((await db.Set<DocumentVersionEntity>().AsNoTracking()
                .SingleAsync(version => version.Id == key.DocumentVersionId)).CustodyStatus);
        });
        var custody = new EfCaseArtifactCustody(
            factory,
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System,
            cachePublisher: publisher);
        var bytes = "a report the caller filed and still holds"u8.ToArray();
        var request = ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes);

        var channel = new ProductionCompositionTests.RecordingTelemetryChannel();
        using var configuration = Microsoft.ApplicationInsights.Extensibility.TelemetryConfiguration.CreateDefault();
        configuration.TelemetryChannel = channel;
        using var bridge = new Pegasus.Web.DocumentReadTelemetryBridge(new Microsoft.ApplicationInsights.TelemetryClient(configuration));
        using var scopeActivity = new System.Diagnostics.Activity("file.request")
            .SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C).Start();
        CaseArtifactCustodyResult result;
        using (DocumentReadTelemetry.StartReportArtifact("AssessmentReport"))
        {
            result = await custody.RetainAsync(request, default);
        }
        var replay = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) }, default);

        var timings = channel.Sent.OfType<Microsoft.ApplicationInsights.DataContracts.DependencyTelemetry>()
            .Where(item => item.Context.Operation.Id == scopeActivity.TraceId.ToHexString()).ToArray();
        foreach (var name in new[] { "report.custody.record", "report.custody.confirm", "report.custody.lock", "report.custody.publish" })
        {
            Assert.Equal("AssessmentReport", Assert.Single(timings, item => item.Name == name).Properties["artifact.kind"]);
        }
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(result.VersionId, replay.VersionId);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(DocumentContentCacheKey.ForVersion(result.VersionId!.Value), published.Key);
        Assert.Equal(bytes, published.Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), published.Sha256);
        Assert.Equal(bytes.LongLength, published.ContentLength);
        Assert.Equal([DocumentCustodyStatus.Confirmed], statusWhenPublished);
    }

    /// <summary>
    /// The read cache is an optimisation, never the record: when the blob store
    /// cannot take the copy the filing is still confirmed, and no cache entry
    /// exists for the first read to trip over.
    /// </summary>
    [Fact]
    public async Task ACachePublishThatFailsLeavesTheFilingConfirmed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var box = new BoxContentClient(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                HoldingBox.RootId,
                "test", "test", "test", "test", "test", "test", HoldingBox.HoldingFolderId),
            new HttpClient(new HoldingBoxHandler(new HoldingBox())),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        var cache = new CachedDocumentContentStore(
            factory, new UnavailableCacheContainer(), box, TimeProvider.System);
        var custody = new EfCaseArtifactCustody(
            factory,
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System,
            cachePublisher: cache);

        var result = await custody.RetainAsync(
            ArtifactRequest(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                caseId,
                "filed while the cache is down"u8.ToArray()),
            default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Confirmed,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
    }

    /// <summary>
    /// A version the Worker's reconciliation files later is published the same
    /// way, from the bytes it read from the pending copy.
    /// </summary>
    [Fact]
    public async Task AVersionFiledByReconciliationIsPublishedToTheReadCache()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new FailFirstContentStore();
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        var bytes = "filed later by reconciliation"u8.ToArray();
        await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes), default));
        var publisher = new RecordingCachePublisher();

        var reconciled = await new ReconcilePendingArtifactCustody(
                factory, content, artifacts, PastInlineFilingGrace(), publisher)
            .ExecuteAsync(10, default);

        Assert.Equal(1, reconciled.Confirmed);
        await using var db = await database.CreateContextAsync();
        var version = await db.Set<DocumentVersionEntity>().SingleAsync();
        var published = Assert.Single(publisher.Published);
        Assert.Equal(DocumentContentCacheKey.ForVersion(version.Id), published.Key);
        Assert.Equal(bytes, published.Bytes);
        Assert.Equal(version.Sha256, published.Sha256);
        Assert.Equal(version.ContentLength, published.ContentLength);
    }

    /// <summary>
    /// A full-size original is the next version of its photo's own Case image:
    /// (docs/product/photo-capture.md Routing and filing): one document, two versions, the one
    /// occurrence now naming the original, with its tags and report place
    /// untouched; Box takes the bytes as the next version of the photo's file.
    /// The same bytes again answer the version they made, and
    /// different bytes over an image that already has a later version are
    /// refused.
    /// </summary>
    [Fact]
    public async Task AnOriginalFilesAsTheNextVersionOfTheSameImageAndTheOccurrenceFollowsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactVersions", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var photo = "compressed photo bytes"u8.ToArray();
            var filed = await custody.RetainAsync(
                new(
                    staff, caseId, null, Guid.NewGuid().ToString("N"), "photo:1",
                    "02-03 Front driver corner closer.jpg", "image/jpeg", photo.LongLength,
                    Convert.ToHexStringLower(SHA256.HashData(photo)), new MemoryStream(photo, writable: false),
                    SemanticRole: DocumentSemanticRole.Image, Source: DocumentSource.Intake),
                CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
            await using (var db = await database.CreateContextAsync())
            {
                // What staff did to the photo before the original arrived.
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.Id == filed.OccurrenceId);
                occurrence.InReport = false;
                occurrence.SupportingOrder = 3;
                db.Add(new DocumentOccurrenceTagEntity
                {
                    OccurrenceId = occurrence.Id,
                    TagId = ImageTagVocabulary.ThirdPartyId,
                    AppliedByKind = "Staff",
                    AppliedBySubjectId = staff.SubjectId,
                    AppliedAtUtc = DateTimeOffset.UtcNow,
                    OperationKey = "tag:1"
                });
                await db.SaveChangesAsync();
            }

            var original = "full-size original bytes"u8.ToArray();
            var worker = ActionActor.SystemWorker("photo-capture-original");
            CaseArtifactVersionRequest Request(byte[] content) => new(
                worker, caseId, filed.OccurrenceId!.Value, "02-03 Front driver corner closer.jpg", "image/jpeg",
                content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                new MemoryStream(content, writable: false));

            var result = await custody.RetainNextVersionAsync(Request(original), CancellationToken.None);

            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
            Assert.Equal(filed.DocumentId, result.DocumentId);
            Assert.Equal(filed.OccurrenceId, result.OccurrenceId);
            Assert.NotEqual(filed.VersionId, result.VersionId);
            Assert.Equal(filed.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            Assert.Equal(2, store.Addresses[^1].Version);
            Assert.Equal(filed.BoxFileId, result.BoxFileId);
            Assert.NotEqual(filed.BoxVersionId, result.BoxVersionId);
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Equal(1, await db.Set<CaseDocumentEntity>().CountAsync(value => value.CaseId == caseId));
                var versions = await db.Set<DocumentVersionEntity>()
                    .Where(value => value.DocumentId == filed.DocumentId)
                    .OrderBy(value => value.Version)
                    .ToListAsync();
                Assert.Equal(2, versions.Count);
                Assert.False(versions[0].IsCurrent);
                Assert.Equal(DocumentCustodyStatus.Confirmed, versions[0].CustodyStatus);
                Assert.True(versions[1].IsCurrent);
                Assert.Equal(DocumentCustodyStatus.Confirmed, versions[1].CustodyStatus);
                Assert.Equal(result.VersionId, versions[1].Id);
                Assert.Equal(original.LongLength, versions[1].ContentLength);
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.CaseId == caseId);
                Assert.Equal(filed.OccurrenceId, occurrence.Id);
                Assert.Equal(result.VersionId, occurrence.VersionId);
                Assert.False(occurrence.InReport);
                Assert.Equal(3, occurrence.SupportingOrder);
                Assert.Equal(1, await db.Set<DocumentOccurrenceTagEntity>().CountAsync(value => value.OccurrenceId == occurrence.Id));
            }

            var writes = store.Addresses.Count;
            var replay = await custody.RetainNextVersionAsync(Request(original), CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, replay.Disposition);
            Assert.Equal(result.VersionId, replay.VersionId);
            Assert.Equal(writes, store.Addresses.Count);

            // Different bytes are a further version of the same image, on the same Box file.
            var further = await custody.RetainNextVersionAsync(Request("another original"u8.ToArray()), CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, further.Disposition);
            Assert.Equal(3, store.Addresses[^1].Version);
            Assert.Equal(filed.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Equal(3, await db.Set<DocumentVersionEntity>().CountAsync(value => value.DocumentId == filed.DocumentId));
                Assert.Equal(further.VersionId, (await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.Id == filed.OccurrenceId)).VersionId);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A version is only added through the occurrence that names the image's
    /// current version: an occurrence left on a superseded version, as a staff
    /// add with the same source identity leaves one, is refused.
    /// </summary>
    [Fact]
    public async Task AnOccurrenceThatNoLongerNamesTheCurrentVersionTakesNoFurtherVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new SeriesRecordingContentStore();
        var custody = new EfCaseArtifactCustody(factory, store, new MemoryArtifactStore(), TimeProvider.System);
        var photo = "compressed photo bytes"u8.ToArray();
        var filed = await custody.RetainAsync(
            new(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, null, Guid.NewGuid().ToString("N"), "photo:1",
                "01-01 Front.jpg", "image/jpeg", photo.LongLength,
                Convert.ToHexStringLower(SHA256.HashData(photo)), new MemoryStream(photo, writable: false),
                SemanticRole: DocumentSemanticRole.Image, Source: DocumentSource.Intake),
            CancellationToken.None);
        await using (var db = await database.CreateContextAsync())
        {
            var first = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == filed.VersionId);
            first.IsCurrent = false;
            db.Add(new DocumentVersionEntity
            {
                Id = Guid.NewGuid(),
                DocumentId = first.DocumentId,
                Version = 2,
                FileName = first.FileName,
                MediaType = first.MediaType,
                ContentLength = 3,
                Sha256 = new string('b', 64),
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = "Staff:test",
                IsCurrent = true,
                BoxFileId = "box-file-other",
                BoxVersionId = "box-version-other"
            });
            await db.SaveChangesAsync();
        }

        var original = "full-size original bytes"u8.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => custody.RetainNextVersionAsync(
            new(
                ActionActor.SystemWorker("photo-capture-original"), caseId, filed.OccurrenceId!.Value, "01-01 Front.jpg", "image/jpeg",
                original.LongLength, Convert.ToHexStringLower(SHA256.HashData(original)),
                new MemoryStream(original, writable: false)),
            CancellationToken.None));
        await using (var check = await database.CreateContextAsync())
        {
            Assert.Equal(2, await check.Set<DocumentVersionEntity>().CountAsync(value => value.DocumentId == filed.DocumentId));
        }
    }

    /// <summary>
    /// An original whose upload failed is a pending version the photo's
    /// occurrence names, so reconciliation finds it like any other and files
    /// it onto the photo's own Box file.
    /// </summary>
    [Fact]
    public async Task AnOriginalLeftPendingIsFiledByReconciliationOntoThePhotosOwnBoxFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactVersions", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var photo = "compressed photo bytes"u8.ToArray();
            var filed = await custody.RetainAsync(
                new(
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, null, Guid.NewGuid().ToString("N"), "photo:1",
                    "01-01 Front.jpg", "image/jpeg", photo.LongLength,
                    Convert.ToHexStringLower(SHA256.HashData(photo)), new MemoryStream(photo, writable: false),
                    SemanticRole: DocumentSemanticRole.Image, Source: DocumentSource.Intake),
                CancellationToken.None);
            var original = "full-size original bytes"u8.ToArray();
            var request = new CaseArtifactVersionRequest(
                ActionActor.SystemWorker("photo-capture-original"), caseId, filed.OccurrenceId!.Value, "01-01 Front.jpg", "image/jpeg",
                original.LongLength, Convert.ToHexStringLower(SHA256.HashData(original)),
                new MemoryStream(original, writable: false));

            store.FailNext = 1;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainNextVersionAsync(request, CancellationToken.None));
            Guid pendingVersionId;
            await using (var db = await database.CreateContextAsync())
            {
                var pending = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.CustodyStatus == DocumentCustodyStatus.Pending);
                pendingVersionId = pending.Id;
                Assert.True(pending.IsCurrent);
                Assert.Equal(2, pending.Version);
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.Id == filed.OccurrenceId);
                Assert.Equal(pending.Id, occurrence.VersionId);
            }

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, CancellationToken.None);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(pendingVersionId, store.Addresses[^1].VersionId);
            Assert.Equal(filed.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using (var db = await database.CreateContextAsync())
            {
                var confirmed = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == pendingVersionId);
                Assert.Equal(DocumentCustodyStatus.Confirmed, confirmed.CustodyStatus);
                Assert.Equal(filed.BoxFileId, confirmed.BoxFileId);
                Assert.True(confirmed.IsCurrent);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ARecordedFolderHoldIsUniqueRechecksAndResumesItsParkedWork()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var clock = new FolderHoldClock(DateTimeOffset.UtcNow);
        var custody = new FolderHoldCustody { Missing = true };
        var signal = new FolderHoldSignal();
        var hold = new EfCaseFolderHold(factory, () => custody, clock, NullLogger<EfCaseFolderHold>.Instance, signal);

        Assert.False(await hold.HoldAsync(caseId, "wrong-folder", CancellationToken.None));
        var observations = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => hold.HoldAsync(caseId, "case-root", CancellationToken.None)));
        Assert.All(observations, value => Assert.True(value));
        Guid holdId;
        Guid parkedId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var row = await context.ExternalWorkItems.SingleAsync(item => item.Kind == ExternalWorkKinds.CaseFolderHold);
            holdId = row.Id;
            Assert.Equal("pending", row.State);
            Assert.Equal(0, row.AttemptCount);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(10), row.DueAtUtc);
            context.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = parkedId, CaseId = caseId, Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
                OperationKey = $"hold-test:{parkedId:N}", State = "pending", DueAtUtc = EfCaseFolderHold.ParkedUntil
            });
            await context.SaveChangesAsync();
        }
        await new EfExternalWorkStore(factory, clock).MarkPoisonedAsync(holdId, clock.GetUtcNow(), CancellationToken.None);
        await hold.ExecuteAsync(holdId, CancellationToken.None);
        Assert.Equal(0, custody.Proofs);
        clock.Advance(TimeSpan.FromMinutes(10));
        await hold.ExecuteAsync(holdId, CancellationToken.None);
        Assert.Equal(1, custody.Proofs);
        Assert.True(await hold.IsHeldAsync(caseId, CancellationToken.None));
        await hold.ExecuteAsync(holdId, CancellationToken.None);
        Assert.Equal(1, custody.Proofs);
        custody.Missing = false;
        clock.Advance(TimeSpan.FromMinutes(10));
        await hold.ExecuteAsync(holdId, CancellationToken.None);
        Assert.False(await hold.IsHeldAsync(caseId, CancellationToken.None));
        await using (var context = await database.CreateContextAsync())
        {
            Assert.Equal("completed", (await context.ExternalWorkItems.SingleAsync(item => item.Id == holdId)).State);
            var parked = await context.ExternalWorkItems.SingleAsync(item => item.Id == parkedId);
            Assert.Equal(0, parked.AttemptCount);
            Assert.Equal(clock.GetUtcNow(), parked.DueAtUtc);
        }
        Assert.Contains(caseId, signal.Cases);
        Assert.True(await hold.HoldAsync(caseId, "case-root", CancellationToken.None));
        await using var final = await database.CreateContextAsync();
        Assert.Single(await final.ExternalWorkItems.Where(item => item.Kind == ExternalWorkKinds.CaseFolderHold).ToListAsync());
    }

    [Fact]
    public async Task HoldLogsItsEntryAndLiftButNotTheRepeatedMetric()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var clock = new FolderHoldClock(DateTimeOffset.UtcNow);
        var logger = new FolderHoldLogger();
        var signal = new FolderHoldSignal();
        var hold = new EfCaseFolderHold(factory, () => new FolderHoldCustody(), clock, logger, signal);
        Assert.True(await hold.HoldAsync(caseId, "case-root", default));
        await hold.PublishActiveAsync(default);
        await hold.PublishActiveAsync(default);
        Assert.Single(logger.Messages);
        Assert.Equal(3, signal.Cases.Count);
        await using var db = await database.CreateContextAsync();
        var key = EfCaseFolderHold.OperationKey(caseId);
        var row = await db.ExternalWorkItems.SingleAsync(item => item.OperationKey == key);
        clock.Advance(TimeSpan.FromMinutes(10));
        await hold.ExecuteAsync(row.Id, default);
        Assert.Equal(2, logger.Messages.Count);
        Assert.Contains("placed", logger.Messages[0], StringComparison.Ordinal);
        Assert.Contains("lifted", logger.Messages[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("forbidden", "custody_scope_denied")]
    [InlineData("unavailable", "custody_dependency_failure")]
    [InlineData("missing", null)]
    public async Task AuditCustodyClaimsBeforeTheBoxProofAndParksOnlyConfirmedMissing(string failure, string? code)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var workId = Guid.NewGuid();
        await using (var db = await database.CreateContextAsync())
        {
            var owner = await db.Cases.SingleAsync(item => item.Id == caseId);
            owner.OriginIntakeReceiptId = null;
            owner.Type = "inspection_and_audit";
            owner.AuditReference = $"a.{owner.Reference}";
            db.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = workId, CaseId = caseId, Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
                OperationKey = $"audit-test:{workId:N}", State = "queued", DueAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new FolderHoldCustody
        {
            Missing = failure == "missing",
            Failure = failure == "forbidden" ? new UnauthorizedAccessException("denied")
                : failure == "unavailable" ? new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable) : null
        };
        var hold = new EfCaseFolderHold(factory, () => custody, TimeProvider.System, NullLogger<EfCaseFolderHold>.Instance);
        var work = new EfExternalWorkStore(factory, TimeProvider.System);
        var processor = new EfQueuedCustodyProcessor(factory, work, custody, TimeProvider.System, caseFolderHold: hold);
        if (code is null) await processor.ExecuteAsync(workId, default);
        else await Assert.ThrowsAnyAsync<Exception>(() => processor.ExecuteAsync(workId, default));
        await using var verify = await database.CreateContextAsync();
        var row = await verify.ExternalWorkItems.SingleAsync(item => item.Id == workId);
        Assert.Equal(code is null ? "pending" : "failed", row.State);
        Assert.Equal(code is null ? 0 : 1, row.AttemptCount);
        Assert.Equal(code, row.FailureCode);
        Assert.Equal(code is null, await hold.IsHeldAsync(caseId, default));
        Assert.Equal(1, custody.Proofs);
    }

    [Fact]
    public async Task APreclaimHoldCheckDoesNotContactBox()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new FolderHoldCustody { Missing = true };
        var hold = new EfCaseFolderHold(factory, () => custody, TimeProvider.System, NullLogger<EfCaseFolderHold>.Instance);
        Assert.True(await hold.MayFileAsync(caseId, default));
        Assert.Equal(0, custody.Proofs);
    }

    [Fact]
    public async Task ASerializableHoldLookupDoesNotLockAnUnrelatedWorkInsert()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, sequence: 1);
        var otherId = await SeedCaseAsync(database, sequence: 2);
        // Bound the absent hold key's index gap; the unrelated insertion is outside it.
        await using (var setup = await database.CreateContextAsync())
        {
            foreach (var boundary in new[] { "case-folder-hold:", "case-folder-hold;" })
                setup.ExternalWorkItems.Add(new ExternalWorkItemEntity
                {
                    Id = Guid.NewGuid(), CaseId = otherId, Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
                    OperationKey = boundary, State = "completed", DueAtUtc = DateTimeOffset.UtcNow
                });
            await setup.SaveChangesAsync();
        }
        await using var reader = await database.CreateContextAsync();
        await using var transaction = await reader.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var key = EfCaseFolderHold.OperationKey(caseId);
        Assert.False(await reader.ExternalWorkItems.AnyAsync(item => item.OperationKey == key && item.State != "completed"));
        await using var writer = await database.CreateContextAsync();
        writer.ExternalWorkItems.Add(new ExternalWorkItemEntity
        {
            Id = Guid.NewGuid(), CaseId = otherId, Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
            OperationKey = $"other-work:{Guid.NewGuid():N}", State = "pending", DueAtUtc = DateTimeOffset.UtcNow
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await writer.SaveChangesAsync(deadline.Token);
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderHoldDoesNotWaitForAnOpenCaseRowWrite(bool triage)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, triage);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var hold = new EfCaseFolderHold(factory, () => new FolderHoldCustody(), TimeProvider.System,
            NullLogger<EfCaseFolderHold>.Instance);
        await using var caller = await database.CreateContextAsync();
        await using var transaction = await caller.Database.BeginTransactionAsync();
        await caller.Database.ExecuteSqlInterpolatedAsync($"UPDATE [Cases] SET [Version] = [Version] WHERE [Id] = {caseId}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await hold.HoldAsync(caseId, "case-root", deadline.Token));
        await transaction.RollbackAsync();
        Assert.True(await hold.IsHeldAsync(caseId, CancellationToken.None));
    }

    [Fact]
    public async Task AFolderHoldDoesNotClaimItsCaseWorkOrStarveAnotherCase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var heldCase = await SeedCaseAsync(database, sequence: 1);
        var otherCase = await SeedCaseAsync(database, sequence: 2);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var clock = new FolderHoldClock(DateTimeOffset.UtcNow);
        var hold = new EfCaseFolderHold(factory, () => new FolderHoldCustody(), clock, NullLogger<EfCaseFolderHold>.Instance);
        Assert.True(await hold.HoldAsync(heldCase, "case-root", default));
        var heldId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await using (var db = await database.CreateContextAsync())
        {
            db.ExternalWorkItems.AddRange(
                new ExternalWorkItemEntity { Id = heldId, CaseId = heldCase, Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
                    OperationKey = $"held:{heldId:N}", State = "pending", DueAtUtc = clock.GetUtcNow().AddMinutes(-2) },
                new ExternalWorkItemEntity { Id = otherId, CaseId = otherCase, Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
                    OperationKey = $"other:{otherId:N}", State = "pending", DueAtUtc = clock.GetUtcNow().AddMinutes(-1) });
            await db.SaveChangesAsync();
        }
        var dispatch = new EfExternalWorkStore(factory, clock);
        var claim = await dispatch.ClaimDispatchAsync(clock.GetUtcNow(), TimeSpan.FromMinutes(1), default);
        Assert.NotNull(claim);
        Assert.Equal(otherId, claim.WorkItemId);
        await using var verify = await database.CreateContextAsync();
        var untouched = await verify.ExternalWorkItems.SingleAsync(item => item.Id == heldId);
        Assert.Equal("pending", untouched.State);
        Assert.Equal(0, untouched.AttemptCount);
    }

    [Fact]
    public async Task FirstMarketResearchSubmissionRetainsItsFilesWhenTheCaseFolderIsMissing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var handler = new ProductionBoxCustodyTests.DelegateHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/405543781910", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"405543781910","type":"folder","trashed_at":null}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = ProductionBoxCustodyTests.CreateClient(handler);
        var hold = new EfCaseFolderHold(factory, () => new FolderHoldCustody(), TimeProvider.System,
            NullLogger<EfCaseFolderHold>.Instance);
        var content = new BoxDocumentContentStore(client, hold);
        var artifacts = new MemoryArtifactStore();
        var record = new MarketResearchRecord(MarketResearchSubmissionPolicy.SchemaVersion, null, null, null,
            null, 42000, null, null, null,
            [new MarketResearchRecordAdvert(1, "search", null, null, null, null, null, 9800m, null,
                "Close match.", true, 90, null, ["advert-1.jpg"], null)],
            new MarketResearchRecordValue(1, null, null, null, null, null, 9900m, "average", null), "pack.pdf");
        var command = new SubmitMarketResearchCommand(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            "mcp:missing-research", MarketResearchReview.Accepted, new DateOnly(2031, 5, 1), record,
            [new(Guid.NewGuid(), "report.pdf", "application/pdf", MarketResearchFileKind.Report),
             new(Guid.NewGuid(), "pack.pdf", "application/pdf", MarketResearchFileKind.EvidencePack),
             new(Guid.NewGuid(), "advert-1.jpg", "image/jpeg", MarketResearchFileKind.Screenshot)], "staff:test");
        var recordJson = MarketResearchSubmissionPolicy.RecordJson(record);
        var submission = await new EfMarketResearchSubmissionStore(factory, content, TimeProvider.System,
            quarantineArtifactStore: artifacts, caseFolderHold: hold).SubmitAsync(
            new(command, MarketResearchSubmissionPolicy.InputHash(command, recordJson), recordJson,
                ["report"u8.ToArray(), "pack"u8.ToArray(), "screenshot"u8.ToArray()]), default);
        Assert.Equal(3, submission.Files.Count);
        Assert.True(await hold.IsHeldAsync(caseId, default));
        Assert.Equal(2, handler.Uris.Count);
        await using var db = await database.CreateContextAsync();
        var versions = await db.Set<DocumentVersionEntity>().ToListAsync();
        Assert.Equal(3, versions.Count);
        Assert.All(versions, version =>
        {
            Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
            Assert.NotNull(version.PendingContentStorageKey);
        });
        // A second outage when only the pack remains pending must place the
        // hold again without writing a reconciliation failure or attempt.
        foreach (var version in versions.Where(version => version.FileName != "pack.pdf"))
            version.CustodyStatus = DocumentCustodyStatus.Confirmed;
        var holdKey = EfCaseFolderHold.OperationKey(caseId);
        var held = await db.ExternalWorkItems.SingleAsync(item => item.OperationKey == holdKey);
        held.State = "completed";
        await db.SaveChangesAsync();
        var clock = new FolderHoldClock(DateTimeOffset.UtcNow.AddMinutes(3));
        var reconcile = new ReconcilePendingArtifactCustody(factory, content, artifacts, clock, null, null, hold);
        var retry = await reconcile.ExecuteAsync(1, default);
        Assert.Equal(1, retry.Candidates);
        Assert.Equal(1, retry.Retained);
        Assert.Equal(0, retry.Failures);
        Assert.True(await hold.IsHeldAsync(caseId, default));
        await using var verify = await database.CreateContextAsync();
        Assert.Empty(await verify.Set<ActionHistoryEntity>()
            .Where(item => item.EventKind == "ArtifactCustodyReconciliationAttempt").ToArrayAsync());
    }

    [Fact]
    public async Task HeldArtifactsDoNotConsumeTheBatchOrRetryUntilTheFolderReturns()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new FailFirstContentStore();
        var artifacts = new MemoryArtifactStore();
        var intake = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        await Assert.ThrowsAsync<IOException>(() => intake.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, "held"u8.ToArray()), default));
        var clock = new FolderHoldClock(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3));
        var proof = new FolderHoldCustody { Missing = false };
        var hold = new EfCaseFolderHold(factory, () => proof, clock, NullLogger<EfCaseFolderHold>.Instance);
        Assert.True(await hold.HoldAsync(caseId, "case-root", default));
        var reconcile = new ReconcilePendingArtifactCustody(factory, content, artifacts, clock, null, null, hold);
        var waiting = await reconcile.ExecuteAsync(10, default);
        Assert.Equal(0, waiting.Candidates);
        Assert.Single(content.Addresses);
        Guid holdId;
        await using (var db = await database.CreateContextAsync())
        {
            holdId = (await db.ExternalWorkItems.SingleAsync(item => item.Kind == ExternalWorkKinds.CaseFolderHold)).Id;
            Assert.Empty(await db.Set<ActionHistoryEntity>().Where(item => item.EventKind == "ArtifactCustodyReconciliationAttempt").ToArrayAsync());
        }
        clock.Advance(TimeSpan.FromMinutes(10));
        await hold.ExecuteAsync(holdId, default);
        var resumed = await reconcile.ExecuteAsync(10, default);
        Assert.Equal(1, resumed.Confirmed);
        Assert.Equal(2, content.Addresses.Count);
    }

    [Fact]
    public async Task AHoldAppearingDuringAnUploadKeepsTheVersionPending()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var hold = new EfCaseFolderHold(factory, () => new FolderHoldCustody(), TimeProvider.System,
            NullLogger<EfCaseFolderHold>.Instance);
        var content = new SuccessfulContentStore(async () =>
        {
            Assert.True(await hold.HoldAsync(caseId, "case-root", default));
        });
        var intake = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);
        var result = await intake.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, "in-flight"u8.ToArray()), default);
        Assert.Equal(CaseArtifactCustodyDisposition.Pending, result.Disposition);
        Assert.Equal(1, content.WriteCount);
        await using var context = await database.CreateContextAsync();
        Assert.Equal(DocumentCustodyStatus.Pending, (await context.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
    }

    [Fact]
    public async Task TheCaseFilesAndHealthShowAnActiveFolderHoldAsWaiting()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "FOLDER-HOLD-VISIBILITY");
        // Establish that the Case page and site probes work before the hold,
        // then assert the same endpoints while the hold is active.
        _ = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        using (var readyBefore = await client.GetAsync("/health/ready"))
            Assert.Equal(HttpStatusCode.OK, readyBefore.StatusCode);
        using (var liveBefore = await client.GetAsync("/health/live"))
            Assert.Equal(HttpStatusCode.OK, liveBefore.StatusCode);
        var database = await factory.DatabaseAsync;
        await using (var context = await database.CreateContextAsync())
        {
            // The test host discards external work; record the folder that a
            // completed custody operation would have stored for this Case.
            var owner = await context.Cases.SingleAsync(item => item.Id == caseId);
            owner.CustodyState = "confirmed";
            owner.CustodyRootRemoteId = "case-root";
            context.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(), WorkId = caseId, Kind = ExternalWorkKinds.CaseFolderHold,
                OperationKey = $"case-folder-hold:{caseId:N}", State = "pending",
                DueAtUtc = DateTimeOffset.UtcNow.AddMinutes(10), ExternalReceipt = "case-root"
            });
            await context.SaveChangesAsync();
        }
        var files = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        var health = await IntakeWebDriver.GetHtmlAsync(client, "/Administration/Health");
        using var readyWithHold = await client.GetAsync("/health/ready");
        using var liveWithHold = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, readyWithHold.StatusCode);
        Assert.Equal(HttpStatusCode.OK, liveWithHold.StatusCode);
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.CaseFolderFilingPaused, files, StringComparison.Ordinal);
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.CaseFolderFilingPaused, health, StringComparison.Ordinal);
        Assert.DoesNotContain("status--red status--plain\" data-custody-chip", files, StringComparison.Ordinal);
    }

    private sealed class FolderHoldLogger : ILogger<EfCaseFolderHold>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class FolderHoldClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class FolderHoldSignal : ICaseFolderHoldSignal
    {
        public ConcurrentBag<Guid> Cases { get; } = [];
        public void Active(Guid caseId) => Cases.Add(caseId);
    }

    private sealed class FolderHoldCustody : ICaseCustody
    {
        public bool Missing { get; set; }
        public Exception? Failure { get; set; }
        public int Proofs { get; private set; }
        public Task<CaseCustodyRoot> GetExistingCaseRootAsync(Guid id, string reference, CancellationToken token) =>
            GetExistingCaseRootAsync(id, reference, "case-root", token);
        public Task<CaseCustodyRoot> GetExistingCaseRootAsync(Guid id, string reference, string remoteId, CancellationToken token)
        {
            Proofs++;
            if (Failure is not null) throw Failure;
            if (Missing) throw new CaseFolderMissingException(remoteId);
            return Task.FromResult(new CaseCustodyRoot(id, remoteId, reference));
        }
        public Task<CaseCustodyRoot> CreateCaseRootAsync(Guid id, string reference, string owner, string key, CancellationToken token) => throw new NotSupportedException();
        public Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(CaseCustodyRoot root, IntakeSourceCustodyReference source, string key, CancellationToken token) => throw new NotSupportedException();
        public Task<string> CreateAuditReferenceFolderAsync(CaseCustodyRoot root, string reference, string owner, string key, CancellationToken token) => throw new NotSupportedException();
    }

    private static CaseArtifactCustodyRequest ArtifactRequest(
        ActionActor actor, Guid caseId, byte[] content) => new(
        actor, caseId, null, $"test:{Guid.NewGuid():N}", $"test:{Guid.NewGuid():N}",
        "evidence.txt", "text/plain", content.LongLength,
        Convert.ToHexString(SHA256.HashData(content)),
        new MemoryStream(content, writable: false));

    /// <summary>
    /// A Case with its origin receipt: a workflow Case in Not ready, or a
    /// Triage Case, which has a Triage row and no workflow.
    /// </summary>
    internal static async Task<Guid> SeedCaseAsync(
        LocalDbTestDatabase database, bool triage = false, int sequence = 1, bool withSnapshot = false)
    {
        await using var db = await database.CreateContextAsync();
        var seeded = await SeededPrincipals.QdosAsync(db);
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        if (triage)
        {
            db.Triage.Add(new TriageEntity
            {
                CaseId = caseId,
                NormalizedVehicleRegistration = "AB12CDE",
                State = "open",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreationOperationKey = $"triage:{caseId:N}",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            });
        }
        else
        {
            db.CaseWorkflows.Add(new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = "NotReady",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid(),
            });
        }
        db.AddRange(
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "source.eml",
                MediaType = "message/rfc822",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"recovery:{Guid.NewGuid():N}",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ProcessedAtUtc = DateTimeOffset.UtcNow,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Decision = "case_created",
                DecisionReason = "Test.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = seeded.Id,
                SequenceLineageId = seeded.SequenceLineageId,
                Year = 2031,
                Sequence = sequence,
                Reference = $"QDOS{sequence:000}",
                Type = triage ? "triage" : "inspection",
                InitialState = triage ? null : "NotReady",
                CustodyState = "confirmed",
                OriginIntakeReceiptId = receiptId,
                CustodyRootRemoteId = "case-root",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                ConcurrencyToken = Guid.NewGuid()
            });
        if (withSnapshot)
        {
            // Image completion re-evaluates readiness from the primary work.
            db.Add(new CaseDataSnapshotEntity
            {
                WorkId = caseId,
                CompletenessPolicyKey = "case_completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false,
                AcceptedAtUtc = DateTimeOffset.UtcNow
            });
        }
        await db.SaveChangesAsync();
        return caseId;
    }

    /// <summary>
    /// A second receipt with one retained asset, actively associated with the
    /// Case by <paramref name="associatedBy"/>, and the automatic filing of
    /// that asset planned at <paramref name="expectedCaseVersion"/>, as
    /// <see cref="PromoteAssociatedIntakeCaseEvidence"/> sends it. With
    /// <paramref name="planned"/>, the receipt's plan is recorded too (no
    /// selected photographs), so the filing's confirmation completes it.
    /// </summary>
    private static async Task<CaseArtifactCustodyRequest> AssociatedEvidenceRequestAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        ActorKind associatedBy,
        long expectedCaseVersion,
        byte[] content,
        bool planned = false,
        bool photograph = false)
    {
        var fileName = photograph ? "photo.jpg" : "evidence.txt";
        var mediaType = photograph ? "image/jpeg" : "text/plain";
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        await using (var db = await database.CreateContextAsync())
        {
            db.AddRange(
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = photograph ? fileName : "evidence.eml",
                    MediaType = photograph ? mediaType : "message/rfc822",
                    SourceLength = content.Length,
                    SourceHash = hash,
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"associated:{receiptId:N}",
                    ReceivedAtUtc = DateTimeOffset.UtcNow,
                    ProcessedAtUtc = DateTimeOffset.UtcNow,
                    SourceReaderKey = "test",
                    SourceReaderVersion = "1",
                    Decision = "needs_sorting",
                    DecisionReason = "Test.",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                },
                new IntakeAssetEntity
                {
                    Id = assetId,
                    IntakeReceiptId = receiptId,
                    SourceLabel = "uploaded evidence.eml",
                    FileName = fileName,
                    MediaType = mediaType,
                    Kind = "source",
                    Disposition = "source",
                    ContentLength = content.Length,
                    ContentHash = hash,
                    StorageKey = $"retained/{receiptId:N}"
                },
                new IntakeManualAssociationEntity
                {
                    IntakeReceiptId = receiptId,
                    CaseId = caseId,
                    IsActive = true,
                    Version = 1,
                    LinkedAtUtc = DateTimeOffset.UtcNow,
                    ActorKind = associatedBy.ToString(),
                    ActorSubjectId = "test",
                    ActorRolesJson = "[]",
                    LastOperationKey = $"link:{receiptId:N}"
                });
            if (planned)
            {
                db.Add(new IntakeMutationHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptId,
                    CaseId = caseId,
                    EventType = "intake_case_evidence_promotion_started",
                    ActorKind = nameof(ActorKind.SystemWorker),
                    ActorSubjectId = "intake-processing",
                    ActorRolesJson = "[]",
                    Reason = "Test.",
                    OperationKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId),
                    RequestFingerprint = new string('e', 64),
                    OccurredAtUtc = DateTimeOffset.UtcNow,
                    ExpectedCaseVersion = expectedCaseVersion,
                    BeforeCaseVersion = expectedCaseVersion,
                    AfterCaseVersion = expectedCaseVersion,
                    AfterJson = JsonSerializer.Serialize(new AutomaticCaseEvidencePromotionPlan([assetId], false))
                });
            }
            await db.SaveChangesAsync();
        }

        return new(
            ActionActor.SystemWorker("intake-processing"),
            caseId,
            receiptId,
            assetId.ToString("N"),
            AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId),
            fileName,
            mediaType,
            content.LongLength,
            hash,
            new MemoryStream(content, writable: false),
            SemanticRole: photograph ? DocumentSemanticRole.Image : DocumentSemanticRole.OriginalSource,
            Source: DocumentSource.Intake,
            ExpectedCaseVersion: expectedCaseVersion,
            IsAutomaticIntakeEvidencePromotion: true);
    }

    /// <summary>
    /// A Case whose receipt's filing completed with both its pictures passed
    /// over for other arrivals' pending copies. Those arrivals have since left
    /// the Case, so both pictures are filed again and wait for Box.
    /// </summary>
    private static async Task<ReopenedPictures> ReopenTwoPicturesAsync(LocalDbTestDatabase database)
    {
        var caseId = await SeedCaseAsync(database, withSnapshot: true);
        var factory = InterceptedFactory(database);
        var artifacts = new MemoryArtifactStore();
        var content = new IdentifiedContentStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);

        // Two arrivals each hold one picture that still waits for Box.
        byte[][] pictures = ["first picture"u8.ToArray(), "second picture"u8.ToArray()];
        var owners = new List<Guid>();
        var storageKeys = new List<string>();
        foreach (var picture in pictures)
        {
            var owner = await AssociatedEvidenceRequestAsync(
                database, caseId, ActorKind.Staff, 0, picture, photograph: true);
            var held = await custody.RetainAsync(owner with { FileInline = false }, default);
            Assert.Equal(CaseArtifactCustodyDisposition.Pending, held.Disposition);
            owners.Add(owner.IntakeReceiptId!.Value);
            storageKeys.Add(held.PendingContentStorageKey!);
        }

        // A third arrival carries both. Its plan completes with both passed over.
        var arrival = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, 0, pictures[0], photograph: true);
        var receiptId = arrival.IntakeReceiptId!.Value;
        var firstAsset = Guid.ParseExact(arrival.OccurrenceIdentity, "N");
        await using var db = await database.CreateContextAsync();
        await db.IntakeAssets.Where(asset => asset.Id == firstAsset)
            .ExecuteUpdateAsync(update => update.SetProperty(asset => asset.StorageKey, storageKeys[0]));
        var secondAsset = await AddSecondPhotographAsync(db, receiptId, pictures[1], storageKeys[1]);
        var preparation = await new EfIntakeMutationStore(factory).PrepareAsync(
            new(receiptId, caseId, [firstAsset, secondAsset], HasSelectedPhotographs: true), default);
        Assert.Equal(2, preparation.SkippedAssetIds!.Count);
        var completionKey = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseId);
        Assert.Equal(1, await db.IntakeMutationHistory.CountAsync(item => item.OperationKey == completionKey));

        // The first two leave, so both pictures are reopened for the third.
        foreach (var owner in owners)
        {
            await using var withdrawal = await database.CreateContextAsync();
            await using var transaction = await withdrawal.Database.BeginReadCommittedAsync(default);
            await EfDocumentCustodyStore.ReleaseReceiptAsync(
                withdrawal, caseId, owner, DateTimeOffset.UtcNow, default, withdrawing: true);
            var association = await withdrawal.IntakeManualAssociations.SingleAsync(item => item.IntakeReceiptId == owner);
            association.IsActive = false;
            association.Version++;
            await withdrawal.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        var firstKey = AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, firstAsset);
        var secondKey = AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, secondAsset);
        Assert.Equal(2, await db.Set<DocumentOccurrenceEntity>()
            .CountAsync(item => item.OperationKey == firstKey || item.OperationKey == secondKey));
        return new(factory, content, artifacts, caseId, firstKey, secondKey, completionKey);
    }

    private sealed record ReopenedPictures(
        IDbContextFactory<PegasusDbContext> Factory, IdentifiedContentStore Content, MemoryArtifactStore Artifacts,
        Guid CaseId, string FirstKey, string SecondKey, string CompletionKey)
    {
        public Task<(int Confirmed, int Failures)> SweepAsync(int maximumItems) =>
            SweepPendingAsync(Factory, Content, Artifacts, maximumItems);
    }

    /// <summary>
    /// A receipt linked to a Case <paramref name="linkedAgo"/> before now,
    /// whose filing plan of two files is still open: Box owes the first, a
    /// photograph or a text file, and has confirmed the second, a
    /// photograph, unless <paramref name="keptIsInBox"/> is false. With
    /// <paramref name="associationVersion"/> the plan is a linked failed
    /// mail's, bound to that version.
    /// </summary>
    private static async Task<OpenFiling> OpenFilingAsync(
        LocalDbTestDatabase database,
        ActorKind linkedBy,
        TimeSpan linkedAgo = default,
        bool owedIsPhotograph = true,
        bool keptIsInBox = true,
        long? associationVersion = null)
    {
        var caseId = await SeedCaseAsync(database, withSnapshot: true);
        var factory = InterceptedFactory(database);
        var artifacts = new MemoryArtifactStore();
        var content = new IdentifiedContentStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        await using var db = await database.CreateContextAsync();

        var picture = "second picture"u8.ToArray();
        var arrival = await AssociatedEvidenceRequestAsync(
            database, caseId, linkedBy, 0, "first file"u8.ToArray(), photograph: owedIsPhotograph);
        var receiptId = arrival.IntakeReceiptId!.Value;
        var owedAsset = Guid.ParseExact(arrival.OccurrenceIdentity, "N");
        var keptAsset = await AddSecondPhotographAsync(db, receiptId, picture, $"retained/{Guid.NewGuid():N}");
        var linkedAtUtc = DateTimeOffset.UtcNow - linkedAgo;
        await db.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.LinkedAtUtc, linkedAtUtc));
        var preparation = await new EfIntakeMutationStore(factory).PrepareAsync(
            new(receiptId, caseId, [owedAsset, keptAsset], HasSelectedPhotographs: true,
                AssociationVersion: associationVersion), default);
        Assert.Empty(preparation.SkippedAssetIds!);

        var owed = arrival with
        {
            FileInline = false,
            ExpectedAssociationVersion = associationVersion,
            ImageReservationId = owedIsPhotograph ? preparation.Reservations![owedAsset] : null
        };
        var waiting = await custody.RetainAsync(owed, default);
        Assert.Equal(CaseArtifactCustodyDisposition.Pending, waiting.Disposition);
        await using var keptContent = new MemoryStream(picture, writable: false);
        var kept = arrival with
        {
            OccurrenceIdentity = keptAsset.ToString("N"),
            OperationKey = AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, keptAsset),
            FileName = "second.jpg",
            MediaType = "image/jpeg",
            SemanticRole = DocumentSemanticRole.Image,
            ContentLength = picture.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(picture)),
            Content = keptContent,
            FileInline = keptIsInBox,
            ExpectedAssociationVersion = associationVersion,
            ImageReservationId = preparation.Reservations![keptAsset]
        };
        Assert.Equal(
            keptIsInBox ? CaseArtifactCustodyDisposition.Confirmed : CaseArtifactCustodyDisposition.Pending,
            (await custody.RetainAsync(kept, default)).Disposition);
        return new(factory, content, artifacts, custody, caseId, owed, kept, waiting.PendingContentStorageKey!,
            associationVersion is { } version
                ? AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, version)
                : AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseId));
    }

    private sealed record OpenFiling(
        IDbContextFactory<PegasusDbContext> Factory, IdentifiedContentStore Content, MemoryArtifactStore Artifacts,
        EfCaseArtifactCustody Custody, Guid CaseId, CaseArtifactCustodyRequest Owed, CaseArtifactCustodyRequest Kept,
        string OwedStorageKey, string CompletionKey)
    {
        public Task<(int Confirmed, int Failures)> SweepAsync(int maximumItems) =>
            SweepPendingAsync(Factory, Content, Artifacts, maximumItems);

        public Task<List<IntakeMutationHistoryEntity>> CompletionsAsync(PegasusDbContext db) =>
            db.IntakeMutationHistory.AsNoTracking()
                .Where(item => item.OperationKey == CompletionKey)
                .ToListAsync();
    }

    /// <summary>One custody reconciliation sweep, past the inline-filing grace.</summary>
    private static async Task<(int Confirmed, int Failures)> SweepPendingAsync(
        IDbContextFactory<PegasusDbContext> factory, IdentifiedContentStore content, MemoryArtifactStore artifacts,
        int maximumItems)
    {
        var swept = await new ReconcilePendingArtifactCustody(factory, content, artifacts, PastInlineFilingGrace())
            .ExecuteAsync(maximumItems, default);
        return (swept.Confirmed, swept.Failures);
    }

    /// <summary>The staged upload a receipt was read from and its completed intake work, as the replay and Upload read them.</summary>
    private static async Task<Guid> AddCompletedWorkAsync(
        PegasusDbContext db, CaseArtifactCustodyRequest arrival, string storageKey)
    {
        var receiptId = arrival.IntakeReceiptId!.Value;
        var stagedId = Guid.NewGuid();
        var token = await db.IntakeReceipts.Where(item => item.Id == receiptId)
            .Select(item => item.ExternalReceiptToken).SingleAsync();
        db.AddRange(
            new IntakeStagedReceiptEntity
            {
                Id = stagedId, SourceFileName = arrival.FileName, MediaType = arrival.MediaType,
                SourceLength = arrival.ContentLength, SourceHash = arrival.Sha256, SourceChannel = "manual_upload",
                ExternalReceiptToken = token, ReceivedAtUtc = DateTimeOffset.UtcNow, Actor = "staff:test",
                StorageKey = storageKey, StagedAtUtc = DateTimeOffset.UtcNow
            },
            new IntakeWorkItemEntity
            {
                Id = Guid.NewGuid(), StagedReceiptId = stagedId, OperationKey = $"manual-upload:{token}",
                State = "completed", AttemptCount = 1, DueAtUtc = DateTimeOffset.UtcNow,
                ProcessedReceiptId = receiptId, CompletedAtUtc = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();
        return stagedId;
    }

    /// <summary>The Case's history lines that say its images were completed, by any route.</summary>
    private static Task<List<CaseWorkflowEventEntity>> ImagesLinesAsync(PegasusDbContext db, Guid caseId) =>
        db.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType.StartsWith("case_images_completed"))
            .ToListAsync();

    /// <summary>Gives a receipt a second photograph beside the one it was seeded with.</summary>
    private static async Task<Guid> AddSecondPhotographAsync(
        PegasusDbContext db, Guid receiptId, byte[] picture, string storageKey)
    {
        var assetId = Guid.NewGuid();
        db.Add(new IntakeAssetEntity
        {
            Id = assetId,
            IntakeReceiptId = receiptId,
            SourceLabel = "uploaded evidence, image 2",
            FileName = "second.jpg",
            MediaType = "image/jpeg",
            Kind = "embedded_image",
            Disposition = "embedded",
            ContentLength = picture.Length,
            ContentHash = Convert.ToHexStringLower(SHA256.HashData(picture)),
            StorageKey = storageKey
        });
        await db.SaveChangesAsync();
        return assetId;
    }

    private static Task<bool> ImagesCompleteAsync(PegasusDbContext db, Guid caseId) =>
        db.Cases.Where(item => item.Id == caseId).Select(item => item.ImagesComplete).SingleAsync();

    /// <summary>Removes the Case file filed under the operation key, as a member of staff does on the Case page.</summary>
    private static Task RemoveFileAsync(LocalDbTestDatabase database, Guid caseId, string operationKey) =>
        EditFileAsync(database, caseId, operationKey, (documents, file, staff, lease) =>
            ((ILogicallyRemoveDocument)documents).ExecuteAsync(
                new(caseId, file.Id, staff, "Not a vehicle image", $"remove-image:{Guid.NewGuid():N}",
                    lease.Version, lease.Token), default));

    /// <summary>Changes the type of the Case file filed under the operation key, as Change type does on the Case page.</summary>
    private static Task RetypeFileAsync(
        LocalDbTestDatabase database, Guid caseId, string operationKey, DocumentSemanticRole newRole) =>
        EditFileAsync(database, caseId, operationKey, (documents, file, staff, lease) =>
            ((ISetDocumentTypeStore)documents).SetDocumentTypeAsync(
                new(caseId, file.Id, file.VersionId, newRole, staff, "Filed as the wrong type",
                    $"retype-file:{Guid.NewGuid():N}", lease.Version, lease.Token), reading: null, default));

    /// <summary>One edit of a Case file by a member of staff, under an edit lease of its own.</summary>
    private static async Task EditFileAsync(
        LocalDbTestDatabase database, Guid caseId, string operationKey,
        Func<EfDocumentCustodyStore, DocumentOccurrenceEntity, ActionActor, CaseEditLease, Task> edit)
    {
        await using var db = await database.CreateContextAsync();
        var file = await db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .SingleAsync(item => item.CaseId == caseId && item.OperationKey == operationKey);
        var version = await db.CaseWorkflows.Where(item => item.CaseId == caseId)
            .Select(item => item.Version).SingleAsync();
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();
        var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
            .ClaimAsync(new(caseId, version, staff, $"edit-file-lease:{Guid.NewGuid():N}"), default);
        // Built here because the composition registers the document store only
        // with document storage, which these tests bring themselves.
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await edit(
            new EfDocumentCustodyStore(
                InterceptedFactory(database), new IdentifiedContentStore(), TimeProvider.System, cache),
            file, staff, lease);
    }

    /// <summary>A context factory over the test database with the given interceptors.</summary>
    private static PooledDbContextFactory<PegasusDbContext> InterceptedFactory(
        LocalDbTestDatabase database, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>()
            .UseSqlServer(database.ConnectionString)
            .AddInterceptors(interceptors)
            .Options);

    /// <summary>The number of the first SQL error in the exception's chain.</summary>
    private static int? SqlErrorNumber(Exception? exception) => exception switch
    {
        null => null,
        SqlException sql => sql.Number,
        _ => SqlErrorNumber(exception.InnerException)
    };

    /// <summary>
    /// A SqlException with the given error number, built through SqlClient's
    /// internal factory as <c>StoreConcurrencyRetryTests</c> builds one.
    /// </summary>
    private static SqlException Sql(int number)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type[] errorParameters =
            [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)];
        var error = typeof(SqlError).GetConstructor(all, binder: null, errorParameters, modifiers: null)!
            .Invoke([number, (byte)0, (byte)0, "server", "sample error", string.Empty, 1, null]);
        var errors = typeof(SqlErrorCollection).GetConstructor(all, binder: null, Type.EmptyTypes, modifiers: null)!
            .Invoke([]);
        typeof(SqlErrorCollection).GetMethod("Add", all, [typeof(SqlError)])!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", all, [typeof(SqlErrorCollection), typeof(string), typeof(Guid), typeof(Exception)])!
            .Invoke(null, [errors, "16.0.0", Guid.NewGuid(), null])!;
    }

    /// <summary>Counts the contexts it hands out.</summary>
    private sealed class CountingContextFactory(
        IDbContextFactory<PegasusDbContext> inner) : IDbContextFactory<PegasusDbContext>
    {
        private int created;

        public int Created => created;

        public PegasusDbContext CreateDbContext()
        {
            Interlocked.Increment(ref created);
            return inner.CreateDbContext();
        }

        public Task<PegasusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref created);
            return inner.CreateDbContextAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Throws a deadlock (SQL 1205) once, from the first command whose text
    /// contains <paramref name="fragment"/>.
    /// </summary>
    private sealed class DeadlockOnceInterceptor(string fragment) : DbCommandInterceptor
    {
        private int thrown;

        public int Thrown => thrown;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowOnce(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowOnce(command);
            return ValueTask.FromResult(result);
        }

        private void ThrowOnce(DbCommand command)
        {
            if (fragment.Split('|').All(part => command.CommandText.Contains(part, StringComparison.Ordinal))
                && Interlocked.CompareExchange(ref thrown, 1, 0) == 0)
            {
                throw Sql(1205);
            }
        }
    }

    /// <summary>
    /// Holds each of the first <paramref name="writers"/> inserts into
    /// <c>[CaseDocuments]</c> until all of them have arrived, so racing writers
    /// have all read the same next ordinal; later commands pass straight
    /// through. A writer that never arrives, such as one waiting on a lock
    /// another holds here, fails the wait instead of hanging the test.
    /// </summary>
    private sealed class DocumentInsertBarrier(int writers) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int inserts;

        public int Inserts => inserts;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await ArriveAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await ArriveAsync(command, cancellationToken);
            return result;
        }

        private async Task ArriveAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!command.CommandText.Contains("INSERT INTO [CaseDocuments]", StringComparison.Ordinal))
            {
                return;
            }
            var arrival = Interlocked.Increment(ref inserts);
            if (arrival > writers)
            {
                return;
            }
            if (arrival == writers)
            {
                allArrived.TrySetResult();
            }
            await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }

    /// <summary>
    /// Records, in order, each read of a Case's next document ordinal
    /// ("next") and each insert of a Case document ("insert").
    /// </summary>
    private sealed class OrdinalStepLog : DbCommandInterceptor
    {
        private readonly List<string> steps = [];

        public IReadOnlyList<string> Steps
        {
            get
            {
                lock (steps)
                {
                    return [.. steps];
                }
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        private void Note(DbCommand command)
        {
            var text = command.CommandText;
            var step = text.Contains("INSERT INTO [CaseDocuments]", StringComparison.Ordinal)
                ? "insert"
                : text.Contains("MAX(", StringComparison.Ordinal)
                    && text.Contains("[Ordinal]", StringComparison.Ordinal)
                    && text.Contains("FROM [CaseDocuments]", StringComparison.Ordinal)
                    ? "next"
                    : null;
            if (step is null)
            {
                return;
            }
            lock (steps)
            {
                steps.Add(step);
            }
        }
    }

    /// <summary>
    /// Sets each connection's lock wait to none, so a statement that meets a
    /// lock another session holds fails at once with SQL 1222.
    /// </summary>
    private sealed class NoLockWaitInterceptor : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SET LOCK_TIMEOUT 0";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed class FailFirstContentStore(Exception? failure = null) : IDocumentContentStore
    {
        private int calls;
        public List<ManagedDocumentContentAddress> Addresses { get; } = [];

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            Addresses.Add(address);
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw failure ?? new IOException("Injected pre-write dependency failure.");
            }
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, null, null));
        }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            Addresses.Add(address);
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw failure ?? new IOException("Injected pre-write dependency failure.");
            }
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, null, null));
        }

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A failed save must not delete remote content.");
    }

    /// <summary>
    /// A content store that refuses its first <paramref name="failures"/>
    /// writes and answers each later one with a stored identity of its own.
    /// </summary>
    private sealed class IdentifiedContentStore(int failures = 0) : IDocumentContentStore
    {
        private int writes;
        public int WriteCount => writes;
        public Func<ManagedDocumentContentAddress, Task>? DuringWrite { get; init; }

        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken)
        {
            if (DuringWrite is not null)
            {
                await DuringWrite(address);
            }

            return await WriteAsync();
        }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken) => WriteAsync();

        private Task<DocumentContentWriteResult> WriteAsync()
        {
            var write = Interlocked.Increment(ref writes);
            return write <= failures
                ? Task.FromException<DocumentContentWriteResult>(new IOException("Injected write failure."))
                : Task.FromResult(new DocumentContentWriteResult(
                    DocumentContentWriteDisposition.Created, $"file-{write}", $"version-{write}"));
        }

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => throw new InvalidOperationException("A refiled version must not delete remote content.");
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>
    /// A sweep clock past the inline-filing grace of a version recorded now, so
    /// a test can reconcile what its request has just left pending.
    /// </summary>
    private static FixedClock PastInlineFilingGrace() =>
        new(DateTimeOffset.UtcNow + PendingCustodyRetryPolicy.InlineFilingGrace + TimeSpan.FromSeconds(1));

    /// <summary>Fails the context creation with the given call number, and only that one.</summary>
    private sealed class ThrowingContextFactory(
        IDbContextFactory<PegasusDbContext> inner, int throwOnCall, Exception? exception = null) : IDbContextFactory<PegasusDbContext>
    {
        private int calls;

        public PegasusDbContext CreateDbContext() =>
            Interlocked.Increment(ref calls) == throwOnCall
                ? throw (exception ?? new InvalidOperationException("Injected context creation failure."))
                : inner.CreateDbContext();

        public Task<PegasusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref calls) == throwOnCall
                ? throw (exception ?? new InvalidOperationException("Injected context creation failure."))
                : inner.CreateDbContextAsync(cancellationToken);
    }

    private sealed class RecordingLogger : ILogger<ReconcilePendingArtifactCustody>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class CountingArtifactStore(
        ReadOnlyMemory<byte>? content = null,
        Func<Task>? duringRead = null)
        : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        public int ReadCount { get; private set; }
        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash,
            Stream content, long contentLength, DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public async Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
        {
            ReadCount++;
            if (duringRead is not null)
            {
                await duringRead();
            }
            return content;
        }
        public Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>A cache container whose blobs refuse every upload.</summary>
    private sealed class UnavailableCacheContainer : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) => new UnavailableCacheBlob();
    }

    private sealed class UnavailableCacheBlob : BlobClient
    {
        public override Task<Response<BlobContentInfo>> UploadAsync(
            Stream content,
            BlobUploadOptions options,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Response<BlobContentInfo>>(
                new RequestFailedException(503, "The blob store is unavailable."));
    }

    /// <summary>
    /// Writes every version. <paramref name="duringWrite"/> runs inside the
    /// request's write, between its record and confirm steps.
    /// </summary>
    private sealed class SuccessfulContentStore(Func<Task>? duringWrite = null) : IDocumentContentStore
    {
        private int writes;
        public int WriteCount => writes;
        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref writes);
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, null, null));
        }
        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref writes);
            if (duringWrite is not null)
            {
                await duringWrite();
            }
            return new DocumentContentWriteResult(DocumentContentWriteDisposition.Created, null, null);
        }
        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// A content store whose write for the request lets the Worker's
    /// reconciliation run to its end first, as a sweep past the inline-filing
    /// grace can while a slow write is still running. Each writer is answered
    /// with its own stored identities.
    /// </summary>
    private sealed class ReconcilingContentStore(
        IDbContextFactory<PegasusDbContext> factory,
        IIntakeArtifactStore artifacts) : IDocumentContentStore
    {
        internal const string ReconciledFileId = "reconciled-file";
        internal const string ReconciledVersionId = "reconciled-version";

        public PendingArtifactCustodyReconciliationResult? Reconciled { get; private set; }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, ReconciledFileId, ReconciledVersionId));

        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken)
        {
            Reconciled = await new ReconcilePendingArtifactCustody(factory, this, artifacts, PastInlineFilingGrace())
                .ExecuteAsync(10, cancellationToken);
            return new(DocumentContentWriteDisposition.Replay, "request-file", "request-version");
        }

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MemoryArtifactStore : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ReadOnlyMemory<byte>> values = new();
        private int storeCount;
        public int StoreCount => storeCount;
        private int stagedStoreCount;
        public int StagedStoreCount => stagedStoreCount;
        public bool RefuseVerification { get; init; }

        public Task<IntakeQuarantineArtifact> StoreStagedStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref stagedStoreCount);
            return StoreStreamAsync(content, contentLength, cancellationToken);
        }

        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref storeCount);
            var key = $"test/{contentHash}";
            values[key] = content;
            return Task.FromResult(key);
        }
        public async Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash,
            Stream content, long contentLength, DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var storageKey = await StoreAsync(contentHash, buffer.ToArray(), cancellationToken);
            return new(storageKey, contentHash, contentLength, firstSeenAtUtc,
                StagedArtifactDisposition.Pending, string.Empty);
        }
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult(values.TryGetValue(storageKey, out var content)
                ? (ReadOnlyMemory<byte>?)content
                : null);

        public async Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length != contentLength)
            {
                throw new InvalidDataException("Test artifact length mismatch.");
            }
            var value = buffer.ToArray();
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value));
            var key = await StoreAsync(hash, value, cancellationToken);
            return new IntakeQuarantineArtifact(key, hash, contentLength);
        }

        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken)
        {
            if (RefuseVerification || !values.TryGetValue(artifact.StorageKey, out var value)
                || value.Length != artifact.ContentLength
                || !string.Equals(
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value.Span)),
                    artifact.ContentHash,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Test artifact verification failed.");
            }
            return Task.CompletedTask;
        }

        public IntakeQuarantineArtifact? TryAdopt(string storageKey, string sha256, long contentLength) =>
            string.Equals(storageKey, $"test/{sha256.ToUpperInvariant()}", StringComparison.Ordinal)
                ? new IntakeQuarantineArtifact(storageKey, sha256.ToUpperInvariant(), contentLength)
                : null;
    }

    private sealed class BlockingReadStream(byte[] content) : Stream
    {
        private int position;
        private bool blocked;
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => content.LongLength;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!blocked)
            {
                blocked = true;
                ReadEntered.SetResult();
                await ReleaseRead.Task.WaitAsync(cancellationToken);
            }
            if (position >= content.Length)
                return 0;
            var count = Math.Min(buffer.Length, content.Length - position);
            content.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CallbackArtifactStore(Func<Task> onStore)
        : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        public int StoreCount { get; private set; }
        public async Task<string> StoreAsync(
            string contentHash, ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            StoreCount++;
            await onStore();
            return $"test/{contentHash}";
        }
        public async Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId,
            string contentHash, Stream content, long contentLength,
            DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var storageKey = await StoreAsync(contentHash, buffer.ToArray(), cancellationToken);
            return new(storageKey, contentHash, contentLength, firstSeenAtUtc,
                StagedArtifactDisposition.Pending, string.Empty);
        }
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public async Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length != contentLength)
            {
                throw new InvalidDataException("Test artifact length mismatch.");
            }
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer.ToArray()));
            await onStore();
            StoreCount++;
            return new IntakeQuarantineArtifact($"test/{hash}", hash, contentLength);
        }

        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class StaticBoxAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromResult("Bearer test-token");

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class NotFoundAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromException<string>(new HttpRequestException(
                "Synthetic authorization provider 404.", null, HttpStatusCode.NotFound));

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class TimedOutAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromException<string>(new TaskCanceledException("Synthetic provider timeout."));

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>
    /// A cache publisher that holds every publish until released, then reads
    /// the staged bytes it was handed, so a stream disposed too early fails it.
    /// </summary>
    private sealed class HeldCachePublisher : IDocumentContentCachePublisher
    {
        private readonly TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte[]> published = [];

        public Task FirstStarted => firstStarted.Task;

        public IReadOnlyList<byte[]> Published
        {
            get { lock (published) { return [.. published]; } }
        }

        public void Release() => release.TrySetResult();

        public async Task PublishAsync(
            DocumentContentCacheKey key, Stream content, string sha256, long contentLength,
            CancellationToken cancellationToken)
        {
            firstStarted.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            using var copy = new MemoryStream();
            content.Position = 0;
            await content.CopyToAsync(copy, cancellationToken);
            lock (published) { published.Add(copy.ToArray()); }
        }

        public Task PublishRetainedIntakeCopyAsync(
            DocumentContentCacheKey key, string storageKey, string sha256, long contentLength,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// The minimum Box surface holding custody uses: the holding folder's
    /// proof and upload, which answers with the file's SHA-1 when the upload
    /// asks for it as Box does, and for a name already in use the folder
    /// listing and the occupying file. Keeping it local to this
    /// regression makes the test exercise the real Box adapter rather than a
    /// replacement custody implementation. Every request is recorded, so a
    /// test can state exactly what custody asked Box for.
    /// </summary>
    private sealed class BrokenBody(Action onRead) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            onRead();
            throw new IOException("broken response body");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    internal sealed class HoldingBox
    {
        public const string RootId = "405543781910";
        public const string HoldingFolderId = "holding-folder";
        public const string ParentFolderId = "holding-parent";
        public const string CaseFolderId = "case-folder";
        private readonly ConcurrentDictionary<string, (string Name, byte[] Bytes)> files = [];
        private int uploadCount;
        public int UploadCount => Volatile.Read(ref uploadCount);
        public bool LoseFirstUploadReply { get; set; }
        public string? LostUploadName { get; private set; }
        public string[] StoredNames => files.Values.Select(file => file.Name).ToArray();
        public ConcurrentQueue<string> Requests { get; } = new();

        /// <summary>How many uploads Box answers 429 before it takes one.</summary>
        public int ThrottledUploads { get; set; }

        public HttpStatusCode? UploadFailureStatus { get; set; }

        public bool FileIdentityMissing { get; set; }

        /// <summary>Every upload finds its name already holding these same bytes: Box's 409.</summary>
        public bool NameAlreadyInUse { get; set; }

        /// <summary>The SHA-1 Box answers a created upload with is not that of the uploaded bytes.</summary>
        public bool ReportsAWrongSha1 { get; set; }

        /// <summary>Box answers a created upload without a SHA-1, whatever the upload asked for.</summary>
        public bool OmitsSha1 { get; set; }

        /// <summary>Box answers 404 to the holding folder's identity check.</summary>
        public bool FolderMissing { get; set; }
        public bool MissingAfterFailedUpload { get; set; }
        public bool BrokenMissingBody { get; set; }
        public int BrokenBodyReads;

        /// <summary>A non-404 response to the holding folder's identity check.</summary>
        public HttpStatusCode? FolderIdentityFailureStatus { get; set; }

        /// <summary>Box answers 404 to the holding folder's parent identity check.</summary>
        public bool ParentFolderMissing { get; set; }

        /// <summary>Box answers 404 to an ordinary Case folder proof.</summary>
        public bool CaseFolderMissing { get; set; }

        public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Get && path == $"/2.0/folders/{HoldingFolderId}")
            {
                if (FolderMissing || FolderIdentityFailureStatus is not null)
                {
                    var response = new HttpResponseMessage(FolderIdentityFailureStatus ?? HttpStatusCode.NotFound)
                    {
                        Content = BrokenMissingBody
                            ? new BrokenBody(() => Interlocked.Increment(ref BrokenBodyReads))
                            : new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                    response.Headers.Add("box-request-id", "holding-request");
                    return response;
                }

                return Json(new
                {
                    id = HoldingFolderId,
                    type = "folder",
                    parent = new { id = ParentFolderMissing ? ParentFolderId : RootId },
                    trashed_at = (string?)null
                });
            }

            if (request.Method == HttpMethod.Get && path == $"/2.0/folders/{ParentFolderId}")
            {
                if (ParentFolderMissing)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                }

                return Json(new
                {
                    id = ParentFolderId,
                    type = "folder",
                    parent = new { id = RootId },
                    trashed_at = (string?)null
                });
            }

            if (request.Method == HttpMethod.Get && path == $"/2.0/folders/{CaseFolderId}")
            {
                return CaseFolderMissing
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    }
                    : Json(new
                    {
                        id = CaseFolderId,
                        type = "folder",
                        parent = new { id = RootId },
                        trashed_at = (string?)null
                    });
            }

            if (request.Method == HttpMethod.Get && path == $"/2.0/folders/{HoldingFolderId}/items")
            {
                var entries = files.Select(file => new
                {
                    id = file.Key,
                    name = file.Value.Name,
                    type = "file",
                    file_version = new { id = VersionOf(file.Key) },
                    size = file.Value.Bytes.LongLength,
                    parent = new { id = HoldingFolderId }
                }).ToArray();
                return Json(new { total_count = entries.Length, entries });
            }

            if (request.Method == HttpMethod.Post && path == "/api/2.0/files/content")
            {
                if (ThrottledUploads > 0)
                {
                    ThrottledUploads--;
                    var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    throttled.Headers.RetryAfter =
                        new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                    return throttled;
                }
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                var attributes = multipart.First(part =>
                    string.Equals(part.Headers.ContentDisposition?.Name?.Trim('\"'), "attributes", StringComparison.Ordinal));
                using var attributesJson = JsonDocument.Parse(await attributes.ReadAsStringAsync());
                var file = multipart.First(part =>
                    string.Equals(part.Headers.ContentDisposition?.Name?.Trim('\"'), "file", StringComparison.Ordinal));
                var uploadNumber = Interlocked.Increment(ref uploadCount);
                var id = uploadNumber == 1 ? "holding-file" : $"holding-file-{uploadNumber}";
                var uploaded = await file.ReadAsByteArrayAsync();
                if (MissingAfterFailedUpload)
                {
                    FolderMissing = true;
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                }
                if (UploadFailureStatus is { } failureStatus)
                {
                    return new HttpResponseMessage(failureStatus)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                }
                var name = attributesJson.RootElement.GetProperty("name").GetString()!;
                if (LoseFirstUploadReply && files.Values.Any(item => item.Name == name))
                {
                    return new(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { type = "error", status = 409, code = "item_name_in_use" }),
                            Encoding.UTF8, "application/json")
                    };
                }
                files[id] = (name, uploaded);
                if (LoseFirstUploadReply && uploadNumber == 1)
                {
                    LostUploadName = name;
                    throw new HttpRequestException("Synthetic lost upload response.");
                }
                if (NameAlreadyInUse)
                {
                    return new(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { type = "error", status = 409, code = "item_name_in_use" }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                var created = new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["type"] = "file",
                    ["file_version"] = new { id = VersionOf(id) },
                    ["parent"] = new { id = HoldingFolderId }
                };
                // Box answers with the fields the upload names, and no others.
                if (AsksFor(request, "sha1") && !OmitsSha1)
                {
                    created["sha1"] = ReportsAWrongSha1 ? new string('0', 40) : Sha1Of(uploaded);
                }
                return Json(new { entries = new[] { created } });
            }

            foreach (var (id, stored) in files)
            {
                if (request.Method == HttpMethod.Get && path == $"/2.0/files/{id}")
                {
                    if (FileIdentityMissing)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound)
                        {
                            Content = new StringContent("{}", Encoding.UTF8, "application/json")
                        };
                    }
                    return Json(new
                    {
                        id,
                        type = "file",
                        parent = new { id = HoldingFolderId },
                        trashed_at = (string?)null
                    });
                }

                if (request.Method == HttpMethod.Get && path == $"/2.0/files/{id}/content")
                {
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(stored.Bytes) };
                }
            }

            throw new InvalidOperationException($"Unexpected Box request: {request.Method} {request.RequestUri}");
        }

        private static string VersionOf(string fileId) => fileId.Replace("file", "version", StringComparison.Ordinal);

        /// <summary>Whether the request's <c>fields</c> query names <paramref name="field"/>.</summary>
        private static bool AsksFor(HttpRequestMessage request, string field) =>
            request.RequestUri!.Query.TrimStart('?').Split('&')
                .Select(pair => pair.Split('=', 2))
                .Any(pair => pair is ["fields", var list]
                    && list.Split(',').Contains(field, StringComparer.Ordinal));

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Security",
            "CA5350:Do Not Use Weak Cryptographic Algorithms",
            Justification = "Box's file sha1 is SHA-1; the double computes what Box does.")]
        private static string Sha1Of(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }

    private sealed class HoldingBoxHandler(HoldingBox box) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => box.HandleAsync(request);
    }
}
