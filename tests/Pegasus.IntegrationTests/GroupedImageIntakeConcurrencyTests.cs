using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using SkiaSharp;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Reproduces the production race directly against LocalDB — two
/// members of one image group processed by independent, concurrent durable
/// work items must never split (one registered, the sibling stranded at
/// <c>needs_sorting</c> through the instruction fallback). Also covers the
/// reconciliation sweep that recovers a straggler exactly like the production
/// evidence (a receipt that lost its registration race and was left with
/// neither an Image Intake nor an Unidentified reference) without manual SQL.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class GroupedImageIntakeConcurrencyTests
{
    private const int Iterations = 12;

    [Fact]
    public async Task UnreadableImageGroupHasOneUnidentifiedOutcomeAndLeavesTheSweep()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        await using var scope = factory.Services.CreateAsyncScope();
        var groupStore = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
        var group = Assert.IsType<IntakeSubmissionGroup>(await groupStore.GetAsync(groupId));
        var processor = IntakeWebDriver.CreateProcessor(scope.ServiceProvider);
        foreach (var member in group.Members)
        {
            await processor.ExecuteAsync(member.StagedReceiptId);
        }

        var item = Assert.Single(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        Assert.Equal(UnidentifiedOrigin.SubmissionGroup(groupId), item.Origin);
        Assert.Equal(UnidentifiedReasonCode.NoUsableIdentification, item.ReasonCode);
        Assert.Empty(await groupStore.ListPendingImageGroupReceiptsAsync(1));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        // The group resolved Unidentified, so every member is in holding.
        var custody = await MemberCustodyAsync(factory, groupId);
        Assert.Equal(2, custody.Length);
        Assert.All(custody, state => Assert.Equal("confirmed", state));
    }

    /// <summary>
    /// A group with a member that never arrives holds nothing while it is
    /// pending, a redelivery past the window included; the sweep's escape then
    /// holds every member that has a receipt before it registers the group
    /// Unidentified. The window is judged on the SQL
    /// server's clock, so the group's stored receipt time is moved back rather
    /// than the application clock forward.
    /// </summary>
    [Fact]
    public async Task AMissingMemberGroupHoldsNothingThenEveryMemberAtTheEscape()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        Guid firstStagedReceiptId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId);
            firstStagedReceiptId = group!.Members.Single(member => member.Ordinal == 0).StagedReceiptId;
            await new DispatchPendingIntakeWork(
                scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>()).ExecuteAsync(10);
        }

        // Only the first member is processed: its group waits for the second.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Equal(
                QueuedIntakeProcessingOutcome.RetryScheduled,
                await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(firstStagedReceiptId));
        }
        await BackDateGroupPastTheWindowAsync(factory, groupId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Equal(
                QueuedIntakeProcessingOutcome.RetryScheduled,
                await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(firstStagedReceiptId));
        }
        Assert.Null(Assert.Single(await MemberCustodyAsync(factory, groupId)));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var processor = IntakeWebDriver.CreateProcessor(scope.ServiceProvider);
            var result = await ActivatorUtilities.CreateInstance<ReconcileGroupedImageIntake>(
                    scope.ServiceProvider, (IProcessQueuedIntake)processor)
                .ExecuteAsync(10);
            Assert.Equal(new ReconcileGroupedImageIntakeResult(1, 1, 1, 0), result);
            var item = Assert.Single(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
            Assert.Equal(UnidentifiedOrigin.SubmissionGroup(groupId), item.Origin);
        }
        Assert.Equal("confirmed", Assert.Single(await MemberCustodyAsync(factory, groupId)));
    }

    /// <summary>
    /// The group read carries the SQL server's clock, read in the same
    /// statement, not the application's: the factory's clock stands in 2031.
    /// </summary>
    [Fact]
    public async Task TheGroupReadCarriesTheSqlClockNotTheApplicationClock()
    {
        var commands = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: commands);
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        await using var scope = factory.Services.CreateAsyncScope();
        commands.Reset();
        var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId);

        var readAtUtc = Assert.IsType<DateTimeOffset>(group!.ReadAtUtc);
        Assert.InRange(readAtUtc, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Equal(1, commands.CountMentioning("SYSUTCDATETIME()"));
    }

    [Fact]
    public async Task ConcurrentGroupMembersNeverSplitAcrossRepeatedRuns()
    {
        var clock = new AdvanceableTimeProvider(new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero));
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            timeProvider: clock,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);

        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
            var upload = await IntakeWebDriver.PostUploadManyAsync(
                client,
                form.AntiforgeryToken,
                form.ExternalReceiptToken,
                [
                    ($"overview-{iteration}.png", "image/png", TinyPngBytes),
                    ($"close-up-{iteration}.png", "image/png", TinyPngBytes)
                ]);
            Assert.Equal(System.Net.HttpStatusCode.Redirect, upload.StatusCode);
            var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

            Guid[] stagedReceiptIds;
            await using (var lookupScope = factory.Services.CreateAsyncScope())
            {
                var groups = lookupScope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
                var group = await groups.GetAsync(groupId)
                    ?? throw new InvalidOperationException("The submission group was not persisted.");
                stagedReceiptIds = group.Members
                    .OrderBy(member => member.Ordinal)
                    .Select(member => member.StagedReceiptId)
                    .ToArray();
            }
            Assert.Equal(2, stagedReceiptIds.Length);

            // ProcessQueuedIntake.ExecuteAsync only claims work already
            // dispatched/dispatching/processing; move both members past
            // pending->dispatched first (no-op enqueue -- the actual
            // processing below is what races) so the concurrent race is the
            // ClaimProcessingAsync/CompleteProcessingAsync/automation path
            // itself, exactly like two independent queue-trigger deliveries.
            await using (var dispatchOnlyScope = factory.Services.CreateAsyncScope())
            {
                var dispatchOnly = new DispatchPendingIntakeWork(
                    dispatchOnlyScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                    new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                    clock);
                await dispatchOnly.ExecuteAsync(10);
            }

            // The race itself: both members' durable work processed by
            // independent, concurrent scopes -- mirrors two independent
            // Worker queue-trigger invocations racing the same group.
            await Task.WhenAll(stagedReceiptIds.Select(
                id => ProcessWithDeadlockRetryAsync(factory.Services, id)));

            // A member whose own outcome is still pending after the race
            // is recovered one of two ways: if it was deferred (this
            // ticket's fix -- GroupPending, work item left Completed),
            // calling ProcessQueuedIntake again directly is safe and cheap
            // (the replay branch, same mechanism the reconciliation sweep
            // uses). If instead a genuine transient fault hit the
            // evaluation phase itself (pre-existing, unrelated retry
            // machinery), the work item is RetryScheduled with a future
            // due time and needs a real dispatch pass once that time
            // arrives -- advance the clock and dispatch to cover it.
            for (var round = 0; round < 6 && !await AllMembersRegisteredAsync(stagedReceiptIds); round++)
            {
                await Task.WhenAll(stagedReceiptIds.Select(
                    id => ProcessWithDeadlockRetryAsync(factory.Services, id)));
                clock.Advance(TimeSpan.FromMinutes(3));
                await using var redriveScope = factory.Services.CreateAsyncScope();
                var redriveDispatcher = new DispatchPendingIntakeWork(
                    redriveScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                    new ImmediateEnqueuer(factory.Services),
                    clock);
                await redriveDispatcher.ExecuteAsync(10);
            }

            await using var assertScope = factory.Services.CreateAsyncScope();
            var receiptQueries = assertScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var imageIntakeQueries = assertScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
            var assertWorkStore = assertScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var receipts = new List<IntakeReceipt>();
            foreach (var stagedReceiptId in stagedReceiptIds)
            {
                var completed = await assertWorkStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None);
                if (completed is null)
                {
                    var workItem = await IntakeWorkItemReads.FindAsync(assertScope.ServiceProvider, stagedReceiptId);
                    Assert.Fail(
                        $"iteration={iteration} stagedReceiptId={stagedReceiptId} has no completed evaluation. " +
                        $"workItem: State={workItem?.State} Attempts={workItem?.AttemptCount} Due={workItem?.DueAtUtc} " +
                        $"Lease={workItem?.LeaseToken} LeaseExpires={workItem?.LeaseExpiresAtUtc} FailureCode={workItem?.FailureCode}");
                }

                var receipt = await receiptQueries.GetAsync(completed!.ProcessedReceiptId, CancellationToken.None);
                Assert.NotNull(receipt);
                receipts.Add(receipt!);
            }

            var references = new HashSet<string>(StringComparer.Ordinal);
            var intakeIds = new HashSet<Guid>();
            foreach (var receipt in receipts)
            {
                // The one atomic outcome, on every run: registered, never a
                // stranded needs_sorting/instruction-fallback escape.
                Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt.Decision);
                var detail = await imageIntakeQueries.GetByOriginReceiptAsync(receipt.Id, CancellationToken.None);
                Assert.NotNull(detail);
                Assert.Equal("AB12CDE", detail!.Record.NormalizedVehicleRegistration);
                Assert.Equal(groupId, detail.Record.SubmissionGroupId);
                references.Add(detail.Record.ImageIntakeReference);
                intakeIds.Add(detail.Record.Id);
            }

            // The group is the registration unit — every member
            // resolves to the SAME single ImageIntake (one reference, one
            // row), never one registration per member.
            Assert.Single(references);
            Assert.Single(intakeIds);
        }

        async Task<bool> AllMembersRegisteredAsync(IReadOnlyList<Guid> stagedReceiptIds)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var receiptQueries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            foreach (var stagedReceiptId in stagedReceiptIds)
            {
                var completed = await workStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None);
                if (completed is null)
                {
                    return false;
                }

                var receipt = await receiptQueries.GetAsync(completed.ProcessedReceiptId, CancellationToken.None);
                if (receipt?.Decision != IntakeDecision.ImageIntakeRegistered)
                {
                    return false;
                }
            }

            return true;
        }
    }

    [Fact]
    public async Task AMatchingManualUploadRegistersImmediatelyWithoutWaitingForTheEscapeWindow()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        _ = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "NOWAIT-01");
        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .ListPendingImageGroupReceiptsAsync(10));
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeclaredImageAbandonedBeforeProcessingReleasesItsClaim(bool poisoned)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DUP-ABANDONED-01");
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadAsync(client, form.AntiforgeryToken, "waiting.png", "image/png",
            TinyPngBytes, form.ExternalReceiptToken, declaredCaseId: caseId);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var stage = await db.IntakeStagedReceipts.SingleAsync(row => row.ExternalReceiptToken == form.ExternalReceiptToken);
        var original = await db.Set<CaseImageFilingEntity>().AsNoTracking().SingleAsync(row =>
            row.StagedReceiptId == stage.Id && row.OwnsHash);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        var now = DateTimeOffset.UtcNow;
        if (poisoned)
        {
            await store.MarkPoisonedAsync(stage.Id, now, CancellationToken.None);
        }
        else
        {
            var work = await db.IntakeWorkItems.SingleAsync(row => row.StagedReceiptId == stage.Id);
            work.State = "processing";
            work.LeaseToken = Guid.NewGuid().ToString("N");
            work.AttemptCount = 5;
            work.LeaseExpiresAtUtc = now.AddMinutes(-1);
            await db.SaveChangesAsync();
            await store.RecoverInterruptedWorkAsync(now, now.AddMinutes(-5), 10, CancellationToken.None);
        }

        var ended = await db.Set<CaseImageFilingEntity>().AsNoTracking().SingleAsync(row => row.Id == original.Id);
        Assert.False(ended.OwnsHash);
        Assert.NotNull(ended.ReleasedAtUtc);
        await using var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None);
        var retry = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId,
            [new(original.OperationKey, DocumentSemanticRole.Image, stage.MediaType, stage.SourceHash,
                StagedReceiptId: stage.Id)], now, CancellationToken.None);
        Assert.True(retry[original.OperationKey].OwnsHash);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task ADeclaredUploadAfterStaffRemovalOffersAnOverrideAndNeverRestoresTheOldVersion()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DUP-REMOVED-01");
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);

        await SubmitDeclaredPictureAsync(factory, client, caseId, "first.png");
        await using var check = await (await factory.DatabaseAsync).CreateContextAsync();
        var old = await check.Set<CaseImageFilingEntity>()
            .SingleAsync(row => row.CaseId == caseId && row.OwnsHash);
        var removed = await check.Set<DocumentVersionEntity>().SingleAsync(row => row.Id == old.VersionId);
        removed.IsLogicallyRemoved = true;
        removed.IsCurrent = false;
        await check.SaveChangesAsync();

        var repeated = await SubmitDeclaredPictureAsync(factory, client, caseId, "renamed.png");
        using var response = await client.GetAsync($"/Upload/Status/{repeated:D}?handler=Status");
        using var poll = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(poll.RootElement.GetProperty("moving").GetBoolean());
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{repeated:D}");
        Assert.Contains("data-upload-override", html, StringComparison.Ordinal);
        Assert.Contains("renamed.png", html, StringComparison.Ordinal);
        Assert.Contains("A duplicate image was found.", html, StringComparison.Ordinal);
        Assert.True((await check.Set<DocumentVersionEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == removed.Id)).IsLogicallyRemoved);
        Assert.Single(await check.Set<DocumentOccurrenceEntity>().Where(item =>
            item.CaseId == caseId && item.SemanticRole == DocumentSemanticRole.Image).ToListAsync());
    }

    [Fact]
    public async Task AnOverrideOnACaseWithItsImagesIncompleteCompletesThemForTheMemberOfStaff()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DUP-OVERRIDE-01", imagesComplete: false);
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);

        // The Case's only picture is removed and its images stand incomplete,
        // as CS26005-p's did (#3144).
        await SubmitDeclaredPictureAsync(factory, client, caseId, "first.png");
        await using (var arrange = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var old = await arrange.Set<CaseImageFilingEntity>()
                .SingleAsync(row => row.CaseId == caseId && row.OwnsHash);
            var removed = await arrange.Set<DocumentVersionEntity>().SingleAsync(row => row.Id == old.VersionId);
            removed.IsLogicallyRemoved = true;
            removed.IsCurrent = false;
            (await arrange.Cases.SingleAsync(row => row.Id == caseId)).ImagesComplete = false;
            await arrange.SaveChangesAsync();
        }

        var repeated = await SubmitDeclaredPictureAsync(factory, client, caseId, "renamed.png");
        var staff = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        UploadImageOffer choice;
        await using (var review = factory.Services.CreateAsyncScope())
        {
            choice = Assert.Single(await review.ServiceProvider.GetRequiredService<IUploadImageReview>()
                .ListAsync(repeated, false, staff, CancellationToken.None));
        }
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client),
            ["filingId"] = choice.FilingId.ToString("D"),
            ["caseVersion"] = choice.CaseVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["confirmedCaseId"] = caseId.ToString("D")
        });
        using var response = await client.PostAsync($"/Upload/Status/{repeated:D}?handler=Override", body);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        await using var check = await (await factory.DatabaseAsync).CreateContextAsync();
        var overridden = await check.Set<CaseImageFilingEntity>().AsNoTracking()
            .SingleAsync(row => row.CaseId == caseId && row.OverriddenAtUtc != null);
        Assert.Equal(DocumentCustodyStatus.Confirmed, await check.Set<DocumentVersionEntity>().AsNoTracking()
            .Where(row => row.Id == overridden.VersionId).Select(row => row.CustodyStatus).SingleAsync());
        Assert.True(await check.Cases.AsNoTracking()
            .Where(row => row.Id == caseId).Select(row => row.ImagesComplete).SingleAsync());
        var completion = await check.CaseWorkflowEvents.AsNoTracking().SingleAsync(row => row.CaseId == caseId
            && row.EventType == EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind);
        Assert.Equal(nameof(ActorKind.Staff), completion.ActorKind);
        Assert.Equal(staff.SubjectId, completion.ActorSubjectId);
        Assert.Equal("Confirmed image addition completed the Case's images.", completion.Reason);
    }

    private static async Task<Guid> SubmitDeclaredPictureAsync(
        IntakeWebApplicationFactory factory, HttpClient client, Guid caseId, string name)
    {
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadAsync(client, form.AntiforgeryToken, name, "image/png",
            TinyPngBytes, form.ExternalReceiptToken, declaredCaseId: caseId);
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        return await db.IntakeStagedReceipts.Where(row => row.ExternalReceiptToken == form.ExternalReceiptToken)
            .Select(row => row.Id).SingleAsync();
    }

    [Fact]
    public async Task ADuplicateManualUploadWhoseFilesAreAllOnOneCaseClosesAsDiscardedWithZeroImageRecordsUnidentifiedOrHolding()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DUP-CLOSE-01");
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);

        byte[] photoOne = [.. TinyPngBytes, 1];
        byte[] photoTwo = [.. TinyPngBytes, 2];

        // File both photos onto the Case first via declared Case uploads.
        var form1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var declared1 = await IntakeWebDriver.PostUploadAsync(
            client, form1.AntiforgeryToken, "photo-1.png", "image/png", photoOne,
            form1.ExternalReceiptToken, declaredCaseId: caseId);
        var declaredReceipt1 = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(factory, declared1));

        var form2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var declared2 = await IntakeWebDriver.PostUploadAsync(
            client, form2.AntiforgeryToken, "photo-2.png", "image/png", photoTwo,
            form2.ExternalReceiptToken, declaredCaseId: caseId);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, declared2);

        // Now submit the exact same bytes as a 2-file bare manual group AND as a 1-file bare manual upload.
        var groupForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var bareGroup = await IntakeWebDriver.PostUploadManyAsync(
            client, groupForm.AntiforgeryToken, groupForm.ExternalReceiptToken,
            [("photo-1.png", "image/png", photoOne), ("photo-2.png", "image/png", photoTwo)]);
        var groupId = Guid.Parse(bareGroup.Location!.OriginalString.Split('/').Last());
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, bareGroup);

        var singleForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var bareSingle = await IntakeWebDriver.PostUploadAsync(
            client, singleForm.AntiforgeryToken, "photo-1.png", "image/png", photoOne,
            singleForm.ExternalReceiptToken);
        var singleStagedId = IntakeWebDriver.ReceiptId(bareSingle);
        var singleReceiptId = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(factory, bareSingle));

        // Zero ImageIntakes, zero Unidentified items, zero CreateImageCaseCustody work, zero Box holding.
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
            var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            var group = Assert.IsType<IntakeSubmissionGroup>(await groups.GetAsync(groupId));
            Assert.NotNull(group.Discard);
            Assert.Equal(nameof(ActorKind.SystemWorker), group.Discard!.ActorKind);
            Assert.Empty(await groups.ListPendingImageGroupReceiptsAsync(10));
        }

        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            Assert.False(await db.ExternalWorkItems.AsNoTracking()
                .AnyAsync(item => item.Kind == ExternalWorkKinds.CreateImageCaseCustody));
            var history = await db.IntakeSubmissionGroupHistory.AsNoTracking()
                .Where(item => item.GroupId == groupId && item.EventType == "submission_discarded")
                .ToListAsync();
            Assert.Single(history);
            Assert.Equal(nameof(ActorKind.SystemWorker), history[0].ActorKind);

            var singleAssets = await db.IntakeAssets.AsNoTracking()
                .Where(item => item.IntakeReceiptId == singleReceiptId)
                .ToListAsync();
            Assert.All(singleAssets, asset =>
            {
                Assert.Null(asset.CustodyStatus);
                Assert.Null(asset.BoxParentFolderId);
            });
        }

        // Both old upload URLs show the existing discarded wording.
        var groupHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains("Upload discarded", groupHtml, StringComparison.Ordinal);
        var singleHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{singleStagedId:D}");
        Assert.Contains("Upload discarded", singleHtml, StringComparison.Ordinal);

        Assert.Contains("A duplicate image was found.", singleHtml, StringComparison.Ordinal);
        Assert.Contains("data-upload-override", singleHtml, StringComparison.Ordinal);
        Assert.Equal(2, groupHtml.Split("data-upload-override", StringSplitOptions.None).Length - 1);

        await using (var review = factory.Services.CreateAsyncScope())
        {
            var staff = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var pictures = await review.ServiceProvider.GetRequiredService<IUploadImageReview>()
                .ListAsync(groupId, true, staff, CancellationToken.None);
            Assert.Equal(2, pictures.Count);
            var choice = pictures[0];
            var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            async Task OverrideAsync(Guid surface, Guid destination, long version)
            {
                using var body = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = antiforgery,
                    ["filingId"] = choice.FilingId.ToString("D"),
                    ["caseVersion"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["confirmedCaseId"] = destination.ToString("D")
                });
                using var response = await client.PostAsync($"/Upload/Group/{surface:D}?handler=Override", body);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            }

            await OverrideAsync(groupId, Guid.Empty, choice.CaseVersion);
            await OverrideAsync(groupId, Guid.NewGuid(), choice.CaseVersion);
            await OverrideAsync(Guid.NewGuid(), caseId, choice.CaseVersion);
            await OverrideAsync(groupId, caseId, choice.CaseVersion - 1);
            await using var check = await (await factory.DatabaseAsync).CreateContextAsync();
            var decisions = check.Set<CaseImageFilingEntity>().AsNoTracking().Where(item => item.CaseId == caseId);
            var result = review.ServiceProvider.GetRequiredService<IUploadImageReview>();
            var memberIds = await check.IntakeWorkItems.Where(work => work.ProcessedReceiptId != null
                && check.IntakeSubmissionGroupMembers.Any(member => member.GroupId == groupId
                    && member.StagedReceiptId == work.StagedReceiptId))
                .Select(work => work.ProcessedReceiptId!.Value).ToArrayAsync();
            Assert.Equal(["photo-1.png", "photo-2.png"],
                await result.FilesAlreadyHeldAsync(memberIds, null, default));
            Assert.False(await decisions.AnyAsync(item => item.OverriddenAtUtc != null));
            await OverrideAsync(groupId, caseId, choice.CaseVersion);
            await OverrideAsync(groupId, caseId, choice.CaseVersion);
            var overridden = await decisions.SingleAsync(item => item.OverriddenAtUtc != null);
            Assert.Equal(choice.FilingId, overridden.Id);
            Assert.Equal(pictures[1].FileName, Assert.Single(await result.FilesAlreadyHeldAsync(memberIds, null, default)));
            Assert.False(overridden.OwnsHash);
            Assert.NotNull(overridden.VersionId);
            Assert.Equal(staff.SubjectId, overridden.OverriddenBy);
            Assert.Equal(2, await decisions.CountAsync(item => item.OwnsHash));
            Assert.Equal(3, await check.Set<DocumentOccurrenceEntity>().CountAsync(item =>
                item.CaseId == caseId && item.SemanticRole == DocumentSemanticRole.Image));
            Assert.False(await check.CaseWorkflowEvents.AnyAsync(item =>
                item.CaseId == caseId && item.EventType == CaseImageFiling.DuplicateEvent));
            var reviewed = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
            Assert.Contains("Upload discarded", reviewed, StringComparison.Ordinal);
            Assert.Equal(1, reviewed.Split("data-upload-override", StringSplitOptions.None).Length - 1);
        }

        // Even if the Case copy is later unlinked, replay and sweep still never register the discarded uploads.
        await using (var unlinkScope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var workflows = unlinkScope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>();
            var leases = unlinkScope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var receipts = unlinkScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var mutations = unlinkScope.ServiceProvider.GetRequiredService<IIntakeMutationStore>();
            var workflow = await workflows.GetAsync(caseId, CancellationToken.None);
            var lease = await leases.ClaimAsync(
                new ClaimCaseEditLeaseRequest(caseId, workflow!.Version, actor, "unlink-case-copy-lease"),
                CancellationToken.None);
            var receipt = await receipts.GetAsync(declaredReceipt1, CancellationToken.None);
            await mutations.ReverseLinkAsync(
                new(declaredReceipt1, caseId, receipt!.Version, lease.Version, lease.Token,
                    actor, "unlink-case-copy", "Unlinked after duplicate group closed."),
                DateTimeOffset.UtcNow, CancellationToken.None);

            await IntakeWebDriver.ReplayCompletedWorkAsync(unlinkScope.ServiceProvider, singleReceiptId);
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(unlinkScope.ServiceProvider);
            Assert.Empty(await unlinkScope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    [Fact]
    public async Task AMixedManualGroupWithCoveredImageAndUnmatchedDocumentSuppressesRegistrationWithoutDiscardingTheGroup()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "MIXED-DUP-01");

        byte[] photoBytes = [.. TinyPngBytes, 7];
        var declaredForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var declared = await IntakeWebDriver.PostUploadAsync(
            client, declaredForm.AntiforgeryToken, "photo.png", "image/png", photoBytes,
            declaredForm.ExternalReceiptToken, declaredCaseId: caseId);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, declared);

        // Bare 2-file upload: same photo + an unmatched instruction email NOT on the Case.
        var unmatchedEmail = IntakeTestEvidence.CreateEmail(
            "unmatched-estimate.eml",
            "QDOS instruction\r\nClaimant Name: Mixed Claimant\r\nClaim Number: MIXED-NEW-99\r\nVehicle Registration: XY99 ZZZ");
        var groupForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var bareGroup = await IntakeWebDriver.PostUploadManyAsync(
            client, groupForm.AntiforgeryToken, groupForm.ExternalReceiptToken,
            [
                ("photo.png", "image/png", photoBytes),
                (unmatchedEmail.FileName, unmatchedEmail.MediaType, unmatchedEmail.Content)
            ]);
        var groupId = Guid.Parse(bareGroup.Location!.OriginalString.Split('/').Last());
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, bareGroup);

        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
        var group = Assert.IsType<IntakeSubmissionGroup>(await groups.GetAsync(groupId));
        // The group is NOT discarded so staff keep their review of the unmatched document.
        Assert.Null(group.Discard);
        Assert.Empty(await groups.ListPendingImageGroupReceiptsAsync(10));
    }

    [Fact]
    public async Task ActualEfReverseLinkPreventsLaterRegistrationAndSkipsSweep()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "REV-LINK-01");

        // Declared Case upload links the manual receipt in the uploading staff member's name.
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var declared = await IntakeWebDriver.PostUploadAsync(
            client, form.AntiforgeryToken, "photo.png", "image/png", [.. TinyPngBytes, 9],
            form.ExternalReceiptToken, declaredCaseId: caseId);
        var receiptId = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(factory, declared));

        // Reverse that link through the real EF mutation store.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var workflows = scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>();
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var mutations = scope.ServiceProvider.GetRequiredService<IIntakeMutationStore>();
            var workflow = await workflows.GetAsync(caseId, CancellationToken.None);
            var lease = await leases.ClaimAsync(
                new ClaimCaseEditLeaseRequest(caseId, workflow!.Version, actor, "reverse-manual-lease"),
                CancellationToken.None);
            var before = await receipts.GetAsync(receiptId, CancellationToken.None);
            await mutations.ReverseLinkAsync(
                new(receiptId, caseId, before!.Version, lease.Version, lease.Token,
                    actor, "reverse-manual-link", "Wrong Case."),
                DateTimeOffset.UtcNow, CancellationToken.None);

            // Real EF mapper retains ManualAssociationActorKind after reversal.
            var after = await receipts.GetAsync(receiptId, CancellationToken.None);
            Assert.NotNull(after);
            Assert.Null(after!.CurrentCaseId);
            Assert.Equal(ActorKind.Staff, after.ManualAssociationActorKind);
            Assert.False(after.AssociationWasStaffDecision);

            // Sweep excludes the staff-touched manual submission, and replay neither registers nor makes Unidentified.
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .ListPendingImageGroupReceiptsAsync(10));
            await IntakeWebDriver.ReplayCompletedWorkAsync(scope.ServiceProvider, receiptId);
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    [Fact]
    public async Task AnIncompleteManualGroupWhoseFailedMemberAndImageAreBothOnOneCaseDiscardsOnceWithZeroUnidentifiedOrHolding()
    {
        // Reproduces EO16JTZ: a 2-file manual group where the non-image sibling
        // failed processing (so it has no IntakeReceipt row), yet both immutable
        // SourceHash values are already held on one common Case.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("EO16JTZ"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "EO16 JTZ", "EO16-DUP-01");

        byte[] photoOne = [.. TinyPngBytes, 31];
        var estimateOne = IntakeTestEvidence.CreateEmail(
            "MARC2535-one.eml",
            "Estimate document one for EO16 JTZ");

        // File both hashes onto the Case first.
        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "tmp344C-one.png", "image/png", photoOne,
            c1.ExternalReceiptToken, declaredCaseId: caseId));
        var c2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c2.AntiforgeryToken, estimateOne.FileName, estimateOne.MediaType, estimateOne.Content,
            c2.ExternalReceiptToken, declaredCaseId: caseId));

        // Path 1: bare 2-file group arrives when Case already holds both hashes,
        // and member 1 fails before creating an IntakeReceipt.
        var g1Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var g1Upload = await IntakeWebDriver.PostUploadManyAsync(
            client, g1Form.AntiforgeryToken, g1Form.ExternalReceiptToken,
            [
                ("tmp344C-one.png", "image/png", photoOne),
                (estimateOne.FileName, estimateOne.MediaType, estimateOne.Content)
            ]);
        var g1Id = Guid.Parse(g1Upload.Location!.OriginalString.Split('/').Last());

        Guid g1Member0StagedId;
        Guid g1Member1StagedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g1Id));
            var ordered = group.Members.OrderBy(member => member.Ordinal).ToArray();
            g1Member0StagedId = ordered[0].StagedReceiptId;
            g1Member1StagedId = ordered[1].StagedReceiptId;
        }
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == g1Member1StagedId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.State, "failed")
                    .SetProperty(item => item.FailureCode, "unsupported_format"));
        }

        // First delivery of member 0, completed replay, AND aged sweep past escape window.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var completed0 = await IntakeWebDriver.DrainStagedAsync(scope.ServiceProvider, g1Member0StagedId);
            await IntakeWebDriver.ReplayCompletedWorkAsync(scope.ServiceProvider, completed0.ProcessedReceiptId);
        }
        await BackDateGroupPastTheWindowAsync(factory, g1Id);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, g1Id);

        // Path 2: bare 2-file group arrives BEFORE the Case copy, so first
        // delivery leaves it pending; then both hashes reach the Case; then the
        // aged sweep runs past the escape window and discards it instead of
        // creating a U-item or holding files.
        byte[] photoTwo = [.. TinyPngBytes, 32];
        var estimateTwo = IntakeTestEvidence.CreateEmail(
            "MARC2535-two.eml",
            "Estimate document two for EO16 JTZ");
        var g2Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var g2Upload = await IntakeWebDriver.PostUploadManyAsync(
            client, g2Form.AntiforgeryToken, g2Form.ExternalReceiptToken,
            [
                ("tmp344C-two.png", "image/png", photoTwo),
                (estimateTwo.FileName, estimateTwo.MediaType, estimateTwo.Content)
            ]);
        var g2Id = Guid.Parse(g2Upload.Location!.OriginalString.Split('/').Last());

        Guid g2Member0StagedId;
        Guid g2Member1StagedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g2Id));
            var ordered = group.Members.OrderBy(member => member.Ordinal).ToArray();
            g2Member0StagedId = ordered[0].StagedReceiptId;
            g2Member1StagedId = ordered[1].StagedReceiptId;
        }
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == g2Member1StagedId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.State, "failed")
                    .SetProperty(item => item.FailureCode, "unsupported_format"));
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            _ = await IntakeWebDriver.DrainStagedAsync(scope.ServiceProvider, g2Member0StagedId);
            var stillOpen = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g2Id));
            Assert.Null(stillOpen.Discard);
        }

        // Now staff re-upload both files onto the Case.
        var c3 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c3.AntiforgeryToken, "tmp344C-two.png", "image/png", photoTwo,
            c3.ExternalReceiptToken, declaredCaseId: caseId));
        var c4 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c4.AntiforgeryToken, estimateTwo.FileName, estimateTwo.MediaType, estimateTwo.Content,
            c4.ExternalReceiptToken, declaredCaseId: caseId));

        await BackDateGroupPastTheWindowAsync(factory, g2Id);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, g2Id);
    }

    [Fact]
    public async Task ACompleteDuplicateManualUploadWithUnreadableRegistrationDiscardsInsteadOfUnidentified()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "NR26 UUU", "NOREAD-DUP-01");

        byte[] photoOne = [.. TinyPngBytes, 41];
        byte[] photoTwo = [.. TinyPngBytes, 42];

        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "noread-1.png", "image/png", photoOne,
            c1.ExternalReceiptToken, declaredCaseId: caseId));
        var c2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c2.AntiforgeryToken, "noread-2.png", "image/png", photoTwo,
            c2.ExternalReceiptToken, declaredCaseId: caseId));

        // 2-file group whose photos have no readable VRM: must discard, not become Unidentified.
        var groupForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var groupUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, groupForm.AntiforgeryToken, groupForm.ExternalReceiptToken,
            [("noread-1.png", "image/png", photoOne), ("noread-2.png", "image/png", photoTwo)]);
        var groupId = Guid.Parse(groupUpload.Location!.OriginalString.Split('/').Last());
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, groupUpload);
        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, groupId);

        // Single-file manual upload with no readable VRM: must also discard, not become Unidentified.
        var singleForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var singleUpload = await IntakeWebDriver.PostUploadAsync(
            client, singleForm.AntiforgeryToken, "noread-1.png", "image/png", photoOne,
            singleForm.ExternalReceiptToken);
        var singleReceiptId = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(factory, singleUpload));

        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var singleAssets = await db.IntakeAssets.AsNoTracking()
            .Where(item => item.IntakeReceiptId == singleReceiptId)
            .ToArrayAsync();
        Assert.All(singleAssets, asset => Assert.Null(asset.CustodyStatus));
    }

    [Fact]
    public async Task UnidentifiedWriteRechecksManualUploadCaseCoverageUnderGroupLock()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "UR26 UUU", "UNID-RACE-01");

        byte[] photoOne = [.. TinyPngBytes, 51];
        byte[] photoTwo = [.. TinyPngBytes, 52];

        var groupForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var groupUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, groupForm.AntiforgeryToken, groupForm.ExternalReceiptToken,
            [("race-1.png", "image/png", photoOne), ("race-2.png", "image/png", photoTwo)]);
        var groupId = Guid.Parse(groupUpload.Location!.OriginalString.Split('/').Last());

        // Move the bare group's staged work to Dispatched without processing it
        // so the subsequent ProcessQueuedAsync calls for c1/c2 do not drain the
        // older bare group first and register it as group_no_accepted_vrm.
        await using (var dispatchScope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = new DispatchPendingIntakeWork(
                dispatchScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchScope.ServiceProvider.GetRequiredService<TimeProvider>());
            _ = await dispatcher.ExecuteAsync(10, CancellationToken.None);
        }

        // File both hashes onto the Case before the Unidentified write runs.
        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "race-1.png", "image/png", photoOne,
            c1.ExternalReceiptToken, declaredCaseId: caseId));
        var c2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c2.AntiforgeryToken, "race-2.png", "image/png", photoTwo,
            c2.ExternalReceiptToken, declaredCaseId: caseId));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
            var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
            var outcome = await register.ExecuteIfEligibleAsync(
                ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(
                    group, "group_processing_incomplete"),
                CancellationToken.None);
            Assert.True(outcome.Suppressed);
            Assert.Null(outcome.Result);
        }

        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, groupId);
    }

    [Fact]
    public async Task HoldingCallsStayZeroWhenCoverageTimesOutBeforeRetryOrWhenCaseCoverageWinsRaceBeforeUnidentified()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "HD26 ZER", "HOLD-GUARD-01");

        // Part 1: Already-covered no-read manual group hits a transient
        // TimeoutException during coverage check on attempt 1, then retries on
        // attempt 2. External Box holding calls (CaseId is null) must stay 0
        // across both attempts.
        byte[] photoOne = [.. TinyPngBytes, 71];
        byte[] photoTwo = [.. TinyPngBytes, 72];
        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "hold-1.png", "image/png", photoOne,
            c1.ExternalReceiptToken, declaredCaseId: caseId));
        var c2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c2.AntiforgeryToken, "hold-2.png", "image/png", photoTwo,
            c2.ExternalReceiptToken, declaredCaseId: caseId));

        var g1Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var g1Upload = await IntakeWebDriver.PostUploadManyAsync(
            client, g1Form.AntiforgeryToken, g1Form.ExternalReceiptToken,
            [("hold-1.png", "image/png", photoOne), ("hold-2.png", "image/png", photoTwo)]);
        var g1Id = Guid.Parse(g1Upload.Location!.OriginalString.Split('/').Last());

        Guid[] g1Staged;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g1Id));
            g1Staged = group.Members.OrderBy(member => member.Ordinal).Select(member => member.StagedReceiptId).ToArray();
        }

        // Dispatch both members to ready-to-claim state without processing yet.
        await using (var dispatchScope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = new DispatchPendingIntakeWork(
                dispatchScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchScope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatcher.ExecuteAsync(10);
        }

        // Attempt 1 on member 0: TrySettleManualUploadAsync throws TimeoutException.
        var failOnce = new FailFirstSettlementImageIntakeStore(
            factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            factory.Services.GetRequiredService<TimeProvider>());
        var holdingCounter = new SharedCounter();

        await using (var attempt1Scope = factory.Services.CreateAsyncScope())
        {
            var holdingSpy = new CountingHoldingCustody(
                attempt1Scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var processor1 = CreateProcessorWithCustomStoreAndHolding(
                attempt1Scope.ServiceProvider, failOnce, holdingSpy);
            var firstOutcome = await processor1.ProcessAsync(g1Staged[0], CancellationToken.None);
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, firstOutcome.Outcome);
        }
        Assert.Equal(0, holdingCounter.Value);
        await using (var checkScope = factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await checkScope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }

        // Make retry immediately due and re-dispatch, then run attempt 2.
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await db.IntakeWorkItems.Where(item => item.StagedReceiptId == g1Staged[0])
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.DueAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        await using (var dispatchScope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = new DispatchPendingIntakeWork(
                dispatchScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchScope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatcher.ExecuteAsync(10);
        }
        await using (var attempt2Scope = factory.Services.CreateAsyncScope())
        {
            var holdingSpy = new CountingHoldingCustody(
                attempt2Scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var processor2 = CreateProcessorWithCustomStoreAndHolding(
                attempt2Scope.ServiceProvider, failOnce, holdingSpy);
            var secondOutcome = await processor2.ProcessAsync(g1Staged[0], CancellationToken.None);
            Assert.Equal(QueuedIntakeProcessingOutcome.Completed, secondOutcome.Outcome);
        }
        Assert.Equal(0, holdingCounter.Value);
        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, g1Id);

        // Part 2: Competing Case coverage arrives right before
        // RegisterUnidentifiedSubmissionGroup runs (escape/Unidentified race).
        // The guarded Unidentified writer must suppress and discard BEFORE any
        // external Box holding call starts.
        byte[] photoThree = [.. TinyPngBytes, 73];
        byte[] photoFour = [.. TinyPngBytes, 74];
        var g2Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var g2Upload = await IntakeWebDriver.PostUploadManyAsync(
            client, g2Form.AntiforgeryToken, g2Form.ExternalReceiptToken,
            [("race-hold-1.png", "image/png", photoThree), ("race-hold-2.png", "image/png", photoFour)]);
        var g2Id = Guid.Parse(g2Upload.Location!.OriginalString.Split('/').Last());
        var g2Member0ReceiptId = await DrainFirstMemberReceiptAsync(factory, g2Id);

        // Now competing Case uploads arrive for both files.
        var c3 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c3.AntiforgeryToken, "race-hold-1.png", "image/png", photoThree,
            c3.ExternalReceiptToken, declaredCaseId: caseId));
        var c4 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c4.AntiforgeryToken, "race-hold-2.png", "image/png", photoFour,
            c4.ExternalReceiptToken, declaredCaseId: caseId));

        await using (var raceScope = factory.Services.CreateAsyncScope())
        {
            var holdingSpy = new CountingHoldingCustody(
                raceScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await raceScope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g2Id));
            var member0 = Assert.IsType<IntakeReceipt>(
                await raceScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(g2Member0ReceiptId, CancellationToken.None));
            var processIntake = CreateProcessIntakeWithHolding(raceScope.ServiceProvider, holdingSpy);
            var registerUnidentified = raceScope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
            var imageIntakeStore = raceScope.ServiceProvider.GetRequiredService<IImageIntakeStore>();
            var registered = await new RegisterUnidentifiedSubmissionGroup(
                    processIntake, registerUnidentified, imageIntakeStore)
                .ExecuteAsync(
                    group.Channel,
                    ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(
                        group, "group_processing_incomplete"),
                    [member0],
                    CancellationToken.None);
            Assert.False(registered);
        }

        Assert.Equal(0, holdingCounter.Value);
        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, g2Id);
    }

    [Fact]
    public async Task TwoFreshManualGroupsWithTheSamePlateRegisterConcurrentlyWithoutDeadlock()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var workerActor = ActionActor.SystemWorker(ImageIntakeAutomation.ActorId);

        const int pairCount = 4;
        var expectedReferences = new HashSet<string>(StringComparer.Ordinal);
        for (var pair = 0; pair < pairCount; pair++)
        {
            byte[] photoLeft = [.. TinyPngBytes, (byte)(80 + (pair * 2))];
            byte[] photoRight = [.. TinyPngBytes, (byte)(81 + (pair * 2))];

            var formLeft = await IntakeWebDriver.GetUploadFormTokensAsync(client);
            var uploadLeft = await IntakeWebDriver.PostUploadManyAsync(
                client, formLeft.AntiforgeryToken, formLeft.ExternalReceiptToken,
                [($"same-plate-l1-{pair}.png", "image/png", photoLeft), ($"same-plate-l2-{pair}.png", "image/png", photoLeft)]);
            var groupLeft = Guid.Parse(uploadLeft.Location!.OriginalString.Split('/').Last());
            var receiptLeft = await DrainFirstMemberReceiptAsync(factory, groupLeft);
            var originLeft = await ResolveOriginAsync(factory, receiptLeft);

            var formRight = await IntakeWebDriver.GetUploadFormTokensAsync(client);
            var uploadRight = await IntakeWebDriver.PostUploadManyAsync(
                client, formRight.AntiforgeryToken, formRight.ExternalReceiptToken,
                [($"same-plate-r1-{pair}.png", "image/png", photoRight), ($"same-plate-r2-{pair}.png", "image/png", photoRight)]);
            var groupRight = Guid.Parse(uploadRight.Location!.OriginalString.Split('/').Last());
            var receiptRight = await DrainFirstMemberReceiptAsync(factory, groupRight);
            var originRight = await ResolveOriginAsync(factory, receiptRight);

            using var startGate = new ManualResetEventSlim(false);
            var leftTask = Task.Run(async () =>
            {
                startGate.Wait();
                var store = new EfImageIntakeStore(contextFactory);
                return await store.RegisterOrSettleAsync(
                    new RegisterImageIntakeRequest(
                        originLeft, "SP26CON", workerActor, $"same-plate-left:{groupLeft:N}",
                        "Concurrent same-plate registration.",
                        SubmissionGroupId: groupLeft, AllowManualDuplicateSettlement: true),
                    CancellationToken.None);
            });
            var rightTask = Task.Run(async () =>
            {
                startGate.Wait();
                var store = new EfImageIntakeStore(contextFactory);
                return await store.RegisterOrSettleAsync(
                    new RegisterImageIntakeRequest(
                        originRight, "SP26CON", workerActor, $"same-plate-right:{groupRight:N}",
                        "Concurrent same-plate registration.",
                        SubmissionGroupId: groupRight, AllowManualDuplicateSettlement: true),
                    CancellationToken.None);
            });

            startGate.Set();
            var outcomes = await Task.WhenAll(leftTask, rightTask);
            Assert.All(outcomes, outcome =>
            {
                Assert.False(outcome.Suppressed);
                Assert.NotNull(outcome.Record);
                Assert.True(expectedReferences.Add(outcome.Record!.ImageIntakeReference));
            });
        }

        Assert.Equal(pairCount * 2, expectedReferences.Count);
        Assert.Equal(pairCount * 2, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    [Fact]
    public async Task TwoUnrelatedManualGroupsRegisterUnidentifiedConcurrentlyOnEmptyIndexWithoutDeadlock()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        var f1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var u1 = await IntakeWebDriver.PostUploadManyAsync(
            client, f1.AntiforgeryToken, f1.ExternalReceiptToken,
            [("u-conc-a1.png", "image/png", [.. TinyPngBytes, 91]), ("u-conc-a2.png", "image/png", [.. TinyPngBytes, 92])]);
        var g1Id = Guid.Parse(u1.Location!.OriginalString.Split('/').Last());

        var f2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var u2 = await IntakeWebDriver.PostUploadManyAsync(
            client, f2.AntiforgeryToken, f2.ExternalReceiptToken,
            [("u-conc-b1.png", "image/png", [.. TinyPngBytes, 93]), ("u-conc-b2.png", "image/png", [.. TinyPngBytes, 94])]);
        var g2Id = Guid.Parse(u2.Location!.OriginalString.Split('/').Last());

        IntakeSubmissionGroup g1;
        IntakeSubmissionGroup g2;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            g1 = Assert.IsType<IntakeSubmissionGroup>(await groups.GetAsync(g1Id));
            g2 = Assert.IsType<IntakeSubmissionGroup>(await groups.GetAsync(g2Id));
        }

        using var startGate = new ManualResetEventSlim(false);
        var t1 = Task.Run(async () =>
        {
            startGate.Wait();
            var store = new EfUnidentifiedStore(contextFactory);
            return await store.RegisterIfEligibleAsync(
                ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(g1, "group_processing_incomplete"),
                CancellationToken.None);
        });
        var t2 = Task.Run(async () =>
        {
            startGate.Wait();
            var store = new EfUnidentifiedStore(contextFactory);
            return await store.RegisterIfEligibleAsync(
                ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(g2, "group_processing_incomplete"),
                CancellationToken.None);
        });

        startGate.Set();
        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, attempt =>
        {
            Assert.False(attempt.Suppressed);
            Assert.NotNull(attempt.Result);
        });
        Assert.NotEqual(results[0].Result!.Item.Reference, results[1].Result!.Item.Reference);
    }

    [Fact]
    public async Task AgedEscapeInterruptedAtBoxHoldingPublishesNoOpenUnidentifiedItemAndRecoversOnNextSweep()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);

        // Uncovered 2-file aged manual group: member 0 processed, member 1 never processed.
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client, form.AntiforgeryToken, form.ExternalReceiptToken,
            [("escape-box-1.png", "image/png", [.. TinyPngBytes, 95]), ("escape-box-2.png", "image/png", [.. TinyPngBytes, 96])]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        _ = await DrainFirstMemberReceiptAsync(factory, groupId);
        await BackDateGroupPastTheWindowAsync(factory, groupId);

        var secondForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var secondUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, secondForm.AntiforgeryToken, secondForm.ExternalReceiptToken,
            [("escape-box-3.png", "image/png", [.. TinyPngBytes, 97]), ("escape-box-4.png", "image/png", [.. TinyPngBytes, 98])]);
        var secondGroupId = Guid.Parse(secondUpload.Location!.OriginalString.Split('/').Last());
        _ = await DrainFirstMemberReceiptAsync(factory, secondGroupId);
        await BackDateGroupPastTheWindowAsync(factory, secondGroupId);

        // A completed photo-link group also reaches this sweep, but settles
        // without holding and must keep progressing after the negative proof.
        var standingLink = await StandingCaptureDriver.CreateContactLinkAsync(factory);
        var capture = await StandingCaptureDriver.StartAsync(factory, client, standingLink, "ZZ99 QQQ");
        var captureItem = await StandingCaptureDriver.SendItemAsync(
            factory,
            client,
            capture,
            "kind=overview&position=1&takenAt=2031-05-06T10%3A20%3A00.000Z&live=true&original=false",
            TinyPngBytes,
            "image/png");
        await StandingCaptureDriver.DrainAsync(factory, captureItem);
        await StandingCaptureDriver.CompleteAsync(client, capture.Token);
        await using (var settleScope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.SettlePhotoCapturesAsync(settleScope.ServiceProvider);
        }
        var captureGroupId = (await StandingCaptureDriver.CaptureAsync(factory, capture.Capture.Id)).SubmissionGroupId
            ?? throw new InvalidOperationException("The settled capture has no group.");

        // Pass 1: Box confirms the folder is missing -> must NOT publish an Open U-item.
        await using (var pass1Scope = factory.Services.CreateAsyncScope())
        {
            var missingHolding = new MissingFolderCustody(
                pass1Scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                missing: true);
            var failOneArtifactRead = new FailOneArtifactReadStore(
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>());
            var processIntake = CreateProcessIntakeWithHolding(
                pass1Scope.ServiceProvider, missingHolding, failOneArtifactRead);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(pass1Scope.ServiceProvider, processIntake);
            var registerGroup = new RegisterUnidentifiedSubmissionGroup(
                processIntake,
                pass1Scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>(),
                pass1Scope.ServiceProvider.GetRequiredService<IImageIntakeStore>());
            var sweep = new ReconcileGroupedImageIntake(
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>(),
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                processor,
                registerGroup);
            var pass1 = await sweep.ExecuteAsync(10);
            Assert.Equal(0, pass1.Escaped);
            Assert.True(pass1.Failures > 0);
            Assert.True(pass1.Retried > 0);
            Assert.Equal(1, missingHolding.HoldingCalls);
            Assert.Equal(0, missingHolding.ForwardedHoldingCalls);
            Assert.Equal(1, failOneArtifactRead.ReadFailures);
        }

        await using (var midScope = factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await midScope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
            Assert.NotNull(await StandingCaptureDriver.RecordForGroupAsync(factory, captureGroupId));
        }

        // Pass 2: ordinary next sweep with Box recovered -> confirms holding and publishes one U-item.
        await using (var pass2Scope = factory.Services.CreateAsyncScope())
        {
            var recoveredHolding = new MissingFolderCustody(
                pass2Scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                missing: false);
            var processIntake = CreateProcessIntakeWithHolding(pass2Scope.ServiceProvider, recoveredHolding);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(pass2Scope.ServiceProvider, processIntake);
            var registerGroup = new RegisterUnidentifiedSubmissionGroup(
                processIntake,
                pass2Scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>(),
                pass2Scope.ServiceProvider.GetRequiredService<IImageIntakeStore>());
            var sweep = new ReconcileGroupedImageIntake(
                pass2Scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                pass2Scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>(),
                pass2Scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                processor,
                registerGroup);
            var pass2 = await sweep.ExecuteAsync(10);
            Assert.Equal(2, pass2.Escaped);
            Assert.Equal(0, pass2.Failures);
            Assert.Equal(2, (await pass2Scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync()).Count);
        }

        Assert.All(await MemberCustodyAsync(factory, groupId), status => Assert.Equal("confirmed", status));
    }

    [Fact]
    public async Task OneMissingHoldingProofCoversTheGroupedSweepWhileAnUnrelatedGroupSettles()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var photos = Enumerable.Range(0, 5)
            .Select(index => ($"photo-{index}.png", "image/png", SyntheticPhoto(index)))
            .ToArray();
        var mail = IntakeTestEvidence.CreateEmail("photos.eml", "Synthetic photographs.",
            senderAddress: "sender@example.invalid", subject: "Photographs", attachments: photos);

        var firstForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var firstUpload = await IntakeWebDriver.PostUploadManyAsync(client,
            firstForm.AntiforgeryToken, firstForm.ExternalReceiptToken,
            [(mail.FileName, mail.MediaType, mail.Content), ("unprocessed.png", "image/png", [.. TinyPngBytes, 203])]);
        var firstGroup = Guid.Parse(firstUpload.Location!.OriginalString.Split('/').Last());
        var firstReceipt = await DrainFirstMemberReceiptAsync(factory, firstGroup);
        await BackDateGroupPastTheWindowAsync(factory, firstGroup);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(firstReceipt, CancellationToken.None));
            Assert.True(InstructionEvidenceImages.Select(receipt.AssetRecords).Count >= 5);
        }

        var secondForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var secondUpload = await IntakeWebDriver.PostUploadManyAsync(client,
            secondForm.AntiforgeryToken, secondForm.ExternalReceiptToken,
            [("waiting-a.png", "image/png", [.. TinyPngBytes, 204]), ("waiting-b.png", "image/png", [.. TinyPngBytes, 205])]);
        var secondGroup = Guid.Parse(secondUpload.Location!.OriginalString.Split('/').Last());
        _ = await DrainFirstMemberReceiptAsync(factory, secondGroup);
        await BackDateGroupPastTheWindowAsync(factory, secondGroup);

        var standingLink = await StandingCaptureDriver.CreateContactLinkAsync(factory);
        var capture = await StandingCaptureDriver.StartAsync(factory, client, standingLink, "ZZ99 QQQ");
        var captureItem = await StandingCaptureDriver.SendItemAsync(factory, client, capture,
            "kind=overview&position=1&takenAt=2031-05-06T10%3A20%3A00.000Z&live=true&original=false",
            TinyPngBytes, "image/png");
        await StandingCaptureDriver.DrainAsync(factory, captureItem);
        await StandingCaptureDriver.CompleteAsync(client, capture.Token);
        await using (var settleScope = factory.Services.CreateAsyncScope())
        {
            await ActivatorUtilities.CreateInstance<Pegasus.Core.PhotoCapture.SettlePhotoCaptures>(
                settleScope.ServiceProvider, (IProcessQueuedIntake)new DeferredQueuedIntake())
                .ExecuteAsync(50, CancellationToken.None);
        }
        var thirdGroup = (await StandingCaptureDriver.CaptureAsync(factory, capture.Capture.Id)).SubmissionGroupId
            ?? throw new InvalidOperationException("The settled capture has no group.");

        await using (var db = await factory.Database.CreateContextAsync())
        {
            Assert.False(await db.ImageIntakes.AnyAsync(item => item.SubmissionGroupId == thirdGroup));
        }
        var beforeWork = await GroupWorkAsync(factory, [firstGroup, secondGroup]);
        Assert.Contains(await GroupWorkAsync(factory, [firstGroup]), item => item.State == "completed");
        Assert.Contains(await GroupWorkAsync(factory, [secondGroup]), item => item.State == "completed");
        var originalKeys = await GroupAssetKeysAsync(factory, [firstGroup, secondGroup]);
        var box = new CaseArtifactCustodyRecoveryTests.HoldingBox { FolderMissing = true };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var custody = CaseArtifactCustodyRecoveryTests.HoldingCustody(scoped, box,
                quarantineArtifactStore: scoped.GetRequiredService<IIntakeQuarantineArtifactStore>());
            var readFault = new FailOneArtifactReadStore(scoped.GetRequiredService<IIntakeArtifactStore>());
            var process = CreateProcessIntakeWithHolding(scoped, custody, readFault);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(scoped, process);
            var registration = new RegisterUnidentifiedSubmissionGroup(process,
                scoped.GetRequiredService<IRegisterUnidentified>(), scoped.GetRequiredService<IImageIntakeStore>());
            var sweep = new ReconcileGroupedImageIntake(scoped.GetRequiredService<IIntakeReceiptQueries>(),
                scoped.GetRequiredService<IIntakeSubmissionGroupStore>(), scoped.GetRequiredService<IIntakeWorkStore>(),
                processor, registration);
            var result = await sweep.ExecuteAsync(10);
            Assert.True(result.Failures > 0);
            Assert.Equal(0, result.Escaped);
            Assert.Equal(1, readFault.ReadFailures);
        }
        Assert.Equal(1, box.Requests.Count(item => item == $"GET /2.0/folders/{CaseArtifactCustodyRecoveryTests.HoldingBox.HoldingFolderId}"));
        Assert.Equal(0, box.UploadCount);
        Assert.Equal(beforeWork, await GroupWorkAsync(factory, [firstGroup, secondGroup]));
        await using (var db = await factory.Database.CreateContextAsync())
        {
            Assert.Equal(1, await db.ImageIntakes.CountAsync(item => item.SubmissionGroupId == thirdGroup));
            Assert.False(await db.ImageIntakes.AnyAsync(item => item.SubmissionGroupId == firstGroup || item.SubmissionGroupId == secondGroup));
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }

        box.FolderMissing = false;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var scoped = scope.ServiceProvider;
            var custody = CaseArtifactCustodyRecoveryTests.HoldingCustody(scoped, box,
                quarantineArtifactStore: scoped.GetRequiredService<IIntakeQuarantineArtifactStore>());
            var process = CreateProcessIntakeWithHolding(scoped, custody);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(scoped, process);
            var registration = new RegisterUnidentifiedSubmissionGroup(process,
                scoped.GetRequiredService<IRegisterUnidentified>(), scoped.GetRequiredService<IImageIntakeStore>());
            var sweep = new ReconcileGroupedImageIntake(scoped.GetRequiredService<IIntakeReceiptQueries>(),
                scoped.GetRequiredService<IIntakeSubmissionGroupStore>(), scoped.GetRequiredService<IIntakeWorkStore>(),
                processor, registration);
            var result = await sweep.ExecuteAsync(10);
            Assert.Equal(2, result.Escaped);
            Assert.Equal(0, result.Failures);
            var items = await scoped.GetRequiredService<IUnidentifiedStore>().ListAsync();
            Assert.Single(items, item => item.Origin == UnidentifiedOrigin.SubmissionGroup(firstGroup));
            Assert.Single(items, item => item.Origin == UnidentifiedOrigin.SubmissionGroup(secondGroup));
            Assert.Equal(2, items.Count);
            var confirmed = await GroupConfirmedFilesAsync(factory, [firstGroup, secondGroup]);
            Assert.NotEmpty(confirmed);
            Assert.Equal(confirmed.Length, confirmed.Select(item => item.BoxFileId).Distinct().Count());
            Assert.All(confirmed, item =>
            {
                Assert.NotNull(item.BoxFileId);
                Assert.NotNull(item.BoxVersionId);
            });
            await sweep.ExecuteAsync(10);
            Assert.Equal(confirmed, await GroupConfirmedFilesAsync(factory, [firstGroup, secondGroup]));
            var repeated = await scoped.GetRequiredService<IUnidentifiedStore>().ListAsync();
            Assert.Single(repeated, item => item.Origin == UnidentifiedOrigin.SubmissionGroup(firstGroup));
            Assert.Single(repeated, item => item.Origin == UnidentifiedOrigin.SubmissionGroup(secondGroup));
            Assert.Equal(2, repeated.Count);
        }
        Assert.Equal(originalKeys, await GroupAssetKeysAsync(factory, [firstGroup, secondGroup]));
        Assert.All(await MemberCustodyAsync(factory, firstGroup), status => Assert.Equal("confirmed", status));
        Assert.All(await MemberCustodyAsync(factory, secondGroup), status => Assert.Equal("confirmed", status));
    }

    [Fact]
    public async Task PostWindowRegistrationTimeoutRetriesAndRegistersVehicleImagesWithZeroUnidentifiedOrHolding()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("PW26REG"));
        using var client = IntakeWebDriver.CreateClient(factory);

        // Complete 2-file manual group with one confident plate, back-dated past escape window.
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client, form.AntiforgeryToken, form.ExternalReceiptToken,
            [("pw-1.png", "image/png", [.. TinyPngBytes, 97]), ("pw-2.png", "image/png", [.. TinyPngBytes, 98])]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        Guid[] stagedIds;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
            stagedIds = group.Members.OrderBy(member => member.Ordinal).Select(member => member.StagedReceiptId).ToArray();
        }
        // Drain member 0 (pending), then drain member 1 with a failing registration
        // so both receipts exist at NeedsSorting, then back-date past the window.
        await using (var dispatchScope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = new DispatchPendingIntakeWork(
                dispatchScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchScope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatcher.ExecuteAsync(10);
        }
        await using (var s0 = factory.Services.CreateAsyncScope())
        {
            await ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(s0.ServiceProvider).ExecuteAsync(stagedIds[0]);
        }
        await using (var s1 = factory.Services.CreateAsyncScope())
        {
            // Process member 1 with a non-transient failure on register so both
            // receipts finish evaluation at NeedsSorting without registering yet.
            var deferringRegister = new DeferFirstRegisterImageIntake(
                s1.ServiceProvider.GetRequiredService<IRegisterImageIntake>(),
                new SharedCounter(),
                new InvalidOperationException("Deferred initial registration."));
            var automation = ActivatorUtilities.CreateInstance<ImageIntakeAutomation>(
                s1.ServiceProvider, (IRegisterImageIntake)deferringRegister);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                s1.ServiceProvider, (IImageIntakeAutomation)automation);
            await processor.ExecuteAsync(stagedIds[1]);
        }
        await BackDateGroupPastTheWindowAsync(factory, groupId);

        // Post-window sweep pass 1: ExecuteOrSettleAsync hits a one-shot TimeoutException.
        var holdingCounter = new SharedCounter();
        var registerTimeoutGate = new SharedCounter();

        await using (var pass1Scope = factory.Services.CreateAsyncScope())
        {
            var holdingSpy = new CountingHoldingCustody(
                pass1Scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var failOnceRegister = new DeferFirstRegisterImageIntake(
                pass1Scope.ServiceProvider.GetRequiredService<IRegisterImageIntake>(),
                registerTimeoutGate,
                new TimeoutException("Synthetic SQL timeout in ExecuteOrSettleAsync."));
            var processIntake = CreateProcessIntakeWithHolding(pass1Scope.ServiceProvider, holdingSpy);
            var automation = ActivatorUtilities.CreateInstance<ImageIntakeAutomation>(
                pass1Scope.ServiceProvider, (IRegisterImageIntake)failOnceRegister);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                pass1Scope.ServiceProvider, processIntake, (IImageIntakeAutomation)automation);
            var registerGroup = new RegisterUnidentifiedSubmissionGroup(
                processIntake,
                pass1Scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>(),
                pass1Scope.ServiceProvider.GetRequiredService<IImageIntakeStore>());
            var sweep = new ReconcileGroupedImageIntake(
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>(),
                pass1Scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                processor,
                registerGroup);
            var pass1 = await sweep.ExecuteAsync(10);
            Assert.Equal(0, pass1.Escaped);
            Assert.True(pass1.Failures >= 1);
        }
        Assert.Equal(0, holdingCounter.Value);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using (var checkScope = factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await checkScope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }

        // Post-window sweep pass 2: ExecuteOrSettleAsync succeeds -> registers Vehicle images, zero U-items, zero holding.
        await using (var pass2Scope = factory.Services.CreateAsyncScope())
        {
            var holdingSpy = new CountingHoldingCustody(
                pass2Scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var recoveredRegister = new DeferFirstRegisterImageIntake(
                pass2Scope.ServiceProvider.GetRequiredService<IRegisterImageIntake>(),
                registerTimeoutGate,
                new TimeoutException("Already fired on pass 1."));
            var processIntake = CreateProcessIntakeWithHolding(pass2Scope.ServiceProvider, holdingSpy);
            var automation = ActivatorUtilities.CreateInstance<ImageIntakeAutomation>(
                pass2Scope.ServiceProvider, (IRegisterImageIntake)recoveredRegister);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                pass2Scope.ServiceProvider, processIntake, (IImageIntakeAutomation)automation);
            var registerGroup = new RegisterUnidentifiedSubmissionGroup(
                processIntake,
                pass2Scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>(),
                pass2Scope.ServiceProvider.GetRequiredService<IImageIntakeStore>());
            var sweep = new ReconcileGroupedImageIntake(
                pass2Scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                pass2Scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>(),
                pass2Scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                processor,
                registerGroup);
            var pass2 = await sweep.ExecuteAsync(10);
            Assert.Equal(0, pass2.Escaped);
            Assert.Equal(0, pass2.Failures);
            Assert.Empty(await pass2Scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
        Assert.Equal(0, holdingCounter.Value);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    [Fact]
    public async Task UnidentifiedWriteAndCompetingCaseLinkSerializeUnderSharedLockInBothCommitOrders()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "UL26 SER", "UNID-LINK-01");
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var staffActor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

        // --- Order 1: Staff LinkAsync of a same-hash receipt wins the shared lock before RegisterIfEligibleAsync ---
        byte[] photoOne = [.. TinyPngBytes, 101];
        var r1Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var r1Id = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.PostUploadAsync(
                client, r1Form.AntiforgeryToken, "unid-link-1.png", "image/png", photoOne,
                r1Form.ExternalReceiptToken)));

        var g1Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var g1Upload = await IntakeWebDriver.PostUploadManyAsync(
            client, g1Form.AntiforgeryToken, g1Form.ExternalReceiptToken,
            [("unid-link-1a.png", "image/png", photoOne), ("unid-link-1b.png", "image/png", photoOne)]);
        var g1Id = Guid.Parse(g1Upload.Location!.OriginalString.Split('/').Last());
        IntakeSubmissionGroup g1;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            g1 = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g1Id));
        }

        var lease1 = await ClaimLeaseAsync(factory, caseId, staffActor, "unid-link-lease-1");
        var caseVersion1 = await CaseVersionAsync(factory, caseId);
        var r1Version = await ReceiptVersionAsync(factory, r1Id);
        var linkPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLinkCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var linkPausingFactory = new PauseBeforeSavingFactory(
            contextFactory,
            context => context.ChangeTracker.Entries<IntakeManualAssociationEntity>()
                .Any(entry => entry.Entity.IntakeReceiptId == r1Id && entry.Entity.IsActive),
            linkPaused,
            allowLinkCommit);

        var linkTask1 = Task.Run(async () =>
        {
            var mutations = new EfIntakeMutationStore(linkPausingFactory);
            await mutations.LinkAsync(
                new LinkIntakeRequest(
                    r1Id, caseId, r1Version, caseVersion1, lease1.Token,
                    staffActor, $"unid-link-first:{r1Id:N}", "Staff link wins shared lock."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        });
        await linkPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var unidTask1 = Task.Run(async () =>
        {
            var store = new EfUnidentifiedStore(contextFactory);
            return await store.RegisterIfEligibleAsync(
                ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(
                    g1, "group_processing_incomplete"),
                CancellationToken.None);
        });

        await Task.Delay(150);
        Assert.False(unidTask1.IsCompleted, "RegisterIfEligibleAsync must wait on the shared settlement lock while LinkAsync commits.");

        allowLinkCommit.TrySetResult();
        await linkTask1.WaitAsync(TimeSpan.FromSeconds(10));
        var unidAttempt1 = await unidTask1.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(unidAttempt1.Suppressed);
        Assert.Null(unidAttempt1.Result);
        await using (var verify1 = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await verify1.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g1Id));
            Assert.NotNull(group.Discard);
        }

        // --- Order 2: RegisterIfEligibleAsync wins the shared lock before staff LinkAsync of a same-hash receipt ---
        byte[] photoTwo = [.. TinyPngBytes, 102];
        var r2Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var r2Id = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.PostUploadAsync(
                client, r2Form.AntiforgeryToken, "unid-link-2.png", "image/png", photoTwo,
                r2Form.ExternalReceiptToken)));

        var g2Form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var g2Upload = await IntakeWebDriver.PostUploadManyAsync(
            client, g2Form.AntiforgeryToken, g2Form.ExternalReceiptToken,
            [("unid-link-2a.png", "image/png", photoTwo), ("unid-link-2b.png", "image/png", photoTwo)]);
        var g2Id = Guid.Parse(g2Upload.Location!.OriginalString.Split('/').Last());
        IntakeSubmissionGroup g2;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            g2 = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(g2Id));
        }

        var lease2 = await ClaimLeaseAsync(factory, caseId, staffActor, "unid-link-lease-2");
        var caseVersion2 = await CaseVersionAsync(factory, caseId);
        var r2Version = await ReceiptVersionAsync(factory, r2Id);
        var unidPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUnidCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unidPausingFactory = new PauseBeforeSavingFactory(
            contextFactory,
            context => context.ChangeTracker.Entries<UnidentifiedItemEntity>()
                .Any(entry => entry.Entity.OriginId == g2Id),
            unidPaused,
            allowUnidCommit);

        var unidTask2 = Task.Run(async () =>
        {
            var store = new EfUnidentifiedStore(unidPausingFactory);
            return await store.RegisterIfEligibleAsync(
                ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(
                    g2, "group_processing_incomplete"),
                CancellationToken.None);
        });
        await unidPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var linkTask2 = Task.Run(async () =>
        {
            var mutations = new EfIntakeMutationStore(contextFactory);
            await mutations.LinkAsync(
                new LinkIntakeRequest(
                    r2Id, caseId, r2Version, caseVersion2, lease2.Token,
                    staffActor, $"unid-link-second:{r2Id:N}", "Staff link waits for U-item commit."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        });

        await Task.Delay(150);
        Assert.False(linkTask2.IsCompleted, "LinkAsync must wait on the shared settlement lock while RegisterIfEligibleAsync commits.");

        allowUnidCommit.TrySetResult();
        var unidAttempt2 = await unidTask2.WaitAsync(TimeSpan.FromSeconds(10));
        await linkTask2.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(unidAttempt2.Suppressed);
        Assert.NotNull(unidAttempt2.Result);
    }

    /// <summary>
    /// A staff link of a whole upload has read the group and is about to lock
    /// its Unidentified item. A split of that item takes no row lock until the
    /// link commits, so neither is a deadlock victim, and then it refuses.
    /// </summary>
    [Fact]
    public async Task ASplitWaitsForAGroupLinkWithoutADeadlock()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "SP26 LNK", "SPLIT-LINK-01");
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client, form.AntiforgeryToken, form.ExternalReceiptToken,
            [("split-link-1.png", "image/png", [.. TinyPngBytes, 111]), ("split-link-2.png", "image/png", [.. TinyPngBytes, 112])]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        var staffActor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        await using var db = await factory.Database.CreateContextAsync();
        var item = await db.UnidentifiedItems.AsNoTracking().SingleAsync(row => row.OriginId == groupId);
        var receipts = await (
            from member in db.IntakeSubmissionGroupMembers
            join work in db.IntakeWorkItems on member.StagedReceiptId equals work.StagedReceiptId
            join receipt in db.IntakeReceipts on work.ProcessedReceiptId equals (Guid?)receipt.Id
            where member.GroupId == groupId
            orderby member.Ordinal
            select new { receipt.Id, receipt.Version }).ToArrayAsync();
        Assert.Equal(2, receipts.Length);
        var secondId = receipts[1].Id;
        var ticked = await db.IntakeAssets.Where(asset => asset.IntakeReceiptId == secondId).Select(asset => asset.Id).SingleAsync();
        var lease = await ClaimLeaseAsync(factory, caseId, staffActor, "split-link-lease");

        IDbContextFactory<PegasusDbContext> With(DbCommandInterceptor interceptor) =>
            new PooledDbContextFactory<PegasusDbContext>(new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(factory.Database.ConnectionString)
                .AddInterceptors(interceptor)
                .Options);
        var pause = new PauseBeforeItemLock();
        var link = Task.Run(() => new EfIntakeMutationStore(With(pause)).LinkGroupAsync(
            new(groupId, caseId, lease.Version, lease.Token, staffActor,
                [.. receipts.Select(row => new LinkIntakeGroupMember(row.Id, row.Version, $"split-link:{row.Id:N}"))]),
            DateTimeOffset.UtcNow,
            CancellationToken.None));
        if (await Task.WhenAny(pause.Reached.Task, link, Task.Delay(TimeSpan.FromMinutes(2))) == link)
        {
            // A link that ended before the item lock reports its own failure.
            await link;
        }
        Assert.True(pause.Reached.Task.IsCompleted, "The link never reached the item lock.");

        var rowLock = new LockStatementGate(expected: 1);
        var split = Task.Run(() => new EfImageIntakeStore(With(rowLock)).SplitAsync(
            new(IntakeRecord.Unidentified(item.Id), [ticked], "XY34ZZZ", staffActor, "split-during-link", "Another car."),
            CancellationToken.None));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(split.IsCompleted, "The split must wait for the link.");
        Assert.False(rowLock.Reached.Task.IsCompleted, "The split must not lock a row while the link runs.");

        pause.Resume.TrySetResult();
        await link.WaitAsync(TimeSpan.FromMinutes(1));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => split.WaitAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(ImageIntakeSplitRules.NotOffered, refused.Message);
        Assert.Equal(2, await db.IntakeSubmissionGroupMembers.CountAsync(row => row.GroupId == groupId));
        Assert.Equal(2, await db.IntakeManualAssociations.CountAsync(row => row.CaseId == caseId && row.IsActive
            && (row.IntakeReceiptId == receipts[0].Id || row.IntakeReceiptId == receipts[1].Id)));
    }

    private sealed class PauseBeforeItemLock : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[UnidentifiedItems] WITH (UPDLOCK", StringComparison.Ordinal))
            {
                Reached.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task ApplicationLockTimeoutRaisesTransientTimeoutException()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        // Seed the target Case BEFORE acquiring the manual settlement lock:
        // SeedInstructionCaseAsync uses a ManualUpload instruction PDF, which
        // legitimately takes the manual settlement lock during processing.
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "WA26 FRE", "WA-NO-LOCK-01");
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        await using var holder = await contextFactory.CreateDbContextAsync();
        await using var holderTx = await holder.Database.BeginReadCommittedAsync(CancellationToken.None);
        await holder.Database.AcquireExclusiveAppLockAsync(
            holderTx,
            EfImageIntakeStore.ManualSettlementLockResource,
            "Holder lock failed.",
            CancellationToken.None);

        await using var waiter = await contextFactory.CreateDbContextAsync();
        await using var waiterTx = await waiter.Database.BeginReadCommittedAsync(CancellationToken.None);
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            waiter.Database.AcquireExclusiveAppLockAsync(
                waiterTx,
                EfImageIntakeStore.ManualSettlementLockResource,
                "The manual image intake settlement could not be serialized.",
                CancellationToken.None,
                lockTimeout: TimeSpan.FromMilliseconds(200)));

        Assert.True(IntakeExceptionPolicy.IsTransientFailure(error));
        Assert.Contains("sp_getapplock returned -1", error.Message, StringComparison.Ordinal);

        // End-to-end: while the lock is held, ProcessQueuedIntake hitting the
        // real sp_getapplock -1 timeout goes to RetryScheduled (never
        // Completed, never Box holding, never Unidentified).
        var gForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var gUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, gForm.AntiforgeryToken, gForm.ExternalReceiptToken,
            [("lock-to-1.png", "image/png", [.. TinyPngBytes, 105]), ("lock-to-2.png", "image/png", [.. TinyPngBytes, 106])]);
        var gId = Guid.Parse(gUpload.Location!.OriginalString.Split('/').Last());
        Guid staged0;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(gId));
            staged0 = group.Members.OrderBy(member => member.Ordinal).First().StagedReceiptId;
            var dispatcher = new DispatchPendingIntakeWork(
                scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatcher.ExecuteAsync(10);
        }

        var holdingCounter = new SharedCounter();
        var shortTimeoutFactory = new ShortTimeoutDbContextFactory(contextFactory, timeoutSeconds: 1);
        var timedOutStore = new EfImageIntakeStore(shortTimeoutFactory, factory.Services.GetRequiredService<TimeProvider>());
        await using (var retryScope = factory.Services.CreateAsyncScope())
        {
            var holdingSpy = new CountingHoldingCustody(
                retryScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var processor = CreateProcessorWithCustomStoreAndHolding(
                retryScope.ServiceProvider, timedOutStore, holdingSpy);
            var result = await processor.ProcessAsync(staged0, CancellationToken.None);
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
            Assert.Empty(await retryScope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
        Assert.Equal(0, holdingCounter.Value);

        // WhatsApp declared Case uploads do NOT contend on the manual
        // settlement lock even while holderTx holds it exclusively.
        await using (var waScope = factory.Services.CreateAsyncScope())
        {
            var waReceiptId = await AllocationTestData.SubmitAndProcessAsync(
                waScope.ServiceProvider,
                new IntakeSource(
                    "whatsapp-photo.png",
                    "image/png",
                    (byte[])[.. TinyPngBytes, 107],
                    DateTimeOffset.UtcNow,
                    "system-worker:whatsapp-burst",
                    new(IntakeSourceChannel.WhatsApp, $"wa:{Guid.NewGuid():N}")),
                $"wa-submit:{Guid.NewGuid():N}");
            var mutations = waScope.ServiceProvider.GetRequiredService<IIntakeMutationStore>();
            var outcome = await mutations.LinkDeclaredDestinationAsync(
                new DeclaredDestinationLinkRequest(
                    waReceiptId,
                    caseId,
                    ActionActor.SystemWorker("whatsapp-burst"),
                    $"wa-declared:{waReceiptId:N}",
                    "Declared WhatsApp burst."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.Equal(DeclaredDestinationLinkOutcome.Linked, outcome);
        }
    }

    [Fact]
    public async Task OnceAGroupReachesBoxHoldingSettlementNeverDiscardsItAndLeavesItForStaff()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "BH26 STY", "HELD-STAY-01");

        byte[] photoOne = [.. TinyPngBytes, 111];
        byte[] photoTwo = [.. TinyPngBytes, 112];
        var gForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var gUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, gForm.AntiforgeryToken, gForm.ExternalReceiptToken,
            [("held-1.png", "image/png", photoOne), ("held-2.png", "image/png", photoTwo)]);
        var groupId = Guid.Parse(gUpload.Location!.OriginalString.Split('/').Last());
        var member0ReceiptId = await DrainFirstMemberReceiptAsync(factory, groupId);

        // Simulate Box holding confirming member 0 before a competing Case
        // upload finishes filing the matching bytes.
        await using (var holdScope = factory.Services.CreateAsyncScope())
        {
            var member0 = Assert.IsType<IntakeReceipt>(
                await holdScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(member0ReceiptId, CancellationToken.None));
            await holdScope.ServiceProvider.GetRequiredService<ProcessIntake>()
                .HoldAssetsAsync(member0, CancellationToken.None);
        }

        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "held-1.png", "image/png", photoOne,
            c1.ExternalReceiptToken, declaredCaseId: caseId));
        var c2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c2.AntiforgeryToken, "held-2.png", "image/png", photoTwo,
            c2.ExternalReceiptToken, declaredCaseId: caseId));

        // Settlement must NOT discard the already-held group; the U-item
        // finishes publishing so staff see it instead of orphaned Box files.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
            var member0 = Assert.IsType<IntakeReceipt>(
                await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(member0ReceiptId, CancellationToken.None));
            var settled = await scope.ServiceProvider.GetRequiredService<IImageIntakeStore>()
                .TrySettleManualUploadAsync(
                    member0.SourceIdentity,
                    ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
                    requireFullGroupCoverage: true,
                    CancellationToken.None);
            Assert.False(settled);

            var attempt = await scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>()
                .ExecuteIfEligibleAsync(
                    ImageIntakeGroupRoutingPolicy.BuildUnidentifiedRegistrationRequest(
                        group, "group_processing_incomplete"),
                    CancellationToken.None);
            Assert.False(attempt.Suppressed);
            Assert.NotNull(attempt.Result);

            var reloaded = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
            Assert.Null(reloaded.Discard);
            Assert.Single(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateManualGroupOfPlainPdfAndPhotoDiscardsWithZeroHoldingInEitherDeliveryOrder(
        bool pdfDrainsFirst)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("DP26 PDF"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "DP26 PDF", pdfDrainsFirst ? "PDF-FIRST-01" : "PHOTO-FIRST-01");

        var plainPdfBytes = IntakeTestEvidence.CreatePdf(
            "Estimate summary with no vehicle registration for DP26 PDF.");
        byte[] photoBytes = [.. TinyPngBytes, pdfDrainsFirst ? (byte)121 : (byte)122];

        // File both the plain PDF and the photo onto the Case first.
        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "plain-estimate.pdf", "application/pdf", plainPdfBytes,
            c1.ExternalReceiptToken, declaredCaseId: caseId));
        var c2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c2.AntiforgeryToken, "vehicle.png", "image/png", photoBytes,
            c2.ExternalReceiptToken, declaredCaseId: caseId));

        // Submit the exact same two files as a bare manual group.
        var gForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var gUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, gForm.AntiforgeryToken, gForm.ExternalReceiptToken,
            [
                ("plain-estimate.pdf", "application/pdf", plainPdfBytes),
                ("vehicle.png", "image/png", photoBytes)
            ]);
        var groupId = Guid.Parse(gUpload.Location!.OriginalString.Split('/').Last());

        Guid[] stagedIds;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
            stagedIds = group.Members.OrderBy(member => member.Ordinal).Select(member => member.StagedReceiptId).ToArray();
            var dispatcher = new DispatchPendingIntakeWork(
                scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatcher.ExecuteAsync(10);
        }

        var drainOrder = pdfDrainsFirst
            ? new[] { stagedIds[0], stagedIds[1] }
            : new[] { stagedIds[1], stagedIds[0] };
        var holdingCounter = new SharedCounter();
        foreach (var stagedId in drainOrder)
        {
            await using var drainScope = factory.Services.CreateAsyncScope();
            var holdingSpy = new CountingHoldingCustody(
                drainScope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>(),
                holdingCounter);
            var processIntake = CreateProcessIntakeWithHolding(drainScope.ServiceProvider, holdingSpy);
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                drainScope.ServiceProvider, processIntake);
            _ = await processor.ProcessAsync(stagedId, CancellationToken.None);
        }

        Assert.Equal(0, holdingCounter.Value);
        await AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(factory, groupId);
    }

    [Fact]
    public async Task PartialCoveragePlainPdfDrainedFirstStillSuppressesCoveredPhotoWithoutDiscardingGroup()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("PC26 PDF"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "PC26 PDF", "PARTIAL-PDF-FIRST-01");

        byte[] photoBytes = [.. TinyPngBytes, 123];
        var unmatchedPdfBytes = IntakeTestEvidence.CreatePdf(
            "Unmatched plain estimate PDF not filed on the Case.");

        // Only the photo is on the Case; the plain PDF is new and unmatched.
        var c1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, await IntakeWebDriver.PostUploadAsync(
            client, c1.AntiforgeryToken, "vehicle.png", "image/png", photoBytes,
            c1.ExternalReceiptToken, declaredCaseId: caseId));

        var gForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var gUpload = await IntakeWebDriver.PostUploadManyAsync(
            client, gForm.AntiforgeryToken, gForm.ExternalReceiptToken,
            [
                ("unmatched-estimate.pdf", "application/pdf", unmatchedPdfBytes),
                ("vehicle.png", "image/png", photoBytes)
            ]);
        var groupId = Guid.Parse(gUpload.Location!.OriginalString.Split('/').Last());

        Guid[] stagedIds;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
            stagedIds = group.Members.OrderBy(member => member.Ordinal).Select(member => member.StagedReceiptId).ToArray();
            var dispatcher = new DispatchPendingIntakeWork(
                scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatcher.ExecuteAsync(10);
        }

        // Drain the unmatched plain PDF FIRST (enters Box holding), then the covered photo SECOND.
        foreach (var stagedId in stagedIds)
        {
            await using var drainScope = factory.Services.CreateAsyncScope();
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(drainScope.ServiceProvider);
            _ = await processor.ProcessAsync(stagedId, CancellationToken.None);
        }

        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
            var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            var group = Assert.IsType<IntakeSubmissionGroup>(await groups.GetAsync(groupId));
            Assert.Null(group.Discard);
            Assert.Empty(await groups.ListPendingImageGroupReceiptsAsync(10));
        }
    }

    [Fact]
    public async Task CaseEvidenceConcurrencySerializesCompetingUnlinkAndLinkWithRegistrationInBothCommitOrders()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "CC26 SER", "CONC-SER-01");
        var contextFactory = factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var workerActor = ActionActor.SystemWorker(ImageIntakeAutomation.ActorId);
        var staffActor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

        // --- Commit Order 1: Real ReverseLinkAsync wins the VRM app lock before RegisterOrSettleAsync ---
        byte[] photoA = [.. TinyPngBytes, 61];
        var bareFormA = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var bareUploadA = await IntakeWebDriver.PostUploadManyAsync(
            client, bareFormA.AntiforgeryToken, bareFormA.ExternalReceiptToken,
            [("conc-a-1.png", "image/png", photoA), ("conc-a-2.png", "image/png", photoA)]);
        var groupA = Guid.Parse(bareUploadA.Location!.OriginalString.Split('/').Last());
        var bareReceiptA = await DrainFirstMemberReceiptAsync(factory, groupA);
        var originA = await ResolveOriginAsync(factory, bareReceiptA);

        var caseFormA = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var caseReceiptA = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.PostUploadAsync(
                client, caseFormA.AntiforgeryToken, "conc-a.png", "image/png", photoA,
                caseFormA.ExternalReceiptToken, declaredCaseId: caseId)));

        var leaseA = await ClaimLeaseAsync(factory, caseId, staffActor, "conc-lease-a");
        var caseVersionA = await CaseVersionAsync(factory, caseId);
        var caseReceiptAVersion = await ReceiptVersionAsync(factory, caseReceiptA);
        var unlinkPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUnlinkCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unlinkPausingFactory = new PauseBeforeSavingFactory(
            contextFactory,
            context => context.ChangeTracker.Entries<IntakeManualAssociationEntity>()
                .Any(entry => entry.Entity.IntakeReceiptId == caseReceiptA && !entry.Entity.IsActive),
            unlinkPaused,
            allowUnlinkCommit);

        var unlinkTask = Task.Run(async () =>
        {
            var mutations = new EfIntakeMutationStore(unlinkPausingFactory);
            await mutations.ReverseLinkAsync(
                new ReverseIntakeLinkRequest(
                    caseReceiptA, caseId, caseReceiptAVersion, caseVersionA, leaseA.Token,
                    staffActor, $"conc-reverse-a:{caseReceiptA:N}", "Competing staff unlink commits first."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        });
        await unlinkPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registerTaskA = Task.Run(async () =>
        {
            var store = new EfImageIntakeStore(contextFactory);
            return await store.RegisterOrSettleAsync(
                new RegisterImageIntakeRequest(
                    originA, "CC26SER", workerActor, $"conc-order1:{groupA:N}",
                    "Concurrent order-1 registration.",
                    SubmissionGroupId: groupA, AllowManualDuplicateSettlement: true),
                CancellationToken.None);
        });

        await Task.Delay(150);
        Assert.False(registerTaskA.IsCompleted, "VRM application lock must hold RegisterOrSettleAsync until ReverseLinkAsync commits.");

        allowUnlinkCommit.TrySetResult();
        await unlinkTask.WaitAsync(TimeSpan.FromSeconds(10));
        var outcomeA = await registerTaskA.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(outcomeA.Suppressed);
        Assert.NotNull(outcomeA.Record);

        // --- Commit Order 2: Real LinkAsync wins the VRM app lock before negative-lookup RegisterOrSettleAsync ---
        byte[] photoB = [.. TinyPngBytes, 62];
        var caseFormB = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var caseReceiptB = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.PostUploadAsync(
                client, caseFormB.AntiforgeryToken, "conc-b.png", "image/png", photoB,
                caseFormB.ExternalReceiptToken)));

        var bareFormB = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var bareUploadB = await IntakeWebDriver.PostUploadManyAsync(
            client, bareFormB.AntiforgeryToken, bareFormB.ExternalReceiptToken,
            [("conc-b-1.png", "image/png", photoB), ("conc-b-2.png", "image/png", photoB)]);
        var groupB = Guid.Parse(bareUploadB.Location!.OriginalString.Split('/').Last());
        var bareReceiptB = await DrainFirstMemberReceiptAsync(factory, groupB);
        var originB = await ResolveOriginAsync(factory, bareReceiptB);

        var leaseB = await ClaimLeaseAsync(factory, caseId, staffActor, "conc-lease-b");
        var caseVersionB = await CaseVersionAsync(factory, caseId);
        var caseReceiptBVersion = await ReceiptVersionAsync(factory, caseReceiptB);
        var linkPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLinkCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var linkPausingFactory = new PauseBeforeSavingFactory(
            contextFactory,
            context => context.ChangeTracker.Entries<IntakeManualAssociationEntity>()
                .Any(entry => entry.Entity.IntakeReceiptId == caseReceiptB && entry.Entity.IsActive),
            linkPaused,
            allowLinkCommit);

        var linkTask = Task.Run(async () =>
        {
            var mutations = new EfIntakeMutationStore(linkPausingFactory);
            await mutations.LinkAsync(
                new LinkIntakeRequest(
                    caseReceiptB, caseId, caseReceiptBVersion, caseVersionB, leaseB.Token,
                    staffActor, $"conc-link-b:{caseReceiptB:N}", "Competing staff link commits first."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        });
        await linkPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registerTaskB = Task.Run(async () =>
        {
            var store = new EfImageIntakeStore(contextFactory);
            return await store.RegisterOrSettleAsync(
                new RegisterImageIntakeRequest(
                    originB, "CC26SER", workerActor, $"conc-order2:{groupB:N}",
                    "Concurrent order-2 registration.",
                    SubmissionGroupId: groupB, AllowManualDuplicateSettlement: true),
                CancellationToken.None);
        });

        await Task.Delay(150);
        Assert.False(registerTaskB.IsCompleted, "VRM application lock must hold negative-lookup RegisterOrSettleAsync until LinkAsync commits.");

        allowLinkCommit.TrySetResult();
        await linkTask.WaitAsync(TimeSpan.FromSeconds(10));
        var outcomeB = await registerTaskB.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(outcomeB.Suppressed);
        Assert.Null(outcomeB.Record);

        await using (var verifyB = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await verifyB.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupB));
            Assert.NotNull(group.Discard);
        }

        // --- Commit Order 3: RegisterOrSettleAsync discard wins the VRM app lock before real ReverseLinkAsync ---
        byte[] photoC = [.. TinyPngBytes, 63];
        var bareFormC = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var bareUploadC = await IntakeWebDriver.PostUploadManyAsync(
            client, bareFormC.AntiforgeryToken, bareFormC.ExternalReceiptToken,
            [("conc-c-1.png", "image/png", photoC), ("conc-c-2.png", "image/png", photoC)]);
        var groupC = Guid.Parse(bareUploadC.Location!.OriginalString.Split('/').Last());
        var bareReceiptC = await DrainFirstMemberReceiptAsync(factory, groupC);
        var originC = await ResolveOriginAsync(factory, bareReceiptC);

        var caseFormC = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var caseReceiptC = IntakeWebDriver.ReceiptId(await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.PostUploadAsync(
                client, caseFormC.AntiforgeryToken, "conc-c.png", "image/png", photoC,
                caseFormC.ExternalReceiptToken, declaredCaseId: caseId)));

        var leaseC = await ClaimLeaseAsync(factory, caseId, staffActor, "conc-lease-c");
        var caseVersionC = await CaseVersionAsync(factory, caseId);
        var caseReceiptCVersion = await ReceiptVersionAsync(factory, caseReceiptC);
        var discardPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDiscardCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discardPausingFactory = new PauseBeforeSavingFactory(
            contextFactory,
            context => context.ChangeTracker.Entries<IntakeSubmissionGroupEntity>()
                .Any(entry => entry.Entity.Id == groupC && entry.Entity.DiscardedAtUtc is not null),
            discardPaused,
            allowDiscardCommit);

        var discardTask = Task.Run(async () =>
        {
            var store = new EfImageIntakeStore(discardPausingFactory);
            return await store.RegisterOrSettleAsync(
                new RegisterImageIntakeRequest(
                    originC, "CC26SER", workerActor, $"conc-order3:{groupC:N}",
                    "Concurrent order-3 registration.",
                    SubmissionGroupId: groupC, AllowManualDuplicateSettlement: true),
                CancellationToken.None);
        });

        await discardPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While the discard holds the shared settlement lock, a competing real
        // ReverseLinkAsync on Case C must block until the discard commits.
        var competingUnlinkTask = Task.Run(async () =>
        {
            var mutations = new EfIntakeMutationStore(contextFactory);
            await mutations.ReverseLinkAsync(
                new ReverseIntakeLinkRequest(
                    caseReceiptC, caseId, caseReceiptCVersion, caseVersionC, leaseC.Token,
                    staffActor, $"conc-reverse-c:{caseReceiptC:N}", "Competing unlink waits on discard lock."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        });

        await Task.Delay(150);
        Assert.False(competingUnlinkTask.IsCompleted, "Real ReverseLinkAsync must block while RegisterOrSettleAsync holds the VRM application lock.");

        allowDiscardCommit.TrySetResult();
        var outcomeC = await discardTask.WaitAsync(TimeSpan.FromSeconds(10));
        await competingUnlinkTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(outcomeC.Suppressed);
        Assert.Null(outcomeC.Record);
        await using (var verifyC = factory.Services.CreateAsyncScope())
        {
            var group = Assert.IsType<IntakeSubmissionGroup>(
                await verifyC.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupC));
            Assert.NotNull(group.Discard);
            Assert.Null(await verifyC.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(bareReceiptC, CancellationToken.None));
        }
    }

    private static async Task AssertSupersededDiscardedOnceWithZeroSideEffectsAsync(
        IntakeWebApplicationFactory factory,
        Guid groupId)
    {
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
        var group = Assert.IsType<IntakeSubmissionGroup>(await groups.GetAsync(groupId));
        Assert.NotNull(group.Discard);
        Assert.Equal(nameof(ActorKind.SystemWorker), group.Discard!.ActorKind);
        Assert.All(await MemberCustodyAsync(factory, groupId), status => Assert.Null(status));
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var discards = await db.IntakeSubmissionGroupHistory.AsNoTracking()
            .Where(item => item.GroupId == groupId && item.EventType == "submission_discarded")
            .ToArrayAsync();
        Assert.Single(discards);
    }

    private static async Task<Guid> DrainFirstMemberReceiptAsync(
        IntakeWebApplicationFactory factory,
        Guid groupId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var group = Assert.IsType<IntakeSubmissionGroup>(
            await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId));
        var stagedId = group.Members.OrderBy(member => member.Ordinal).First().StagedReceiptId;
        var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
        // Move pending items to Dispatched without executing siblings so only
        // member 0 is processed (neither DueAtUtc ties nor later ProcessQueuedAsync
        // calls will accidentally drain sibling members before the test wants).
        var dispatcher = new DispatchPendingIntakeWork(
            workStore,
            new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
            scope.ServiceProvider.GetRequiredService<TimeProvider>());
        _ = await dispatcher.ExecuteAsync(100, CancellationToken.None);
        var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(scope.ServiceProvider);
        _ = await processor.ProcessAsync(stagedId, CancellationToken.None);
        var completed = await workStore.GetCompletedEvaluationAsync(stagedId, CancellationToken.None);
        return Assert.IsType<IntakeEvaluationRevision>(completed).ProcessedReceiptId;
    }

    private static async Task<ImageIntakeOrigin> ResolveOriginAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var origin = await scope.ServiceProvider.GetRequiredService<IImageIntakeOriginResolver>()
            .ResolveOriginAsync(receiptId, CancellationToken.None);
        return Assert.IsType<ImageIntakeOrigin>(origin);
    }

    private static ProcessIntake CreateProcessIntakeWithHolding(
        IServiceProvider services,
        ICaseArtifactCustody custody,
        IIntakeArtifactStore? artifactStore = null)
    {
        var retention = new RetainIncomingArtifact(
            custody,
            services.GetRequiredService<IIncomingArtifactRetentionStore>());
        return artifactStore is null
            ? ActivatorUtilities.CreateInstance<ProcessIntake>(services, retention)
            : ActivatorUtilities.CreateInstance<ProcessIntake>(services, artifactStore, retention);
    }

    private static ProcessQueuedIntake CreateProcessorWithCustomStoreAndHolding(
        IServiceProvider services,
        IImageIntakeStore imageIntakeStore,
        ICaseArtifactCustody custody)
    {
        var processIntake = CreateProcessIntakeWithHolding(services, custody);
        var automation = ActivatorUtilities.CreateInstance<ImageIntakeAutomation>(
            services,
            imageIntakeStore);
        return ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
            services,
            processIntake,
            (IImageIntakeAutomation)automation);
    }

    private sealed class SharedCounter
    {
        private int count;

        public int Value => Volatile.Read(ref count);

        public int Increment() => Interlocked.Increment(ref count);

        public bool TryTakeFirst() => Interlocked.Exchange(ref count, 1) == 0;
    }

    private static byte[] SyntheticPhoto(int index)
    {
        using var bitmap = new SKBitmap(256, 256);
        bitmap.Erase(new SKColor((byte)(30 + index), (byte)(60 + index), (byte)(90 + index)));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private sealed class DeferredQueuedIntake : IProcessQueuedIntake
    {
        public Task<QueuedIntakeProcessingResult> ProcessAsync(Guid stagedReceiptId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedIntakeProcessingResult(QueuedIntakeProcessingOutcome.NoOp));
    }

    private sealed class MissingFolderCustody(
        ICaseArtifactCustody inner,
        bool missing) : ICaseArtifactCustody
    {
        private readonly ConcurrentDictionary<Guid, HoldingFolderNotFoundException> missingByReceipt = new();
        private int holdingCalls;
        private int forwardedHoldingCalls;

        public int HoldingCalls => Volatile.Read(ref holdingCalls);
        public int ForwardedHoldingCalls => Volatile.Read(ref forwardedHoldingCalls);

        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken)
        {
            if (request.CaseId is null)
            {
                if (missing)
                {
                    var receiptId = request.IntakeReceiptId
                        ?? throw new InvalidOperationException("A holding request has no receipt id.");
                    var observed = new HoldingFolderNotFoundException(
                        new HttpRequestException("Synthetic Box 404.", null, HttpStatusCode.NotFound));
                    if (missingByReceipt.TryAdd(receiptId, observed))
                    {
                        Interlocked.Increment(ref holdingCalls);
                    }
                    else
                    {
                        observed = missingByReceipt[receiptId];
                    }

                    return Task.FromException<CaseArtifactCustodyResult>(observed);
                }

                Interlocked.Increment(ref holdingCalls);
                Interlocked.Increment(ref forwardedHoldingCalls);
            }

            return inner.RetainAsync(request, cancellationToken);
        }

        public IAsyncDisposable BeginDocumentBatch() => inner.BeginDocumentBatch();
    }

    private sealed class FailOneArtifactReadStore(IIntakeArtifactStore inner) : IIntakeArtifactStore
    {
        private int readFailures;
        public int ReadFailures => Volatile.Read(ref readFailures);

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken) => inner.StoreAsync(contentHash, content, cancellationToken);

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) =>
            inner.StageAsync(stagedReceiptId, contentHash, content, contentLength, firstSeenAtUtc, cancellationToken);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref readFailures, 1) == 0)
            {
                return Task.FromException<ReadOnlyMemory<byte>?>(new FileNotFoundException(
                    "Synthetic group sibling blob disappeared."));
            }

            return inner.ReadAsync(storageKey, cancellationToken);
        }

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(
            string contentHash,
            CancellationToken cancellationToken) => inner.ReadByHashAsync(contentHash, cancellationToken);
    }

    private sealed class DeferFirstRegisterImageIntake(
        IRegisterImageIntake inner,
        SharedCounter gate,
        Exception firstException) : IRegisterImageIntake
    {
        public Task<ImageIntakeRecord> ExecuteAsync(
            RegisterImageIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(request, cancellationToken);

        public Task<RegisterImageIntakeOutcome> ExecuteOrSettleAsync(
            RegisterImageIntakeRequest request,
            CancellationToken cancellationToken = default)
        {
            if (gate.TryTakeFirst())
            {
                return Task.FromException<RegisterImageIntakeOutcome>(firstException);
            }

            return inner.ExecuteOrSettleAsync(request, cancellationToken);
        }
    }

    private sealed class CountingHoldingCustody(
        ICaseArtifactCustody inner,
        SharedCounter counter) : ICaseArtifactCustody
    {
        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken)
        {
            if (request.CaseId is null)
            {
                counter.Increment();
            }

            return inner.RetainAsync(request, cancellationToken);
        }
    }

    private sealed class FailFirstSettlementImageIntakeStore(
        IDbContextFactory<PegasusDbContext> contextFactory,
        TimeProvider timeProvider) : IImageIntakeStore
    {
        private readonly EfImageIntakeStore inner = new(contextFactory, timeProvider);
        private int failedOnce;

        public Task<bool> TrySettleManualUploadAsync(
            IntakeSourceIdentity sourceIdentity,
            ActionActor actor,
            bool requireFullGroupCoverage = false,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref failedOnce, 1) == 0)
            {
                throw new TimeoutException("Synthetic SQL timeout during manual duplicate coverage check.");
            }

            return inner.TrySettleManualUploadAsync(sourceIdentity, actor, requireFullGroupCoverage, cancellationToken);
        }

        public Task<IReadOnlyList<ImageIntakeSummary>> ListPendingPairingAsync(int maximumItems, Guid? caseId, CancellationToken cancellationToken) =>
            inner.ListPendingPairingAsync(maximumItems, caseId, cancellationToken);
        public Task<ImageIntakeOperationReplay?> ProbeRegisterReplayAsync(RegisterImageIntakeRequest request, CancellationToken cancellationToken) =>
            inner.ProbeRegisterReplayAsync(request, cancellationToken);
        public Task<ImageIntakeRecord> RegisterAsync(RegisterImageIntakeRequest request, CancellationToken cancellationToken) =>
            inner.RegisterAsync(request, cancellationToken);
        public Task<RegisterImageIntakeOutcome> RegisterOrSettleAsync(RegisterImageIntakeRequest request, CancellationToken cancellationToken) =>
            inner.RegisterOrSettleAsync(request, cancellationToken);
        public Task EnsureRegisteredReceiptDecisionAsync(Guid intakeReceiptId, CancellationToken cancellationToken) =>
            inner.EnsureRegisteredReceiptDecisionAsync(intakeReceiptId, cancellationToken);
        public Task<ImageIntakeRecord> CorrectRegistrationAsync(CorrectImageIntakeRegistrationRequest request, CancellationToken cancellationToken) =>
            inner.CorrectRegistrationAsync(request, cancellationToken);
        public Task<ImageIntakeRecord> MergeAsync(MergeImageInitiatedCaseRequest request, CancellationToken cancellationToken) =>
            inner.MergeAsync(request, cancellationToken);
        public Task<ImageIntakeRecord> CloseAsync(CloseImageInitiatedCaseRequest request, CancellationToken cancellationToken) =>
            inner.CloseAsync(request, cancellationToken);
        public Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(bool? associated, ImageInitiatedCaseState? state, CancellationToken cancellationToken) =>
            inner.ListAsync(associated, state, cancellationToken);
        public Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            inner.GetAsync(id, cancellationToken);
        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken) =>
            inner.ExistsAsync(id, cancellationToken);
        public Task<ImageIntakeDetail?> GetByReferenceAsync(string imageIntakeReference, CancellationToken cancellationToken) =>
            inner.GetByReferenceAsync(imageIntakeReference, cancellationToken);
        public Task<ImageIntakeDetail?> GetByOriginReceiptAsync(Guid intakeReceiptId, CancellationToken cancellationToken) =>
            inner.GetByOriginReceiptAsync(intakeReceiptId, cancellationToken);
        public Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(Guid intakeReceiptId, CancellationToken cancellationToken) =>
            inner.GetRecordByOriginReceiptAsync(intakeReceiptId, cancellationToken);
        public Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            inner.ListForCaseAsync(caseId, cancellationToken);
        public Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(string normalizedVehicleRegistration, CancellationToken cancellationToken) =>
            inner.SearchByRegistrationAsync(normalizedVehicleRegistration, cancellationToken);
        public Task<IReadOnlyList<ImageIntakeImage>> ListImagesAsync(Guid imageIntakeId, CancellationToken cancellationToken) =>
            inner.ListImagesAsync(imageIntakeId, cancellationToken);
        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(IReadOnlyCollection<Guid> imageIntakeIds, CancellationToken cancellationToken) =>
            inner.ListImagesAsync(imageIntakeIds, cancellationToken);
    }

    private static async Task<CaseEditLease> ClaimLeaseAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId,
        ActionActor actor,
        string operationKey)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var workflows = scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>();
        var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
        var workflow = await workflows.GetAsync(caseId, CancellationToken.None);
        return await leases.ClaimAsync(
            new ClaimCaseEditLeaseRequest(caseId, workflow!.Version, actor, operationKey),
            CancellationToken.None);
    }

    private static async Task<long> CaseVersionAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(caseId, CancellationToken.None);
        return workflow!.Version;
    }

    private static async Task<long> ReceiptVersionAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        return receipt!.Version;
    }

    private sealed class ShortTimeoutDbContextFactory(
        IDbContextFactory<PegasusDbContext> inner,
        int timeoutSeconds) : IDbContextFactory<PegasusDbContext>
    {
        public PegasusDbContext CreateDbContext()
        {
            var context = inner.CreateDbContext();
            context.Database.SetCommandTimeout(timeoutSeconds);
            return context;
        }
    }

    /// <summary>Stops a writer at its save, its transaction open and its locks held, until the test lets it go.</summary>
    internal sealed class PauseBeforeSavingFactory(
        IDbContextFactory<PegasusDbContext> inner,
        Func<PegasusDbContext, bool> shouldPause,
        TaskCompletionSource paused,
        TaskCompletionSource allowCommit) : IDbContextFactory<PegasusDbContext>
    {
        public PegasusDbContext CreateDbContext()
        {
            var context = inner.CreateDbContext();
            context.SavingChanges += (_, _) =>
            {
                if (shouldPause(context))
                {
                    paused.TrySetResult();
                    allowCommit.Task.GetAwaiter().GetResult();
                }
            };
            return context;
        }
    }

    [Fact]
    public async Task ADeclinedMatchRoundTripsAndIsRecordedOnce()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        await using var scope = factory.Services.CreateAsyncScope();
        var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
        Assert.Null((await groups.GetAsync(groupId))!.ImageMatchDeclined);
        var firstAt = new DateTimeOffset(2031, 5, 6, 11, 0, 0, TimeSpan.Zero);

        await groups.DeclineImageMatchAsync(groupId, "staff-1", firstAt);
        await groups.DeclineImageMatchAsync(groupId, "staff-2", firstAt.AddMinutes(5));

        var declined = (await groups.GetAsync(groupId))!.ImageMatchDeclined;
        Assert.Equal(new ImageMatchDeclined("staff-1", firstAt), declined);
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var history = await context.IntakeSubmissionGroupHistory.AsNoTracking()
            .Where(item => item.GroupId == groupId && item.EventType == "image_match_declined")
            .ToListAsync();
        Assert.Equal($"image-match-decline:{groupId:N}", Assert.Single(history).OperationKey);
    }

    [Fact]
    public async Task ReconciliationRecoversAStrandedGroupMember()
    {
        // Mirrors the production shape exactly: one member registers its own
        // Image Intake normally, the sibling ends up stuck at needs_sorting
        // carrying the generic instruction-fallback reason, with no Image
        // Intake and no Unidentified registration -- the pre-fix shape the
        // production evidence showed. That exact combination is reproduced
        // directly against the store (rather than via the nondeterministic
        // race) so this test asserts the reconciliation mechanism in
        // isolation: given a stranded member, does the product's own
        // mechanism -- not manual SQL -- recover it.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", TinyPngBytes),
                ("close-up.png", "image/png", TinyPngBytes)
            ]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        Guid[] stagedReceiptIds;
        await using (var lookupScope = factory.Services.CreateAsyncScope())
        {
            var groups = lookupScope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            var group = await groups.GetAsync(groupId)
                ?? throw new InvalidOperationException("The submission group was not persisted.");
            stagedReceiptIds = group.Members
                .OrderBy(member => member.Ordinal)
                .Select(member => member.StagedReceiptId)
                .ToArray();
        }

        // Move both members past pending->dispatched (ProcessQueuedIntake
        // only claims already-dispatched work), then process them
        // sequentially (no contention): both register successfully, exactly
        // like a clean, non-racing group.
        await using (var dispatchOnlyScope = factory.Services.CreateAsyncScope())
        {
            var dispatchOnly = new DispatchPendingIntakeWork(
                dispatchOnlyScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchOnlyScope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatchOnly.ExecuteAsync(10);
        }

        Guid strandedReceiptId;
        await using (var firstScope = factory.Services.CreateAsyncScope())
        {
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(firstScope.ServiceProvider);
            await processor.ExecuteAsync(stagedReceiptIds[0]);
        }

        await using (var secondScope = factory.Services.CreateAsyncScope())
        {
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(secondScope.ServiceProvider);
            var workStore = secondScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            await processor.ExecuteAsync(stagedReceiptIds[1]);
            var completed = await workStore.GetCompletedEvaluationAsync(stagedReceiptIds[1], CancellationToken.None);
            strandedReceiptId = completed!.ProcessedReceiptId;
        }

        // The ordinary sequential group path settles every member before the
        // recovery fixture below removes the late member's registration history.
        await using (var lateMemberScope = factory.Services.CreateAsyncScope())
        {
            var receiptQueries = lateMemberScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var imageIntakeQueries = lateMemberScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
            var lateMember = await receiptQueries.GetAsync(strandedReceiptId, CancellationToken.None);
            Assert.NotNull(lateMember);
            Assert.Equal(IntakeDecision.ImageIntakeRegistered, lateMember!.Decision);
            var lateMemberDetail = await imageIntakeQueries.GetByOriginReceiptAsync(
                strandedReceiptId,
                CancellationToken.None);
            Assert.NotNull(lateMemberDetail);
            Assert.Equal(groupId, lateMemberDetail!.Record.SubmissionGroupId);
        }

        // Construct the deterministic late-member state: its evaluation and
        // the group's one registration exist, but no registration history was
        // written for this receipt because that evaluation arrived after the
        // winner's group transaction. Before the fix, replay could not find
        // the group registration and left this needs_sorting decision behind.
        await using (var contextFactoryScope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = contextFactoryScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            var receipt = await context.IntakeReceipts.SingleAsync(item => item.Id == strandedReceiptId);
            receipt.Decision = "needs_sorting";
            receipt.DecisionReason =
                "Unrecognised Principal";
            receipt.FailureCode = null;
            receipt.FailureReason = null;
            receipt.Version++;
            var registrationHistory = await context.IntakeMutationHistory
                .Where(item => item.IntakeReceiptId == strandedReceiptId
                    && (item.EventType == "image_intake_registered"
                        || item.EventType == "image_intake_registration_reasserted"))
                .ToArrayAsync();
            context.IntakeMutationHistory.RemoveRange(registrationHistory);
            await context.SaveChangesAsync();
        }

        await using (var strandedScope = factory.Services.CreateAsyncScope())
        {
            var receiptQueries = strandedScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var workStore = strandedScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var strandedReceipt = await receiptQueries.GetAsync(strandedReceiptId, CancellationToken.None);
            Assert.Equal(IntakeDecision.NeedsSorting, strandedReceipt!.Decision);
            Assert.NotNull(await workStore.GetCompletedEvaluationAsync(
                stagedReceiptIds[1],
                CancellationToken.None));
            var contextFactory = strandedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.True(await context.ImageIntakes.AnyAsync(item => item.SubmissionGroupId == groupId));
            Assert.Empty(await context.IntakeMutationHistory
                .Where(item => item.IntakeReceiptId == strandedReceiptId
                    && (item.EventType == "image_intake_registered"
                        || item.EventType == "image_intake_registration_reasserted"))
                .ToArrayAsync());
        }

        // Reconcile: this is the product's own mechanism recovering the
        // straggler -- no manual SQL. It re-drives the member's already-
        // completed work item synchronously (the safe replay branch), so no
        // separate redispatch step is needed afterwards.
        ReconcileGroupedImageIntakeResult reconcileResult;
        // Newer unrelated NeedsSorting documents must not occupy the bounded
        // candidate page ahead of this older image group.
        for (var index = 0; index < 3; index++)
        {
            var unrelated = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services, Pegasus.Core.Cases.CaseType.Inspection, "QDOS");
            await using var unrelatedScope = factory.Services.CreateAsyncScope();
            await using var unrelatedContext = await unrelatedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var entity = await unrelatedContext.IntakeReceipts.SingleAsync(item => item.Id == unrelated.Id);
            entity.Decision = "needs_sorting";
            entity.ReceivedAtUtc = unrelatedScope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(1);
            await unrelatedContext.SaveChangesAsync();
        }
        await using (var reconcileScope = factory.Services.CreateAsyncScope())
        {
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(reconcileScope.ServiceProvider);
            var reconciler = ActivatorUtilities.CreateInstance<ReconcileGroupedImageIntake>(
                reconcileScope.ServiceProvider,
                (IProcessQueuedIntake)processor);
            reconcileResult = await reconciler.ExecuteAsync(1);
        }
        Assert.True(
            reconcileResult.Candidates >= 1,
            $"Reconciliation must find the stranded group member as a candidate. {reconcileResult}");
        Assert.True(
            reconcileResult.Retried >= 1,
            $"Reconciliation must re-drive the stranded member within its retry window. {reconcileResult}");

        await using var finalScope = factory.Services.CreateAsyncScope();
        var finalReceiptQueries = finalScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        var finalImageIntakeQueries = finalScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
        var finalReceipt = await finalReceiptQueries.GetAsync(strandedReceiptId, CancellationToken.None);
        Assert.NotNull(finalReceipt);
        Assert.Equal(IntakeDecision.ImageIntakeRegistered, finalReceipt!.Decision);
        var finalDetail = await finalImageIntakeQueries.GetByOriginReceiptAsync(strandedReceiptId, CancellationToken.None);
        Assert.NotNull(finalDetail);
        Assert.Equal("AB12CDE", finalDetail!.Record.NormalizedVehicleRegistration);
        // The straggler resolved into the group's ONE registration -- the
        // group-aware lookup reaches it from the member receipt, and no
        // second reference was allocated for the recovery.
        Assert.Equal(groupId, finalDetail.Record.SubmissionGroupId);
    }

    private static readonly byte[] TinyPngBytes = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);

    /// <summary>
    /// Moves the group's stored receipt time back past its escape window on
    /// the SQL server's clock, the clock the window is judged on.
    /// </summary>
    private static async Task BackDateGroupPastTheWindowAsync(IntakeWebApplicationFactory factory, Guid groupId)
    {
        await using var context = await factory.Database.CreateContextAsync();
        var receivedAtUtc = DateTimeOffset.UtcNow - IntakeEscapeWindow.Length - TimeSpan.FromMinutes(5);
        Assert.Equal(1, await context.IntakeSubmissionGroups
            .Where(group => group.Id == groupId)
            .ExecuteUpdateAsync(update => update.SetProperty(group => group.ReceivedAtUtc, receivedAtUtc)));
    }

    /// <summary>The custody state of each processed member's retained files, in member order.</summary>
    private static async Task<string?[]> MemberCustodyAsync(IntakeWebApplicationFactory factory, Guid groupId)
    {
        await using var context = await factory.Database.CreateContextAsync();
        return await (
                from member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                join work in context.IntakeWorkItems.AsNoTracking() on member.StagedReceiptId equals work.StagedReceiptId
                join asset in context.IntakeAssets.AsNoTracking() on work.ProcessedReceiptId equals (Guid?)asset.IntakeReceiptId
                where member.GroupId == groupId
                orderby member.Ordinal
                select asset.CustodyStatus)
            .ToArrayAsync();
    }

    private static async Task<(Guid StagedId, string State, int Attempts, string? FailureCode)[]> GroupWorkAsync(
        IntakeWebApplicationFactory factory, Guid[] groupIds)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var rows = await (from member in db.IntakeSubmissionGroupMembers.AsNoTracking()
                          join work in db.IntakeWorkItems.AsNoTracking() on member.StagedReceiptId equals work.StagedReceiptId
                          where groupIds.Contains(member.GroupId)
                          orderby work.StagedReceiptId
                          select new { work.StagedReceiptId, work.State, work.AttemptCount, work.FailureCode }).ToArrayAsync();
        return rows.Select(item => (item.StagedReceiptId, item.State, item.AttemptCount, (string?)item.FailureCode)).ToArray();
    }

    private static async Task<(Guid AssetId, string? BoxFileId, string? BoxVersionId)[]> GroupConfirmedFilesAsync(
        IntakeWebApplicationFactory factory, Guid[] groupIds)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var rows = await (from member in db.IntakeSubmissionGroupMembers.AsNoTracking()
                          join work in db.IntakeWorkItems.AsNoTracking() on member.StagedReceiptId equals work.StagedReceiptId
                          join asset in db.IntakeAssets.AsNoTracking() on work.ProcessedReceiptId equals (Guid?)asset.IntakeReceiptId
                          where groupIds.Contains(member.GroupId)
                          orderby asset.Id
                          select new { asset.Id, asset.BoxFileId, asset.BoxVersionId }).ToArrayAsync();
        return rows.Select(item => (item.Id, (string?)item.BoxFileId, (string?)item.BoxVersionId)).ToArray();
    }

    private static async Task<(Guid AssetId, string StorageKey, string ContentHash)[]> GroupAssetKeysAsync(
        IntakeWebApplicationFactory factory, Guid[] groupIds)
    {
        await using var db = await factory.Database.CreateContextAsync();
        var rows = await (from member in db.IntakeSubmissionGroupMembers.AsNoTracking()
                          join work in db.IntakeWorkItems.AsNoTracking() on member.StagedReceiptId equals work.StagedReceiptId
                          join asset in db.IntakeAssets.AsNoTracking() on work.ProcessedReceiptId equals (Guid?)asset.IntakeReceiptId
                          where groupIds.Contains(member.GroupId)
                          orderby asset.Id
                          select new { asset.Id, asset.StorageKey, asset.ContentHash }).ToArrayAsync();
        return rows.Select(item => (item.Id, item.StorageKey, item.ContentHash)).ToArray();
    }

    /// <summary>
    /// Processes one staged receipt in its own scope, standing in for a Worker
    /// queue-trigger delivery. Racing deliveries legitimately deadlock against
    /// each other (SQL error 1205) -- production retries such a delivery from
    /// the queue, so the test retries here rather than failing the race it is
    /// deliberately provoking.
    /// </summary>
    private static async Task ProcessWithDeadlockRetryAsync(
        IServiceProvider services,
        Guid stagedReceiptId,
        CancellationToken cancellationToken = default)
    {
        const int maximumAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(scope.ServiceProvider);
                await processor.ExecuteAsync(stagedReceiptId, cancellationToken);
                return;
            }
            catch (SqlException exception) when (exception.Number == 1205 && attempt < maximumAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
        }
    }
    private sealed class AdvanceableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset now = utcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now = now.Add(by);
    }

    private sealed class ImmediateEnqueuer(IServiceProvider services) : IIntakeWorkEnqueuer
    {
        public Task EnqueueAsync(Guid stagedReceiptId, CancellationToken cancellationToken) =>
            ProcessWithDeadlockRetryAsync(services, stagedReceiptId, cancellationToken);
    }
}
