using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Transport;
using Pegasus.Worker;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AssociatedMailEvidenceIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReasonedReevaluationRepairsAnExistingFollowUpLinkButDoesNotRefileTheCaseOrigin(bool isCaseOrigin)
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, stagedReceiptId) = await LinkWithoutFilingAsync(services, caseId);
        await using (var before = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            Assert.False(await before.Set<CaseDocumentEntity>().AnyAsync(value => value.CaseId == caseId));
            Assert.False(await before.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
            Assert.True(await before.Set<IntakeSearchDocumentEntity>().AnyAsync(value =>
                value.IntakeReceiptId == receipt.Id && value.AttachmentFileName == "1_Images-V1.pdf"));
            if (isCaseOrigin)
            {
                await before.Cases.Where(value => value.Id == caseId).ExecuteUpdateAsync(update => update
                    .SetProperty(value => value.OriginIntakeReceiptId, receipt.Id));
            }
            else
            {
                // Re-evaluation can discover a photograph missing from the earlier extraction.
                var rediscovered = InstructionEvidenceImages.Select(receipt.AssetRecords)[0].Id;
                await before.IntakeAssets.Where(value => value.Id == rediscovered).ExecuteDeleteAsync();
            }
        }
        await services.GetRequiredService<IReevaluateIntake>().ExecuteAsync(new(
            receipt.Id, receipt.Version, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            $"repair-linked-evidence:{Guid.NewGuid():N}", "Recover retained photographs from the association-only route."), default);
        await DispatchAsync(services, stagedReceiptId);
        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await IntakeWebDriver.CreateProcessor(services).ExecuteAsync(stagedReceiptId, default));
        await using var after = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.True(await after.Set<IntakeSearchDocumentEntity>().AnyAsync(value =>
            value.IntakeReceiptId == receipt.Id && value.AttachmentFileName == "1_Images-V1.pdf"));
        if (isCaseOrigin)
        {
            Assert.False(await after.Set<CaseDocumentEntity>().AnyAsync(value => value.CaseId == caseId));
            Assert.False(await after.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        }
        else
        {
            await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
            Assert.True(await after.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        }
        Assert.Equal(1, await after.Cases.CountAsync());
    }

    /// <summary>
    /// Filing a linked message's photographs carries what staff made of each
    /// before the Case had it: its crop, rotation and tags. One
    /// tagged Third party arrives out of the report.
    /// </summary>
    [Fact]
    public async Task FilingALinkedMessageCarriesAPhotographsCropRotationAndTags()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, stagedReceiptId) = await LinkWithoutFilingAsync(services, caseId);
        var photographId = InstructionEvidenceImages.Select(receipt.AssetRecords)[0].Id;
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await services.GetRequiredService<ISavePreCaseImageCrop>().ExecuteAsync(
            new(photographId, 0, CaseAssetRotation.Clockwise90, new CaseAssetCrop(0.1m, 0.2m, 0.5m, 0.6m),
                staff, $"linked-crop:{Guid.NewGuid():N}"), default);
        await services.GetRequiredService<ITagPreCaseImage>().ExecuteAsync(
            new(photographId, ImageTagVocabulary.ThirdPartyId, true, staff, $"linked-tag:{Guid.NewGuid():N}"), default);

        await services.GetRequiredService<IReevaluateIntake>().ExecuteAsync(new(
            receipt.Id, receipt.Version, staff,
            $"file-linked-evidence:{Guid.NewGuid():N}", "File the linked message's evidence on its Case."), default);
        await DispatchAsync(services, stagedReceiptId);
        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await IntakeWebDriver.CreateProcessor(services).ExecuteAsync(stagedReceiptId, default));

        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var images = await db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .Where(value => value.CaseId == caseId && value.SemanticRole == DocumentSemanticRole.Image)
            .ToListAsync();
        Assert.Equal(4, images.Count);
        var prepared = Assert.Single(images, image => image.SourceOccurrenceIdentity == photographId.ToString("N"));
        Assert.False(prepared.InReport);
        Assert.Equal(90, prepared.RotationDegrees);
        Assert.Equal(0.1m, prepared.CropLeft);
        Assert.Equal(0.6m, prepared.CropHeight);
        var imageIds = images.Select(image => image.Id).ToArray();
        var tag = Assert.Single(await db.Set<DocumentOccurrenceTagEntity>().AsNoTracking()
            .Where(value => imageIds.Contains(value.OccurrenceId)).ToListAsync());
        Assert.Equal(prepared.Id, tag.OccurrenceId);
        Assert.Equal(ImageTagVocabulary.ThirdPartyId, tag.TagId);
        Assert.All(images.Where(image => image.Id != prepared.Id), image =>
        {
            Assert.True(image.InReport);
            Assert.Null(image.CropLeft);
        });
    }

    [Fact]
    public async Task PipelineReplayRecordsPendingFilesDuringALongCaseFolderHold()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, _) = await LinkWithoutFilingAsync(services, caseId);
        var database = await factory.DatabaseAsync;
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var hold = new EfCaseFolderHold(dbFactory, () => services.GetRequiredService<ICaseCustody>(),
            new FixedTestClock(now), NullLogger<EfCaseFolderHold>.Instance);
        Assert.True(await hold.HoldAsync(caseId, "case-root", default));
        var box = new CaseFolderBox();
        var store = BoxStore(box, hold);
        await using (var db = await database.CreateContextAsync())
        {
            var link = await db.IntakeManualAssociations.SingleAsync(item => item.IntakeReceiptId == receipt.Id);
            Assert.Equal(nameof(ActorKind.SystemWorker), link.ActorKind);
        }
        var replay = ReplayWithBox(services, store, new FixedTestClock(now));
        var result = await replay.ExecuteAsync(50);
        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.Filed);
        Assert.Equal(0, result.Failures);
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Pending);
        await using (var db = await database.CreateContextAsync())
        {
            Assert.False(await db.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receipt.Id
                && (item.EventType == "replay_failed" || item.EventType == "replay_exhausted")));
            var holdKey = EfCaseFolderHold.OperationKey(caseId);
            await db.ExternalWorkItems.Where(item => item.OperationKey == holdKey)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, "completed"));
            await db.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receipt.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.LinkedAtUtc, now.AddHours(-3)));
        }
        var expired = await services.GetRequiredService<ICaseFilingReplayStore>().ListDueAsync(
            null, now.AddHours(1), 50, default);
        Assert.DoesNotContain(expired, item => item.ReceiptId == receipt.Id);
        var reconcile = new ReconcilePendingArtifactCustody(dbFactory, store,
            services.GetRequiredService<IIntakeArtifactStore>(), new FixedTestClock(now.AddHours(3)), null, null, hold);
        var filed = await reconcile.ExecuteAsync(50, default);
        Assert.Equal(6, filed.Confirmed);
        Assert.Equal(0, filed.Failures);
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
    }

    [Fact]
    public async Task ConfirmedPipelineReplayOnAHeldCaseSpendsNoAttempt()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, _) = await LinkWithoutFilingAsync(services, caseId);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var box = new CaseFolderBox();
        Assert.Equal(1, (await ReplayWithBox(services, box).ExecuteAsync(50)).Filed);
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        var database = await factory.DatabaseAsync;
        await using (var db = await database.CreateContextAsync())
        {
            await db.IntakeMutationHistory.Where(item => item.IntakeReceiptId == receipt.Id
                && item.EventType == "intake_case_evidence_promotion_completed").ExecuteDeleteAsync();
        }
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var hold = new EfCaseFolderHold(dbFactory, () => services.GetRequiredService<ICaseCustody>(),
            new FixedTestClock(now), NullLogger<EfCaseFolderHold>.Instance);
        Assert.True(await hold.HoldAsync(caseId, "case-root", default));
        var store = BoxStore(box, hold);
        var before = box.Requests.Count;
        var candidate = Assert.Single(await services.GetRequiredService<ICaseFilingReplayStore>().ListDueAsync(
            null, now.AddHours(-2), 50, default), item => item.ReceiptId == receipt.Id);
        Assert.True(candidate.RecordedOccurrences > 0);
        Assert.Equal(0, candidate.PendingOccurrences);
        var result = await ReplayWithBox(services, store, new FixedTestClock(now)).ExecuteAsync(50);
        Assert.Equal(1, result.Candidates);
        Assert.Equal(0, result.Failures);
        Assert.Equal(before, box.Requests.Count);
        await using var verify = await database.CreateContextAsync();
        Assert.False(await verify.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receipt.Id
            && (item.EventType == "replay_failed" || item.EventType == "replay_exhausted")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchedAuditFollowUpFilesPdfAndFourPhotosAndPreservesOtherReadinessGates(
        bool instructionsComplete)
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, instructionsComplete: instructionsComplete, registered: true);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, default));

        Assert.Equal(caseId, receipt.CurrentCaseId);
        // No predicate matched, so the follow-up has no category: linked, it
        // is plain Case correspondence (operator, 27 October 2026).
        Assert.Null(receipt.MailClassificationDecision!.Category);
        Assert.Equal(CaseMatchOutcome.UniqueMatch, receipt.CaseMatchDecision!.Outcome);
        Assert.Equal(4, InstructionEvidenceImages.Select(receipt.AssetRecords).Count);
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var stored = await db.Cases.SingleAsync(value => value.Id == caseId);
        Assert.True(stored.ImagesComplete);
        Assert.Equal(instructionsComplete, stored.InstructionComplete);
        var workflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == caseId);
        Assert.Equal(instructionsComplete ? nameof(CaseLifecycleState.Review) : nameof(CaseLifecycleState.NotReady), workflow.State);
        Assert.Null(workflow.AssignedEngineerId);
        Assert.Single(await db.Cases.Where(value => value.Id == caseId).ToListAsync());
        Assert.False(await db.ImageIntakes.AnyAsync(value => value.OriginReceiptId == receiptId));
        Assert.Equal(4, await db.Set<DocumentOccurrenceEntity>().CountAsync(value => value.CaseId == caseId && value.SemanticRole == DocumentSemanticRole.Image));

        var identities = await db.Set<DocumentOccurrenceEntity>()
            .Where(value => value.CaseId == caseId).Select(value => value.Id).ToArrayAsync();
        var stagedId = await db.IntakeWorkItems.Where(value => value.ProcessedReceiptId == receiptId)
            .Select(value => value.StagedReceiptId).SingleAsync();
        var historyCount = await db.Set<CaseHistoryEntity>().CountAsync(value => value.CaseId == caseId);
        Assert.Equal(QueuedIntakeProcessingOutcome.NoOp,
            await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(stagedId, default));
        Assert.Equal(identities.Order(), (await db.Set<DocumentOccurrenceEntity>()
            .Where(value => value.CaseId == caseId).Select(value => value.Id).ToArrayAsync()).Order());
        Assert.Equal(historyCount, await db.Set<CaseHistoryEntity>().CountAsync(value => value.CaseId == caseId));
    }

    /// <summary>
    /// A Case's images are completed once (operator, 31 December 2026,
    /// #3163). A second follow-up's new photographs are filed and its receipt
    /// settles, but the Case gains no second images line and no new version,
    /// and readiness is not worked out: a Case returned to Not ready stays
    /// there, though nothing it needs is missing.
    /// </summary>
    [Fact]
    public async Task ASecondFollowUpsPhotographsCompleteNothingAgainOnceTheImagesAreComplete()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, registered: true);
        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, _) = await LinkWithoutFilingAsync(services, caseId, firstPhoto: 5);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.True(await db.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        Assert.Equal(1, await db.CaseWorkflows
            .Where(value => value.CaseId == caseId && value.State == nameof(CaseLifecycleState.Review))
            .ExecuteUpdateAsync(update => update
                .SetProperty(value => value.State, nameof(CaseLifecycleState.NotReady))));
        var caseVersion = await CaseVersionAsync(services, caseId);

        var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(services);
        Assert.Equal(new ReplayCaseFilingsResult(1, 1, 0, 0), await replay.ExecuteAsync(50));

        Assert.Equal(8, await (
            from occurrence in db.Set<DocumentOccurrenceEntity>()
            join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
            where occurrence.CaseId == caseId && occurrence.SemanticRole == DocumentSemanticRole.Image
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed
            select occurrence.Id).CountAsync());
        Assert.Equal(1, await db.CaseWorkflowEvents.CountAsync(value => value.CaseId == caseId
            && value.EventType == "case_images_completed_from_automatic_intake_evidence"));
        Assert.Equal(caseVersion, await CaseVersionAsync(services, caseId));
        Assert.Equal(nameof(CaseLifecycleState.NotReady), await db.CaseWorkflows
            .Where(value => value.CaseId == caseId).Select(value => value.State).SingleAsync());
        var completion = await db.IntakeMutationHistory.AsNoTracking().SingleAsync(value =>
            value.IntakeReceiptId == receipt.Id && value.EventType == "intake_case_evidence_promotion_completed");
        Assert.Equal("All planned retained receipt evidence has confirmed Case custody.", completion.Reason);
        Assert.Equal(caseVersion, completion.BeforeCaseVersion);
        Assert.Equal(caseVersion, completion.AfterCaseVersion);
    }

    [Fact]
    public async Task PendingCaseCustodyResumesWithoutDuplicatesAndOnlyThenClearsImages()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Pending);
        Guid[] originalIds;
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            Assert.False((await db.Cases.SingleAsync(value => value.Id == caseId)).ImagesComplete);
            originalIds = await db.Set<DocumentVersionEntity>()
                .Where(value => db.Set<CaseDocumentEntity>().Any(document => document.Id == value.DocumentId && document.CaseId == caseId))
                .Select(value => value.Id).ToArrayAsync();
            await db.Cases.Where(value => value.Id == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.CustodyRootRemoteId, "case-root"));
            // A completed intervening edit must trigger a fresh guard, not strand the old plan.
            await db.CaseWorkflows.Where(value => value.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.Version, value => value.Version + 1));
            await AgePastInlineFilingGraceAsync(db);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var reconciliation = await scope.ServiceProvider.GetRequiredService<ReconcilePendingArtifactCustody>()
            .ExecuteAsync(20, default);
        Assert.Equal(6, reconciliation.Confirmed);
        Assert.Equal(0, reconciliation.Failures);
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.True((await verify.Cases.SingleAsync(value => value.Id == caseId)).ImagesComplete);
        Assert.Equal(originalIds.Order(), (await verify.Set<DocumentVersionEntity>()
            .Where(value => originalIds.Contains(value.Id)).Select(value => value.Id).ToArrayAsync()).Order());

        // A later staff decision must not be overwritten by an old receipt replay.
        await verify.Cases.Where(value => value.Id == caseId)
            .ExecuteUpdateAsync(update => update.SetProperty(value => value.ImagesComplete, false));
        var stagedId = await verify.IntakeWorkItems.Where(value => value.ProcessedReceiptId == receiptId)
            .Select(value => value.StagedReceiptId).SingleAsync();
        await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(stagedId, default);
        Assert.False(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        Assert.Equal(6, await verify.Set<CaseDocumentEntity>().CountAsync(value => value.CaseId == caseId));
    }

    /// <summary>
    /// A file removed from the Case is nothing left to file (operator,
    /// 31 December 2026, #3145). Removed while it still waits for Box, it is
    /// not filed again and the replay records no failure; the receipt's
    /// filing completes on the files that are left, whose photographs
    /// complete the Case's images.
    /// </summary>
    [Fact]
    public async Task AFileRemovedWhileItWaitsForBoxIsNotFiledAgainAndTheRestCompletes()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Pending);
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var photograph = await db.Set<DocumentOccurrenceEntity>()
                .Where(value => value.CaseId == caseId && value.SemanticRole == DocumentSemanticRole.Image)
                .OrderBy(value => value.Ordinal)
                .Select(value => value.VersionId)
                .FirstAsync();
            await db.Set<DocumentVersionEntity>().Where(value => value.Id == photograph)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(value => value.IsLogicallyRemoved, true)
                    .SetProperty(value => value.IsCurrent, false));
            await db.Cases.Where(value => value.Id == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.CustodyRootRemoteId, "case-root"));
            await AgePastInlineFilingGraceAsync(db);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider);
        // Every planned file is recorded and Box still owes the ones that are
        // left their copies: the set is custody reconciliation's.
        Assert.Equal(new ReplayCaseFilingsResult(0, 0, 0, 0), await replay.ExecuteAsync(50));
        var reconciliation = await scope.ServiceProvider.GetRequiredService<ReconcilePendingArtifactCustody>()
            .ExecuteAsync(20, default);
        Assert.Equal(6, reconciliation.Confirmed);
        Assert.Equal(0, reconciliation.Failures);
        Assert.Equal(new ReplayCaseFilingsResult(0, 0, 0, 0), await replay.ExecuteAsync(50));

        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal("intake_case_evidence_promotion_completed",
            Assert.Single(await FilingOutcomeRowsAsync(verify, receiptId)));
        Assert.True(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
    }

    /// <summary>
    /// A file that Box never took and that is then removed from the Case does
    /// not keep its receipt open (operator, 31 December 2026, #3145): the
    /// replay completes the filing on the files that are left. Box taking the
    /// removed file later changes nothing and records no second completion.
    /// </summary>
    [Fact]
    public async Task AFileRemovedAfterItsUploadFailedDoesNotKeepTheReceiptOpen()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Pending);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var photograph = await (
            from occurrence in db.Set<DocumentOccurrenceEntity>()
            join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
            where occurrence.CaseId == caseId && occurrence.SemanticRole == DocumentSemanticRole.Image
            orderby occurrence.Ordinal
            select new { version.Id, version.PendingContentStorageKey }).FirstAsync();
        await db.Cases.Where(value => value.Id == caseId).ExecuteUpdateAsync(update => update
            .SetProperty(value => value.CustodyRootRemoteId, "case-root"));
        await AgePastInlineFilingGraceAsync(db);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var artifacts = new FailOneReadArtifactStore(
            services.GetRequiredService<IIntakeArtifactStore>(), photograph.PendingContentStorageKey!);
        ReconcilePendingArtifactCustody Reconciliation(DateTimeOffset at) => new(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            services.GetRequiredService<IDocumentContentStore>(), artifacts, new FixedTestClock(at));
        var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(services);
        var first = await Reconciliation(now).ExecuteAsync(20, default);
        Assert.Equal((5, 1), (first.Confirmed, first.Failures));
        // Still on the Case, the photograph is custody reconciliation's.
        Assert.Equal(new ReplayCaseFilingsResult(0, 0, 0, 0), await replay.ExecuteAsync(50));
        Assert.Empty(await FilingOutcomeRowsAsync(db, receiptId));

        await db.Set<DocumentVersionEntity>().Where(value => value.Id == photograph.Id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(value => value.IsLogicallyRemoved, true)
                .SetProperty(value => value.IsCurrent, false));
        Assert.Equal(new ReplayCaseFilingsResult(1, 1, 0, 0), await replay.ExecuteAsync(50));
        Assert.Equal("intake_case_evidence_promotion_completed",
            Assert.Single(await FilingOutcomeRowsAsync(db, receiptId)));
        Assert.True(await db.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        var caseVersion = await db.CaseWorkflows.Where(value => value.CaseId == caseId)
            .Select(value => value.Version).SingleAsync();

        // Box takes the removed file on a later sweep.
        var later = await Reconciliation(now.AddHours(1)).ExecuteAsync(20, default);
        Assert.Equal((1, 0), (later.Confirmed, later.Failures));
        Assert.Equal(new ReplayCaseFilingsResult(0, 0, 0, 0), await replay.ExecuteAsync(50));
        Assert.Single(await FilingOutcomeRowsAsync(db, receiptId));
        Assert.Equal(caseVersion, await db.CaseWorkflows.Where(value => value.CaseId == caseId)
            .Select(value => value.Version).SingleAsync());
    }

    /// <summary>
    /// A receipt whose every filed file was removed from the Case has nothing
    /// left to file (operator, 31 December 2026, #3145): the replay settles
    /// it in one pass, files nothing, records no failure and does not list
    /// it again. Thirteen receipts of production's CS26005-p stood like this.
    /// </summary>
    [Fact]
    public async Task AReceiptWhoseFiledFilesWereAllRemovedHasNothingLeftToFile()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Pending);
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            // Every file was removed, and Box has taken each one since.
            await db.Set<DocumentVersionEntity>()
                .Where(value => db.Set<CaseDocumentEntity>().Any(document =>
                    document.Id == value.DocumentId && document.CaseId == caseId))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(value => value.IsLogicallyRemoved, true)
                    .SetProperty(value => value.IsCurrent, false)
                    .SetProperty(value => value.CustodyStatus, DocumentCustodyStatus.Confirmed)
                    .SetProperty(value => value.PendingContentStorageKey, (string?)null));
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider);
        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 0, 0), await replay.ExecuteAsync(50));
        Assert.Equal(new ReplayCaseFilingsResult(0, 0, 0, 0), await replay.ExecuteAsync(50));

        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal("intake_case_evidence_promotion_completed",
            Assert.Single(await FilingOutcomeRowsAsync(verify, receiptId)));
        Assert.StartsWith(
            "Nothing was left to file",
            await verify.IntakeMutationHistory
                .Where(item => item.IntakeReceiptId == receiptId
                    && item.EventType == "intake_case_evidence_promotion_completed")
                .Select(item => item.Reason).SingleAsync(),
            StringComparison.Ordinal);
        Assert.False(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
    }

    /// <summary>A receipt's filing completion and replay failure rows, by event type.</summary>
    private static Task<string[]> FilingOutcomeRowsAsync(PegasusDbContext db, Guid receiptId) =>
        db.IntakeMutationHistory
            .Where(item => item.IntakeReceiptId == receiptId
                && (item.EventType == "intake_case_evidence_promotion_completed"
                    || item.EventType == "replay_failed"
                    || item.EventType == "replay_exhausted"))
            .OrderBy(item => item.EventType)
            .Select(item => item.EventType)
            .ToArrayAsync();

    /// <summary>
    /// Files that wait for Box follow the link they came by: an unlinked
    /// message's stay as they are, and those of a filing that began before the
    /// report was sent are filed and complete it (#3182).
    /// </summary>
    [Theory]
    [InlineData("unlink", false)]
    [InlineData("report-sent-state", true)]
    [InlineData("report-sent", true)]
    public async Task DelayedCustodyFollowsTheLinkAndFinishesAFilingTheReportOvertook(string change, bool finishes)
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Pending);
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var storedCase = await db.Cases.SingleAsync(value => value.Id == caseId);
            storedCase.CustodyRootRemoteId = "case-root";
            var workflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == caseId);
            switch (change)
            {
                case "unlink":
                    (await db.IntakeManualAssociations.SingleAsync(value => value.IntakeReceiptId == receiptId)).IsActive = false;
                    break;
                case "report-sent-state":
                    workflow.State = nameof(CaseLifecycleState.ReportSent);
                    break;
                case "report-sent":
                    AddSentEvidence(db, workflow);
                    break;
            }
            await db.SaveChangesAsync();
            await AgePastInlineFilingGraceAsync(db);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ReconcilePendingArtifactCustody>()
            .ExecuteAsync(20, default);
        Assert.Equal(finishes ? 6 : 0, result.Confirmed);
        await AssertFiledAsync(factory, caseId, finishes ? DocumentCustodyStatus.Confirmed : DocumentCustodyStatus.Pending);
        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal(finishes, (await verify.Cases.SingleAsync(value => value.Id == caseId)).ImagesComplete);
        Assert.Equal(finishes ? 1 : 0, (await FilingOutcomeRowsAsync(verify, receiptId)).Length);
    }

    /// <summary>
    /// The report is sent while Box takes the message's first file, between
    /// the link and the confirmation (#3182, BC26028-p's automatic reply). The
    /// same run confirms every file and completes the filing, and the Case
    /// stays Report sent.
    /// </summary>
    [Fact]
    public async Task AReportSentBetweenTheLinkAndTheConfirmationLeavesNoFileWaiting()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var box = new CaseFolderBox();
        box.OnUpload = async () =>
        {
            box.OnUpload = null;
            await SendReportAsync(factory, caseId);
        };
        var received = await ReceiveAndDispatchFollowUpAsync(services, $"sent-mid-filing:{Guid.NewGuid():N}");

        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, BoxPromotion(services, box))
                .ExecuteAsync(received.StagedReceiptId, default));

        Assert.Null(box.OnUpload);
        Assert.Equal(2, box.FileCount);
        Assert.Equal((2, 0), await CustodyCountsAsync(factory, caseId));
        var receiptId = Assert.IsType<Guid>(await WorkReceiptAsync(factory, received.StagedReceiptId));
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal("intake_case_evidence_promotion_completed",
            Assert.Single(await FilingOutcomeRowsAsync(db, receiptId)));
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), await db.CaseWorkflows
            .Where(value => value.CaseId == caseId).Select(value => value.State).SingleAsync());
    }

    /// <summary>
    /// An attempt Box refuses leaves the filing open, and the report is sent
    /// before the next one (#3182). The replay still lists it and files what
    /// is not recorded yet, custody reconciliation files the one left waiting,
    /// and the filing completes.
    /// </summary>
    [Fact]
    public async Task AFilingThatFailedBeforeTheReportWasSentIsRetriedAndCompletes()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, _) = await LinkWithoutFilingAsync(services, caseId);
        var box = new CaseFolderBox(firstUploadAccepted: false);
        var store = BoxStore(box);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var first = await ReplayWithBox(services, store, new FixedTestClock(now)).ExecuteAsync(50);
        Assert.Equal((1, 1), (first.Candidates, first.Failures));
        await SendReportAsync(factory, caseId);

        var second = await ReplayWithBox(services, store, new FixedTestClock(now.AddMinutes(1))).ExecuteAsync(50);
        Assert.Equal((1, 1, 0), (second.Candidates, second.Filed, second.Failures));
        var reconciled = await new ReconcilePendingArtifactCustody(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), store,
            services.GetRequiredService<IIntakeArtifactStore>(), new FixedTestClock(now.AddMinutes(3)))
            .ExecuteAsync(50, default);

        Assert.Equal((1, 0), (reconciled.Confirmed, reconciled.Failures));
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Collection(await FilingOutcomeRowsAsync(db, receipt.Id),
            row => Assert.Equal("intake_case_evidence_promotion_completed", row),
            row => Assert.Equal("replay_failed", row));
    }

    /// <summary>The report goes out: its Sent evidence is linked and the Case becomes Report sent.</summary>
    private static async Task SendReportAsync(IntakeWebApplicationFactory factory, Guid caseId)
    {
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var workflow = await db.CaseWorkflows.SingleAsync(value => value.CaseId == caseId);
        workflow.State = nameof(CaseLifecycleState.ReportSent);
        AddSentEvidence(db, workflow);
        await db.SaveChangesAsync();
    }

    private static void AddSentEvidence(PegasusDbContext db, CaseWorkflowEntity workflow)
    {
        workflow.ReportSentEvidence = new CaseReportSentEvidenceEntity
        {
            Id = Guid.NewGuid(), CaseId = workflow.CaseId, MailboxIdentity = "test-mailbox",
            SentFolderIdentity = "sent", ImmutableItemIdentity = "sent-item",
            InternetMessageIdentity = "sent@test.invalid", ConversationIdentity = "conversation",
            ReplyChainIdentity = "reply-chain", SourceOccurrenceIdentity = "sent-source",
            SourceSha256 = new string('A', 64), MimeSha256 = new string('B', 64),
            SentAtUtc = DateTimeOffset.UtcNow, DiscoveredAtUtc = DateTimeOffset.UtcNow,
            DiscoveredByKind = nameof(ActorKind.SystemWorker), DiscoveredBySubjectId = "test",
            RetentionOperationKey = "retained-sent-test", RetentionRequestHash = new string('C', 64)
        };
        db.Add(workflow.ReportSentEvidence);
    }

    [Theory]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.Review, true)]
    public async Task FilingPreReportEvidencePreservesTheExistingHoldAndEngineerWorkflow(
        CaseLifecycleState state, bool assigned)
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, instructionsComplete: false);
        Guid? engineerId = assigned ? Guid.NewGuid() : null;
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await db.CaseWorkflows.Where(value => value.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.State, state.ToString())
                .SetProperty(value => value.AssignedEngineerId, engineerId));
        }
        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        var workflow = await verify.CaseWorkflows.SingleAsync(value => value.CaseId == caseId);
        Assert.Equal(state.ToString(), workflow.State);
        Assert.Equal(engineerId, workflow.AssignedEngineerId);
        Assert.True(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        Assert.False(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.InstructionComplete).SingleAsync());
    }

    [Fact]
    public async Task CorruptParentPdfWithholdsReadinessEvenWhenEveryPhotographHasConfirmed()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        string storageKey;
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            storageKey = await db.Set<DocumentVersionEntity>()
                .Where(value => value.FileName == "1_Images-V1.pdf")
                .Select(value => value.PendingContentStorageKey!).SingleAsync();
            await db.Cases.Where(value => value.Id == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.CustodyRootRemoteId, "case-root"));
            await AgePastInlineFilingGraceAsync(db);
        }
        var path = Path.Combine(factory.ArtifactDirectory, storageKey.Replace('/', Path.DirectorySeparatorChar));
        var original = await File.ReadAllBytesAsync(path);
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await using var scope = factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<ReconcilePendingArtifactCustody>();
        var partial = await reconciler.ExecuteAsync(20, default);
        Assert.Equal(5, partial.Confirmed);
        Assert.Equal(1, partial.Failures);
        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal(4, await (from occurrence in verify.Set<DocumentOccurrenceEntity>()
                              join version in verify.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                              where occurrence.CaseId == caseId && occurrence.SemanticRole == DocumentSemanticRole.Image
                                  && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                              select version.Id).CountAsync());
        Assert.False(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        await File.WriteAllBytesAsync(path, original);
        // A failed attempt waits before the sweep offers the version again, so the
        // recorded failure is aged past its longest wait first.
        await verify.ActionHistory
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt"
                && value.Outcome == "Failed")
            .ExecuteUpdateAsync(update => update.SetProperty(
                value => value.OccurredAtUtc, DateTimeOffset.UtcNow.AddHours(-1)));
        var recovered = await reconciler.ExecuteAsync(20, default);
        Assert.Equal(1, recovered.Confirmed);
        Assert.True(await verify.Cases.Where(value => value.Id == caseId).Select(value => value.ImagesComplete).SingleAsync());
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
    }

    [Fact]
    public async Task AnAmbiguousClaimMatchDoesNotFilePhotographsToEitherCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        var first = await SeedCaseAsync(factory);
        var second = await SeedCaseAsync(factory, sequence: 10);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, default));
        Assert.Null(receipt.CurrentCaseId);
        Assert.Equal(CaseMatchOutcome.Ambiguous, receipt.CaseMatchDecision!.Outcome);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False(await db.Set<CaseDocumentEntity>().AnyAsync(value => value.CaseId == first || value.CaseId == second));
        Assert.False(await db.Cases.AnyAsync(value => (value.Id == first || value.Id == second) && value.ImagesComplete));
    }

    [Fact]
    public async Task ALinkedPdfContainingOnlyABannerCannotSatisfyImages()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp(includePhotos: false));
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, default));
        Assert.Equal(caseId, receipt.CurrentCaseId);
        Assert.Empty(InstructionEvidenceImages.Select(receipt.AssetRecords));
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False((await db.Cases.SingleAsync(value => value.Id == caseId)).ImagesComplete);
        Assert.False(await db.Set<DocumentOccurrenceEntity>().AnyAsync(value => value.CaseId == caseId && value.SemanticRole == DocumentSemanticRole.Image));
    }

    [Fact]
    public async Task AMatchedFollowUpWithoutPhotographsIsFiledOnTheCaseAndNotHeld()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp(includePhotos: false));
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var files = await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                           join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                           where occurrence.CaseId == caseId
                           select new
                           {
                               occurrence.SemanticRole,
                               occurrence.SourceOccurrenceIdentity,
                               version.FileName,
                               version.CustodyStatus
                           }).ToArrayAsync();
        Assert.Equal(2, files.Length);
        Assert.All(files, file => Assert.Equal(DocumentCustodyStatus.Confirmed, file.CustodyStatus));
        Assert.Single(files, file => file.FileName == "follow-up.eml" && file.SemanticRole == DocumentSemanticRole.OriginalSource);
        Assert.Single(files, file => file.FileName == "1_Images-V1.pdf" && file.SemanticRole == DocumentSemanticRole.Correspondence);
        Assert.False((await db.Cases.SingleAsync(value => value.Id == caseId)).ImagesComplete);

        // Filed on the Case, the receipt's files are read from the Case folder:
        // none of them is copied to the holding folder.
        var filedAssetIds = files.Select(file => file.SourceOccurrenceIdentity).ToHashSet(StringComparer.Ordinal);
        var filedAssets = (await db.IntakeAssets.Where(asset => asset.IntakeReceiptId == receiptId).ToListAsync())
            .Where(asset => filedAssetIds.Contains(asset.Id.ToString("N")))
            .ToArray();
        Assert.Equal(2, filedAssets.Length);
        Assert.All(filedAssets, asset =>
        {
            Assert.Equal("confirmed", asset.CustodyStatus);
            Assert.Equal("case-root", asset.BoxParentFolderId);
        });
    }

    /// <summary>
    /// A matched follow-up whose message carried a file the reader passed
    /// over: the follow-up is filed on its Case as any other, and the passed-
    /// over file is named once on the Case's history, in the reader's words.
    /// </summary>
    [Fact]
    public async Task ASecondMailWithFourHeldPhotosFilesItsCarrierAndOnlyOneDuplicateHistoryLine()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, FollowUp());
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services,
            FollowUp() with { FileName = "second.eml" });
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, default));
        Assert.Equal(caseId, receipt.CurrentCaseId);
        await scope.ServiceProvider.GetRequiredService<PromoteAssociatedIntakeCaseEvidence>().ExecuteAsync(receipt);

        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var filed = db.Set<DocumentOccurrenceEntity>().Where(row => row.CaseId == caseId);
        Assert.Equal(4, await filed.CountAsync(row => row.SemanticRole == DocumentSemanticRole.Image));
        Assert.Equal(2, await filed.CountAsync(row => row.SemanticRole == DocumentSemanticRole.OriginalSource));
        Assert.Equal(2, await filed.CountAsync(row => row.SemanticRole == DocumentSemanticRole.Correspondence));
        Assert.Equal(4, await db.Set<CaseImageFilingEntity>().CountAsync(row => row.CaseId == caseId && !row.OwnsHash));
        Assert.Single(await db.CaseWorkflowEvents.Where(row =>
            row.CaseId == caseId && row.EventType == CaseImageFiling.DuplicateEvent).ToListAsync());
        Assert.Single(await db.IntakeMutationHistory.Where(row => row.IntakeReceiptId == receiptId
            && row.EventType == "intake_case_evidence_promotion_completed").ToListAsync());
    }

    [Fact]
    public async Task AMatchedFollowUpNamesItsPassedOverFileOnTheCaseHistory()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        page.AddText("Your Ref: 48450/1", 10, new PdfPoint(36, 780), font);
        var email = IntakeTestEvidence.CreateEmail("follow-up-card.eml", "Please find the attached report.",
            subject: "Fw: (EREF10) RTA on 09/09/2031 : Mr Test Person (Our Ref: SCL/ND/48450/1)",
            attachments:
            [
                ("report.pdf", "application/pdf", builder.Build()),
                ("sender.vcf", "text/vcard", "BEGIN:VCARD"u8.ToArray())
            ]);

        await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, email);

        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var filed = await FiledRolesAsync(db, caseId);
        Assert.Equal(DocumentSemanticRole.OriginalSource, filed["follow-up-card.eml"]);
        Assert.Equal(DocumentSemanticRole.Correspondence, filed["report.pdf"]);
        Assert.False(filed.ContainsKey("sender.vcf"));
        var line = await db.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == caseId
                && item.EventType == PassedOverAttachments.HistoryEventType);
        Assert.Equal("sender.vcf was not kept: this file type is not read.", line.Reason);
    }

    /// <summary>
    /// A matched follow-up's message and its one attachment are filed on the
    /// Case by the promotion the intake processor runs, into Box through the
    /// store the Worker composes. Beside the uploads, the only Box call is one
    /// read that proves the Case folder for the whole batch: the name is not looked up first,
    /// nothing is walked afterwards, and no folder is listed.
    /// </summary>
    [Fact]
    public async Task FilingAMailAttachmentReadsTheCaseFolderOnceForTheBatchOfUploads()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var box = new CaseFolderBox();
        var promotion = BoxPromotion(services, box);
        var received = await ReceiveAndDispatchFollowUpAsync(services, $"box-filing:{Guid.NewGuid():N}");

        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, promotion)
                .ExecuteAsync(received.StagedReceiptId, default));

        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var filed = (await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                            join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                            where occurrence.CaseId == caseId
                            select new { version.FileName, version.CustodyStatus, version.BoxFileId })
                .ToArrayAsync())
            .OrderBy(file => file.FileName, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["1_Images-V1.pdf", "follow-up.eml"], filed.Select(file => file.FileName).ToArray());
        Assert.All(filed, file =>
        {
            Assert.Equal(DocumentCustodyStatus.Confirmed, file.CustodyStatus);
            Assert.StartsWith("file-", file.BoxFileId, StringComparison.Ordinal);
        });
        Assert.Equal(2, box.Requests.Count(request => request == CaseFolderBox.Upload));
        Assert.Equal(
            ["GET /2.0/folders/case-root"],
            box.Requests.Where(request => request != CaseFolderBox.Upload).ToArray());
    }

    /// <summary>
    /// A mailbox follow-up recorded for the main Case folder before that
    /// folder existed (and before any Box upload call began) files on the first
    /// reconciliation sweep once the folder exists, inside inline grace, and
    /// replays confirm without a second upload.
    /// </summary>
    [Fact]
    public async Task FilesOnFirstReadySweep()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var box = new CaseFolderBox();
        var boxStore = BoxStore(box);
        var promotion = BoxPromotion(services, boxStore);
        var received = await ReceiveAndDispatchFollowUpAsync(services, $"early-mail:{Guid.NewGuid():N}");

        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, promotion)
                .ExecuteAsync(received.StagedReceiptId, default));
        Assert.Equal(0, box.FileCount);

        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var versions = await (from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                                  join version in db.Set<DocumentVersionEntity>().AsNoTracking()
                                      on occurrence.VersionId equals version.Id
                                  where occurrence.CaseId == caseId
                                  select version)
                .ToArrayAsync();
            Assert.Equal(2, versions.Length);
            Assert.All(versions, version =>
            {
                Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
                Assert.True(version.CanFileBeforeInlineGrace);
            });

            await db.Cases.Where(value => value.Id == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(value => value.CustodyRootRemoteId, "case-root"));
        }

        var insideGrace = new FixedTestClock(
            services.GetRequiredService<TimeProvider>().GetUtcNow() + TimeSpan.FromSeconds(30));
        var reconciler = new ReconcilePendingArtifactCustody(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            boxStore,
            services.GetRequiredService<IIntakeArtifactStore>(),
            insideGrace);
        var reconciled = await reconciler.ExecuteAsync(20, default);
        Assert.Equal((2, 0, 0), (reconciled.Confirmed, reconciled.Retained, reconciled.Failures));
        Assert.Equal(2, box.Requests.Count(request => request == CaseFolderBox.Upload));

        // Confirmed replay (both pipeline replay, promotion replay, and another sweep inside grace) never uploads again.
        Assert.Equal(QueuedIntakeProcessingOutcome.NoOp,
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, promotion)
                .ExecuteAsync(received.StagedReceiptId, default));
        var evaluation = Assert.IsType<IntakeEvaluationRevision>(await services.GetRequiredService<IIntakeWorkStore>()
            .GetCompletedEvaluationAsync(received.StagedReceiptId, default));
        var receipt = Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(evaluation.ProcessedReceiptId, default));
        Assert.Equal(AutomaticCaseEvidencePromotionOutcome.NotApplicable,
            await promotion.ExecuteAsync(receipt, cancellationToken: default));
        var replaySweep = await reconciler.ExecuteAsync(20, default);
        Assert.Equal(0, replaySweep.Candidates);
        Assert.Equal(2, box.Requests.Count(request => request == CaseFolderBox.Upload));

        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        var confirmed = await (from occurrence in verify.Set<DocumentOccurrenceEntity>().AsNoTracking()
                               join version in verify.Set<DocumentVersionEntity>().AsNoTracking()
                                   on occurrence.VersionId equals version.Id
                               where occurrence.CaseId == caseId
                               select version)
            .ToArrayAsync();
        Assert.Equal(2, confirmed.Length);
        Assert.All(confirmed, version =>
        {
            Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
            Assert.False(version.CanFileBeforeInlineGrace);
            Assert.StartsWith("file-", version.BoxFileId, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// A matched follow-up is read back once when it is processed, after its
    /// association is written. The allocator is handed the receipt the processor
    /// holds, and declines a receipt that has its Case without a read of its own.
    /// </summary>
    [Fact]
    public async Task AMatchedFollowUpIsReadBackAtMostOnceWhenItIsProcessed()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var email = FollowUp(includePhotos: false);
        var received = await services.GetRequiredService<ReceiveIntake>().ExecuteAsync(
            new(email.FileName, email.MediaType, email.Content,
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
            $"receipt-reads:{Guid.NewGuid():N}", default);
        await DispatchAsync(services, received.StagedReceiptId);
        var receipts = new CountingReceiptQueries(services.GetRequiredService<IIntakeReceiptQueries>());

        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                    services,
                    receipts,
                    ActivatorUtilities.CreateInstance<AllocateIntake>(services, receipts))
                .ExecuteAsync(received.StagedReceiptId, default));

        Assert.True(
            receipts.GetCount <= 1,
            $"A matched follow-up was read back {receipts.GetCount} times; at most 1 is allowed.");
        var evaluation = Assert.IsType<IntakeEvaluationRevision>(await services.GetRequiredService<IIntakeWorkStore>()
            .GetCompletedEvaluationAsync(received.StagedReceiptId, default));
        Assert.Equal(caseId, Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(evaluation.ProcessedReceiptId, default)).CurrentCaseId);
    }

    /// <summary>
    /// Box answering the promotion's upload with a 503 is an outage, not an
    /// unexpected failure: the custody adapter names it, so the work item is
    /// scheduled to retry under the ordinary failure code, and the version the
    /// write left Pending stays for reconciliation.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ABoxHttpFailureDuringCasePromotionStillSchedulesARetryAndLeavesTheVersionPending(
        HttpStatusCode statusCode)
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var promotion = BoxPromotion(services, new CaseFolderBox(statusCode));
        var received = await ReceiveAndDispatchFollowUpAsync(services, $"box-outage:{Guid.NewGuid():N}");

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, promotion)
                .ExecuteAsync(received.StagedReceiptId, default));

        var work = Assert.IsType<IntakeWorkItem>(await IntakeWorkItemReads.FindAsync(
            services, received.StagedReceiptId));
        Assert.Equal(IntakeWorkState.RetryScheduled, work.State);
        Assert.Equal("intake_processing_failure", work.FailureCode);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var custody = await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                             join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                             where occurrence.CaseId == caseId
                             select version.CustodyStatus).ToArrayAsync();
        Assert.Equal(DocumentCustodyStatus.Pending, Assert.Single(custody));
    }

    /// <summary>
    /// An original report e-mailed separately to an Audit created without it
    /// (#901): the matched follow-up files the report and Pegasus recognises
    /// it, so the Audit has its original report and its cells, in the
    /// system's name, and a replay records nothing more.
    /// </summary>
    [Fact]
    public async Task AMatchedFollowUpCarryingOneRecognisedReportGivesTheAuditItsOriginalReport()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            factory.Services, ReportFollowUp(("connexus-report.pdf", ConnexusReport)));

        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var files = await FiledRolesAsync(db, caseId);
        Assert.Equal(DocumentSemanticRole.AuditReport, files["connexus-report.pdf"]);
        Assert.Equal(DocumentSemanticRole.OriginalSource, files["report-follow-up.eml"]);
        var assessor = await db.CaseAssessmentFields.SingleAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.OriginalReportAssessor);
        Assert.Equal("Connexus Vehicle Assessors", assessor.Value);
        var recorded = await db.CaseWorkflowEvents.SingleAsync(item =>
            item.CaseId == caseId && item.EventType == "original_report_recorded");
        Assert.Equal(nameof(ActorKind.SystemWorker), recorded.ActorKind);
        Assert.Equal("Original report: connexus-report.pdf", recorded.Reason);

        var stagedId = await db.IntakeWorkItems.Where(value => value.ProcessedReceiptId == receiptId)
            .Select(value => value.StagedReceiptId).SingleAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(stagedId, default);
        Assert.Equal(1, await db.CaseWorkflowEvents.CountAsync(item =>
            item.CaseId == caseId && item.EventType == "original_report_recorded"));
    }

    /// <summary>
    /// Two recognised reports in one e-mail mark neither (operator, 28
    /// September 2026): both are filed and staff choose with Mark as original
    /// report.
    /// </summary>
    [Fact]
    public async Task AMatchedFollowUpCarryingTwoRecognisedReportsMarksNeither()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await MailboxIntakeTestData.SubmitAndProcessAsync(
            factory.Services,
            ReportFollowUp(
                ("connexus-report.pdf", ConnexusReport),
                ("connexus-supplementary.pdf", ConnexusSupplementaryReport)));

        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var files = await FiledRolesAsync(db, caseId);
        Assert.Equal(DocumentSemanticRole.Correspondence, files["connexus-report.pdf"]);
        Assert.Equal(DocumentSemanticRole.Correspondence, files["connexus-supplementary.pdf"]);
        Assert.False(await db.CaseWorkflowEvents.AnyAsync(item =>
            item.CaseId == caseId && item.EventType == "original_report_recorded"));
    }

    /// <summary>
    /// A linked receipt replayed while a member of staff edits its Case files
    /// its evidence there without waiting for the editor, and the editor's
    /// lease stands (#1852).
    /// </summary>
    [Fact]
    public async Task AnEditedCaseReceivesItsLinkedEvidenceAndTheLeaseStands()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, stagedReceiptId) = await LinkWithoutFilingAsync(services, caseId);
        var holder = Guid.NewGuid().ToString();

        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await db.IntakeAssets.Where(value => value.IntakeReceiptId == receipt.Id).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.CustodyStatus, (string?)null)
                .SetProperty(value => value.BoxParentFolderId, (string?)null)
                .SetProperty(value => value.BoxFileId, (string?)null)
                .SetProperty(value => value.BoxVersionId, (string?)null));
            await db.CaseWorkflows.Where(value => value.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.EditLeaseHolder, holder)
                .SetProperty(value => value.EditLeaseHolderKind, nameof(ActorKind.Staff))
                .SetProperty(value => value.EditLeaseTokenHash, new string('A', 64))
                .SetProperty(value => value.EditLeaseExpiresAtUtc, DateTimeOffset.MaxValue));
        }

        Assert.Equal(
            QueuedIntakeProcessingOutcome.NoOp,
            await IntakeWebDriver.CreateProcessor(services).ExecuteAsync(stagedReceiptId, default));
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);

        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.True((await verify.Cases.SingleAsync(value => value.Id == caseId)).ImagesComplete);
        var lease = await verify.CaseWorkflows.AsNoTracking()
            .Where(value => value.CaseId == caseId)
            .Select(value => new { value.EditLeaseHolder, value.EditLeaseExpiresAtUtc })
            .SingleAsync();
        Assert.Equal(holder, lease.EditLeaseHolder);
        Assert.Equal(DateTimeOffset.MaxValue, lease.EditLeaseExpiresAtUtc);
    }

    /// <summary>
    /// T6 (#1499): a Case-filing replay that ends in
    /// <c>replay_exhausted</c> leaves the receipt's work item completed, so
    /// when a member of staff later unlinks the pipeline's association and
    /// links the receipt to the Case, the Worker's replay of the link files
    /// the evidence there.
    /// </summary>
    [Fact]
    public async Task AnExhaustedReplayKeepsTheWorkItemCompletedAndALaterStaffLinkStillFiles()
    {
        using var factory = new IntakeWebApplicationFactory();
        var caseId = await SeedCaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var (receipt, stagedReceiptId) = await LinkWithoutFilingAsync(services, caseId);

        // A fault that will not clear on retry exhausts the replay at once.
        var exhausting = new ReplayCaseFilings(
            services.GetRequiredService<ICaseFilingReplayStore>(),
            services.GetRequiredService<IIntakeReceiptQueries>(),
            new PromoteAssociatedIntakeCaseEvidence(
                services.GetRequiredService<IIntakeArtifactStore>(),
                services.GetRequiredService<ICaseArtifactCustody>(),
                new FaultingPromotionStore(new InvalidOperationException("The promotion plan cannot be read."))),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<IIntakeStoreClock>());
        Assert.NotEqual(0, (await exhausting.ExecuteAsync(20)).Exhausted);
        await using (var exhausted = await factory.Database.CreateContextAsync())
        {
            Assert.True(await exhausted.IntakeMutationHistory.AnyAsync(value => value.IntakeReceiptId == receipt.Id
                && value.CaseId == caseId
                && value.EventType == "replay_exhausted"));
            Assert.Equal("completed", await exhausted.IntakeWorkItems
                .Where(value => value.StagedReceiptId == stagedReceiptId)
                .Select(value => value.State)
                .SingleAsync());
            Assert.False(await exhausted.Set<CaseDocumentEntity>().AnyAsync(value => value.CaseId == caseId));
        }

        var actor = ActionActor.Staff(
            Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var leases = services.GetRequiredService<CaseEditLeases>();
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var unlinkLease = await leases.ClaimAsync(
            new(caseId, await CaseVersionAsync(services, caseId), actor, $"lease:{Guid.NewGuid():N}"), default);
        await services.GetRequiredService<IReverseIntakeLink>().ExecuteAsync(
            new(
                receipt.Id,
                caseId,
                Assert.IsType<IntakeReceipt>(await receipts.GetAsync(receipt.Id, default)).Version,
                unlinkLease.Version,
                unlinkLease.Token,
                actor,
                $"unlink:{Guid.NewGuid():N}",
                "Unlinked to link again."),
            default);
        var linkLease = await leases.ClaimAsync(
            new(caseId, await CaseVersionAsync(services, caseId), actor, $"lease:{Guid.NewGuid():N}"), default);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(
                receipt.Id,
                caseId,
                Assert.IsType<IntakeReceipt>(await receipts.GetAsync(receipt.Id, default)).Version,
                linkLease.Version,
                linkLease.Token,
                actor,
                $"link:{Guid.NewGuid():N}",
                "Linked to the Case by staff."),
            default);

        // The staff link ended its own lease. The link's hand-over to the
        // Worker: the replay of the receipt's completed work, which a failed
        // work item would have made a NoOp.
        await IntakeWebDriver.ReplayCompletedWorkAsync(services, receipt.Id);

        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Equal("completed", await verify.IntakeWorkItems
            .Where(value => value.StagedReceiptId == stagedReceiptId)
            .Select(value => value.State)
            .SingleAsync());
    }

    /// <summary>
    /// A receipt partly filed on Case A by a build before #2656, under the
    /// receipt's one plan key, and then linked by staff to Case B, files every
    /// file on B whichever way the filing reaches it: the replay sweep, a
    /// completed work item's redelivery, or its own queued retry, each
    /// writing to the same recording Box. B's six files are uploaded into its
    /// folder once; B has its own plan and completion; A's files, their stored
    /// identities and A's history are left as they were; a repeated delivery
    /// uploads nothing and keeps B's stored identities.
    /// </summary>
    [Theory]
    [InlineData("sweep")]
    [InlineData("completed-redelivery")]
    [InlineData("claimed-retry")]
    public async Task RelinkAfterRecordedPlanFilesEveryAssetOnNewCase(string delivery)
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var box = new CaseFolderBox();
        var relinked = await PartlyFiledThenRelinkedAsync(factory, box, completedWork: delivery != "claimed-retry");
        var caseAFiling = await CaseFilingStateAsync(factory, relinked.CaseA);

        await DeliverAsync(firstDelivery: true);
        await AssertFiledAsync(factory, relinked.CaseB, DocumentCustodyStatus.Confirmed);
        await AssertEachFileInBoxAsync(factory, box, relinked.CaseB);
        var caseBFiles = await CaseFilingStateAsync(factory, relinked.CaseB, withHistory: false);
        var uploads = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await DeliverAsync(firstDelivery: false);

        await AssertFiledAsync(factory, relinked.CaseB, DocumentCustodyStatus.Confirmed);
        Assert.Equal(uploads, box.Requests.Count(item => item == CaseFolderBox.Upload));
        Assert.Equal(PartlyFiledBoxFiles + 6, box.FileCount);
        Assert.Equal(caseBFiles, await CaseFilingStateAsync(factory, relinked.CaseB, withHistory: false));
        Assert.Equal(caseAFiling, await CaseFilingStateAsync(factory, relinked.CaseA));
        Assert.Equal(
            new[]
            {
                AutomaticCaseEvidencePromotionOperationKey.Plan(relinked.ReceiptId, relinked.CaseB),
                AutomaticCaseEvidencePromotionOperationKey.Completion(relinked.ReceiptId, relinked.CaseB)
            }.Order(StringComparer.Ordinal),
            (await PromotionKeysAsync(factory, relinked.ReceiptId, relinked.CaseB)).Order(StringComparer.Ordinal));

        async Task DeliverAsync(bool firstDelivery)
        {
            await using var scope = services.CreateAsyncScope();
            var scoped = scope.ServiceProvider;
            switch (delivery)
            {
                case "sweep":
                    Assert.Equal(firstDelivery ? 1 : 0, (await ReplayWithBox(scoped, box).ExecuteAsync(50)).Filed);
                    break;
                case "claimed-retry" when firstDelivery:
                    // The link made the waiting retry due; the dispatcher claims it.
                    await DispatchAsync(services, relinked.StagedReceiptId);
                    Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
                        await BoxProcessor(scoped, box).ExecuteAsync(relinked.StagedReceiptId, default));
                    break;
                default:
                    // The completed work item delivered again.
                    await BoxProcessor(scoped, box).ExecuteAsync(relinked.StagedReceiptId, default);
                    break;
            }
        }
    }

    /// <summary>
    /// The same re-linked receipt after Case B's replay was exhausted: the
    /// sweep no longer offers it, and redelivering its completed work uploads
    /// every file into B's Box folder once. The work item stays Completed, the
    /// exhaustion and the rest of the history stay, and a second redelivery
    /// uploads nothing and keeps B's stored identities.
    /// </summary>
    [Fact]
    public async Task ExhaustedRelinkFilesOnCompletedWorkRedelivery()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var box = new CaseFolderBox();
        var relinked = await PartlyFiledThenRelinkedAsync(factory, box, completedWork: true);
        var caseAFiling = await CaseFilingStateAsync(factory, relinked.CaseA);
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            // A fault that will not clear exhausts B's replay at once, a
            // minute after the link, as the refused attempts did before #2656.
            var exhausting = new ReplayCaseFilings(
                scoped.GetRequiredService<ICaseFilingReplayStore>(),
                scoped.GetRequiredService<IIntakeReceiptQueries>(),
                new PromoteAssociatedIntakeCaseEvidence(
                    scoped.GetRequiredService<IIntakeArtifactStore>(),
                    scoped.GetRequiredService<ICaseArtifactCustody>(),
                    new FaultingPromotionStore(new InvalidOperationException("The promotion plan cannot be read."))),
                new FixedTestClock(scoped.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1)),
                scoped.GetRequiredService<IIntakeStoreClock>());
            Assert.Equal(1, (await exhausting.ExecuteAsync(50)).Exhausted);
            Assert.Equal(0, (await ReplayWithBox(scoped, box).ExecuteAsync(50)).Candidates);
        }
        Guid[] historyBefore;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            historyBefore = await db.IntakeMutationHistory.AsNoTracking()
                .Where(item => item.IntakeReceiptId == relinked.ReceiptId)
                .Select(item => item.Id)
                .ToArrayAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            await BoxProcessor(scope.ServiceProvider, box).ExecuteAsync(relinked.StagedReceiptId, default);
        }
        await AssertFiledAsync(factory, relinked.CaseB, DocumentCustodyStatus.Confirmed);
        await AssertEachFileInBoxAsync(factory, box, relinked.CaseB);
        var caseBFiles = await CaseFilingStateAsync(factory, relinked.CaseB, withHistory: false);
        var uploads = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await using (var scope = services.CreateAsyncScope())
        {
            await BoxProcessor(scope.ServiceProvider, box).ExecuteAsync(relinked.StagedReceiptId, default);
        }

        await AssertFiledAsync(factory, relinked.CaseB, DocumentCustodyStatus.Confirmed);
        Assert.Equal(uploads, box.Requests.Count(item => item == CaseFolderBox.Upload));
        Assert.Equal(PartlyFiledBoxFiles + 6, box.FileCount);
        Assert.Equal(caseBFiles, await CaseFilingStateAsync(factory, relinked.CaseB, withHistory: false));
        Assert.Equal(caseAFiling, await CaseFilingStateAsync(factory, relinked.CaseA));
        Assert.Equal(2, (await PromotionKeysAsync(factory, relinked.ReceiptId, relinked.CaseB)).Length);
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Equal("completed", await verify.IntakeWorkItems
            .Where(value => value.StagedReceiptId == relinked.StagedReceiptId)
            .Select(value => value.State)
            .SingleAsync());
        Assert.True(await verify.IntakeMutationHistory.AnyAsync(value => value.IntakeReceiptId == relinked.ReceiptId
            && value.CaseId == relinked.CaseB
            && value.EventType == "replay_exhausted"));
        var historyAfter = await verify.IntakeMutationHistory.AsNoTracking()
            .Where(value => value.IntakeReceiptId == relinked.ReceiptId)
            .Select(value => value.Id)
            .ToArrayAsync();
        Assert.All(historyBefore, id => Assert.Contains(id, historyAfter));
    }

    /// <summary>
    /// Terminally failed mail that a build before #2656 had planned and
    /// completed on the Case as ordinary filing, under the receipt's one keys,
    /// and that staff then link to the same Case. With no plan yet for the
    /// current link, reconciliation keeps its pending file and does not fall
    /// back to the ordinary plan; once the link's plan exists and its content
    /// is proved, it completes under its own versioned key; a later link
    /// whose content cannot be proved records no completion, the ordinary one
    /// notwithstanding. The ordinary plan and completion stay throughout.
    /// </summary>
    [Fact]
    public async Task AnOrdinaryCompletionCannotCompleteATerminalLink()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var (receiptId, _) = await SeedTerminalMailAsync(factory);
        var caseId = await SeedCaseAsync(factory);
        await RecordPreChangeOrdinaryCompletionAsync(factory, receiptId, caseId);
        var box = new CaseFolderBox(firstUploadAccepted: false);
        var boxStore = BoxStore(box);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        // A first link leaves one file pending; the link after it has no plan yet.
        await LinkAsync(services, receiptId, caseId);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await ReplayWithBox(scope.ServiceProvider, boxStore, new FixedTestClock(now))
                .ExecuteAsync(50)).Failures);
        }
        Assert.Equal(1, (await CustodyCountsAsync(factory, caseId)).Pending);
        await UnlinkAsync(services, receiptId, caseId);
        await LinkAsync(services, receiptId, caseId);
        var proved = await AssociationVersionAsync(factory, receiptId);
        var uploads = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(0, (await Reconcile(scope.ServiceProvider, now.AddMinutes(3)).ExecuteAsync(50, default)).Confirmed);
        }
        Assert.Equal(uploads, box.Requests.Count(item => item == CaseFolderBox.Upload));
        Assert.Equal(1, (await CustodyCountsAsync(factory, caseId)).Pending);
        Assert.False(await HistoryKeyExistsAsync(
            factory, AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, proved)));

        // The link's own plan, its pending file filed, and its content proved.
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            Assert.Equal(1, (await ReplayWithBox(scoped, boxStore, new FixedTestClock(now.AddMinutes(4)))
                .ExecuteAsync(50)).Filed);
            Assert.Equal(1, (await Reconcile(scoped, now.AddMinutes(5)).ExecuteAsync(50, default)).Confirmed);
            Assert.Equal(1, (await ReplayWithBox(scoped, boxStore, new FixedTestClock(now.AddMinutes(6)))
                .ExecuteAsync(50)).Filed);
        }
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await AssertSingleOccurrenceSetAsync(factory, caseId);
        Assert.True(await HistoryKeyExistsAsync(
            factory, AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, proved)));

        // A later link whose content cannot be proved: its plan, no completion.
        box.OutsideRoot = true;
        await UnlinkAsync(services, receiptId, caseId);
        await LinkAsync(services, receiptId, caseId);
        var unproved = await AssociationVersionAsync(factory, receiptId);
        uploads = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await ReplayWithBox(scope.ServiceProvider, boxStore, new FixedTestClock(now.AddMinutes(7)))
                .ExecuteAsync(50)).Failures);
        }
        Assert.Equal(uploads, box.Requests.Count(item => item == CaseFolderBox.Upload));
        Assert.True(await HistoryKeyExistsAsync(
            factory, AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, unproved)));

        await using var verify = await factory.Database.CreateContextAsync();
        var completions = await verify.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId
                && item.EventType == "intake_case_evidence_promotion_completed")
            .Select(item => new { item.OperationKey, item.CaseId })
            .ToArrayAsync();
        Assert.Equal(
            new[]
            {
                AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, null),
                AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, proved)
            }.Order(StringComparer.Ordinal),
            completions.Select(item => item.OperationKey).Order(StringComparer.Ordinal));
        Assert.All(completions, item => Assert.Equal(caseId, item.CaseId));
        Assert.True(await HistoryKeyExistsAsync(factory, AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId)));

        ReconcilePendingArtifactCustody Reconcile(IServiceProvider scoped, DateTimeOffset at) => new(
            scoped.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), boxStore,
            scoped.GetRequiredService<IIntakeArtifactStore>(), new FixedTestClock(at));
    }

    /// <summary>
    /// The receipt's ordinary plan and completion as a build before #2656 and
    /// #2593 recorded them on the Case: under the receipt's one keys, for
    /// every retained file.
    /// </summary>
    private static async Task RecordPreChangeOrdinaryCompletionAsync(
        IntakeWebApplicationFactory factory, Guid receiptId, Guid caseId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var assetIds = await db.IntakeAssets.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId)
            .Select(item => item.Id)
            .OrderBy(item => item)
            .ToArrayAsync();
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        db.IntakeMutationHistory.Add(PreChangeRow(
            "intake_case_evidence_promotion_started", AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId),
            JsonSerializer.Serialize(new AutomaticCaseEvidencePromotionPlan(assetIds, true))));
        db.IntakeMutationHistory.Add(PreChangeRow(
            "intake_case_evidence_promotion_completed",
            AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, null), null));
        await db.SaveChangesAsync();

        IntakeMutationHistoryEntity PreChangeRow(string eventType, string operationKey, string? afterJson) => new()
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            EventType = eventType,
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "intake-processing",
            ActorRolesJson = "[]",
            Reason = "Automatic filing of retained receipt evidence on its uniquely associated Case.",
            OperationKey = operationKey,
            RequestFingerprint = new string('e', 64),
            OccurredAtUtc = now,
            AfterJson = afterJson
        };
    }

    private static async Task<long> AssociationVersionAsync(IntakeWebApplicationFactory factory, Guid receiptId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        return await db.IntakeManualAssociations.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId)
            .Select(item => item.Version)
            .SingleAsync();
    }

    private static async Task<bool> HistoryKeyExistsAsync(IntakeWebApplicationFactory factory, string operationKey)
    {
        await using var db = await factory.Database.CreateContextAsync();
        return await db.IntakeMutationHistory.AsNoTracking().AnyAsync(item => item.OperationKey == operationKey);
    }

    /// <summary>
    /// A follow-up filed on Case A (sequence 9) as a build before #2656
    /// filed it: Box took two files and refused the third, which stays
    /// Pending, and the plan is under the receipt's one key. Staff then
    /// unlink it and link it to Case B (sequence 10, its own Box folder).
    /// With <paramref name="completedWork"/> its work item had completed and
    /// the replay sweep made the filing; otherwise its own queued processing
    /// did and its retry waits.
    /// </summary>
    private static async Task<RelinkedReceipt> PartlyFiledThenRelinkedAsync(
        IntakeWebApplicationFactory factory, CaseFolderBox box, bool completedWork)
    {
        var services = factory.Services;
        var caseA = await SeedCaseAsync(factory, sequence: 9);
        Guid receiptId;
        Guid stagedReceiptId;
        box.RefuseUploadsAfter = PartlyFiledBoxFiles;
        if (completedWork)
        {
            await using var scope = services.CreateAsyncScope();
            var linked = await LinkWithoutFilingAsync(scope.ServiceProvider, caseA);
            receiptId = linked.Receipt.Id;
            stagedReceiptId = linked.StagedReceiptId;
            Assert.Equal(1, (await ReplayWithBox(scope.ServiceProvider, box).ExecuteAsync(50)).Failures);
        }
        else
        {
            var email = FollowUp();
            var received = await ReceiveIntakeAsync(services,
                new(email.FileName, email.MediaType, email.Content,
                    services.GetRequiredService<TimeProvider>().GetUtcNow(),
                    "system-worker:approved-inbox-poller",
                    new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
                $"relink-claimed:{Guid.NewGuid():N}");
            await DispatchAsync(services, received.StagedReceiptId);
            await using (var scope = services.CreateAsyncScope())
            {
                Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
                    await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                            scope.ServiceProvider, BoxPromotion(scope.ServiceProvider, box))
                        .ExecuteAsync(received.StagedReceiptId, default));
            }
            stagedReceiptId = received.StagedReceiptId;
            receiptId = (await WorkReceiptAsync(factory, stagedReceiptId))!.Value;
        }
        box.RefuseUploadsAfter = null;
        Assert.Equal((PartlyFiledBoxFiles, 1), await CustodyCountsAsync(factory, caseA));
        await RecordAsPreChangePlanAsync(factory, receiptId, caseA);

        var caseB = await SeedCaseAsync(factory, sequence: 10);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.Cases.Where(item => item.Id == caseB)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.CustodyRootRemoteId, "case-root-b"));
        }
        await UnlinkAsync(services, receiptId, caseA);
        await LinkAsync(services, receiptId, caseB);
        return new(receiptId, stagedReceiptId, caseA, caseB);
    }

    private sealed record RelinkedReceipt(Guid ReceiptId, Guid StagedReceiptId, Guid CaseA, Guid CaseB);

    /// <summary>The files Box took for Case A before it refused the third.</summary>
    private const int PartlyFiledBoxFiles = 2;

    /// <summary>Queued processing whose Case filing writes into the given Box.</summary>
    private static ProcessQueuedIntake BoxProcessor(IServiceProvider services, CaseFolderBox box) =>
        ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, BoxPromotion(services, box));

    /// <summary>
    /// Each of the Case's six files has its own Box file, and Box holds the
    /// Case's files beside the ones Case A kept.
    /// </summary>
    private static async Task AssertEachFileInBoxAsync(IntakeWebApplicationFactory factory, CaseFolderBox box, Guid caseId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var boxFileIds = await (from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                                join version in db.Set<DocumentVersionEntity>().AsNoTracking()
                                    on occurrence.VersionId equals version.Id
                                where occurrence.CaseId == caseId
                                select version.BoxFileId).ToArrayAsync();
        Assert.Equal(6, boxFileIds.Length);
        Assert.All(boxFileIds, id => Assert.False(string.IsNullOrWhiteSpace(id)));
        Assert.Equal(6, boxFileIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(PartlyFiledBoxFiles + 6, box.FileCount);
    }

    /// <summary>
    /// The receipt's filing plan written as a build before #2656 wrote it:
    /// under the receipt's one key, whatever its Case. The row is otherwise
    /// exactly as this build writes it, and an unfinished filing has no
    /// completion to move.
    /// </summary>
    private static async Task RecordAsPreChangePlanAsync(
        IntakeWebApplicationFactory factory, Guid receiptId, Guid caseId)
    {
        var planKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseId);
        var oldPlanKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId);
        await using var db = await factory.Database.CreateContextAsync();
        Assert.Equal(1, await db.IntakeMutationHistory.Where(item => item.OperationKey == planKey)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.OperationKey, oldPlanKey)));
        Assert.False(await db.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    private static async Task<(int Confirmed, int Pending)> CustodyCountsAsync(
        IntakeWebApplicationFactory factory, Guid caseId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var custody = await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                             join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                             where occurrence.CaseId == caseId
                             select version.CustodyStatus).ToArrayAsync();
        return (custody.Count(item => item == DocumentCustodyStatus.Confirmed),
            custody.Count(item => item == DocumentCustodyStatus.Pending));
    }

    /// <summary>
    /// A Case's files (occurrence, version, custody and stored identities)
    /// and, unless left out, its intake history rows, as comparable lines.
    /// </summary>
    private static async Task<string[]> CaseFilingStateAsync(
        IntakeWebApplicationFactory factory, Guid caseId, bool withHistory = true)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var files = await (from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                           join version in db.Set<DocumentVersionEntity>().AsNoTracking()
                               on occurrence.VersionId equals version.Id
                           where occurrence.CaseId == caseId
                           select new
                           {
                               occurrence.Id,
                               VersionId = version.Id,
                               version.CustodyStatus,
                               version.BoxFileId,
                               version.BoxVersionId,
                               version.PendingContentStorageKey
                           }).ToArrayAsync();
        var history = await db.IntakeMutationHistory.AsNoTracking()
            .Where(item => withHistory && item.CaseId == caseId)
            .Select(item => new { item.Id, item.OperationKey, item.EventType })
            .ToArrayAsync();
        return files
            .Select(file => $"file {file.Id:N} {file.VersionId:N} {file.CustodyStatus} {file.BoxFileId} {file.BoxVersionId} {file.PendingContentStorageKey}")
            .Concat(history.Select(row => $"history {row.Id:N} {row.OperationKey} {row.EventType}"))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The receipt's filing plan and completion keys on the Case.</summary>
    private static async Task<string[]> PromotionKeysAsync(IntakeWebApplicationFactory factory, Guid receiptId, Guid caseId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        return await db.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId
                && item.CaseId == caseId
                && (item.EventType == "intake_case_evidence_promotion_started"
                    || item.EventType == "intake_case_evidence_promotion_completed"))
            .Select(item => item.OperationKey)
            .ToArrayAsync();
    }

    /// <summary>
    /// A confirmed missing holding folder parks the receipt and keeps its
    /// staged bytes intact. The retained-mail MCP link un-parks it even when
    /// its queue wake fails; the durable dispatcher then files the material once.
    /// </summary>
    [Fact]
    public async Task MailLinkAfterMissingHoldingFolderPauseIsDispatchedAndFilesTheCaseOnce()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntakeWorkEnqueuer>();
                services.AddSingleton<IIntakeWorkEnqueuer, FailFirstIntakeWorkEnqueuer>();
            }));
        var services = mcpFactory.Services;
        var mailboxMessage = await ReceiveMailboxIntakeAsync(
            services, $"failed-hold:{Guid.NewGuid():N}");
        var received = mailboxMessage.Received;
        await DispatchAsync(services, received.StagedReceiptId);
        await using (var failedScope = services.CreateAsyncScope())
        {
            var failed = new MissingHoldingFolderHandover(
                failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            var processor = CreateProcessorWithCustody(failedScope.ServiceProvider, failed);
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
                await processor.ExecuteAsync(received.StagedReceiptId));
        }

        await using (var evidenceScope = services.CreateAsyncScope())
        {
            Assert.Null(await evidenceScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>()
                .GetCompletedEvaluationAsync(received.StagedReceiptId, default));
            var parkedStatus = await evidenceScope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>()
                .GetAsync(received.StagedReceiptId, CancellationToken.None);
            Assert.NotNull(parkedStatus);
            Assert.Null(parkedStatus.RetryDueAtUtc);
        }
        var parked = await WorkAsync(factory, received.StagedReceiptId);
        Assert.Equal("retry_scheduled", parked.State);
        Assert.Equal(HoldingFolderNotFoundException.FailureCode, parked.FailureCode);
        Assert.Equal(0, parked.AttemptCount);

        var receiptId = await WorkReceiptAsync(factory, received.StagedReceiptId)
            ?? throw new InvalidOperationException("The failed-hold fixture did not retain its receipt.");
        var retainedMessageId = mailboxMessage.RetainedMessageId;
        var caseId = await SeedCaseAsync(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await ReceiptVersionAsync(services, receiptId);
        using (var linked = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_mail_link_case", new
        {
            messageId = retainedMessageId,
            caseId,
            expectedIntakeVersion = version,
            expectedCaseVersion = await CaseVersionAsync(services, caseId),
            reason = "Linked in the integration fixture.",
            operationKey = $"mcp:link-after-hold:{Guid.NewGuid():N}"
        })))
        {
            var result = await ReadStructuredContentAsync(linked);
            Assert.Equal(caseId, result.GetProperty("summary").GetProperty("caseId").GetGuid());
        }

        Assert.Equal(services.GetRequiredService<TimeProvider>().GetUtcNow(),
            await DueAsync(factory, received.StagedReceiptId));
        Assert.Equal(1, await DispatchDueAsync(services));
        await using (var retryScope = services.CreateAsyncScope())
        {
            Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
                await IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider)
                    .ExecuteAsync(received.StagedReceiptId));
            Assert.Equal(QueuedIntakeProcessingOutcome.NoOp,
                await IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider)
                    .ExecuteAsync(received.StagedReceiptId));
        }

        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await AssertSingleOccurrenceSetAsync(factory, caseId);
    }

    [Theory]
    [InlineData("processing", "intake_processing_failure", false)]
    [InlineData("retry_scheduled", "intake_processing_failure", false)]
    [InlineData("retry_scheduled", null, false)]
    [InlineData("completed", null, true)]
    public async Task PoisonSettlementPreservesTerminalAndSettlesOrdinaryWork(
        string state, string? failureCode, bool completed)
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var received = await ReceiveUnmatchedMailAsync(services);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var originalDue = now.AddHours(1);
        var firstPoison = now.AddMinutes(2);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.State, state)
                    .SetProperty(item => item.FailureCode, failureCode)
                    .SetProperty(item => item.AttemptCount, 3)
                    .SetProperty(item => item.DueAtUtc, originalDue)
                    .SetProperty(item => item.LeaseToken, "fixture-lease")
                    .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)now.AddHours(2)));
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var store = scoped.GetRequiredService<IIntakeWorkStore>();
            foreach (var time in new[] { firstPoison, firstPoison.AddHours(1) })
            {
                var clock = new FixedTestClock(time);
                var poison = new UnifiedWorkPoisonFunction(
                    new ReconcilePoisonedQueueWork(new ReconcilePoisonedIntakeWork(store, clock), null!), null!, clock);
                await poison.RunAsync(UnifiedWorkQueueMessage.Format(UnifiedWorkQueueKind.Intake, received.StagedReceiptId), default);
            }
        }
        await using var verify = await factory.Database.CreateContextAsync();
        var work = await verify.IntakeWorkItems.AsNoTracking().SingleAsync(item => item.StagedReceiptId == received.StagedReceiptId);
        Assert.Equal(completed ? "completed" : "failed", work.State);
        Assert.Equal(completed ? failureCode : "queue_poisoned", work.FailureCode);
        Assert.Equal(completed ? originalDue : firstPoison, work.DueAtUtc);
        Assert.Equal(3, work.AttemptCount);
        Assert.Equal(completed ? "fixture-lease" : null, work.LeaseToken);
        Assert.Equal(completed ? now.AddHours(2) : null, work.LeaseExpiresAtUtc);
    }

    [Fact]
    public async Task PoisonSettlementOfAnUnknownReceiptKeepsItsExistingFailure()
    {
        using var factory = new IntakeWebApplicationFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        var poison = new UnifiedWorkPoisonFunction(new ReconcilePoisonedQueueWork(
            new ReconcilePoisonedIntakeWork(services.GetRequiredService<IIntakeWorkStore>(), clock), null!), null!, clock);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => poison.RunAsync(
            UnifiedWorkQueueMessage.Format(UnifiedWorkQueueKind.Intake, Guid.NewGuid()), default));
        Assert.Equal("The poisoned intake work message does not identify a staged receipt.", exception.Message);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task TerminallyFailedMailFilesAfterADeliberateLink(bool connector, bool lostWake, bool noWorkBinding)
    {
        using var factory = new IntakeWebApplicationFactory();
        var enqueuer = new ControlledLinkEnqueuer();
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntakeWorkEnqueuer>();
                services.AddSingleton<IIntakeWorkEnqueuer>(enqueuer);
            }));
        var services = mcpFactory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"terminal-mail:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var failedScope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, custody)
                    .ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId)
            ?? throw new InvalidOperationException("The fixture did not retain its receipt.");
        if (noWorkBinding)
        {
            await using var db = await factory.Database.CreateContextAsync();
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ProcessedReceiptId, (Guid?)null));
        }
        var before = await WorkAsync(factory, mailbox.Received.StagedReceiptId);
        Assert.Equal("failed", before.State);
        Assert.Equal(5, before.AttemptCount);
        var caseId = await SeedCaseAsync(factory);
        int caseCount;
        int allocationCount;
        (Guid LineageId, int Year, int LastAllocatedSequence)[] sequences;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            caseCount = await db.Cases.CountAsync();
            allocationCount = await db.IntakeAllocationAttempts.CountAsync();
            sequences = (await db.CaseSequences.AsNoTracking()
                .OrderBy(item => item.SequenceLineageId).ThenBy(item => item.Year)
                .Select(item => new { item.SequenceLineageId, item.Year, item.LastAllocatedSequence }).ToArrayAsync())
                .Select(item => (item.SequenceLineageId, item.Year, item.LastAllocatedSequence)).ToArray();
        }
        enqueuer.Fail = lostWake;
        var callsBeforeLink = enqueuer.Calls;
        if (connector)
        {
            using var client = mcpFactory.CreateClient();
            var token = await RequestTokenAsync(client, AllScopes);
            using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_mail_link_case", new
            {
                messageId = mailbox.RetainedMessageId, caseId,
                expectedIntakeVersion = await ReceiptVersionAsync(services, receiptId),
                expectedCaseVersion = await CaseVersionAsync(services, caseId),
                reason = "Linked in the integration fixture.", operationKey = $"mcp:terminal-link:{Guid.NewGuid():N}"
            }));
            Assert.Equal(caseId, (await ReadStructuredContentAsync(response)).GetProperty("summary").GetProperty("caseId").GetGuid());
        }
        else
        {
            await using var scope = services.CreateAsyncScope();
            var scoped = scope.ServiceProvider;
            var actor = ActionActor.Staff(
                Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var lease = await scoped.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, await CaseVersionAsync(scoped, caseId), actor, $"lease:{Guid.NewGuid():N}"), default);
            var request = new LinkIntakeRequest(receiptId, caseId, await ReceiptVersionAsync(scoped, receiptId),
                lease.Version, lease.Token, actor, $"terminal-link:{Guid.NewGuid():N}", "Linked in the integration fixture.");
            var linker = scoped.GetRequiredService<ILinkIntake>();
            await linker.ExecuteAsync(request, default);
            await linker.ExecuteAsync(request, default);
            // The successful staff link ends its lease; a second act claims a fresh one.
            var freshLease = await scoped.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, await CaseVersionAsync(scoped, caseId), actor, $"lease:{Guid.NewGuid():N}"), default);
            var freshRequest = request with
            {
                ExpectedIntakeVersion = await ReceiptVersionAsync(scoped, receiptId),
                ExpectedCaseVersion = freshLease.Version,
                EditLeaseToken = freshLease.Token,
                OperationKey = $"terminal-link:{Guid.NewGuid():N}"
            };
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => linker.ExecuteAsync(freshRequest, default));
        }
        Assert.Equal(callsBeforeLink + (connector ? 1 : 2), enqueuer.Calls);

        await using var poisonCheck = await factory.Database.CreateContextAsync();
        var beforePoisonWork = await poisonCheck.IntakeWorkItems.AsNoTracking()
            .Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
            .Select(item => new { item.State, item.FailureCode, item.DueAtUtc, item.AttemptCount,
                item.LeaseToken, item.LeaseExpiresAtUtc, item.ProcessedReceiptId, item.CompletedAtUtc }).SingleAsync();
        var beforePoisonEvaluations = await poisonCheck.IntakeEvaluations.AsNoTracking()
            .Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId).OrderBy(item => item.Revision)
            .Select(item => new { item.Id, item.ProcessedReceiptId, item.Revision, item.EvaluatedAtUtc }).ToArrayAsync();
        var beforePoisonHistory = await poisonCheck.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId).OrderBy(item => item.OperationKey)
            .Select(item => new { item.OperationKey, item.EventType, item.Reason, item.AfterJson }).ToArrayAsync();
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var now = scoped.GetRequiredService<TimeProvider>().GetUtcNow();
            for (var minute = 1; minute <= 2; minute++)
            {
                var clock = new FixedTestClock(now.AddMinutes(minute));
                var poison = new UnifiedWorkPoisonFunction(
                    new ReconcilePoisonedQueueWork(new ReconcilePoisonedIntakeWork(
                        scoped.GetRequiredService<IIntakeWorkStore>(), clock), null!), null!, clock);
                await poison.RunAsync(
                    UnifiedWorkQueueMessage.Format(UnifiedWorkQueueKind.Intake, mailbox.Received.StagedReceiptId), default);
            }
        }
        Assert.Equal(before, await WorkAsync(factory, mailbox.Received.StagedReceiptId));
        var afterPoisonWork = await poisonCheck.IntakeWorkItems.AsNoTracking()
            .Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
            .Select(item => new { item.State, item.FailureCode, item.DueAtUtc, item.AttemptCount,
                item.LeaseToken, item.LeaseExpiresAtUtc, item.ProcessedReceiptId, item.CompletedAtUtc }).SingleAsync();
        var afterPoisonEvaluations = await poisonCheck.IntakeEvaluations.AsNoTracking()
            .Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId).OrderBy(item => item.Revision)
            .Select(item => new { item.Id, item.ProcessedReceiptId, item.Revision, item.EvaluatedAtUtc }).ToArrayAsync();
        Assert.Equal(beforePoisonWork, afterPoisonWork);
        Assert.Equal(beforePoisonEvaluations, afterPoisonEvaluations);
        var afterPoisonHistory = await poisonCheck.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId).OrderBy(item => item.OperationKey)
            .Select(item => new { item.OperationKey, item.EventType, item.Reason, item.AfterJson }).ToArrayAsync();
        Assert.Equal(beforePoisonHistory, afterPoisonHistory);

        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scoped);
            if (lostWake)
            {
                Assert.Equal(1, (await replay.ExecuteAsync(50)).Filed);
            }
            else
            {
                var worker = new UnifiedWorkFunction(
                    IntakeWebDriver.CreateProcessor(scoped), null!, null!, null!, null!,
                    scoped.GetRequiredService<TimeProvider>(), NullLogger<UnifiedWorkFunction>.Instance, replay);
                var message = UnifiedWorkQueueMessage.Format(UnifiedWorkQueueKind.Intake, mailbox.Received.StagedReceiptId);
                await worker.RunAsync(message, default);
                await worker.RunAsync(message, default);
            }
        }
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await AssertSingleOccurrenceSetAsync(factory, caseId);
        Assert.Equal(before, await WorkAsync(factory, mailbox.Received.StagedReceiptId));
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Equal(caseCount, await verify.Cases.CountAsync());
        Assert.Equal(allocationCount, await verify.IntakeAllocationAttempts.CountAsync());
        var afterSequences = (await verify.CaseSequences.AsNoTracking()
            .OrderBy(item => item.SequenceLineageId).ThenBy(item => item.Year)
            .Select(item => new { item.SequenceLineageId, item.Year, item.LastAllocatedSequence }).ToArrayAsync())
            .Select(item => (item.SequenceLineageId, item.Year, item.LastAllocatedSequence)).ToArray();
        Assert.Equal(sequences, afterSequences);
        Assert.Equal(1, await verify.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_linked"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("metadata")]
    public async Task AnUnreadableOrCorruptMiddleFileDoesNotPreventItsSiblingsFiling(string fault)
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"bad-evidence:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var failedScope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, custody)
                    .ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        Guid assetId;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            var asset = await db.IntakeAssets.SingleAsync(item =>
                item.IntakeReceiptId == receiptId && item.FileName == "1_Images-V1.pdf");
            assetId = asset.Id;
            if (fault == "corrupt")
            {
                asset.ContentHash = new string('0', 64);
            }
            else if (fault == "metadata")
            {
                asset.StorageKey = " ";
            }
            else
            {
                asset.StorageKey = $"fixture-missing/{Guid.NewGuid():N}";
            }
            await db.SaveChangesAsync();
        }
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(services, receiptId, caseId);
        await using (var scope = services.CreateAsyncScope())
        {
            var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider);
            var result = await replay.ExecuteAsync(50);
            Assert.Equal(1, result.Failures);
        }
        await using var verify = await factory.Database.CreateContextAsync();
        var occurrences = await verify.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId).ToArrayAsync();
        Assert.Equal(5, occurrences.Length);
        Assert.DoesNotContain(occurrences, item => item.SourceOccurrenceIdentity == assetId.ToString("N"));
        var failure = await verify.IntakeMutationHistory.SingleAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_file_failed");
        Assert.Equal(fault == "missing" ? "artifact_read_failure" : "artifact_integrity_failure", failure.Reason);
        Assert.False(await verify.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
        Assert.Equal("failed", (await WorkAsync(factory, mailbox.Received.StagedReceiptId)).State);
    }

    [Fact]
    public async Task ACorruptFileDoesNotSpendAnotherFilesRetry()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"mixed-failure:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(scope.ServiceProvider, custody).ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        string transientKey;
        Guid transientAssetId;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            var corrupt = await db.IntakeAssets.SingleAsync(item => item.IntakeReceiptId == receiptId
                && item.FileName == "1_Images-V1.pdf");
            corrupt.ContentHash = new string('0', 64);
            var transient = await db.IntakeAssets.Where(item => item.IntakeReceiptId == receiptId
                && item.MediaType == "image/jpeg").FirstAsync();
            transientAssetId = transient.Id;
            transientKey = transient.StorageKey;
            await db.SaveChangesAsync();
        }
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(services, receiptId, caseId);
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var artifacts = new FailOneReadArtifactStore(scoped.GetRequiredService<IIntakeArtifactStore>(), transientKey);
            var filer = new PromoteAssociatedIntakeCaseEvidence(artifacts,
                scoped.GetRequiredService<ICaseArtifactCustody>(), scoped.GetRequiredService<IAutomaticCaseEvidencePromotionStore>());
            var store = scoped.GetRequiredService<ICaseFilingReplayStore>();
            var receipts = scoped.GetRequiredService<IIntakeReceiptQueries>();
            var storeClock = scoped.GetRequiredService<IIntakeStoreClock>();
            var now = scoped.GetRequiredService<TimeProvider>().GetUtcNow();
            var first = new ReplayCaseFilings(store, receipts, filer, new FixedTestClock(now), storeClock);
            Assert.Equal(1, (await first.ExecuteAsync(50)).Failures);
            var second = new ReplayCaseFilings(store, receipts, filer, new FixedTestClock(now.AddMinutes(1)), storeClock);
            Assert.Equal(1, (await second.ExecuteAsync(50)).Failures);
        }
        await using var verify = await factory.Database.CreateContextAsync();
        var transientIdentity = transientAssetId.ToString("N");
        Assert.Single(await verify.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId
            && item.SourceOccurrenceIdentity == transientIdentity).ToArrayAsync());
        Assert.Equal(5, await verify.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseId));
        Assert.False(await verify.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    [Fact]
    public async Task AnInvalidUnselectedImagePlacementDoesNotBlockTheSelectedAttachment()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"duplicate-image:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(scope.ServiceProvider, custody).ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        Guid attachmentId;
        Guid duplicateId;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            var embedded = await db.IntakeAssets.Where(item => item.IntakeReceiptId == receiptId
                && item.MediaType == "image/jpeg").FirstAsync();
            // Receipt reads order by asset id. Make the invalid embedded
            // placement come first every time, independent of random ids.
            attachmentId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
            duplicateId = embedded.Id;
            Assert.True(duplicateId.CompareTo(attachmentId) < 0);
            db.IntakeAssets.Add(new IntakeAssetEntity
            {
                Id = attachmentId, IntakeReceiptId = receiptId, SourceLabel = "fixture attachment",
                FileName = "selected-photo.jpg", MediaType = embedded.MediaType,
                Kind = "attachment", Disposition = "attachment", ContentLength = embedded.ContentLength,
                ContentHash = embedded.ContentHash, StorageKey = embedded.StorageKey
            });
            embedded.StorageKey = " ";
            await db.SaveChangesAsync();
        }
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(services, receiptId, caseId);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider)
                .ExecuteAsync(50)).Filed);
        }
        await using var verify = await factory.Database.CreateContextAsync();
        var attachmentIdentity = attachmentId.ToString("N");
        var duplicateIdentity = duplicateId.ToString("N");
        Assert.Equal(1, await verify.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseId
            && item.SourceOccurrenceIdentity == attachmentIdentity));
        Assert.False(await verify.Set<DocumentOccurrenceEntity>().AnyAsync(item => item.CaseId == caseId
            && item.SourceOccurrenceIdentity == duplicateIdentity));
        Assert.True(await verify.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    [Fact]
    public async Task AFileDisappearingDuringItsSiblingUploadDoesNotUndoTheSibling()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory, includePhotos: false);
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(factory.Services, receiptId, caseId);
        var box = new CaseFolderBox { RemoveFirstOnSecondUpload = true };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var result = await ReplayWithBox(scope.ServiceProvider, box).ExecuteAsync(50);
            Assert.Equal(1, result.Failures);
        }
        await using var db = await factory.Database.CreateContextAsync();
        var files = await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                           join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                           where occurrence.CaseId == caseId
                           select new { occurrence.SourceOccurrenceIdentity, version.BoxFileId, version.CustodyStatus }).ToArrayAsync();
        Assert.Equal(2, files.Length);
        Assert.All(files, file => Assert.Equal(DocumentCustodyStatus.Confirmed, file.CustodyStatus));
        var missing = Assert.Single(files, item => item.BoxFileId == "file-1");
        Assert.Contains(files, item => item.BoxFileId == "file-2" && item.CustodyStatus == DocumentCustodyStatus.Confirmed);
        var failure = await db.IntakeMutationHistory.SingleAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_file_failed");
        Assert.Equal("artifact_read_failure", failure.Reason);
        using var payload = JsonDocument.Parse(failure.AfterJson!);
        Assert.Equal(Guid.ParseExact(missing.SourceOccurrenceIdentity, "N"), payload.RootElement.GetProperty("AssetId").GetGuid());
        Assert.False(await db.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    [Theory]
    [InlineData("trashed")]
    [InlineData("stream")]
    [InlineData("timeout")]
    public async Task AnUnreadableCopyDoesNotPreventALaterOriginalFromFiling(string fault)
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory, includePhotos: false);
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(factory.Services, receiptId, caseId);
        string laterKey;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            laterKey = await db.IntakeAssets.Where(item => item.IntakeReceiptId == receiptId
                && item.FileName == "1_Images-V1.pdf").Select(item => item.StorageKey).SingleAsync();
        }
        var box = new CaseFolderBox();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var artifacts = new FailOneReadArtifactStore(services.GetRequiredService<IIntakeArtifactStore>(), laterKey);
        var custody = new EfCaseArtifactCustody(services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            BoxStore(box), services.GetRequiredService<IIntakeQuarantineArtifactStore>(), new FixedTestClock(clock));
        var filer = new PromoteAssociatedIntakeCaseEvidence(artifacts, custody,
            services.GetRequiredService<IAutomaticCaseEvidencePromotionStore>());
        var store = services.GetRequiredService<ICaseFilingReplayStore>();
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var storeClock = services.GetRequiredService<IIntakeStoreClock>();
        Assert.Equal(1, (await new ReplayCaseFilings(store, receipts, filer, new FixedTestClock(clock), storeClock)
            .ExecuteAsync(50)).Failures);
        box.FirstFileTrashed = fault == "trashed";
        box.FirstFileStreamFault = fault == "stream";
        box.FirstFileTimeout = fault == "timeout";
        var second = await new ReplayCaseFilings(store, receipts, filer, new FixedTestClock(clock.AddMinutes(1)), storeClock)
            .ExecuteAsync(50);
        Assert.Equal(1, second.Failures);
        await using var verify = await factory.Database.CreateContextAsync();
        var filed = await (from occurrence in verify.Set<DocumentOccurrenceEntity>()
                           join version in verify.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                           where occurrence.CaseId == caseId
                           select new { occurrence.SourceOccurrenceIdentity, version.FileName, version.CustodyStatus }).ToArrayAsync();
        Assert.Single(filed, item => item.FileName == "1_Images-V1.pdf" && item.CustodyStatus == DocumentCustodyStatus.Confirmed);
        var firstIdentity = Assert.Single(filed, item => item.FileName == "follow-up.eml").SourceOccurrenceIdentity;
        var failures = await verify.IntakeMutationHistory.Where(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_file_failed").ToArrayAsync();
        var firstFailure = Assert.Single(failures, item => item.AfterJson!.Contains(Guid.ParseExact(firstIdentity, "N").ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(fault == "trashed" ? "artifact_integrity_failure" : "intake_processing_failure", firstFailure.Reason);
        Assert.False(await verify.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    /// <summary>
    /// A file removed from the Case is nothing left to file (operator,
    /// 31 December 2026, #3145): removed during the last proof, it is left
    /// out, the rest of the set completes on its own proofs and no failure
    /// is recorded.
    /// </summary>
    [Fact]
    public async Task AFileRemovedDuringTheLastProofIsLeftOutAndTheRestCompletes()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory, includePhotos: false);
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(factory.Services, receiptId, caseId);
        var box = new CaseFolderBox();
        var fired = 0;
        box.OnContentRead = async path =>
        {
            if (path == "/2.0/files/file-2/content" && Interlocked.Exchange(ref fired, 1) == 0)
            {
                await using var db = await factory.Database.CreateContextAsync();
                await db.Set<DocumentVersionEntity>().Where(item => item.BoxFileId == "file-1")
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.IsLogicallyRemoved, true));
            }
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var store = BoxStore(box);
        var first = await ReplayWithBox(services, store, new FixedTestClock(now)).ExecuteAsync(50);
        Assert.Equal(new ReplayCaseFilingsResult(1, 1, 0, 0), first);
        box.OnContentRead = null;
        var second = await ReplayWithBox(services, store, new FixedTestClock(now.AddMinutes(1))).ExecuteAsync(50);
        Assert.Equal(new ReplayCaseFilingsResult(0, 0, 0, 0), second);
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.True(await verify.Set<DocumentVersionEntity>().AnyAsync(item => item.BoxFileId == "file-2"
            && item.CustodyStatus == DocumentCustodyStatus.Confirmed));
        Assert.Equal("intake_case_evidence_promotion_completed",
            Assert.Single(await FilingOutcomeRowsAsync(verify, receiptId)));
    }

    [Fact]
    public async Task ConfirmedCopyProofsShareTheFourReadLimit()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory);
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(factory.Services, receiptId, caseId);
        var box = new CaseFolderBox();
        var boxStore = BoxStore(box);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        Assert.Equal(1, (await ReplayWithBox(services, boxStore, clock).ExecuteAsync(50)).Filed);
        await UnlinkAsync(factory.Services, receiptId, caseId);
        await LinkAsync(factory.Services, receiptId, caseId);
        var receipt = Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, default));
        string[] identities;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            identities = await db.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId)
                .Select(item => item.SourceOccurrenceIdentity).ToArrayAsync();
        }
        var assets = receipt.AssetRecords.Where(item => identities.Contains(item.Id.ToString("N"), StringComparer.Ordinal))
            .Take(5).ToArray();
        Assert.Equal(5, assets.Length);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fifthAtGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var parentActivity = new Activity("filing-proof-read-limit").SetIdFormat(ActivityIdFormat.W3C).Start();
        var gateArrivals = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DocumentReadTelemetry.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.TraceId == parentActivity.TraceId && activity.OperationName == "document.provider.gate"
                    && Interlocked.Increment(ref gateArrivals) == 5)
                {
                    fifthAtGate.TrySetResult();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        var active = 0;
        var peak = 0;
        var transportArrivals = 0;
        var fifthBeforeRelease = 0;
        var sync = new object();
        box.OnContentRead = async _ =>
        {
            if (Interlocked.Increment(ref transportArrivals) == 5 && !release.Task.IsCompleted)
            {
                Interlocked.Exchange(ref fifthBeforeRelease, 1);
            }
            var count = Interlocked.Increment(ref active);
            lock (sync) { peak = Math.Max(peak, count); }
            if (count == 4) { fourEntered.TrySetResult(); }
            try { await release.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { Interlocked.Decrement(ref active); }
        };
        var artifactStore = services.GetRequiredService<IIntakeArtifactStore>();
        var custody = new EfCaseArtifactCustody(services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            boxStore, services.GetRequiredService<IIntakeQuarantineArtifactStore>(), clock);
        var caseVersion = await CaseVersionAsync(services, caseId);
        var generation = receipt.ManualAssociationVersion!.Value;
        var tasks = assets.Select(async asset =>
        {
            var bytes = await artifactStore.ReadAsync(asset.StorageKey, default)
                ?? throw new FileNotFoundException();
            await using var content = new MemoryStream(bytes.ToArray(), writable: false);
            return await custody.RetainAsync(new CaseArtifactCustodyRequest(
                ActionActor.SystemWorker("intake-processing"), caseId, receiptId, asset.Id.ToString("N"),
                AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, asset.Id), asset.FileName,
                asset.MediaType, asset.ContentLength, asset.ContentHash, content,
                ExpectedCaseVersion: caseVersion, IsAutomaticIntakeEvidencePromotion: true,
                RetainedStorageKey: asset.StorageKey, ExpectedAssociationVersion: generation), default);
        }).ToArray();
        try
        {
            await fourEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await fifthAtGate.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(4, Volatile.Read(ref transportArrivals));
        }
        finally
        {
            release.TrySetResult();
        }
        var results = await Task.WhenAll(tasks);
        Assert.Equal(4, peak);
        Assert.Equal(5, transportArrivals);
        Assert.Equal(0, fifthBeforeRelease);
        Assert.All(results, result => Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition));
    }

    [Fact]
    public async Task AConfirmedCopyOutsideTheRootCannotCompleteANewLinkEvenAfterACachedRead()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory);
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(factory.Services, receiptId, caseId);
        var box = new CaseFolderBox();
        var boxStore = BoxStore(box);
        await using var scope = factory.Services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var clock = scoped.GetRequiredService<TimeProvider>();
        Assert.Equal(1, (await ReplayWithBox(scoped, boxStore, clock).ExecuteAsync(50)).Filed);
        ManagedDocumentContentAddress address;
        string hash;
        long length;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            var row = await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                             join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                             join document in db.Set<CaseDocumentEntity>() on version.DocumentId equals document.Id
                             join caseEntity in db.Cases on occurrence.CaseId equals caseEntity.Id
                             where occurrence.CaseId == caseId && version.BoxFileId == "file-1"
                             select new { occurrence, version, document, caseEntity }).SingleAsync();
            address = new(caseId, row.caseEntity.Reference, row.caseEntity.CustodyRootRemoteId,
                row.occurrence.Id, row.occurrence.Ordinal, row.document.Id, row.version.Id,
                row.version.Version, row.version.FileName, row.version.MediaType,
                row.version.BoxFileId, row.version.BoxVersionId);
            hash = row.version.Sha256;
            length = row.version.ContentLength;
        }
        await using (await boxStore.OpenReadVersionAsync(address, hash, length, default)) { }
        box.OutsideRoot = true;
        var uploads = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await UnlinkAsync(factory.Services, receiptId, caseId);
        await LinkAsync(factory.Services, receiptId, caseId);
        Assert.Equal(1, (await ReplayWithBox(scoped, boxStore, clock).ExecuteAsync(50)).Failures);
        Assert.Equal(uploads, box.Requests.Count(item => item == CaseFolderBox.Upload));
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Equal(1, await verify.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    [Fact]
    public async Task ATemporaryBoxReadFailureRetriesTheSameLinkWithoutDuplicateOccurrences()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory);
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(factory.Services, receiptId, caseId);
        var box = new CaseFolderBox();
        var boxStore = BoxStore(box);
        await using var scope = factory.Services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var now = scoped.GetRequiredService<TimeProvider>().GetUtcNow();
        Assert.Equal(1, (await ReplayWithBox(scoped, boxStore, new FixedTestClock(now)).ExecuteAsync(50)).Filed);
        await UnlinkAsync(factory.Services, receiptId, caseId);
        await LinkAsync(factory.Services, receiptId, caseId);
        box.FailNextContentReads(3);
        var first = await ReplayWithBox(scoped, boxStore, new FixedTestClock(now)).ExecuteAsync(50);
        Assert.Equal(1, first.Failures);
        Assert.Equal(0, first.Exhausted);
        await using (var before = await factory.Database.CreateContextAsync())
        {
            Assert.Equal(1, await before.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId
                && item.EventType == "intake_case_evidence_promotion_completed"));
        }
        var second = await ReplayWithBox(scoped, boxStore, new FixedTestClock(now.AddMinutes(1))).ExecuteAsync(50);
        Assert.Equal(1, second.Filed);
        await AssertSingleOccurrenceSetAsync(factory, caseId);
        Assert.Equal(6, box.FileCount);
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Equal(2, await verify.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task FailedMailPendingPhotographsResumeUnderANewLinkToTheSameCase(
        bool beforeReservations, bool withdrawSuccessor, bool arriveWhileUnlinked)
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _) = await SeedTerminalMailAsync(factory);
        var otherReceiptId = withdrawSuccessor ? (await SeedTerminalMailAsync(factory)).ReceiptId : Guid.Empty;
        var caseId = await SeedCaseAsync(factory, hasCustodyRoot: false);
        await LinkAsync(factory.Services, receiptId, caseId);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var box = new CaseFolderBox();
        await ReplayWithBox(services, box).ExecuteAsync(50);
        await using var db = await factory.Database.CreateContextAsync();
        var photos = db.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId
            && item.SemanticRole == DocumentSemanticRole.Image);
        var ids = await photos.Select(item => item.VersionId).ToArrayAsync();
        Assert.Equal(4, ids.Length);
        Assert.Equal(4, await db.Set<DocumentVersionEntity>().CountAsync(item => ids.Contains(item.Id)
            && item.CustodyStatus == DocumentCustodyStatus.Pending));
        if (beforeReservations)
        {
            // Simulate the database immediately after the additive migration.
            await db.Set<CaseImageFilingEntity>().Where(row => row.CaseId == caseId).ExecuteDeleteAsync();
        }
        if (withdrawSuccessor && !arriveWhileUnlinked)
        {
            // B's photographs are passed over for A's pending copies.
            await LinkAsync(factory.Services, otherReceiptId, caseId);
            await ReplayWithBox(services, box).ExecuteAsync(50);
            Assert.Equal(4, await photos.CountAsync());
        }
        await UnlinkAsync(factory.Services, receiptId, caseId);
        if (arriveWhileUnlinked)
        {
            // B can also arrive independently while A is away.
            await LinkAsync(factory.Services, otherReceiptId, caseId);
            await ReplayWithBox(services, box).ExecuteAsync(50);
        }
        if (withdrawSuccessor)
        {
            Assert.Equal(4, await photos.CountAsync(item => !ids.Contains(item.VersionId)));
        }
        await LinkAsync(factory.Services, receiptId, caseId);
        await ReplayWithBox(services, box).ExecuteAsync(50);
        if (withdrawSuccessor)
        {
            // A now defers to B. Removing B must hand the same four
            // versions back to A without recreating any occurrence.
            var claims = db.Set<CaseImageFilingEntity>().Where(row => row.CaseId == caseId
                && row.ReleasedAtUtc == null);
            Assert.Equal(4, await claims.CountAsync(row => !row.OwnsHash));
            await UnlinkAsync(factory.Services, otherReceiptId, caseId);
            Assert.Equal(4, await claims.CountAsync(row => row.OwnsHash && row.VersionId != null
                && ids.Contains(row.VersionId.Value)));
            Assert.Equal(8, await photos.CountAsync());
        }
        Assert.False(await db.Set<CaseImageFilingEntity>().AnyAsync(row => row.CaseId == caseId
            && row.ReleasedAtUtc == null && !row.OwnsHash));
        await db.Cases.Where(row => row.Id == caseId).ExecuteUpdateAsync(set =>
            set.SetProperty(row => row.CustodyRootRemoteId, "case-root"));
        await AgePastInlineFilingGraceAsync(db);
        var reconcile = new ReconcilePendingArtifactCustody(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), BoxStore(box),
            services.GetRequiredService<IIntakeArtifactStore>(), services.GetRequiredService<TimeProvider>());
        Assert.Equal(6, (await reconcile.ExecuteAsync(50, default)).Confirmed);
        if (withdrawSuccessor)
        {
            Assert.False(await db.Cases.AnyAsync(row => row.Id == caseId && row.ImagesComplete));
        }
        Assert.Equal(1, (await ReplayWithBox(services, box).ExecuteAsync(50)).Filed);
        Assert.Equal(4, await photos.CountAsync(item => ids.Contains(item.VersionId)));
        Assert.Equal(withdrawSuccessor ? 12 : 6,
            await db.Set<DocumentOccurrenceEntity>().CountAsync(value => value.CaseId == caseId));
        Assert.Equal(6, box.FileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingFirstLinkReturnsToTheSameCaseWithoutASecondOccurrence(bool boxAcceptedFirstUpload)
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"pending-link:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var failedScope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, custody)
                    .ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        var caseA = await SeedCaseAsync(factory, sequence: 9);
        var caseB = await SeedCaseAsync(factory, sequence: 10);
        var box = new CaseFolderBox(firstUploadAccepted: boxAcceptedFirstUpload);
        await LinkAsync(services, receiptId, caseA);
        await using (var scope = services.CreateAsyncScope())
        {
            var replay = ReplayWithBox(scope.ServiceProvider, box);
            Assert.Equal(1, (await replay.ExecuteAsync(50)).Failures);
        }
        await using (var db = await factory.Database.CreateContextAsync())
        {
            Assert.Equal(1, await db.Set<DocumentVersionEntity>()
                .CountAsync(item => item.CustodyStatus == DocumentCustodyStatus.Pending));
        }
        await UnlinkAsync(services, receiptId, caseA);
        await LinkAsync(services, receiptId, caseB);
        var uploadsBefore = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var clock = new FixedTestClock(scoped.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(3));
            var reconcile = new ReconcilePendingArtifactCustody(
                scoped.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), BoxStore(box),
                scoped.GetRequiredService<IIntakeArtifactStore>(), clock);
            Assert.Equal(0, (await reconcile.ExecuteAsync(50, default)).Confirmed);
        }
        Assert.Equal(uploadsBefore, box.Requests.Count(item => item == CaseFolderBox.Upload));

        await UnlinkAsync(services, receiptId, caseB);
        await LinkAsync(services, receiptId, caseA);
        await using (var scope = services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            Assert.Equal(1, (await ReplayWithBox(scoped, box).ExecuteAsync(50)).Filed);
            var clock = new FixedTestClock(scoped.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(3));
            var reconcile = new ReconcilePendingArtifactCustody(
                scoped.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), BoxStore(box),
                scoped.GetRequiredService<IIntakeArtifactStore>(), clock);
            Assert.Equal(1, (await reconcile.ExecuteAsync(50, default)).Confirmed);
            Assert.Equal(1, (await ReplayWithBox(scoped, box).ExecuteAsync(50)).Filed);
        }
        await AssertFiledAsync(factory, caseA, DocumentCustodyStatus.Confirmed);
        await AssertSingleOccurrenceSetAsync(factory, caseA);
        Assert.Equal(6, box.FileCount);
        Assert.Equal(boxAcceptedFirstUpload ? 1 : 0, box.Conflicts);
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Empty(await verify.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseB).ToArrayAsync());
    }

    [Fact]
    public async Task ALinkDuringTheFinalHeldAttemptSurvivesItsTerminalSettlement()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"held-terminal:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using var workerScope = services.CreateAsyncScope();
        var holding = new BlockingFailedHoldingHandover(workerScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
        var processing = CreateProcessorWithCustody(workerScope.ServiceProvider, holding)
            .ExecuteAsync(mailbox.Received.StagedReceiptId);
        await holding.HoldEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
            var caseId = await SeedCaseAsync(factory);
            await LinkAsync(services, receiptId, caseId);
            holding.Release.TrySetResult();
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed, await processing);
            var failedWork = await WorkAsync(factory, mailbox.Received.StagedReceiptId);
            await using (var scope = services.CreateAsyncScope())
            {
                var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider);
                Assert.Equal(1, (await replay.ExecuteAsync(50)).Filed);
            }
            await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
            Assert.Equal(failedWork, await WorkAsync(factory, mailbox.Received.StagedReceiptId));
        }
        finally
        {
            holding.Release.TrySetResult();
            if (!processing.IsCompleted)
            {
                await processing;
            }
        }
    }

    [Fact]
    public async Task AnEarlierActiveLinkDoesNotAuthorizeAutomaticReplayOfFailedWork()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"old-link:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var failedScope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, custody)
                    .ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(services, receiptId, caseId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            var history = await db.IntakeMutationHistory.SingleAsync(item =>
                item.IntakeReceiptId == receiptId && item.EventType == "intake_case_linked");
            using var snapshot = JsonDocument.Parse(history.AfterJson!);
            var oldSnapshot = System.Text.Json.Nodes.JsonNode.Parse(snapshot.RootElement.GetRawText())!.AsObject();
            oldSnapshot.Remove("TerminalFilingAuthorized");
            history.AfterJson = oldSnapshot.ToJsonString();
            await db.SaveChangesAsync();
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider);
            Assert.Equal(0, (await replay.ExecuteAsync(50)).Candidates);
            Assert.Equal(0, (await replay.ExecuteForStagedReceiptAsync(mailbox.Received.StagedReceiptId)).Candidates);
        }
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Empty(await verify.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId).ToArrayAsync());
    }

    [Fact]
    public async Task AFailedWorkItemWithDifferentStagedBytesCannotAuthorizeTheReceipt()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"different-hash:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var failedScope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, custody)
                    .ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ProcessedReceiptId, (Guid?)null));
            await db.IntakeStagedReceipts.Where(item => item.Id == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SourceHash, new string('0', 64)));
        }
        var caseId = await SeedCaseAsync(factory);
        await LinkAsync(services, receiptId, caseId);
        await using (var scope = services.CreateAsyncScope())
        {
            var replay = ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider);
            Assert.Equal(0, (await replay.ExecuteAsync(50)).Candidates);
            Assert.Equal(0, (await replay.ExecuteForStagedReceiptAsync(mailbox.Received.StagedReceiptId)).Candidates);
        }
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Empty(await verify.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId).ToArrayAsync());
    }

    [Fact]
    public async Task ReturningToAFileAlreadyConfirmedOnTheCaseReusesItsOccurrences()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"confirmed-relink:{Guid.NewGuid():N}");
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var failedScope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, custody)
                    .ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        var receiptId = (await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value;
        var caseA = await SeedCaseAsync(factory, sequence: 9);
        var caseB = await SeedCaseAsync(factory, sequence: 10);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.Cases.Where(item => item.Id == caseB)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.CustodyRootRemoteId, "case-root-b"));
        }
        var box = new CaseFolderBox();
        await LinkAsync(services, receiptId, caseA);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await ReplayWithBox(scope.ServiceProvider, box).ExecuteAsync(50)).Filed);
        }
        await AssertSingleOccurrenceSetAsync(factory, caseA);
        await UnlinkAsync(services, receiptId, caseA);
        await LinkAsync(services, receiptId, caseB);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await ReplayWithBox(scope.ServiceProvider, box).ExecuteAsync(50)).Filed);
        }
        await UnlinkAsync(services, receiptId, caseB);
        await LinkAsync(services, receiptId, caseA);
        var uploads = box.Requests.Count(item => item == CaseFolderBox.Upload);
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await ReplayWithBox(scope.ServiceProvider, box).ExecuteAsync(50)).Filed);
        }
        Assert.Equal(uploads, box.Requests.Count(item => item == CaseFolderBox.Upload));
        await AssertSingleOccurrenceSetAsync(factory, caseA);
        await using var verify = await factory.Database.CreateContextAsync();
        Assert.Equal(3, await verify.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId
            && item.EventType == "intake_case_evidence_promotion_completed"));
        Assert.Equal(6, await verify.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseB));
        var aFiles = await (from occurrence in verify.Set<DocumentOccurrenceEntity>()
                            join version in verify.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                            where occurrence.CaseId == caseA
                            select new { occurrence.SourceOccurrenceIdentity, version.BoxFileId, version.BoxVersionId }).ToArrayAsync();
        var assets = await verify.IntakeAssets.Where(item => item.IntakeReceiptId == receiptId).ToArrayAsync();
        foreach (var file in aFiles)
        {
            var asset = Assert.Single(assets, item => item.Id.ToString("N") == file.SourceOccurrenceIdentity);
            Assert.Equal(file.BoxFileId, asset.BoxFileId);
            Assert.Equal(file.BoxVersionId, asset.BoxVersionId);
            Assert.Equal("case-root", asset.BoxParentFolderId);
        }
    }

    /// <summary>
    /// The Worker holds the SQL work lease during a missing-folder hand-over.
    /// A separate request scope links the receipt before settlement; settlement
    /// observes the link and makes the Case-filing work due instead of parking it.
    /// </summary>
    [Fact]
    public async Task LinkCommittedDuringMissingFolderHoldIsDurablyDueAtSettlement()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var received = await ReceiveUnmatchedMailAsync(services);
        await DispatchAsync(services, received.StagedReceiptId);
        Guid receiptId;
        Task<QueuedIntakeProcessingOutcome> processing;
        await using (var workerScope = services.CreateAsyncScope())
        {
            var holding = new BlockingMissingHoldingFolderHandover(
                workerScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            var worker = CreateProcessorWithCustody(workerScope.ServiceProvider, holding);
            processing = worker.ExecuteAsync(received.StagedReceiptId);
            await holding.HoldEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            try
            {
                receiptId = (await WorkReceiptAsync(factory, received.StagedReceiptId))
                    ?? throw new InvalidOperationException("The processing attempt did not retain its receipt.");

                var caseId = await SeedCaseAsync(factory);
                await using (var linkScope = services.CreateAsyncScope())
                {
                    await LinkAsync(linkScope.ServiceProvider, receiptId, caseId);
                }

                holding.Release.TrySetResult();
                Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, await processing);
                Assert.Equal(services.GetRequiredService<TimeProvider>().GetUtcNow(),
                    await DueAsync(factory, received.StagedReceiptId));
                var linkedWork = await WorkAsync(factory, received.StagedReceiptId);
                Assert.Null(linkedWork.FailureCode);
                Assert.Equal(0, linkedWork.AttemptCount);
                Assert.Equal(1, await DispatchDueAsync(services));
                await using var retryScope = services.CreateAsyncScope();
                Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
                    await IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider)
                        .ExecuteAsync(received.StagedReceiptId));
                await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
                await AssertSingleOccurrenceSetAsync(factory, caseId);
            }
            finally
            {
                holding.Release.TrySetResult();
                if (!processing.IsCompleted)
                {
                    await processing;
                }
            }
        }
    }

    [Fact]
    public async Task ReevaluationOfParkedWorkWithANewCaseDestinationFilesTheCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var caseId = await SeedCaseAsync(factory);
        var source = ManualUploadSource(FollowUp(), $"reevaluate-parked-case:{Guid.NewGuid():N}");
        var received = await ReceiveIntakeAsync(services, source, $"reevaluate-parked-case:{Guid.NewGuid():N}");
        await DispatchAsync(services, received.StagedReceiptId);
        await using (var firstScope = services.CreateAsyncScope())
        {
            var missing = new MissingHoldingFolderHandover(
                firstScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
                await CreateProcessorWithCustody(firstScope.ServiceProvider, missing)
                    .ExecuteAsync(received.StagedReceiptId));
        }

        var receiptId = await WorkReceiptAsync(factory, received.StagedReceiptId)
            ?? throw new InvalidOperationException("The parked work did not retain its receipt.");
        await LinkAsync(services, receiptId, caseId);
        var receiptVersion = await ReceiptVersionAsync(services, receiptId);
        await using (var reevaluationRequestScope = services.CreateAsyncScope())
        {
            await reevaluationRequestScope.ServiceProvider.GetRequiredService<IReevaluateIntake>().ExecuteAsync(new(
                receiptId,
                receiptVersion,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                $"reevaluate-parked-case:{Guid.NewGuid():N}",
                "Re-evaluate the linked source under the current policy."),
                CancellationToken.None);
        }

        await DispatchAsync(services, received.StagedReceiptId);
        await using (var reevaluationScope = services.CreateAsyncScope())
        {
            Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
                await IntakeWebDriver.CreateProcessor(reevaluationScope.ServiceProvider)
                    .ExecuteAsync(received.StagedReceiptId));
        }

        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        Assert.Equal("completed", (await WorkAsync(factory, received.StagedReceiptId)).State);
    }

    /// <summary>
    /// Once an external link was observed at claim, a later unrelated filing
    /// failure keeps its ordinary attempt backoff instead of reusing the
    /// one-time link hand-off.
    /// </summary>
    [Fact]
    public async Task AnAlreadyObservedLinkKeepsTheNextRetryBackoff()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var received = await ReceiveUnmatchedMailAsync(services);
        await DispatchAsync(services, received.StagedReceiptId);
        await using (var failedScope = services.CreateAsyncScope())
        {
            var failed = new FailFirstHoldingHandover(
                failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, failed)
                    .ExecuteAsync(received.StagedReceiptId));
        }

        var receiptId = (await WorkReceiptAsync(factory, received.StagedReceiptId))!.Value;
        var caseId = await SeedCaseAsync(factory);
        await using (var linkScope = services.CreateAsyncScope())
        {
            await LinkAsync(linkScope.ServiceProvider, receiptId, caseId);
        }
        await DispatchAsync(services, received.StagedReceiptId);

        await using var retryScope = services.CreateAsyncScope();
        var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
            retryScope.ServiceProvider,
            BoxPromotion(retryScope.ServiceProvider, new CaseFolderBox(HttpStatusCode.ServiceUnavailable)));
        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
            await processor.ExecuteAsync(received.StagedReceiptId));

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var work = await WorkAsync(factory, received.StagedReceiptId);
        Assert.Equal("retry_scheduled", work.State);
        Assert.Equal(now.AddMinutes(2), work.DueAtUtc);
        Assert.Equal(2, work.AttemptCount);
        Assert.Equal("intake_processing_failure", work.FailureCode);
    }

    /// <summary>
    /// While the Worker is filing on the first Case, a separate scope unlinks
    /// and relinks the receipt to a second Case. The changed association version
    /// makes the retry due; the next Worker pass files only to the new target.
    /// </summary>
    [Fact]
    public async Task RelinkingDuringFilingMakesTheAttemptDueForTheNewCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var received = await ReceiveUnmatchedMailAsync(services);
        await DispatchAsync(services, received.StagedReceiptId);
        await using (var failedScope = services.CreateAsyncScope())
        {
            var failedHold = new FailFirstHoldingHandover(
                failedScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
                await CreateProcessorWithCustody(failedScope.ServiceProvider, failedHold)
                    .ExecuteAsync(received.StagedReceiptId));
        }

        var receiptId = (await WorkReceiptAsync(factory, received.StagedReceiptId))!.Value;
        var firstCaseId = await SeedCaseAsync(factory, sequence: 9);
        await using (var firstLinkScope = services.CreateAsyncScope())
        {
            await LinkAsync(firstLinkScope.ServiceProvider, receiptId, firstCaseId);
        }
        await DispatchAsync(services, received.StagedReceiptId);

        var blockingPromotion = new BlockingFailurePromotionStore(firstCaseId);
        Task<QueuedIntakeProcessingOutcome> processing;
        await using (var workerScope = services.CreateAsyncScope())
        {
            var promotion = new PromoteAssociatedIntakeCaseEvidence(
                workerScope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>(),
                workerScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                blockingPromotion);
            var worker = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                workerScope.ServiceProvider, promotion);
            processing = worker.ExecuteAsync(received.StagedReceiptId);
            await blockingPromotion.FilingEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            try
            {
                var secondCaseId = await SeedCaseAsync(factory, sequence: 10);
                await using (var linkScope = services.CreateAsyncScope())
                {
                    await UnlinkAsync(linkScope.ServiceProvider, receiptId, firstCaseId);
                    await LinkAsync(linkScope.ServiceProvider, receiptId, secondCaseId);
                }

                blockingPromotion.Release.TrySetResult();
                Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, await processing);
                Assert.Equal(services.GetRequiredService<TimeProvider>().GetUtcNow(),
                    await DueAsync(factory, received.StagedReceiptId));
                Assert.Equal(1, await DispatchDueAsync(services));

                await using var retryScope = services.CreateAsyncScope();
                Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
                    await IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider)
                        .ExecuteAsync(received.StagedReceiptId));
                await AssertFiledAsync(factory, secondCaseId, DocumentCustodyStatus.Confirmed);
                await using var db = await factory.Database.CreateContextAsync();
                Assert.Empty(await db.Set<DocumentOccurrenceEntity>()
                    .Where(value => value.CaseId == firstCaseId).ToListAsync());
                Assert.Equal(6, await db.Set<DocumentOccurrenceEntity>()
                    .CountAsync(value => value.CaseId == secondCaseId));
            }
            finally
            {
                blockingPromotion.Release.TrySetResult();
                if (!processing.IsCompleted)
                {
                    await processing;
                }
            }
        }
    }

    /// <summary>
    /// A processor's own staff-declared destination is not a new external
    /// hand-off; its unrelated transient filing failure keeps ordinary backoff.
    /// </summary>
    [Fact]
    public async Task WorkerDeclaredDestinationDoesNotShortenItsOwnRetryBackoff()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var caseId = await SeedCaseAsync(factory);
        var source = FollowUp(includePhotos: false);
        var received = await ReceiveIntakeAsync(services,
            new(source.FileName, source.MediaType, source.Content,
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                $"staff:{Guid.NewGuid():D}",
                new(IntakeSourceChannel.ManualUpload, $"declared-source:{Guid.NewGuid():N}"), caseId),
            $"declared-source:{Guid.NewGuid():N}");
        await DispatchAsync(services, received.StagedReceiptId);
        await using var scope = services.CreateAsyncScope();
        var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
            scope.ServiceProvider,
            BoxPromotion(scope.ServiceProvider, new CaseFolderBox(HttpStatusCode.ServiceUnavailable)));

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
            await processor.ExecuteAsync(received.StagedReceiptId));
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var work = await WorkAsync(factory, received.StagedReceiptId);
        Assert.Equal("retry_scheduled", work.State);
        Assert.Equal(now.AddSeconds(30), work.DueAtUtc);
        Assert.Equal("intake_processing_failure", work.FailureCode);
        Assert.NotNull(work.ProcessedReceiptId);
        Assert.Equal(1, work.AttemptCount);
        var processedReceiptId = work.ProcessedReceiptId.Value;
        await using var db = await factory.Database.CreateContextAsync();
        var association = await db.IntakeManualAssociations.SingleAsync(value => value.IntakeReceiptId == processedReceiptId);
        Assert.Equal($"declared-destination:{processedReceiptId:N}", association.LastOperationKey);
    }

    /// <summary>
    /// A held source-identity range keeps a receipt creator behind retry
    /// settlement when no receipt exists yet. Once released, either staff or
    /// MCP can link the direct receipt and the real Worker files it once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbsentReceiptSettlementSerializesCreationAndFilesForBothLinkEntrypoints(
        bool throughAutomation)
    {
        var gate = new SettlementWorkLockGate();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, commandInterceptor: gate);
        using var mcpFactory = throughAutomation ? WithAutomationMcp(factory) : null;
        var services = (mcpFactory ?? factory).Services;
        var immutableMessageId = $"settlement-source:{Guid.NewGuid():N}";
        var identity = throughAutomation
            ? MailboxExternalReceiptToken(immutableMessageId)
            : $"settlement-source:{Guid.NewGuid():N}";
        var sourceChannel = throughAutomation ? "mailbox" : "manual_upload";
        var mailboxMessage = throughAutomation
            ? await ReceiveMailboxIntakeAsync(services, immutableMessageId)
            : null;
        var source = mailboxMessage?.Source ?? ManualUploadSource(FollowUp(), identity);
        var received = mailboxMessage?.Received ?? await ReceiveIntakeAsync(
            services, source, $"settlement-stage:{Guid.NewGuid():N}");
        await DispatchAsync(services, received.StagedReceiptId);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var futureDue = now.AddHours(2);
        await using var workerScope = services.CreateAsyncScope();
        var workStore = workerScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        var attempt = Assert.IsType<IntakeWorkItem>(
            (await workStore.ClaimProcessingAsync(
                received.StagedReceiptId, now, TimeSpan.FromMinutes(5), default))?.WorkItem);
        Assert.Null(attempt.ProcessedReceiptId);
        Assert.Equal(0, attempt.ObservedLinkStamp);
        await using (var before = await factory.Database.CreateContextAsync())
        {
            Assert.False(await before.IntakeReceipts.AsNoTracking()
                .AnyAsync(item => item.SourceChannel == sourceChannel
                    && item.ExternalReceiptToken == identity));
            Assert.False(await before.IntakeEvaluations.AsNoTracking()
                .AnyAsync(item => item.StagedReceiptId == received.StagedReceiptId));
        }

        gate.Arm();
        var settlement = workStore.RetryProcessingAsync(
            attempt.Id,
            Assert.IsType<string>(attempt.LeaseToken),
            futureDue,
            "intake_processing_failure",
            false,
            attempt.ObservedLinkStamp,
            now,
            default);
        try
        {
            await gate.BeforeWorkLock.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using var contender = await factory.Database.CreateContextAsync();
            await contender.Database.OpenConnectionAsync();
            try
            {
                await contender.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 0");
                await using var transaction = await contender.Database.BeginTransactionAsync();
                try
                {
                    var blocked = await Assert.ThrowsAsync<SqlException>(async () =>
                        await contender.Database.SqlQuery<Guid>(
                                $"""
                                SELECT [Id] AS [Value]
                                FROM [IntakeReceipts] WITH (UPDLOCK, HOLDLOCK, INDEX([IX_IntakeReceipts_SourceChannel_ExternalReceiptToken]), FORCESEEK)
                                WHERE [SourceChannel] = {sourceChannel}
                                  AND [ExternalReceiptToken] = {identity}
                                """)
                            .ToListAsync());
                    Assert.Equal(1222, blocked.Number);
                }
                finally
                {
                    await transaction.RollbackAsync();
                }
            }
            finally
            {
                await contender.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT -1");
                await contender.Database.CloseConnectionAsync();
            }
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (!settlement.IsCompleted)
            {
                await settlement;
            }
        }

        await settlement;
        Assert.Equal(futureDue, await DueAsync(factory, received.StagedReceiptId));

        IntakeReceipt directReceipt;
        await using (var createScope = services.CreateAsyncScope())
        {
            directReceipt = await createScope.ServiceProvider.GetRequiredService<ProcessIntake>()
                .ExecuteAsync(source);
        }
        Assert.Null(await workStore.FindStagedReceiptIdForReceiptAsync(directReceipt.Id, default));
        Assert.Equal(received.StagedReceiptId,
            await workStore.FindStagedReceiptIdForLinkAsync(directReceipt.Id, default));
        await using (var beforeLink = await factory.Database.CreateContextAsync())
        {
            Assert.False(await beforeLink.IntakeEvaluations.AsNoTracking()
                .AnyAsync(item => item.StagedReceiptId == received.StagedReceiptId));
        }

        var caseId = await SeedCaseAsync(factory);
        if (throughAutomation)
        {
            using var client = mcpFactory!.CreateClient();
            var token = await RequestTokenAsync(client, AllScopes);
            var messageId = mailboxMessage!.RetainedMessageId;
            using var response = await PostMcpAsync(client, token,
                ToolCallPayload(1, "pegasus_mail_link_case", new
                {
                    messageId,
                    caseId,
                    expectedIntakeVersion = await ReceiptVersionAsync(services, directReceipt.Id),
                    expectedCaseVersion = await CaseVersionAsync(services, caseId),
                    reason = "Linked in the integration fixture.",
                    operationKey = $"mcp:link-created-after-settlement:{Guid.NewGuid():N}"
                }));
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(caseId, result.GetProperty("summary").GetProperty("caseId").GetGuid());
        }
        else
        {
            await using var linkScope = services.CreateAsyncScope();
            await LinkAsync(linkScope.ServiceProvider, directReceipt.Id, caseId);
        }

        Assert.Equal(services.GetRequiredService<TimeProvider>().GetUtcNow(),
            await DueAsync(factory, received.StagedReceiptId));
        Assert.Equal(1, await DispatchDueAsync(services));
        await using (var retryScope = services.CreateAsyncScope())
        {
            Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
                await IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider)
                    .ExecuteAsync(received.StagedReceiptId));
            Assert.Equal(QueuedIntakeProcessingOutcome.NoOp,
                await IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider)
                    .ExecuteAsync(received.StagedReceiptId));
        }
        await using (var completedScope = services.CreateAsyncScope())
        {
            Assert.NotNull(await completedScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>()
                .GetCompletedEvaluationAsync(received.StagedReceiptId, default));
        }
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await AssertSingleOccurrenceSetAsync(factory, caseId);
    }

    /// <summary>
    /// The link owns the association write while settlement attempts its
    /// association read. Settlement must observe the committed link and its
    /// retry must remain due through the first Worker filing pass.
    /// </summary>
    [Fact]
    public async Task ExistingReceiptLinkFirstSettlementObservesLinkAndFilesOnce()
    {
        var gate = new ExistingReceiptHandoffGate(linkFirst: true);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, commandInterceptor: gate);
        var services = factory.Services;
        var source = ManualUploadSource(FollowUp(), $"existing-link-first:{Guid.NewGuid():N}");
        var received = await ReceiveIntakeAsync(services,
            source, $"existing-link-first-stage:{Guid.NewGuid():N}");
        await DispatchAsync(services, received.StagedReceiptId);
        var receipt = await ProcessIntakeAsync(services, source);
        var caseId = await SeedCaseAsync(factory);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var futureDue = now.AddHours(2);
        await using var workerScope = services.CreateAsyncScope();
        var workStore = workerScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        var attempt = Assert.IsType<IntakeWorkItem>(
            (await workStore.ClaimProcessingAsync(
                received.StagedReceiptId, now, TimeSpan.FromMinutes(5), default))?.WorkItem);
        Assert.Null(attempt.ProcessedReceiptId);
        Assert.Equal(0, attempt.ObservedLinkStamp);

        gate.Arm();
        var link = LinkAsync(services, receipt.Id, caseId);
        Task settlement = Task.CompletedTask;
        try
        {
            // The association has been written in the link transaction, which
            // is held immediately before its work-row update.
            await gate.BeforeLinkWorkUpdate.Task.WaitAsync(TimeSpan.FromSeconds(30));
            settlement = workStore.RetryProcessingAsync(
                attempt.Id,
                Assert.IsType<string>(attempt.LeaseToken),
                futureDue,
                "intake_processing_failure",
                false,
                attempt.ObservedLinkStamp,
                now,
                default);
            await gate.BeforeSettlementAssociationRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await AssertAssociationKeyIsLockedAsync(factory, receipt.Id);
        }
        finally
        {
            gate.ReleaseSettlementAssociationRead.TrySetResult(true);
            gate.ReleaseLinkWorkUpdate.TrySetResult(true);
            await Task.WhenAll(link, settlement);
        }

        Assert.Equal(now, await DueAsync(factory, received.StagedReceiptId));
        await AssertFirstEligibleFilingAsync(services, factory, received.StagedReceiptId, caseId);
    }

    /// <summary>
    /// Settlement owns the empty association key range for an existing
    /// receipt while the actual link attempts to insert the association. The
    /// link then brings the committed retry due and the Worker files once.
    /// </summary>
    [Fact]
    public async Task ExistingReceiptSettlementFirstLinkBringsRetryDueAndFilesOnce()
    {
        var gate = new ExistingReceiptHandoffGate(linkFirst: false);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, commandInterceptor: gate);
        var services = factory.Services;
        var source = ManualUploadSource(FollowUp(), $"existing-settlement-first:{Guid.NewGuid():N}");
        var received = await ReceiveIntakeAsync(services,
            source, $"existing-settlement-first-stage:{Guid.NewGuid():N}");
        await DispatchAsync(services, received.StagedReceiptId);
        var receipt = await ProcessIntakeAsync(services, source);
        var caseId = await SeedCaseAsync(factory);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var futureDue = now.AddHours(2);
        await using var workerScope = services.CreateAsyncScope();
        var workStore = workerScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        var attempt = Assert.IsType<IntakeWorkItem>(
            (await workStore.ClaimProcessingAsync(
                received.StagedReceiptId, now, TimeSpan.FromMinutes(5), default))?.WorkItem);
        Assert.Null(attempt.ProcessedReceiptId);
        Assert.Equal(0, attempt.ObservedLinkStamp);

        gate.Arm();
        var settlement = workStore.RetryProcessingAsync(
            attempt.Id,
            Assert.IsType<string>(attempt.LeaseToken),
            futureDue,
            "intake_processing_failure",
            false,
            attempt.ObservedLinkStamp,
            now,
            default);
        Task link = Task.CompletedTask;
        try
        {
            // ReaderExecuted means settlement has acquired the absent
            // association key-range lock, before it proceeds to the work row.
            await gate.AfterSettlementAssociationRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
            link = LinkAsync(services, receipt.Id, caseId);
            await gate.BeforeLinkAssociationInsert.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await AssertAssociationKeyIsLockedAsync(factory, receipt.Id);
        }
        finally
        {
            gate.ReleaseSettlementAssociationRead.TrySetResult(true);
            gate.ReleaseLinkAssociationInsert.TrySetResult(true);
            await Task.WhenAll(settlement, link);
        }

        Assert.Equal(now, await DueAsync(factory, received.StagedReceiptId));
        await AssertFirstEligibleFilingAsync(services, factory, received.StagedReceiptId, caseId);
    }

    private static async Task AssertFirstEligibleFilingAsync(
        IServiceProvider services,
        IntakeWebApplicationFactory factory,
        Guid stagedReceiptId,
        Guid caseId)
    {
        Assert.Equal(1, await DispatchDueAsync(services));
        await using var retryScope = services.CreateAsyncScope();
        var processor = IntakeWebDriver.CreateProcessor(retryScope.ServiceProvider);
        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await processor.ExecuteAsync(stagedReceiptId));
        Assert.Equal(QueuedIntakeProcessingOutcome.NoOp,
            await processor.ExecuteAsync(stagedReceiptId));
        await AssertFiledAsync(factory, caseId, DocumentCustodyStatus.Confirmed);
        await AssertSingleOccurrenceSetAsync(factory, caseId);
    }

    private static async Task AssertAssociationKeyIsLockedAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId)
    {
        await using var contender = await factory.Database.CreateContextAsync();
        await contender.Database.OpenConnectionAsync();
        try
        {
            await contender.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 0");
            await using var transaction = await contender.Database.BeginTransactionAsync();
            try
            {
                var blocked = await Assert.ThrowsAsync<SqlException>(async () =>
                    await contender.Database.SqlQuery<Guid>(
                            $"""
                            SELECT [IntakeReceiptId] AS [Value]
                            FROM [IntakeManualAssociations] WITH (UPDLOCK, HOLDLOCK)
                            WHERE [IntakeReceiptId] = {receiptId}
                            """)
                        .ToListAsync());
                Assert.Equal(1222, blocked.Number);
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }
        finally
        {
            await contender.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT -1");
            await contender.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// A real staged delivery and a direct receipt that reuse its source token
    /// with different bytes cannot make a link on the receipt accelerate the
    /// currently leased attempt for the staged bytes.
    /// </summary>
    [Fact]
    public async Task ConflictingSourceHashCannotShortenTheLeasedRetrySettlement()
    {
        using var factory = new IntakeWebApplicationFactory();
        var services = factory.Services;
        var token = $"shared-source:{Guid.NewGuid():N}";
        var stagedSource = ManualUploadSource(FollowUp(includePhotos: false), token);
        var received = await ReceiveIntakeAsync(services,
            stagedSource, $"staged-source:{Guid.NewGuid():N}");
        await DispatchAsync(services, received.StagedReceiptId);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        await using var workerScope = services.CreateAsyncScope();
        var workStore = workerScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        var attempt = Assert.IsType<IntakeWorkItem>(
            (await workStore.ClaimProcessingAsync(
                received.StagedReceiptId, now, TimeSpan.FromMinutes(5), default))?.WorkItem);
        Assert.Equal(0, attempt.ObservedLinkStamp);

        var different = IntakeTestEvidence.CreateEmail("follow-up.eml", "Different retained bytes.");
        var conflictingReceipt = await ProcessIntakeAsync(services,
            ManualUploadSource(different, token));
        Assert.Null(await workStore.FindStagedReceiptIdForLinkAsync(conflictingReceipt.Id, default));
        var caseId = await SeedCaseAsync(factory);
        await using (var linkScope = services.CreateAsyncScope())
        {
            await LinkAsync(linkScope.ServiceProvider, conflictingReceipt.Id, caseId);
        }

        var futureDue = now.AddHours(2);
        await workStore.RetryProcessingAsync(
            attempt.Id,
            Assert.IsType<string>(attempt.LeaseToken),
            futureDue,
            "intake_processing_failure",
            terminal: false,
            attempt.ObservedLinkStamp,
            now,
            default);

        Assert.Equal(futureDue, await DueAsync(factory, received.StagedReceiptId));
    }

    private const string HandoffMailboxGraphId = "link-handoff-fixture";
    private const string HandoffMailboxAddress = "link-handoff-fixture@example.invalid";

    private sealed record MailboxIntakeFixture(
        ReceivedIntake Received,
        IntakeSource Source,
        Guid RetainedMessageId);

    private static async Task<(Guid ReceiptId, Guid StagedReceiptId)> SeedTerminalMailAsync(
        IntakeWebApplicationFactory factory, bool includePhotos = true)
    {
        var services = factory.Services;
        var mailbox = await ReceiveMailboxIntakeAsync(services, $"box-proof:{Guid.NewGuid():N}", includePhotos);
        await DispatchAsync(services, mailbox.Received.StagedReceiptId);
        await using (var db = await factory.Database.CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == mailbox.Received.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.AttemptCount, 4));
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var custody = new FailFirstHoldingHandover(scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>());
            Assert.Equal(QueuedIntakeProcessingOutcome.Failed,
                await CreateProcessorWithCustody(scope.ServiceProvider, custody).ExecuteAsync(mailbox.Received.StagedReceiptId));
        }
        return ((await WorkReceiptAsync(factory, mailbox.Received.StagedReceiptId))!.Value, mailbox.Received.StagedReceiptId);
    }

    private static string MailboxExternalReceiptToken(string immutableMessageId)
    {
        var mailboxIdentity = TestMailboxId.From(HandoffMailboxGraphId).ToString("D");
        var internetMessageIdentity = MailboxInternetMessageIdentity(immutableMessageId);
        var sourceMessageIdentity = $"rfc:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(internetMessageIdentity))))}";
        return $"{mailboxIdentity.Length}:{mailboxIdentity}{sourceMessageIdentity}";
    }

    private static string MailboxInternetMessageIdentity(string immutableMessageId) =>
        $"<{immutableMessageId}@example.invalid>";

    private static async Task<MailboxIntakeFixture> ReceiveMailboxIntakeAsync(
        IServiceProvider services,
        string immutableMessageId,
        bool includePhotos = true)
    {
        var email = FollowUp(includePhotos);
        var source = new IntakeSource(
            email.FileName,
            email.MediaType,
            email.Content,
            IntakeWebApplicationFactory.FixedUtcNow,
            "system-worker:approved-inbox-poller",
            new(IntakeSourceChannel.Mailbox, MailboxExternalReceiptToken(immutableMessageId)));
        await using var scope = services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var contextFactory = scoped.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var mailboxId = TestMailboxId.From(HandoffMailboxGraphId);
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var approvedMailboxId = await TestMailboxId.EnsureApprovedAsync(
                context,
                HandoffMailboxGraphId,
                HandoffMailboxAddress,
                IntakeWebApplicationFactory.FixedUtcNow.AddDays(-1));
            if (!await context.ApprovedInboxPollStates.AnyAsync(
                    item => item.ApprovedMailboxId == approvedMailboxId))
            {
                context.ApprovedInboxPollStates.Add(new()
                {
                    ApprovedMailboxId = approvedMailboxId,
                    MailboxAddress = HandoffMailboxAddress,
                    ScopeFingerprint = new string('A', 64),
                    ActivatedAtUtc = IntakeWebApplicationFactory.FixedUtcNow.AddDays(-1),
                    DueAtUtc = IntakeWebApplicationFactory.FixedUtcNow,
                    LastCompletedAtUtc = IntakeWebApplicationFactory.FixedUtcNow.AddMinutes(-1)
                });
            }

            await context.SaveChangesAsync();
        }

        await scoped.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
            new(
                mailboxId,
                HandoffMailboxAddress,
                immutableMessageId,
                source.SourceIdentity.ExternalReceiptToken,
                source.ReceivedAtUtc,
                source.Content.Length,
                Convert.ToHexString(SHA256.HashData(source.Content.Span)),
                new(
                    "inbox",
                    $"conversation:{immutableMessageId}",
                    MailboxInternetMessageIdentity(immutableMessageId),
                    [],
                    "sender@example.invalid",
                    "Fixture sender",
                    ["intake@example.invalid"],
                    [],
                    [],
                    "Engineer follow-up",
                    "Please find the engineer's report attached.",
                    [],
                    IsRead: false),
                IntakeWebApplicationFactory.FixedUtcNow),
            CancellationToken.None);

        var received = await scoped.GetRequiredService<ReceiveIntake>()
            .ExecuteAsync(source, $"mailbox-handoff-stage:{Guid.NewGuid():N}");
        await using var read = await contextFactory.CreateDbContextAsync();
        var retainedMessageId = await read.RetainedMailboxMessages
            .Where(item => item.MailboxId == mailboxId
                && item.ImmutableMessageId == immutableMessageId)
            .Select(item => item.Id)
            .SingleAsync();
        return new(received, source, retainedMessageId);
    }

    private static IntakeSource ManualUploadSource(TestEmail email, string identity) => new(
        email.FileName,
        email.MediaType,
        email.Content,
        IntakeWebApplicationFactory.FixedUtcNow,
        $"staff:{Guid.NewGuid():D}",
        new(IntakeSourceChannel.ManualUpload, identity));

    private static async Task<ReceivedIntake> ReceiveUnmatchedMailAsync(IServiceProvider services)
    {
        var source = ManualUploadSource(FollowUp(), $"handoff:{Guid.NewGuid():N}");
        return await ReceiveIntakeAsync(services,
            source, $"handoff-submit:{Guid.NewGuid():N}");
    }

    private static async Task<ReceivedIntake> ReceiveIntakeAsync(
        IServiceProvider services,
        IntakeSource source,
        string operationKey)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReceiveIntake>()
            .ExecuteAsync(source, operationKey);
    }

    private static async Task<IntakeReceipt> ProcessIntakeAsync(IServiceProvider services, IntakeSource source)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ProcessIntake>().ExecuteAsync(source);
    }

    private static ProcessQueuedIntake CreateProcessorWithCustody(
        IServiceProvider services, ICaseArtifactCustody custody)
    {
        var retention = new RetainIncomingArtifact(
            custody, services.GetRequiredService<IIncomingArtifactRetentionStore>());
        var processing = ActivatorUtilities.CreateInstance<ProcessIntake>(services, retention);
        return ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(services, processing);
    }

    private static async Task<Guid?> WorkReceiptAsync(IntakeWebApplicationFactory factory, Guid stagedReceiptId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        return await db.IntakeWorkItems.AsNoTracking()
            .Where(value => value.StagedReceiptId == stagedReceiptId)
            .Select(value => value.ProcessedReceiptId)
            .SingleAsync();
    }

    private static async Task<(string State, string? FailureCode, DateTimeOffset DueAtUtc, Guid? ProcessedReceiptId, int AttemptCount)> WorkAsync(
        IntakeWebApplicationFactory factory, Guid stagedReceiptId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var work = await db.IntakeWorkItems.AsNoTracking()
            .Where(value => value.StagedReceiptId == stagedReceiptId)
            .Select(value => new
            {
                value.State,
                value.FailureCode,
                value.DueAtUtc,
                value.ProcessedReceiptId,
                value.AttemptCount
            })
            .SingleAsync();
        return (work.State, work.FailureCode, work.DueAtUtc, work.ProcessedReceiptId, work.AttemptCount);
    }

    private static async Task<DateTimeOffset> DueAsync(IntakeWebApplicationFactory factory, Guid stagedReceiptId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        return await db.IntakeWorkItems.AsNoTracking()
            .Where(value => value.StagedReceiptId == stagedReceiptId)
            .Select(value => value.DueAtUtc)
            .SingleAsync();
    }

    private static async Task<int> DispatchDueAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await ActivatorUtilities.CreateInstance<DispatchPendingIntakeWork>(scope.ServiceProvider)
            .ExecuteAsync(10);
    }

    private static async Task<long> ReceiptVersionAsync(IServiceProvider services, Guid receiptId) =>
        await WithScopeAsync(services, async scoped =>
            Assert.IsType<IntakeReceipt>(await scoped.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, default)).Version);

    private static async Task LinkAsync(IServiceProvider services, Guid receiptId, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var actor = ActionActor.Staff(
            Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var lease = await scoped.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, await CaseVersionAsync(scoped, caseId), actor, $"lease:{Guid.NewGuid():N}"), default);
        await scoped.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(receiptId, caseId, await ReceiptVersionAsync(scoped, receiptId), lease.Version,
                lease.Token, actor, $"link:{Guid.NewGuid():N}", "Linked in the integration fixture."), default);
    }

    private static async Task UnlinkAsync(IServiceProvider services, Guid receiptId, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var actor = ActionActor.Staff(
            Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var lease = await scoped.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, await CaseVersionAsync(scoped, caseId), actor, $"unlink-lease:{Guid.NewGuid():N}"), default);
        await scoped.GetRequiredService<IReverseIntakeLink>().ExecuteAsync(
            new(receiptId, caseId, await ReceiptVersionAsync(scoped, receiptId), lease.Version,
                lease.Token, actor, $"unlink:{Guid.NewGuid():N}", "Unlinked in the integration fixture."), default);
    }

    private static async Task AssertSingleOccurrenceSetAsync(IntakeWebApplicationFactory factory, Guid caseId)
    {
        await using var db = await factory.Database.CreateContextAsync();
        Assert.Equal(6, await db.Set<DocumentOccurrenceEntity>().CountAsync(value => value.CaseId == caseId));
    }

    private sealed class FailFirstIntakeWorkEnqueuer : IIntakeWorkEnqueuer
    {
        private int calls;

        public Task EnqueueAsync(Guid stagedReceiptId, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException(new IOException("Synthetic queue interruption."))
                : Task.CompletedTask;
    }

    private sealed class ControlledLinkEnqueuer : IIntakeWorkEnqueuer
    {
        public bool Fail { get; set; }
        public int Calls { get; private set; }

        public Task EnqueueAsync(Guid stagedReceiptId, CancellationToken cancellationToken)
        {
            Calls++;
            return Fail ? Task.FromException(new IOException("Synthetic queue interruption.")) : Task.CompletedTask;
        }
    }

    private sealed class FailOneReadArtifactStore(IIntakeArtifactStore inner, string failingKey) : IIntakeArtifactStore
    {
        private int failed;

        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            inner.StoreAsync(contentHash, content, cancellationToken);

        public Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash, Stream content,
            long contentLength, DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) =>
            inner.StageAsync(stagedReceiptId, contentHash, content, contentLength, firstSeenAtUtc, cancellationToken);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            storageKey == failingKey && Interlocked.Exchange(ref failed, 1) == 0
                ? Task.FromException<ReadOnlyMemory<byte>?>(new IOException())
                : inner.ReadAsync(storageKey, cancellationToken);

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            inner.ReadByHashAsync(contentHash, cancellationToken);
    }

    private sealed class FailFirstHoldingHandover(ICaseArtifactCustody inner) : ICaseArtifactCustody
    {
        private int failed;

        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken)
        {
            if (request.CaseId is null && Interlocked.Exchange(ref failed, 1) == 0)
            {
                throw new IOException("Synthetic holding handover interruption.");
            }
            return inner.RetainAsync(request, cancellationToken);
        }

        public IAsyncDisposable BeginDocumentBatch() => inner.BeginDocumentBatch();
    }

    private sealed class MissingHoldingFolderHandover(ICaseArtifactCustody inner) : ICaseArtifactCustody
    {
        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken) =>
            request.CaseId is null
                ? Task.FromException<CaseArtifactCustodyResult>(MissingHoldingFolderException())
                : inner.RetainAsync(request, cancellationToken);

        public IAsyncDisposable BeginDocumentBatch() => inner.BeginDocumentBatch();
    }

    private sealed class BlockingFailedHoldingHandover(ICaseArtifactCustody inner) : ICaseArtifactCustody
    {
        private int entered;
        public TaskCompletionSource HoldEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken)
        {
            if (request.CaseId is null && Interlocked.Exchange(ref entered, 1) == 0)
            {
                HoldEntered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                throw new IOException("Synthetic holding handover interruption.");
            }
            return await inner.RetainAsync(request, cancellationToken);
        }

        public IAsyncDisposable BeginDocumentBatch() => inner.BeginDocumentBatch();
    }

    private sealed class BlockingMissingHoldingFolderHandover(ICaseArtifactCustody inner) : ICaseArtifactCustody
    {
        private int entered;
        public TaskCompletionSource HoldEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken)
        {
            if (request.CaseId is null && Interlocked.Exchange(ref entered, 1) == 0)
            {
                HoldEntered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                throw MissingHoldingFolderException();
            }
            return await inner.RetainAsync(request, cancellationToken);
        }

        public IAsyncDisposable BeginDocumentBatch() => inner.BeginDocumentBatch();
    }

    private static HoldingFolderNotFoundException MissingHoldingFolderException() => new(
        new HttpRequestException("Synthetic Box 404.", null, HttpStatusCode.NotFound));

    private sealed class BlockingFailurePromotionStore(Guid blockedCaseId) : IAutomaticCaseEvidencePromotionStore
    {
        private int entered;
        public TaskCompletionSource FilingEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
            AutomaticCaseEvidencePromotionRequest request, CancellationToken cancellationToken)
        {
            if (request.CaseId == blockedCaseId && Interlocked.Exchange(ref entered, 1) == 0)
            {
                FilingEntered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                throw new IOException("Synthetic Case filing interruption.");
            }

            return new(AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable);
        }
    }

    private sealed class SettlementWorkLockGate : DbCommandInterceptor
    {
        private int armed;
        private int paused;

        public TaskCompletionSource<bool> BeforeWorkLock { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1
                && command.CommandText.Contains(
                    "FROM [IntakeWorkItems] WITH (UPDLOCK, HOLDLOCK)", StringComparison.Ordinal)
                && Interlocked.Exchange(ref paused, 1) == 0)
            {
                BeforeWorkLock.TrySetResult(true);
                await Release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class ExistingReceiptHandoffGate(bool linkFirst) : DbCommandInterceptor
    {
        private int armed;
        private int linkWorkUpdatePaused;
        private int settlementAssociationPaused;
        private int linkAssociationInsertPaused;

        public TaskCompletionSource<bool> BeforeLinkWorkUpdate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> BeforeSettlementAssociationRead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AfterSettlementAssociationRead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> BeforeLinkAssociationInsert { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseLinkWorkUpdate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseSettlementAssociationRead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseLinkAssociationInsert { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await PauseBeforeExecutionAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await PauseBeforeExecutionAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!linkFirst && IsAssociationLockRead(command)
                && Volatile.Read(ref armed) == 1
                && Interlocked.Exchange(ref settlementAssociationPaused, 1) == 0)
            {
                AfterSettlementAssociationRead.TrySetResult(true);
                await ReleaseSettlementAssociationRead.Task.WaitAsync(cancellationToken);
            }

            return result;
        }

        private async Task PauseBeforeExecutionAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref armed) != 1)
            {
                return;
            }

            if (linkFirst && IsAssociationLockRead(command)
                && Interlocked.Exchange(ref settlementAssociationPaused, 1) == 0)
            {
                BeforeSettlementAssociationRead.TrySetResult(true);
                await ReleaseSettlementAssociationRead.Task.WaitAsync(cancellationToken);
            }
            else if (!linkFirst && IsAssociationInsert(command)
                && Interlocked.Exchange(ref linkAssociationInsertPaused, 1) == 0)
            {
                BeforeLinkAssociationInsert.TrySetResult(true);
                await ReleaseLinkAssociationInsert.Task.WaitAsync(cancellationToken);
            }
            else if (linkFirst && IsLinkWorkUpdate(command)
                && Interlocked.Exchange(ref linkWorkUpdatePaused, 1) == 0)
            {
                BeforeLinkWorkUpdate.TrySetResult(true);
                await ReleaseLinkWorkUpdate.Task.WaitAsync(cancellationToken);
            }
        }

        private static bool IsAssociationLockRead(DbCommand command) =>
            command.CommandText.Contains(
                "FROM [IntakeManualAssociations] WITH (UPDLOCK, HOLDLOCK)", StringComparison.Ordinal);

        private static bool IsAssociationInsert(DbCommand command) =>
            command.CommandText.Contains("[IntakeManualAssociations]", StringComparison.Ordinal)
            && (command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                || command.CommandText.Contains("MERGE", StringComparison.OrdinalIgnoreCase));

        private static bool IsLinkWorkUpdate(DbCommand command) =>
            command.CommandText.Contains("[IntakeWorkItems]", StringComparison.Ordinal)
            && command.CommandText.Contains("[DueAtUtc]", StringComparison.Ordinal)
            && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<long> CaseVersionAsync(IServiceProvider services, Guid caseId) =>
        await WithScopeAsync(services, async scoped =>
            Assert.IsType<CaseWorkflowRecord>(await scoped.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(caseId, default)).Version);

    private static async Task<T> WithScopeAsync<T>(
        IServiceProvider services,
        Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    /// <summary>
    /// The Connexus report the fixtures attach: its title is printed as a
    /// heading line of its own, with the details under it, as a real report
    /// prints them.
    /// </summary>
    private static readonly string[] ConnexusReport =
    [
        "Engineer Repairable Report",
        "Our Ref: 48450/1 Roadworthy: No Connexus Vehicle Assessors"
    ];

    private static readonly string[] ConnexusSupplementaryReport =
    [
        "Engineer Repairable Report - Supplementary Report",
        "Our Ref: 48450/1 Roadworthy: No Connexus Vehicle Assessors"
    ];

    private static TestEmail ReportFollowUp(params (string FileName, string[] Lines)[] reports) =>
        IntakeTestEvidence.CreateEmail("report-follow-up.eml", "Please find the engineer's report attached.",
            subject: "Fw: (EREF10) RTA on 09/09/2031 : Mr Test Person (Our Ref: SCL/ND/48450/1)",
            attachments: [.. reports.Select(report =>
                (report.FileName, "application/pdf", IntakeTestEvidence.CreatePdf(report.Lines)))]);

    private static async Task<Dictionary<string, DocumentSemanticRole>> FiledRolesAsync(
        PegasusDbContext db, Guid caseId) =>
        await (from occurrence in db.Set<DocumentOccurrenceEntity>()
               join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
               where occurrence.CaseId == caseId
               select new { version.FileName, occurrence.SemanticRole })
            .ToDictionaryAsync(file => file.FileName, file => file.SemanticRole);

    /// <summary>
    /// The sweep leaves a newly recorded version to the request that recorded
    /// it for the inline-filing grace; ages every version past it so the sweep
    /// offers what intake left pending.
    /// </summary>
    private static Task<int> AgePastInlineFilingGraceAsync(PegasusDbContext db) =>
        db.Set<DocumentVersionEntity>().ExecuteUpdateAsync(update => update.SetProperty(
            value => value.CreatedAtUtc, DateTimeOffset.UtcNow.AddHours(-1)));

    private static async Task AssertFiledAsync(IntakeWebApplicationFactory factory, Guid caseId, DocumentCustodyStatus custody)
    {
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var files = await (from occurrence in db.Set<DocumentOccurrenceEntity>()
                           join version in db.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                           where occurrence.CaseId == caseId
                           select new { occurrence.SemanticRole, occurrence.Source, version.FileName, version.MediaType, version.CustodyStatus }).ToArrayAsync();
        Assert.Equal(6, files.Length);
        Assert.All(files, file =>
        {
            Assert.Equal(DocumentSource.Intake, file.Source);
            Assert.Equal(custody, file.CustodyStatus);
        });
        Assert.Single(files, file => file.FileName == "follow-up.eml" && file.SemanticRole == DocumentSemanticRole.OriginalSource);
        Assert.Single(files, file => file.FileName == "1_Images-V1.pdf" && file.SemanticRole == DocumentSemanticRole.Correspondence);
        Assert.Equal(4, files.Count(file => file.SemanticRole == DocumentSemanticRole.Image && file.MediaType == "image/jpeg"));
        Assert.DoesNotContain(files, file => file.MediaType == "image/png");
    }

    /// <summary>
    /// A follow-up the association-only route linked to its Case and did not
    /// file there, modelled through the existing promotion port.
    /// </summary>
    private static async Task<(IntakeReceipt Receipt, Guid StagedReceiptId)> LinkWithoutFilingAsync(
        IServiceProvider services, Guid caseId, int firstPhoto = 1)
    {
        await using var scope = services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var email = FollowUp(firstPhoto: firstPhoto);
        var now = scoped.GetRequiredService<TimeProvider>().GetUtcNow();
        var received = await scoped.GetRequiredService<ReceiveIntake>().ExecuteAsync(
            new(email.FileName, email.MediaType, email.Content, now,
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
            $"existing-link:{Guid.NewGuid():N}", default);
        var oldRoute = new PromoteAssociatedIntakeCaseEvidence(
            scoped.GetRequiredService<IIntakeArtifactStore>(),
            scoped.GetRequiredService<ICaseArtifactCustody>(), new AssociationOnlyPromotionStore());
        var oldProcessor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(scoped, oldRoute);
        await DispatchAsync(scoped, received.StagedReceiptId);
        Assert.Equal(QueuedIntakeProcessingOutcome.Completed,
            await oldProcessor.ExecuteAsync(received.StagedReceiptId, default));
        var evaluation = Assert.IsType<IntakeEvaluationRevision>(await scoped.GetRequiredService<IIntakeWorkStore>()
            .GetCompletedEvaluationAsync(received.StagedReceiptId, default));
        var receipt = Assert.IsType<IntakeReceipt>(await scoped.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(evaluation.ProcessedReceiptId, default));
        Assert.Equal(caseId, receipt.CurrentCaseId);
        return (receipt, received.StagedReceiptId);
    }

    /// <summary>
    /// The promotion the Worker composes, filing into the given Box through
    /// the Case custody adapter.
    /// </summary>
    private static PromoteAssociatedIntakeCaseEvidence BoxPromotion(IServiceProvider services, CaseFolderBox box) =>
        BoxPromotion(services, BoxStore(box));

    private static PromoteAssociatedIntakeCaseEvidence BoxPromotion(IServiceProvider services, BoxDocumentContentStore boxStore)
    {
        return new PromoteAssociatedIntakeCaseEvidence(
            services.GetRequiredService<IIntakeArtifactStore>(),
            new EfCaseArtifactCustody(
                services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                boxStore,
                services.GetRequiredService<IIntakeQuarantineArtifactStore>(),
                services.GetRequiredService<TimeProvider>()),
            services.GetRequiredService<IAutomaticCaseEvidencePromotionStore>());
    }

    private static ReplayCaseFilings ReplayWithBox(IServiceProvider services, CaseFolderBox box) => new(
        services.GetRequiredService<ICaseFilingReplayStore>(),
        services.GetRequiredService<IIntakeReceiptQueries>(),
        BoxPromotion(services, box),
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<IIntakeStoreClock>());

    private static ReplayCaseFilings ReplayWithBox(
        IServiceProvider services, BoxDocumentContentStore boxStore, TimeProvider clock) => new(
        services.GetRequiredService<ICaseFilingReplayStore>(),
        services.GetRequiredService<IIntakeReceiptQueries>(),
        BoxPromotion(services, boxStore), clock, services.GetRequiredService<IIntakeStoreClock>());

    private sealed class FixedTestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static BoxDocumentContentStore BoxStore(CaseFolderBox box, EfCaseFolderHold? hold = null)
    {
        var client = new BoxContentClient(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                CaseFolderBox.RootId,
                "test", "test", "test", "test", "test", "test", "holding-folder"),
            new HttpClient(box),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        return new BoxDocumentContentStore(client, hold);
    }

    private static async Task<ReceivedIntake> ReceiveAndDispatchFollowUpAsync(
        IServiceProvider services, string operationKey)
    {
        var email = FollowUp(includePhotos: false);
        var received = await ReceiveIntakeAsync(services,
            new(email.FileName, email.MediaType, email.Content,
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
            operationKey);
        await DispatchAsync(services, received.StagedReceiptId);
        return received;
    }

    private static async Task DispatchAsync(IServiceProvider services, Guid stagedId)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var dispatch = Assert.IsType<IntakeWorkItem>(await store.ClaimDispatchAsync(stagedId, now, TimeSpan.FromMinutes(1), default));
        await store.MarkDispatchedAsync(dispatch.Id, Assert.IsType<string>(dispatch.LeaseToken), now, default);
    }

    private sealed class FaultingPromotionStore(Exception fault) : IAutomaticCaseEvidencePromotionStore
    {
        public Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
            AutomaticCaseEvidencePromotionRequest request, CancellationToken cancellationToken) =>
            Task.FromException<AutomaticCaseEvidencePromotionPreparation>(fault);
    }

    private sealed class AssociationOnlyPromotionStore : IAutomaticCaseEvidencePromotionStore
    {
        public Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
            AutomaticCaseEvidencePromotionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new AutomaticCaseEvidencePromotionPreparation(AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable));
    }

    /// <param name="registered">
    /// Whether the Case holds a registration; without one a Case that has
    /// everything else stays Not ready.
    /// </param>
    internal static async Task<Guid> SeedCaseAsync(IntakeWebApplicationFactory factory,
        bool instructionsComplete = true, bool hasCustodyRoot = true, int sequence = 9, bool registered = false)
    {
        _ = factory.Services;
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var principal = await db.Principals.SingleAsync(value => value.Code == "QDOS");
        var id = Guid.NewGuid();
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        db.AddRange(
            new CaseEntity
            {
                Id = id, PrincipalId = principal.Id, SequenceLineageId = principal.SequenceLineageId,
                Year = 2031, Sequence = sequence, Reference = $"a.QDOS31{sequence:000}", Type = "audit",
                InitialState = "NotReady", CustodyState = "confirmed", CreatedAtUtc = now,
                InstructionComplete = instructionsComplete, ImagesComplete = false,
                CustodyRootRemoteId = hasCustodyRoot ? "case-root" : null, ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity { CaseId = id, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid() },
            new CaseDataSnapshotEntity
            {
                WorkId = id, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false, AcceptedAtUtc = now
            },
            new CaseMatchIndexEntity
            {
                CaseId = id, PrincipalCode = "QDOS", DurableClaimToken = "48450/1",
                MatchPolicyKey = "principal_case_match", MatchPolicyVersion = 1, UpdatedAtUtc = now
            },
            // The Case has its mileage: no mileage would keep it Not ready.
            new CaseDataFieldEntity
            {
                WorkId = id, FieldName = CaseDataFieldNames.VehicleMileage, ValueKind = CaseDataCodes.Confirmed,
                ValueType = CaseDataCodes.Integer, Value = "41200", SourceKind = "intake_evidence",
                SourceIdentity = "mileage", SourceLabel = "associated mail fixture",
                PolicyKey = "associated-mail-fixture", PolicyVersion = 1,
                ConfirmedByActor = "staff", ConfirmedAtUtc = now
            },
            new CaseDataFieldEntity
            {
                WorkId = id, FieldName = CaseDataFieldNames.VehicleMileageUnit, ValueKind = CaseDataCodes.Confirmed,
                ValueType = CaseDataCodes.Text, Value = "miles", SourceKind = "intake_evidence",
                SourceIdentity = "mileage-unit", SourceLabel = "associated mail fixture",
                PolicyKey = "associated-mail-fixture", PolicyVersion = 1,
                ConfirmedByActor = "staff", ConfirmedAtUtc = now
            });
        if (registered)
        {
            foreach (var (field, value) in new[]
            {
                (CaseDataFieldNames.VehicleMake, "Ford"), (CaseDataFieldNames.VehicleModel, "Focus")
            })
            {
                db.Add(new CaseDataFieldEntity
                {
                    WorkId = id, FieldName = field, ValueKind = CaseDataCodes.Fact, ValueType = CaseDataCodes.Text,
                    Value = value, SourceKind = CaseDataCodes.IntakeEvidence, SourceIdentity = field,
                    SourceLabel = "associated mail fixture", PolicyKey = "associated-mail-fixture", PolicyVersion = 1
                });
            }
            // No registration would keep the Case Not ready.
            db.Add(new CaseDataFieldEntity
            {
                WorkId = id, FieldName = CaseDataFieldNames.VehicleRegistration, ValueKind = CaseDataCodes.Confirmed,
                ValueType = CaseDataCodes.Text, Value = "AM31FIX", SourceKind = "intake_evidence",
                SourceIdentity = "registration", SourceLabel = "associated mail fixture",
                PolicyKey = "associated-mail-fixture", PolicyVersion = 1,
                ConfirmedByActor = "staff", ConfirmedAtUtc = now
            });
        }
        await db.SaveChangesAsync();
        return id;
    }

    private static TestEmail FollowUp(bool includePhotos = true, int firstPhoto = 1)
    {
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        page.AddText("Your Ref: 48450/1", 10, new PdfPoint(36, 780), font);
        page.AddPng(ImageBytes(1990, 437, 31, SKEncodedImageFormat.Png), new PdfRectangle(36, 695, 556, 765));
        if (includePhotos)
        {
            for (var index = 0; index < 4; index++)
            {
                var jpeg = ImageBytes(584, 650, firstPhoto + index, SKEncodedImageFormat.Jpeg);
                var left = 36 + index % 2 * 260;
                var bottom = 390 - index / 2 * 300;
                page.AddJpeg(jpeg, new PdfRectangle(left, bottom, left + 240, bottom + 270));
            }
        }
        return IntakeTestEvidence.CreateEmail("follow-up.eml", "Please find the attached photographs.",
            subject: "Fw: (EREF10) RTA on 09/09/2031 : Mr Test Person (Our Ref: SCL/ND/48450/1)",
            attachments: [("1_Images-V1.pdf", "application/pdf", builder.Build())]);
    }

    private static byte[] ImageBytes(int width, int height, int seed, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        var random = new Random(seed);
        bitmap.Pixels = Enumerable.Range(0, width * height)
            .Select(_ => new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)))
            .ToArray();
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, 90);
        return encoded.ToArray();
    }

    private sealed class StaticBoxAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromResult("Bearer test-token");

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    /// <summary>
    /// The Box a seeded Case files into: the approved root, the Case folder
    /// <c>case-root</c> under it, and the files uploaded there. It answers
    /// every read the store can make of that folder and its files, and records
    /// each request as its method and path. Given an upload status, it answers
    /// every upload with that status instead.
    /// </summary>
    private sealed class CaseFolderBox(HttpStatusCode? uploadStatus = null, bool? firstUploadAccepted = null) : HttpMessageHandler
    {
        public const string RootId = "405543781910";
        public const string Upload = "POST /api/2.0/files/content";
        private const string CaseFolderId = "case-root";
        private const string CaseBFolderId = "case-root-b";
        private readonly Lock gate = new();
        private readonly List<BoxFile> files = [];
        private bool firstUploadFailed;
        private int failedContentReads;
        private bool firstFileUnavailable;

        public ConcurrentQueue<string> Requests { get; } = new();
        public int Conflicts { get; private set; }
        public int FileCount { get { lock (gate) { return files.Count; } } }
        public bool OutsideRoot { get; set; }

        /// <summary>When set, uploads past this many stored files are refused with 503.</summary>
        public int? RefuseUploadsAfter { get; set; }
        public bool RemoveFirstOnSecondUpload { get; set; }
        public bool FirstFileTrashed { get; set; }
        public bool FirstFileStreamFault { get; set; }
        public bool FirstFileTimeout { get; set; }
        public Func<string, Task>? OnContentRead { get; set; }

        /// <summary>Runs as Box receives an upload, before it answers.</summary>
        public Func<Task>? OnUpload { get; set; }
        public void FailNextContentReads(int count) => failedContentReads = count;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Post && path == "/api/2.0/files/content")
            {
                if (OnUpload is { } onUpload)
                {
                    await onUpload();
                }
                if (uploadStatus is { } refused)
                {
                    return new HttpResponseMessage(refused);
                }
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                using var attributes = JsonDocument.Parse(
                    await Part(multipart, "attributes").ReadAsStringAsync(cancellationToken));
                var parentId = attributes.RootElement.GetProperty("parent").GetProperty("id").GetString()!;
                Assert.True(parentId is CaseFolderId or CaseBFolderId);
                var name = attributes.RootElement.GetProperty("name").GetString()!;
                var content = await Part(multipart, "file").ReadAsByteArrayAsync(cancellationToken);
                lock (gate)
                {
                    if (RefuseUploadsAfter is { } accepted && files.Count >= accepted)
                    {
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    if (RemoveFirstOnSecondUpload && files.Count == 1)
                    {
                        firstFileUnavailable = true;
                    }
                    if (files.Any(file => file.Name == name && file.ParentId == parentId))
                    {
                        Conflicts++;
                        return new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent(
                                """{"code":"item_name_in_use"}""", Encoding.UTF8, "application/json")
                        };
                    }
                    var failThisUpload = firstUploadAccepted is not null && !firstUploadFailed;
                    firstUploadFailed |= failThisUpload;
                    if (failThisUpload && firstUploadAccepted == false)
                    {
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    var id = $"file-{files.Count + 1}";
                    var created = new BoxFile(id, name, content, parentId);
                    files.Add(created);
                    if (failThisUpload)
                    {
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    return Json(new { entries = new[] { FileJson(created) } });
                }
            }
            if (request.Method == HttpMethod.Get
                && (path == $"/2.0/folders/{CaseFolderId}" || path == $"/2.0/folders/{CaseBFolderId}"))
            {
                var folderId = path.EndsWith(CaseBFolderId, StringComparison.Ordinal) ? CaseBFolderId : CaseFolderId;
                return Json(new
                {
                    id = folderId,
                    name = folderId == CaseFolderId ? "a.QDOS31009" : "a.QDOS31010",
                    type = "folder",
                    parent = new { id = OutsideRoot ? "outside-root" : RootId },
                    trashed_at = (string?)null
                });
            }
            if (request.Method == HttpMethod.Get && path == "/2.0/folders/outside-root")
            {
                return Json(new { id = "outside-root", name = "outside", type = "folder", parent = (object?)null, trashed_at = (string?)null });
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/content", StringComparison.Ordinal)
                && OnContentRead is { } onContentRead)
            {
                await onContentRead(path);
            }
            lock (gate)
            {
                if (request.Method == HttpMethod.Get && (path == $"/2.0/folders/{CaseFolderId}/items"
                    || path == $"/2.0/folders/{CaseBFolderId}/items"))
                {
                    var parent = path.Contains(CaseBFolderId, StringComparison.Ordinal) ? CaseBFolderId : CaseFolderId;
                    var entries = files.Where(file => file.ParentId == parent).Select(FileJson).ToArray();
                    return Json(new { total_count = entries.Length, entries });
                }
                if (request.Method == HttpMethod.Get
                    && files.SingleOrDefault(file => path == $"/2.0/files/{file.Id}") is { } found)
                {
                    if (firstFileUnavailable && found.Id == "file-1")
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    if (FirstFileTrashed && found.Id == "file-1")
                    {
                        return Json(new
                        {
                            id = found.Id, name = found.Name, type = "file", etag = "1",
                            file_version = new { id = $"{found.Id}-version" }, size = found.Content.LongLength,
                            parent = new { id = found.ParentId }, trashed_at = "2031-05-06T10:30:00Z"
                        });
                    }
                    return Json(FileJson(found));
                }
                if (request.Method == HttpMethod.Get
                    && files.SingleOrDefault(file => path == $"/2.0/files/{file.Id}/content") is { } contentFile)
                {
                    if (contentFile.Id == "file-1" && FirstFileTimeout)
                    {
                        throw new TaskCanceledException(null, new TimeoutException());
                    }
                    if (contentFile.Id == "file-1" && FirstFileStreamFault)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(new FaultingBoxReadStream(contentFile.Content))
                        };
                    }
                    if (contentFile.Id == "file-1" && failedContentReads > 0)
                    {
                        failedContentReads--;
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    if (contentFile.Id == "file-1" && firstFileUnavailable)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(contentFile.Content) };
                }
            }
            throw new InvalidOperationException($"Unexpected Box request: {request.Method} {request.RequestUri}");
        }

        private static HttpContent Part(MultipartFormDataContent multipart, string name) =>
            multipart.Single(part => part.Headers.ContentDisposition?.Name?.Trim('"') == name);

        private static object FileJson(BoxFile file) => new
        {
            id = file.Id,
            name = file.Name,
            type = "file",
            etag = "1",
            file_version = new { id = $"{file.Id}-version" },
            size = file.Content.LongLength,
            parent = new { id = file.ParentId },
            trashed_at = (string?)null
        };

        private sealed record BoxFile(string Id, string Name, byte[] Content, string ParentId);

        private sealed class FaultingBoxReadStream(byte[] content) : MemoryStream(content, writable: false)
        {
            public override int Read(byte[] buffer, int offset, int count) => throw new IOException();
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromException<int>(new IOException());
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(new IOException());
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }
}
