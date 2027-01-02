using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Case-filing replay's page against SQL Server: one read of held Cases,
/// one statement for the page and one grouped read of its plans, eligibility decided in SQL as
/// <see cref="CaseFilingTargetRule"/> decides it, the pipeline's associations
/// windowed from the cutoff Core passes in, and the replay history it records.
/// (#1498, #1499).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseFilingReplayListingTests
{
    [Fact]
    public async Task ClosedAutomaticWindowReleasesOnlyUnboundClaimsAndOnlyForExpiredPipelineLinks()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddHours(-2);
        foreach (var (actor, linked) in new[]
        {
            (ActorKind.SystemWorker, cutoff), (ActorKind.SystemWorker, now), (ActorKind.Staff, cutoff)
        })
        {
            var target = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
            var receipt = await harness.AddReceiptAsync(target, actor, linked);
            await using var db = await harness.Database.CreateContextAsync();
            var asset = await db.IntakeAssets.SingleAsync(file => file.IntakeReceiptId == receipt.ReceiptId);
            var key = AutomaticCaseEvidencePromotionOperationKey.For(target, receipt.ReceiptId, asset.Id);
            await using var transaction = await db.Database.BeginReadCommittedAsync(default);
            await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, target,
                [new(key, DocumentSemanticRole.Image, asset.MediaType, asset.ContentHash, asset.Id)], linked, default);
            await transaction.CommitAsync();
        }
        await harness.Store.ReleaseExpiredImagesAsync(cutoff, now, 20, default);
        await using var verify = await harness.Database.CreateContextAsync();
        Assert.Equal(2, await verify.Set<CaseImageFilingEntity>().CountAsync(row => row.OwnsHash));
        var released = await verify.Set<CaseImageFilingEntity>().SingleAsync(row => row.ReleasedAtUtc != null);
        Assert.Equal(cutoff, released.RecordedAtUtc);
        Assert.Equal(now, released.ReleasedAtUtc);
    }

    [Fact]
    public async Task TechnicalResultsFollowTheCurrentCaseWhenAnUploadMoves()
    {
        await using var harness = await Harness.CreateAsync();
        var first = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var second = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var receipt = await harness.AddReceiptAsync(first, ActorKind.Staff, DateTimeOffset.UtcNow);
        await using var db = await harness.Database.CreateContextAsync();
        var asset = await db.IntakeAssets.SingleAsync(row => row.IntakeReceiptId == receipt.ReceiptId);
        db.Add(new CaseImageFilingEntity
        {
            Id = Guid.NewGuid(), CaseId = first, Sha256 = asset.ContentHash, RecordedAtUtc = DateTimeOffset.UtcNow,
            IntakeAssetId = asset.Id, OperationKey = AutomaticCaseEvidencePromotionOperationKey.For(first, receipt.ReceiptId, asset.Id)
        });
        await db.SaveChangesAsync();
        var review = new EfUploadImageReview(harness.Factory, null!, null!);
        Assert.Equal(asset.FileName, Assert.Single(await review.FilesAlreadyHeldAsync([receipt.ReceiptId], null, default)));
        await db.IntakeManualAssociations.Where(link => link.IntakeReceiptId == receipt.ReceiptId)
            .ExecuteUpdateAsync(set => set.SetProperty(link => link.CaseId, second));
        Assert.Empty(await review.FilesAlreadyHeldAsync([receipt.ReceiptId], null, default));
    }

    [Fact]
    public async Task ActiveCurrentWorkMarkBlocksAutomaticFilingButAllowsStaffAndMergeFiling()
    {
        await using var harness = await Harness.CreateAsync();
        var caseId = await harness.AddCaseAsync(CaseLifecycleState.ReportPreparation);
        await harness.AddActiveDeclaredSendAsync(caseId);
        var linkedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var automatic = await harness.AddReceiptAsync(caseId, ActorKind.SystemWorker, linkedAt);
        var staff = await harness.AddReceiptAsync(caseId, ActorKind.Staff, linkedAt);
        var mergedRecord = await harness.AddReceiptAsync(caseId, ActorKind.SystemWorker, linkedAt);
        await harness.SetAssociationActorSubjectAsync(
            mergedRecord.ReceiptId, Pegasus.Core.PhotoCapture.PhotoCaptureIntakeRules.ReachActorId);

        await using var db = await harness.Database.CreateContextAsync();
        Assert.Equal(CaseFilingTargetDisposition.NotApplicable,
            (await IntakePromotionTarget.EvaluateAsync(db, caseId, automatic.ReceiptId, default)).Disposition);
        Assert.Equal(CaseFilingTargetDisposition.Current,
            (await IntakePromotionTarget.EvaluateAsync(db, caseId, staff.ReceiptId, default)).Disposition);
        Assert.Equal(CaseFilingTargetDisposition.Current,
            (await IntakePromotionTarget.EvaluateAsync(db, caseId, mergedRecord.ReceiptId, default)).Disposition);
        var replayCandidates = await harness.ListAsync(20);
        Assert.DoesNotContain(replayCandidates, item => item.ReceiptId == automatic.ReceiptId);
        Assert.Contains(replayCandidates, item => item.ReceiptId == staff.ReceiptId);
        Assert.Contains(replayCandidates, item => item.ReceiptId == mergedRecord.ReceiptId);
    }

    [Fact]
    public async Task AStartedAutomaticPlanWithNoImageWaitCanStillRecordItsFirstFileDuringAHold()
    {
        await using var harness = await Harness.CreateAsync();
        var caseId = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var now = DateTimeOffset.UtcNow;
        var receipt = await harness.AddReceiptAsync(caseId, ActorKind.SystemWorker, now.AddMinutes(-5),
            DocumentCustodyStatus.Pending, recordOccurrence: false);
        await using var db = await harness.Database.CreateContextAsync();
        db.ExternalWorkItems.Add(new ExternalWorkItemEntity
        {
            Id = Guid.NewGuid(), WorkId = caseId, Kind = ExternalWorkKinds.CaseFolderHold,
            OperationKey = EfCaseFolderHold.OperationKey(caseId), State = "pending", DueAtUtc = now
        });
        await db.SaveChangesAsync();

        harness.Commands.Reset();
        var candidate = Assert.Single(await harness.ListAsync(1));
        Assert.Equal(receipt.ReceiptId, candidate.ReceiptId);
        Assert.Equal(1, candidate.PlannedOccurrences);
        Assert.Equal(0, candidate.RecordedOccurrences);
        Assert.True(harness.Commands.Count <= 3, harness.Commands.Describe());
    }

    [Fact]
    public async Task APreparedImageWaitingOnAHeldCaseLeavesEverySweepFreeUntilRestoration()
    {
        await using var harness = await Harness.CreateAsync();
        var a = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var b = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var now = DateTimeOffset.UtcNow;
        var waiting = await harness.AddReceiptAsync(a, ActorKind.Staff, now.AddMinutes(-10));
        await using var db = await harness.Database.CreateContextAsync();
        var hash = await db.IntakeAssets.Where(item => item.IntakeReceiptId == waiting.ReceiptId)
            .Select(item => item.ContentHash).SingleAsync();
        var key = EfTriageCaseFilesCopy.FileKeyPrefix(Guid.NewGuid()) + Guid.NewGuid().ToString("N");
        await using (var transaction = await db.Database.BeginReadCommittedAsync(default))
        {
            await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, a,
                [new(key, DocumentSemanticRole.Image, "image/jpeg", hash)], now, default);
            db.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(), WorkId = a, Kind = ExternalWorkKinds.CaseFolderHold,
                OperationKey = EfCaseFolderHold.OperationKey(a), State = "pending", DueAtUtc = now
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // The first preparation still runs. The Triage copy owns the bytes
        // but has no version yet, so A cannot finish its plan during the hold.
        var sweep = harness.Sweep(new EfIntakeMutationStore(harness.Factory));
        Assert.Equal(new ReplayCaseFilingsResult(1, 1, 0, 0), await sweep.ExecuteAsync(1));
        var plan = await db.IntakeMutationHistory.SingleAsync(row => row.IntakeReceiptId == waiting.ReceiptId
            && row.EventType == EfCaseFilingReplayStore.PromotionStartedEventType);
        Assert.True(JsonSerializer.Deserialize<AutomaticCaseEvidencePromotionPlan>(plan.AfterJson!)!.WaitingForImages);

        // A previously confirmed photograph on B lets each staff arrival
        // complete in the real filer without requiring a remote write.
        await harness.AddReceiptAsync(b, ActorKind.SystemWorker, now.AddHours(-4), DocumentCustodyStatus.Confirmed);
        for (var index = 0; index < 2; index++)
        {
            var other = await harness.AddReceiptAsync(b, ActorKind.Staff, now.AddMinutes(-5 + index));
            Assert.Equal(other.ReceiptId, Assert.Single(await harness.ListAsync(1)).ReceiptId);
            var result = await sweep.ExecuteAsync(1);
            Assert.Equal(1, result.Candidates);
            Assert.Equal(0, result.Failures);
            Assert.True(await CompletedAsync(other.ReceiptId));
            Assert.False(await CompletedAsync(waiting.ReceiptId));
        }

        // The folder returned and the copy bound its claim to a version.
        await db.ExternalWorkItems.Where(row => row.WorkId == a)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, "completed").SetProperty(row => row.CompletedAtUtc, now));
        await harness.AddReceiptAsync(a, ActorKind.SystemWorker, now.AddHours(-4), DocumentCustodyStatus.Confirmed);
        var version = await db.Set<DocumentOccurrenceEntity>().Where(row => row.CaseId == a)
            .Select(row => row.VersionId).SingleAsync();
        await db.Set<CaseImageFilingEntity>().Where(row => row.OperationKey == key)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.VersionId, version));
        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 0, 0), await sweep.ExecuteAsync(1));
        Assert.True(await CompletedAsync(waiting.ReceiptId));
        Assert.Empty(await harness.ListAsync());

        Task<bool> CompletedAsync(Guid id) => db.IntakeMutationHistory.AnyAsync(row => row.IntakeReceiptId == id
            && row.EventType == EfCaseFilingReplayStore.PromotionCompletedEventType);
    }

    [Fact]
    public async Task FailedIntakeWithStaffLinkWaitsWithoutSpendingAttemptsOrTakingAPageSlot()
    {
        await using var harness = await Harness.CreateAsync();
        var heldCase = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var otherCase = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var now = DateTimeOffset.UtcNow;
        var held = await harness.AddReceiptAsync(heldCase, ActorKind.Staff, now.AddMinutes(-10));
        var other = await harness.AddReceiptAsync(otherCase, ActorKind.Staff, now.AddMinutes(-5));
        await using (var setup = await harness.Database.CreateContextAsync())
        {
            var receipt = await setup.IntakeReceipts.SingleAsync(item => item.Id == held.ReceiptId);
            var staged = await setup.IntakeStagedReceipts.SingleAsync(item => item.Id == held.StagedReceiptId);
            var work = await setup.IntakeWorkItems.SingleAsync(item => item.StagedReceiptId == held.StagedReceiptId);
            var link = await setup.IntakeManualAssociations.SingleAsync(item => item.IntakeReceiptId == held.ReceiptId);
            receipt.SourceChannel = "mailbox";
            staged.SourceChannel = "mailbox";
            work.State = "failed";
            work.ProcessedReceiptId = null;
            setup.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
            {
                Id = Guid.NewGuid(), IntakeReceiptId = held.ReceiptId, CaseId = heldCase,
                EventType = "intake_case_linked", ActorKind = nameof(ActorKind.Staff), ActorSubjectId = "test",
                ActorRolesJson = "[]", OperationKey = link.LastOperationKey, RequestFingerprint = new string('e', 64),
                OccurredAtUtc = now, AfterJson = "{\"TerminalFilingAuthorized\":true}"
            });
            await setup.SaveChangesAsync();
        }
        var initial = Assert.Single(await harness.ListAsync(), item => item.ReceiptId == held.ReceiptId);
        await harness.Store.RecordAsync(new(initial, CaseFilingReplayEvent.Failed, 1, "custody_dependency_failure", now), default);
        await using (var db = await harness.Database.CreateContextAsync())
        {
            db.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(), WorkId = heldCase, Kind = ExternalWorkKinds.CaseFolderHold,
                OperationKey = EfCaseFolderHold.OperationKey(heldCase), State = "pending", DueAtUtc = now
            });
            await db.SaveChangesAsync();
        }
        var page = await harness.ListAsync(1);
        Assert.Equal(other.ReceiptId, Assert.Single(page).ReceiptId);
        var promotion = new ScriptedPromotionStore(null);
        var swept = await harness.Sweep(promotion).ExecuteAsync(1);
        Assert.Equal(1, swept.Candidates);
        Assert.Equal(1, promotion.Calls);
        var holdKey = EfCaseFolderHold.OperationKey(heldCase);
        await using (var db = await harness.Database.CreateContextAsync())
        {
            Assert.Equal(1, await db.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == held.ReceiptId
                && item.EventType == EfCaseFilingReplayStore.ReplayFailedEventType));
            Assert.False(await db.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == held.ReceiptId
                && item.EventType == EfCaseFilingReplayStore.ReplayExhaustedEventType));
            await db.ExternalWorkItems.Where(item => item.OperationKey == holdKey)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.State, "completed"));
        }
        var resumed = Assert.Single(await harness.ListAsync(), item => item.ReceiptId == held.ReceiptId);
        Assert.Equal(1, resumed.FailedAttempts);
    }

    [Fact]
    public async Task TheGroupListingReturnsGroupMembersOnly()
    {
        await using var harness = await Harness.CreateAsync();
        var caseId = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var older = new DateTimeOffset(2031, 5, 1, 8, 0, 0, TimeSpan.Zero);
        var caseReceipt = await harness.AddReceiptAsync(caseId, ActorKind.Staff, older);
        var olderGroup = await harness.AddImageGroupAsync(older);
        var newerGroup = await harness.AddImageGroupAsync(older.AddHours(1));

        Assert.Equal(
            [olderGroup.ReceiptId, newerGroup.ReceiptId],
            await harness.GroupStore.ListPendingImageGroupReceiptsAsync(3));
        Assert.Equal([olderGroup.ReceiptId], await harness.GroupStore.ListPendingImageGroupReceiptsAsync(1));
        Assert.Contains(caseReceipt.ReceiptId, (await harness.ListAsync()).Select(item => item.ReceiptId));
    }

    /// <summary>
    /// A pipeline association to a Case it may no longer file on, or to a
    /// Triage Case, is neither listed
    /// nor evaluated one by one: the page uses a bounded number of statements
    /// regardless of how many there are (OO-1465-T5). With Engineer (ReportPreparation) is a state the
    /// pipeline files into, so it is listed.
    /// </summary>
    [Theory]
    [InlineData("report-sent", nameof(ActorKind.SystemWorker), nameof(CaseLifecycleState.ReportSent), false)]
    [InlineData("report-evidence", nameof(ActorKind.SystemWorker), nameof(CaseLifecycleState.NotReady), true)]
    [InlineData("cancelled", nameof(ActorKind.SystemWorker), nameof(CaseLifecycleState.PrincipalCancelled), false)]
    [InlineData("system-to-triage", nameof(ActorKind.SystemWorker), null, false)]
    public async Task AnIneligibleTargetIsNeitherListedNorEvaluated(
        string row,
        string actor,
        string? state,
        bool reportSent)
    {
        Assert.NotEmpty(row);
        await using var harness = await Harness.CreateAsync();
        var linkedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10);
        for (var index = 0; index < 12; index++)
        {
            var caseId = state is null
                ? await harness.AddTriageCaseAsync()
                : await harness.AddCaseAsync(Enum.Parse<CaseLifecycleState>(state), reportSent);
            await harness.AddReceiptAsync(caseId, Enum.Parse<ActorKind>(actor), linkedAtUtc.AddSeconds(index));
        }
        var withEngineer = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.ReportPreparation),
            ActorKind.SystemWorker,
            linkedAtUtc);
        harness.Commands.Reset();

        var listed = await harness.ListAsync();

        Assert.Equal([withEngineer.ReceiptId], listed.Select(item => item.ReceiptId));
        // The held Case set and the page; this page has no plan to read.
        Assert.True(harness.Commands.Count == 2, harness.Commands.Describe());
    }

    /// <summary>
    /// A pipeline filing that began before its Case's report was sent is
    /// listed for another try until it completes, by a whole look and by the
    /// looks between, and only inside its two hours (#3182). One that had not
    /// begun is not listed.
    /// </summary>
    [Fact]
    public async Task AFilingBegunBeforeTheReportWasSentIsListedUntilItCompletes()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var caseId = await harness.AddCaseAsync(CaseLifecycleState.ReportPreparation);
        var begun = await harness.AddReceiptAsync(
            caseId, ActorKind.SystemWorker, now.AddMinutes(-10), DocumentCustodyStatus.Pending, recordOccurrence: false);
        await harness.AddReceiptAsync(caseId, ActorKind.SystemWorker, now.AddMinutes(-10));
        await harness.AddReceiptAsync(
            caseId, ActorKind.SystemWorker, now.AddHours(-3), DocumentCustodyStatus.Pending, recordOccurrence: false);
        await harness.SetCaseStateAsync(caseId, CaseLifecycleState.ReportSent);
        await harness.AddActiveDeclaredSendAsync(caseId);
        var store = new EfCaseFilingReplayStore(
            harness.Factory, new UnavailableCaseCustody(), look: new CaseFilingReplayLook());
        var cutoff = IntakeEscapeWindow.LatestClosedStart(now);

        Assert.Equal(begun.ReceiptId, Assert.Single(await store.ListDueAsync(null, cutoff, 50, default)).ReceiptId);
        Assert.Equal(begun.ReceiptId, Assert.Single(await store.ListDueAsync(null, cutoff, 50, default)).ReceiptId);

        await harness.CompleteFilingAsync(begun);

        Assert.Empty(await store.ListDueAsync(null, cutoff, 50, default));
        Assert.Empty(await harness.ListAsync());
        await using var db = await harness.Database.CreateContextAsync();
        Assert.Equal(CaseFilingTargetDisposition.NotApplicable,
            (await IntakePromotionTarget.EvaluateAsync(db, caseId, begun.ReceiptId, default)).Disposition);
    }

    [Fact]
    public async Task APageIsThreeStatementsWhateverTheBacklog()
    {
        await using var harness = await Harness.CreateAsync();
        var linkedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10);
        for (var index = 0; index < 15; index++)
        {
            await harness.AddReceiptAsync(
                await harness.AddCaseAsync(CaseLifecycleState.Review),
                ActorKind.SystemWorker,
                linkedAtUtc.AddSeconds(index),
                DocumentCustodyStatus.Pending);
        }
        harness.Commands.Reset();

        var page = await harness.ListAsync(10);

        Assert.Equal(10, page.Count);
        Assert.All(page, item =>
        {
            Assert.Equal(1, item.PlannedOccurrences);
            Assert.Equal(1, item.RecordedOccurrences);
            Assert.Equal(1, item.PendingOccurrences);
        });
        Assert.True(harness.Commands.Count <= 3, harness.Commands.Describe());
        // The work items are joined on the receipt. A cross join compares
        // every association with every work item (#2641).
        Assert.True(
            harness.Commands.CountMentioning("CROSS JOIN [IntakeWorkItems]") == 0,
            harness.Commands.Describe());
    }

    [Fact]
    public async Task TheStoreClockIsTheDatabaseServersUtcTime()
    {
        await using var harness = await Harness.CreateAsync();
        var before = DateTimeOffset.UtcNow;

        var storeNow = await new EfIntakeStoreClock(harness.Factory).GetUtcNowAsync(default);

        Assert.Equal(TimeSpan.Zero, storeNow.Offset);
        Assert.InRange(storeNow, before.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    /// <summary>
    /// A pipeline association is listed for the
    /// existing two hours after it was made; a member of staff's is not
    /// windowed.
    /// </summary>
    [Fact]
    public async Task TheCutoffKeepsStaffAndDropsAnOldSystemAssociation()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var oldStaff = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff, now.AddHours(-3));
        var oldSystem = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.SystemWorker, now.AddHours(-3));
        var recentSystem = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.SystemWorker, now.AddMinutes(-90));

        var listed = (await harness.ListAsync()).Select(item => item.ReceiptId).ToArray();

        Assert.Contains(oldStaff.ReceiptId, listed);
        Assert.Contains(recentSystem.ReceiptId, listed);
        Assert.DoesNotContain(oldSystem.ReceiptId, listed);
    }

    /// <summary>
    /// With the Worker's memory, the looks of the 15 minutes after a look at
    /// every link list what that look listed, a link made since, and a
    /// pipeline link inside its two hours whose Case it may file on again. An
    /// older staff link that becomes due without a new link waits for the
    /// next whole look.
    /// </summary>
    [Fact]
    public async Task BetweenTwoWholeLooksOnlyAnOlderLinkThatBecomesDueWaits()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var late = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff, now.AddHours(-4));
        await harness.SetWorkStateAsync(late.StagedReceiptId, "processing");
        var waiting = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff, now.AddHours(-3));
        var pipeline = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.PrincipalCancelled), ActorKind.SystemWorker, now.AddMinutes(-90));
        var store = new EfCaseFilingReplayStore(
            harness.Factory, new UnavailableCaseCustody(), look: new CaseFilingReplayLook());

        Assert.Equal([waiting.ReceiptId], await ListAsync(now));

        await harness.SetWorkStateAsync(late.StagedReceiptId, "completed");
        await harness.SetCaseStateAsync(pipeline.CaseId, CaseLifecycleState.Review);
        var linked = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff, now);
        harness.Commands.Reset();
        Assert.Equal(
            [waiting.ReceiptId, pipeline.ReceiptId, linked.ReceiptId],
            await ListAsync(now.AddMinutes(1)));
        // The links to ask for, the held Cases and the page.
        Assert.True(harness.Commands.Count <= 3, harness.Commands.Describe());

        Assert.Equal(
            [late.ReceiptId, waiting.ReceiptId, pipeline.ReceiptId, linked.ReceiptId],
            await ListAsync(now + WholeLook.Interval));

        async Task<Guid[]> ListAsync(DateTimeOffset at) =>
            [.. (await store.ListDueAsync(null, IntakeEscapeWindow.LatestClosedStart(at), 50, default))
                .Select(item => item.ReceiptId)];
    }

    /// <summary>
    /// A filing first listed between two whole looks is remembered as one of
    /// the whole look's is: it is listed again once its link is older than the
    /// recent window, so its retry times hold.
    /// </summary>
    [Fact]
    public async Task AFilingFirstListedBetweenTwoWholeLooksKeepsBeingListed()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var receipt = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff,
            now - WholeLook.RecentWindow + TimeSpan.FromMinutes(1));
        await harness.SetWorkStateAsync(receipt.StagedReceiptId, "processing");
        var store = new EfCaseFilingReplayStore(
            harness.Factory, new UnavailableCaseCustody(), look: new CaseFilingReplayLook());

        Assert.Empty(await ListAsync(now));

        await harness.SetWorkStateAsync(receipt.StagedReceiptId, "completed");
        Assert.Equal([receipt.ReceiptId], await ListAsync(now));
        // The link is now older than the recent window.
        Assert.Equal([receipt.ReceiptId], await ListAsync(now.AddMinutes(2)));

        async Task<Guid[]> ListAsync(DateTimeOffset at) =>
            [.. (await store.ListDueAsync(null, IntakeEscapeWindow.LatestClosedStart(at), 50, default))
                .Select(item => item.ReceiptId)];
    }

    /// <summary>
    /// A look at every link stands only once its last page has been read: one
    /// that stopped at a full page is made again at the next run, and one read
    /// to its end leaves every page's links to the looks after it.
    /// </summary>
    [Fact]
    public async Task AWholeLookStandsOnceItsLastPageIsRead()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var cutoff = IntakeEscapeWindow.LatestClosedStart(now);
        var first = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff, now.AddHours(-4));
        var second = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review), ActorKind.Staff, now.AddHours(-3));
        var store = new EfCaseFilingReplayStore(
            harness.Factory, new UnavailableCaseCustody(), look: new CaseFilingReplayLook());

        Assert.Equal(first.ReceiptId, Assert.Single(await store.ListDueAsync(null, cutoff, 1, default)).ReceiptId);

        harness.Commands.Reset();
        CaseFilingReplayCursor? cursor = null;
        foreach (var expected in new[] { first, second })
        {
            var listed = Assert.Single(await store.ListDueAsync(cursor, cutoff, 1, default));
            Assert.Equal(expected.ReceiptId, listed.ReceiptId);
            cursor = new(listed.LinkedAtUtc, listed.ReceiptId);
        }
        Assert.Empty(await store.ListDueAsync(cursor, cutoff, 1, default));
        Assert.True(harness.Commands.CountMentioning("OPENJSON") == 0, harness.Commands.Describe());

        harness.Commands.Reset();
        Assert.Equal(
            [first.ReceiptId, second.ReceiptId],
            (await store.ListDueAsync(null, cutoff, 50, default)).Select(item => item.ReceiptId));
        Assert.True(harness.Commands.CountMentioning("OPENJSON") == 1, harness.Commands.Describe());
    }

    /// <summary>
    /// The SQL predicate mirrors <see cref="CaseFilingTargetRule"/>: over every
    /// state, report sent or not, a live lease or not, for
    /// both kinds of association, and over Triage Cases and origin receipts, a
    /// pair is listed exactly when the rule answers Current.
    /// </summary>
    [Fact]
    public async Task TheListingAgreesWithTheTargetRule()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var linkedAtUtc = now.AddMinutes(-10);
        var pairs = new List<(Guid CaseId, Guid ReceiptId)>();
        foreach (var actor in new[] { ActorKind.SystemWorker, ActorKind.Staff })
        {
            foreach (var state in Enum.GetValues<CaseLifecycleState>())
            {
                foreach (var reportSent in new[] { false, true })
                {
                    foreach (var leased in new[] { false, true })
                    {
                        var caseId = await harness.AddCaseAsync(
                            state, reportSent, leased ? now.AddHours(1) : now.AddMinutes(-1));
                        pairs.Add((caseId, (await harness.AddReceiptAsync(caseId, actor, linkedAtUtc)).ReceiptId));
                        pairs.Add((caseId, (await harness.AddReceiptAsync(
                            caseId, actor, linkedAtUtc, DocumentCustodyStatus.Pending, recordOccurrence: false)).ReceiptId));
                    }
                }
            }

            foreach (var hasTriage in new[] { false, true })
            {
                var caseId = await harness.AddTriageCaseAsync(hasTriage);
                pairs.Add((caseId, (await harness.AddReceiptAsync(caseId, actor, linkedAtUtc)).ReceiptId));
            }

            var origin = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
            var originReceipt = await harness.AddReceiptAsync(origin, actor, linkedAtUtc);
            await harness.MakeOriginAsync(origin, originReceipt.ReceiptId);
            pairs.Add((origin, originReceipt.ReceiptId));
        }

        var listed = (await harness.ListAsync(pairs.Count + 1)).Select(item => item.ReceiptId).ToHashSet();
        var current = new HashSet<Guid>();
        await using (var db = await harness.Database.CreateContextAsync())
        {
            foreach (var (caseId, receiptId) in pairs)
            {
                var target = await IntakePromotionTarget.EvaluateAsync(db, caseId, receiptId, default);
                if (target.Disposition == CaseFilingTargetDisposition.Current)
                {
                    current.Add(receiptId);
                }
            }
        }

        Assert.NotEmpty(current);
        Assert.True(current.Count < pairs.Count);
        Assert.Equal(current.Order(), listed.Order());
    }

    /// <summary>
    /// A non-transient fault records <c>replay_exhausted</c> at once and
    /// the receipt's work item stays completed; the next sweep does not list
    /// or attempt it.
    /// </summary>
    [Fact]
    public async Task ANonTransientReplayFailureIsNotRetriedOnTheNextSweep()
    {
        await using var harness = await Harness.CreateAsync();
        var seeded = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.NotReady),
            ActorKind.Staff,
            new DateTimeOffset(2026, 5, 2, 9, 0, 0, TimeSpan.Zero));
        var promotion = new ScriptedPromotionStore(new InvalidOperationException("The promotion plan cannot be read."));
        var sweep = harness.Sweep(promotion);

        var first = await sweep.ExecuteAsync(20);

        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 1, 1), first);
        Assert.Equal(1, promotion.Calls);
        await using (var verify = await harness.Database.CreateContextAsync())
        {
            var work = await verify.IntakeWorkItems.SingleAsync(item => item.StagedReceiptId == seeded.StagedReceiptId);
            Assert.Equal("completed", work.State);
            var exhausted = await verify.IntakeMutationHistory.SingleAsync(item =>
                item.IntakeReceiptId == seeded.ReceiptId && item.EventType == "replay_exhausted");
            Assert.Equal("unexpected_intake_processing_failure", exhausted.Reason);
            Assert.Equal(seeded.CaseId, exhausted.CaseId);
        }

        Assert.DoesNotContain(seeded.ReceiptId, (await harness.ListAsync()).Select(item => item.ReceiptId));
        var second = await sweep.ExecuteAsync(20);
        Assert.Equal(0, second.Candidates);
        Assert.Equal(1, promotion.Calls);
    }

    [Fact]
    public async Task FailedWorkWithoutReceiptBindingNeedsNewLinkAuthorityAndMatchingSourceBytes()
    {
        await using var harness = await Harness.CreateAsync();
        var seeded = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.NotReady), ActorKind.Staff, DateTimeOffset.UtcNow.AddMinutes(-5));
        string operationKey;
        await using (var db = await harness.Database.CreateContextAsync())
        {
            var receipt = await db.IntakeReceipts.SingleAsync(item => item.Id == seeded.ReceiptId);
            var staged = await db.IntakeStagedReceipts.SingleAsync(item => item.Id == seeded.StagedReceiptId);
            var work = await db.IntakeWorkItems.SingleAsync(item => item.StagedReceiptId == seeded.StagedReceiptId);
            var association = await db.IntakeManualAssociations.SingleAsync(item => item.IntakeReceiptId == seeded.ReceiptId);
            receipt.SourceChannel = "mailbox";
            staged.SourceChannel = "mailbox";
            work.State = "failed";
            work.ProcessedReceiptId = null;
            operationKey = association.LastOperationKey;
            await db.SaveChangesAsync();
        }
        Assert.Empty(await harness.ListAsync());
        await using (var db = await harness.Database.CreateContextAsync())
        {
            db.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
            {
                Id = Guid.NewGuid(), IntakeReceiptId = seeded.ReceiptId, CaseId = seeded.CaseId,
                EventType = "intake_case_linked", ActorKind = nameof(ActorKind.Staff), ActorSubjectId = "test",
                ActorRolesJson = "[]", OperationKey = operationKey, RequestFingerprint = new string('e', 64),
                OccurredAtUtc = DateTimeOffset.UtcNow, AfterJson = "{\"TerminalFilingAuthorized\":true}"
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(seeded.ReceiptId, Assert.Single(await harness.ListAsync()).ReceiptId);
        await using (var db = await harness.Database.CreateContextAsync())
        {
            await db.IntakeStagedReceipts.Where(item => item.Id == seeded.StagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SourceHash, new string('0', 64)));
        }
        Assert.Empty(await harness.ListAsync());
    }

    /// <summary>
    /// A transient fault records <c>replay_failed</c>; the page counts those
    /// rows for the current association only, and a recorded key counts as
    /// recorded.
    /// </summary>
    [Fact]
    public async Task AFailedAttemptIsCountedForTheCurrentLinkOnly()
    {
        await using var harness = await Harness.CreateAsync();
        var seeded = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review),
            ActorKind.Staff,
            DateTimeOffset.UtcNow.AddMinutes(-5));
        var sweep = harness.Sweep(new ScriptedPromotionStore(new TimeoutException("The filing connection timed out.")));

        var first = await sweep.ExecuteAsync(20);

        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 1, 0), first);
        var listed = Assert.Single(await harness.ListAsync());
        Assert.Equal(1, listed.FailedAttempts);
        Assert.NotNull(listed.LastFailedAtUtc);
        await harness.Store.RecordAsync(
            new(listed with { FailedAttempts = 0 }, CaseFilingReplayEvent.Failed, 1, "intake_processing_failure",
                DateTimeOffset.UtcNow),
            default);
        Assert.Equal(1, Assert.Single(await harness.ListAsync()).FailedAttempts);
        // The 30-second delay has not passed, so the next sweep does not try.
        Assert.Equal(0, (await sweep.ExecuteAsync(20)).Candidates);

        await harness.RelinkAsync(seeded.ReceiptId, DateTimeOffset.UtcNow.AddSeconds(1));

        var relinked = Assert.Single(await harness.ListAsync());
        Assert.Equal(0, relinked.FailedAttempts);
        Assert.Null(relinked.LastFailedAtUtc);
    }

    /// <summary>
    /// The listing names only a source the filer selects, so a listed pair
    /// is never one the filer answers has nothing to file, which would leave
    /// no row and be listed again every tick.
    /// </summary>
    [Theory]
    [InlineData("short-hash")]
    [InlineData("blank-file-name")]
    [InlineData("blank-media-type")]
    [InlineData("blank-storage-key")]
    public async Task ASourceTheFilerWouldNotSelectIsNotListed(string row)
    {
        await using var harness = await Harness.CreateAsync();
        var seeded = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.Review),
            ActorKind.Staff,
            DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Single(await harness.ListAsync());
        await using (var context = await harness.Database.CreateContextAsync())
        {
            var source = context.IntakeAssets.Where(item => item.IntakeReceiptId == seeded.ReceiptId);
            _ = row switch
            {
                "short-hash" => await source.ExecuteUpdateAsync(update =>
                    update.SetProperty(item => item.ContentHash, "d")),
                "blank-file-name" => await source.ExecuteUpdateAsync(update =>
                    update.SetProperty(item => item.FileName, " ")),
                "blank-media-type" => await source.ExecuteUpdateAsync(update =>
                    update.SetProperty(item => item.MediaType, " ")),
                _ => await source.ExecuteUpdateAsync(update =>
                    update.SetProperty(item => item.StorageKey, " "))
            };
        }

        Assert.Empty(await harness.ListAsync());
    }

    [Theory]
    [InlineData("pending", true, false)]
    [InlineData("unrecorded", false, true)]
    public async Task APlannedOccurrenceSetIsReplayedUnlessOneIsPending(string row, bool recordPending, bool replayed)
    {
        Assert.NotEmpty(row);
        await using var harness = await Harness.CreateAsync();
        var seeded = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.NotReady),
            ActorKind.Staff,
            new DateTimeOffset(2026, 5, 3, 9, 0, 0, TimeSpan.Zero),
            DocumentCustodyStatus.Pending,
            recordOccurrence: recordPending);
        var promotion = new ScriptedPromotionStore(null);

        var listed = Assert.Single(await harness.ListAsync());
        await harness.Sweep(promotion).ExecuteAsync(20);

        Assert.Equal(seeded.ReceiptId, listed.ReceiptId);
        Assert.Equal(1, listed.PlannedOccurrences);
        Assert.Equal(recordPending ? 1 : 0, listed.RecordedOccurrences);
        Assert.Equal(replayed ? 1 : 0, promotion.Calls);
    }

    /// <summary>
    /// A planned file removed from the Case is recorded: nothing is left to
    /// file for it (operator, 31 December 2026, #3145). Whether or not Box
    /// has its copy, it waits for nothing and the filer's plan step settles
    /// the set. A look between two whole looks, which the Worker makes almost
    /// every minute, counts it as the whole look does.
    /// </summary>
    [Theory]
    [InlineData(DocumentCustodyStatus.Pending)]
    [InlineData(DocumentCustodyStatus.Confirmed)]
    public async Task APlannedFileRemovedFromTheCaseCountsAsRecorded(DocumentCustodyStatus custody)
    {
        await using var harness = await Harness.CreateAsync();
        var seeded = await harness.AddReceiptAsync(
            await harness.AddCaseAsync(CaseLifecycleState.NotReady),
            ActorKind.Staff,
            new DateTimeOffset(2026, 5, 3, 9, 0, 0, TimeSpan.Zero),
            custody);
        await using (var context = await harness.Database.CreateContextAsync())
        {
            await context.Set<DocumentVersionEntity>()
                .Where(version => context.Set<CaseDocumentEntity>().Any(document =>
                    document.Id == version.DocumentId && document.CaseId == seeded.CaseId))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(version => version.IsLogicallyRemoved, true)
                    .SetProperty(version => version.IsCurrent, false));
        }
        var store = new EfCaseFilingReplayStore(
            harness.Factory, new UnavailableCaseCustody(), look: new CaseFilingReplayLook());
        var cutoff = IntakeEscapeWindow.LatestClosedStart(DateTimeOffset.UtcNow);

        var whole = Assert.Single(await store.ListDueAsync(null, cutoff, 50, default));
        harness.Commands.Reset();
        var between = Assert.Single(await store.ListDueAsync(null, cutoff, 50, default));
        // Only a look between two whole looks names the receipts it asks for.
        Assert.True(harness.Commands.CountMatching(text =>
            text.Contains("OPENJSON", StringComparison.Ordinal)
            && text.Contains("[IntakeManualAssociations]", StringComparison.Ordinal)) == 1, harness.Commands.Describe());
        foreach (var listed in new[] { whole, between })
        {
            Assert.Equal(seeded.ReceiptId, listed.ReceiptId);
            Assert.Equal(1, listed.PlannedOccurrences);
            Assert.Equal(1, listed.RecordedOccurrences);
            Assert.Equal(0, listed.PendingOccurrences);
        }

        var promotion = new ScriptedPromotionStore(null);
        await harness.Sweep(promotion).ExecuteAsync(20);
        Assert.Equal(1, promotion.Calls);
    }

    // An all-waiting plan opens an empty batch. Neither waiting nor
    // already-held pictures may reach the remote writer.
    private sealed class NoWritesExpected : ICaseArtifactCustody
    {
        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No picture should be written during this sweep.");
    }

    private sealed record SeededReceipt(Guid ReceiptId, Guid StagedReceiptId, Guid CaseId);

    /// <summary>The filer's plan step, failing with the given fault or answering that nothing is left to file.</summary>
    private sealed class ScriptedPromotionStore(Exception? fault) : IAutomaticCaseEvidencePromotionStore
    {
        public int Calls { get; private set; }

        public Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
            AutomaticCaseEvidencePromotionRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return fault is null
                ? Task.FromResult(new AutomaticCaseEvidencePromotionPreparation(
                    AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable))
                : Task.FromException<AutomaticCaseEvidencePromotionPreparation>(fault);
        }
    }

    /// <summary>
    /// #1981: an original report recording that waited for a Case
    /// editor stays listed until settled; recording or settling it twice
    /// writes nothing, and a later wait for the same pair is listed again.
    /// </summary>
    [Fact]
    public async Task AnOriginalReportRecordingWaitIsListedUntilSettled()
    {
        await using var harness = await Harness.CreateAsync();
        var caseId = await harness.AddCaseAsync(CaseLifecycleState.NotReady);
        var seeded = await harness.AddReceiptAsync(caseId, ActorKind.SystemWorker, DateTimeOffset.UtcNow);
        var deferrals = new EfOriginalReportRecognitionDeferrals(harness.Factory, TimeProvider.System);
        var waiting = new OriginalReportRecognitionDeferral(caseId, seeded.ReceiptId);

        await deferrals.RecordAsync(caseId, seeded.ReceiptId, 1, default);
        await deferrals.RecordAsync(caseId, seeded.ReceiptId, 1, default);
        Assert.Equal([waiting], await deferrals.ListAsync(50, default));

        await deferrals.SettleAsync(waiting, default);
        await deferrals.SettleAsync(waiting, default);
        Assert.Empty(await deferrals.ListAsync(50, default));

        await deferrals.RecordAsync(caseId, seeded.ReceiptId, 1, default);
        Assert.Equal([waiting], await deferrals.ListAsync(50, default));
        await deferrals.SettleAsync(waiting, default);
        Assert.Empty(await deferrals.ListAsync(50, default));

        await using var context = await harness.Database.CreateContextAsync();
        Assert.Equal(4, await context.IntakeMutationHistory.CountAsync(row => row.IntakeReceiptId == seeded.ReceiptId
            && (row.EventType == "original_report_recognition_deferred"
                || row.EventType == "original_report_recognition_settled")));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Guid principalId = Guid.NewGuid();
        private readonly Guid lineageId = Guid.NewGuid();
        private int nextSequence = 1;
        private int nextDocumentOrdinal = 1;

        private Harness(
            LocalDbTestDatabase database,
            IDbContextFactory<PegasusDbContext> factory,
            SqlStatementCounter commands)
        {
            Database = database;
            Factory = factory;
            Commands = commands;
            Store = new EfCaseFilingReplayStore(factory, new UnavailableCaseCustody());
            GroupStore = new EfIntakeSubmissionGroupStore(factory);
        }

        public LocalDbTestDatabase Database { get; }
        public IDbContextFactory<PegasusDbContext> Factory { get; }
        public EfCaseFilingReplayStore Store { get; }
        public EfIntakeSubmissionGroupStore GroupStore { get; }
        public SqlStatementCounter Commands { get; }

        public static async Task<Harness> CreateAsync()
        {
            var database = await LocalDbTestDatabase.CreateAsync();
            var commands = new SqlStatementCounter();
            var options = new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(database.ConnectionString)
                .AddInterceptors(commands);
            var harness = new Harness(database, new PooledDbContextFactory<PegasusDbContext>(options.Options), commands);
            await harness.SeedPrincipalAsync();
            return harness;
        }

        public Task<IReadOnlyList<CaseFilingReplayCandidate>> ListAsync(int maximumItems = 50) =>
            Store.ListDueAsync(
                null,
                IntakeEscapeWindow.LatestClosedStart(DateTimeOffset.UtcNow),
                maximumItems,
                default);

        public ReplayCaseFilings Sweep(IAutomaticCaseEvidencePromotionStore promotion) =>
            new(
                Store,
                new EfIntakeReceiptStore(Factory),
                new PromoteAssociatedIntakeCaseEvidence(null!, new NoWritesExpected(), promotion),
                TimeProvider.System,
                new EfIntakeStoreClock(Factory));

        public async Task<Guid> AddCaseAsync(
            CaseLifecycleState state,
            bool reportSent = false,
            DateTimeOffset? editLeaseExpiresAtUtc = null)
        {
            await using var context = await Database.CreateContextAsync();
            if (reportSent)
            {
                // Report-sent evidence is a full send record; the listing
                // reads only that the workflow names one.
                await context.Database.ExecuteSqlRawAsync("ALTER TABLE [CaseWorkflows] NOCHECK CONSTRAINT ALL");
            }

            var caseId = AddCase(context, "audit");
            var leased = editLeaseExpiresAtUtc is not null;
            context.CaseWorkflows.Add(new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = state.ToString(),
                Version = 1,
                ConcurrencyToken = Guid.NewGuid(),
                ReportSentEvidenceId = reportSent ? Guid.NewGuid() : null,
                EditLeaseHolder = leased ? "staff:test" : null,
                EditLeaseHolderKind = leased ? nameof(ActorKind.Staff) : null,
                EditLeaseTokenHash = leased ? new string('A', 64) : null,
                EditLeaseExpiresAtUtc = editLeaseExpiresAtUtc
            });
            await context.SaveChangesAsync();
            return caseId;
        }

        public async Task AddActiveDeclaredSendAsync(Guid caseId)
        {
            await using var context = await Database.CreateContextAsync();
            var generationId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            context.Set<CaseReportGenerationEntity>().Add(new CaseReportGenerationEntity
            {
                Id = generationId,
                CaseId = caseId,
                WorkId = caseId,
                CaseVersion = 1,
                SnapshotHash = string.Concat(generationId.ToString("N"), generationId.ToString("N")),
                SnapshotJson = "{}",
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(Pegasus.Core.Reports.CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = now,
                Version = 1
            });
            context.CaseDeclaredReportSends.Add(new CaseDeclaredReportSendEntity
            {
                Id = Guid.NewGuid(),
                WorkId = caseId,
                GenerationId = generationId,
                Channel = nameof(Pegasus.Core.Cases.ReportSendChannel.WhatsApp),
                MarkedAtUtc = now,
                MarkedByKind = nameof(ActorKind.Staff),
                MarkedBySubjectId = Guid.NewGuid().ToString("D"),
                CreditedEngineerId = Guid.NewGuid()
            });
            await context.SaveChangesAsync();
        }

        public async Task SetAssociationActorSubjectAsync(Guid receiptId, string actorSubjectId)
        {
            await using var context = await Database.CreateContextAsync();
            await context.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ActorSubjectId, actorSubjectId));
        }

        /// <summary>The completion the last confirmed file of a begun filing records.</summary>
        public async Task CompleteFilingAsync(SeededReceipt receipt)
        {
            await using var context = await Database.CreateContextAsync();
            context.Add(new IntakeMutationHistoryEntity
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = receipt.ReceiptId,
                CaseId = receipt.CaseId,
                EventType = "intake_case_evidence_promotion_completed",
                ActorKind = "SystemWorker",
                ActorSubjectId = "intake-processing",
                ActorRolesJson = "[]",
                Reason = "seed",
                OperationKey = AutomaticCaseEvidencePromotionOperationKey.Completion(receipt.ReceiptId, (long?)null),
                RequestFingerprint = new string('e', 64),
                OccurredAtUtc = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        public async Task SetWorkStateAsync(Guid stagedReceiptId, string state)
        {
            await using var context = await Database.CreateContextAsync();
            await context.IntakeWorkItems.Where(item => item.StagedReceiptId == stagedReceiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, state));
        }

        public async Task SetCaseStateAsync(Guid caseId, CaseLifecycleState state)
        {
            await using var context = await Database.CreateContextAsync();
            await context.CaseWorkflows.Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, state.ToString()));
        }

        public async Task<Guid> AddTriageCaseAsync(bool hasTriage = true)
        {
            await using var context = await Database.CreateContextAsync();
            var caseId = AddCase(context, "triage");
            if (hasTriage)
            {
                context.Triage.Add(new TriageEntity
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

            await context.SaveChangesAsync();
            return caseId;
        }

        public async Task MakeOriginAsync(Guid caseId, Guid receiptId)
        {
            await using var context = await Database.CreateContextAsync();
            await context.Cases.Where(item => item.Id == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.OriginIntakeReceiptId, (Guid?)receiptId));
        }

        public async Task<SeededReceipt> AddReceiptAsync(
            Guid caseId,
            ActorKind actor,
            DateTimeOffset linkedAtUtc,
            DocumentCustodyStatus? plannedCustody = null,
            bool recordOccurrence = true)
        {
            var token = Guid.NewGuid().ToString("N");
            var stagedReceiptId = Guid.NewGuid();
            var receiptId = Guid.NewGuid();
            var assetId = Guid.NewGuid();
            var hash = new string('d', 64);
            await using var context = await Database.CreateContextAsync();
            context.AddRange(
                ImageStagedReceipt(stagedReceiptId, token, hash, linkedAtUtc),
                ImageReceipt(receiptId, token, hash, linkedAtUtc),
                ImageSourceAsset(receiptId, hash, assetId),
                new IntakeManualAssociationEntity
                {
                    IntakeReceiptId = receiptId, CaseId = caseId, IsActive = true, Version = 1,
                    LinkedAtUtc = linkedAtUtc, ActorKind = actor.ToString(), ActorSubjectId = "test",
                    ActorRolesJson = "[]", LastOperationKey = $"link:{token}"
                },
                CompletedWork(stagedReceiptId, receiptId, $"case:{token}", linkedAtUtc),
                Evaluation(stagedReceiptId, receiptId, linkedAtUtc));
            if (plannedCustody is { } custody)
            {
                context.Add(new IntakeMutationHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptId,
                    CaseId = caseId,
                    EventType = "intake_case_evidence_promotion_started",
                    ActorKind = "SystemWorker",
                    ActorSubjectId = "intake-processing",
                    ActorRolesJson = "[]",
                    Reason = "seed",
                    OperationKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId),
                    RequestFingerprint = new string('e', 64),
                    OccurredAtUtc = linkedAtUtc,
                    AfterJson = JsonSerializer.Serialize(new AutomaticCaseEvidencePromotionPlan([assetId], true))
                });
                if (recordOccurrence)
                {
                    var documentId = Guid.NewGuid();
                    var versionId = Guid.NewGuid();
                    var ordinal = nextDocumentOrdinal++;
                    context.AddRange(
                        new CaseDocumentEntity
                        {
                            Id = documentId, CaseId = caseId, Ordinal = ordinal,
                            SourceOccurrenceIdentity = assetId.ToString("N")
                        },
                        new DocumentVersionEntity
                        {
                            Id = versionId, DocumentId = documentId, Version = 1, FileName = "case.jpg",
                            MediaType = "image/jpeg", ContentLength = 3, Sha256 = hash, CustodyStatus = custody,
                            CreatedAtUtc = linkedAtUtc, CreatedBy = "SystemWorker:intake-processing", IsCurrent = true
                        },
                        new DocumentOccurrenceEntity
                        {
                            Id = Guid.NewGuid(), CaseId = caseId, DocumentId = documentId, VersionId = versionId,
                            Ordinal = ordinal, SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.Intake,
                            SourceOccurrenceIdentity = assetId.ToString("N"), RecordedAtUtc = linkedAtUtc,
                            OperationKey = AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId)
                        });
                }
            }

            await context.SaveChangesAsync();
            return new(receiptId, stagedReceiptId, caseId);
        }

        /// <summary>An unlink and a later link to the same Case: a new association version and link time.</summary>
        public async Task RelinkAsync(Guid receiptId, DateTimeOffset linkedAtUtc, ActorKind actor = ActorKind.Staff)
        {
            await using var context = await Database.CreateContextAsync();
            await context.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.Version, item => item.Version + 2)
                    .SetProperty(item => item.LinkedAtUtc, linkedAtUtc)
                    .SetProperty(item => item.ActorKind, actor.ToString()));
        }

        public async Task<SeededReceipt> AddImageGroupAsync(DateTimeOffset receivedAtUtc)
        {
            var token = Guid.NewGuid().ToString("N");
            var stagedReceiptId = Guid.NewGuid();
            var receiptId = Guid.NewGuid();
            var groupId = Guid.NewGuid();
            var hash = new string('c', 64);
            await using var context = await Database.CreateContextAsync();
            context.AddRange(
                ImageStagedReceipt(stagedReceiptId, token, hash, receivedAtUtc),
                ImageReceipt(receiptId, token, hash, receivedAtUtc),
                ImageSourceAsset(receiptId, hash),
                new IntakeSubmissionGroupEntity
                {
                    Id = groupId, SourceChannel = "manual_upload", SubmissionToken = token,
                    ExpectedMemberCount = 2, Actor = "staff:test", ReceivedAtUtc = receivedAtUtc, Version = 1
                },
                new IntakeSubmissionGroupMemberEntity
                {
                    Id = Guid.NewGuid(), GroupId = groupId, Ordinal = 0, StagedReceiptId = stagedReceiptId,
                    SourceFileName = "group.jpg", SourceHash = hash, AddedAtUtc = receivedAtUtc
                },
                CompletedWork(stagedReceiptId, receiptId, $"group:{token}", receivedAtUtc),
                Evaluation(stagedReceiptId, receiptId, receivedAtUtc));
            await context.SaveChangesAsync();
            return new(receiptId, stagedReceiptId, Guid.Empty);
        }

        private Guid AddCase(PegasusDbContext context, string type)
        {
            var caseId = Guid.NewGuid();
            var sequence = nextSequence++;
            context.Cases.Add(new CaseEntity
            {
                Id = caseId, PrincipalId = principalId, SequenceLineageId = lineageId,
                Year = 2031, Sequence = sequence, Reference = $"REPL31{sequence:000}", Type = type,
                InitialState = type == "triage" ? null : "NotReady", CustodyState = "Pending",
                CreatedAtUtc = DateTimeOffset.UtcNow, Version = 1, ConcurrencyToken = Guid.NewGuid()
            });
            return caseId;
        }

        private async Task SeedPrincipalAsync()
        {
            await using var context = await Database.CreateContextAsync();
            var organizationId = Guid.NewGuid();
            context.AddRange(
                new OrganizationEntity { Role = "principal", Id = organizationId, Name = "Case filing replay test", Version = 0 },
                new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = DateTimeOffset.UtcNow },
                new PrincipalEntity
                {
                    Id = principalId, OrganizationId = organizationId, SequenceLineageId = lineageId,
                    Code = "REPL", IsActive = true, Version = 0
                });
            await context.SaveChangesAsync();
        }

        private static IntakeStagedReceiptEntity ImageStagedReceipt(
            Guid id, string token, string hash, DateTimeOffset receivedAtUtc) => new()
        {
            Id = id, SourceFileName = "case.jpg", MediaType = "image/jpeg", SourceLength = 3, SourceHash = hash,
            SourceChannel = "manual_upload", ExternalReceiptToken = token, ReceivedAtUtc = receivedAtUtc,
            Actor = "staff:test", StorageKey = $"manual/{token}", StagedAtUtc = receivedAtUtc
        };

        private static IntakeReceiptEntity ImageReceipt(
            Guid id, string token, string hash, DateTimeOffset receivedAtUtc) => new()
        {
            Id = id, SourceFileName = "case.jpg", MediaType = "image/jpeg", SourceLength = 3, SourceHash = hash,
            SourceChannel = "manual_upload", ExternalReceiptToken = token, ReceivedAtUtc = receivedAtUtc,
            ProcessedAtUtc = receivedAtUtc, SourceReaderKey = "test", SourceReaderVersion = "1", Version = 1,
            Decision = "needs_sorting", DecisionReason = "test",
            EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
            FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
            OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
        };

        private static IntakeAssetEntity ImageSourceAsset(Guid receiptId, string hash, Guid? assetId = null) => new()
        {
            Id = assetId ?? Guid.NewGuid(), IntakeReceiptId = receiptId, SourceLabel = "uploaded source",
            FileName = "case.jpg", MediaType = "image/jpeg", Kind = "source", Disposition = "source",
            ContentLength = 3, ContentHash = hash, StorageKey = $"retained/{receiptId:N}"
        };

        private static IntakeWorkItemEntity CompletedWork(
            Guid stagedReceiptId, Guid receiptId, string operationKey, DateTimeOffset completedAtUtc) => new()
        {
            Id = Guid.NewGuid(), StagedReceiptId = stagedReceiptId, OperationKey = operationKey,
            State = "completed", AttemptCount = 1, DueAtUtc = completedAtUtc,
            ProcessedReceiptId = receiptId, CompletedAtUtc = completedAtUtc
        };

        private static IntakeEvaluationEntity Evaluation(
            Guid stagedReceiptId, Guid receiptId, DateTimeOffset evaluatedAtUtc) => new()
        {
            Id = Guid.NewGuid(), StagedReceiptId = stagedReceiptId, ProcessedReceiptId = receiptId,
            Revision = 1, EvaluatedAtUtc = evaluatedAtUtc
        };

        public async ValueTask DisposeAsync() => await Database.DisposeAsync();
    }
}
