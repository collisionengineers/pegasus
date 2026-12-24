using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

public sealed class ImageIntakePersistenceTests
{
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    /// <summary>
    /// A minute after the host's fixed clock: a Case seeded with it was created
    /// after the manually uploaded image the test registered, so automatic
    /// pairing may choose it (issue 905).
    /// </summary>
    private static readonly DateTimeOffset CreatedAfterRegistration =
        new(2031, 5, 6, 10, 31, 0, TimeSpan.Zero);

    private static ActionActor StaffActor() => ActionActor.Staff(
        DevelopmentOfflineIdentity.AdministratorId,
        [StaffRole.Administrator]);

    [Fact]
    public async Task ARecordNoteAppendsOnceWithoutALeaseAndClosingLeavesItReadable()
    {
        var (factory, services, detail) = await RegisteredRecordAsync("record-note");
        using var host = factory;
        var id = detail.Record.Id;
        var record = IntakeRecord.VehicleImages(id);
        var add = services.GetRequiredService<AddIntakeRecordNote>();
        var notes = services.GetRequiredService<IIntakeRecordTimelineStore>();
        var actor = StaffActor();
        var body = new string('a', AddCaseNote.MaximumLength);
        var request = new AddIntakeRecordNoteRequest(record, actor, "record-note", $" {body} ");
        var token = CancellationToken.None;

        await Assert.ThrowsAsync<ArgumentException>(() => add.ExecuteAsync(request with { Note = " " }, token));
        await Assert.ThrowsAsync<ArgumentException>(() => add.ExecuteAsync(request with { Note = body + "a" }, token));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => add.ExecuteAsync(
            request with { Actor = ActionActor.Principal(Guid.NewGuid()) }, token));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => add.ExecuteAsync(
            request with { Actor = ActionActor.SystemWorker("worker") }, token));
        await Task.WhenAll(add.ExecuteAsync(request, token), add.ExecuteAsync(request, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => add.ExecuteAsync(
            request with { Note = "Changed" }, token));

        var lease = await ClaimImageEditLeaseAsync(services, id, detail.LifecycleVersion, actor, "record-note-lease");
        await services.GetRequiredService<IImageIntakeStore>().CloseAsync(
            new(id, actor, "record-note-close", "No instructions.", detail.LifecycleVersion) { EditLeaseToken = lease },
            token);
        await add.ExecuteAsync(request, token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => add.ExecuteAsync(
            request with { OperationKey = "after-close" }, token));
        var note = Assert.Single((await notes.ListNotesAsync(record, 1, token)).Items);
        Assert.Equal(body, note.Reason);
        Assert.Equal(actor.SubjectId, note.Actor);
        Assert.Equal(nameof(ActorKind.Staff), note.ActorKind);
        Assert.NotEqual(Guid.Empty, note.EntryId);
        Assert.Empty((await notes.ListNotesAsync(IntakeRecord.Unidentified(id), 1, token)).Items);
    }

    [Fact]
    public async Task RegistrationAllocatesSequentialReferencesAndMovesTheReceiptDecision()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var firstReceiptId = await UploadImageAsync(factory, client);
        var secondReceiptId = await UploadImageAsync(factory, client);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var resolver = services.GetRequiredService<IImageIntakeOriginResolver>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var actor = StaffActor();

        var firstOrigin = await resolver.ResolveOriginAsync(firstReceiptId, CancellationToken.None);
        Assert.NotNull(firstOrigin);
        var firstRequest = new RegisterImageIntakeRequest(
            firstOrigin!,
            "AB12CDE",
            actor,
            "image-intake-register-first",
            "Staff confirmed the registration from the retained image.");
        var first = await register.ExecuteAsync(firstRequest, CancellationToken.None);
        Assert.Equal("AB12CDE-01", first.ImageIntakeReference);

        var secondOrigin = await resolver.ResolveOriginAsync(secondReceiptId, CancellationToken.None);
        var second = await register.ExecuteAsync(
            new(
                secondOrigin!,
                "AB12CDE",
                actor,
                "image-intake-register-second",
                "A second arrival for the same vehicle registration."),
            CancellationToken.None);
        Assert.Equal("AB12CDE-02", second.ImageIntakeReference);

        var replay = await register.ExecuteAsync(firstRequest, CancellationToken.None);
        // The outbox ID is returned only from the commit that created it so
        // Core can publish that exact item. A replay is the same registration,
        // but it intentionally does not publish the old work item again.
        Assert.Equal(first with { PendingExternalWorkId = null }, replay);
        await Assert.ThrowsAsync<ImageIntakeOperationConflictException>(
            () => register.ExecuteAsync(
                firstRequest with { Reason = "Altered request details" },
                CancellationToken.None));
        await Assert.ThrowsAsync<IntakeSourceIdentityConflictException>(
            () => register.ExecuteAsync(
                firstRequest with
                {
                    NormalizedVehicleRegistration = "XY34ZZZ",
                    OperationKey = "image-intake-register-different-vrm"
                },
                CancellationToken.None));

        var firstReceipt = await receipts.GetAsync(firstReceiptId, CancellationToken.None);
        Assert.Equal(IntakeDecision.ImageIntakeRegistered, firstReceipt!.Decision);
        var detail = await queries.GetByOriginReceiptAsync(firstReceiptId, CancellationToken.None);
        Assert.Equal("AB12CDE-01", detail!.Record.ImageIntakeReference);
        Assert.Null(detail.AssociatedCaseId);
        var byReference = await queries.GetByReferenceAsync("ab12cde-02 ", CancellationToken.None);
        Assert.Equal(second.Id, byReference!.Record.Id);
        var byVrm = await queries.SearchByRegistrationAsync("AB12CDE", CancellationToken.None);
        Assert.Equal(2, byVrm.Count);
    }

    [Fact]
    public async Task InstructionBearingReceiptCannotRegister()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var email = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "QDOS instruction\r\nClaim Number: IMG-REG-001\r\nVehicle Registration: AB12 CDE");
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            email.FileName,
            email.MediaType,
            email.Content);
        var receiptId = IntakeWebDriver.ReceiptId(upload);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var resolver = services.GetRequiredService<IImageIntakeOriginResolver>();
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var origin = await resolver.ResolveOriginAsync(receiptId, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => register.ExecuteAsync(
                new(
                    origin!,
                    "AB12CDE",
                    StaffActor(),
                    "image-intake-register-instruction",
                    "Attempted registration of instruction-bearing material."),
                CancellationToken.None));
    }

    [Fact]
    public async Task NonImageNeedsSortingMaterialCannotRegister()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var email = IntakeTestEvidence.CreateEmail(
            "loose-notes.eml",
            "Please review this ordinary correspondence; no instruction, no image.",
            "sender@example.test");
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            email.FileName,
            email.MediaType,
            email.Content);
        var receiptId = IntakeWebDriver.ReceiptId(upload);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var receipt = await receipts.GetAsync(receiptId, CancellationToken.None);
        // The guard under test is the material shape, not the queue decision:
        // this receipt sits in Needs sorting exactly like image-only material.
        Assert.Equal(IntakeDecision.NeedsSorting, receipt!.Decision);

        var resolver = services.GetRequiredService<IImageIntakeOriginResolver>();
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var origin = await resolver.ResolveOriginAsync(receiptId, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => register.ExecuteAsync(
                new(
                    origin!,
                    "AB12CDE",
                    StaffActor(),
                    "image-intake-register-non-image",
                    "Attempted registration of non-image material."),
                CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentSameVrmRegistrationsAllocateDistinctSequentialReferences()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var firstReceiptId = await UploadImageAsync(factory, client);
        var secondReceiptId = await UploadImageAsync(factory, client);

        // Both registrations race the same per-VRM sequence row. The winner
        // commits; a loser that fails must surface that failure rather than
        // reuse or skip a reference, and must succeed cleanly when retried.
        var outcomes = await Task.WhenAll(
            Task.Run(() => TryRegisterAsync(
                factory.Services, firstReceiptId, "concurrent-register-first")),
            Task.Run(() => TryRegisterAsync(
                factory.Services, secondReceiptId, "concurrent-register-second")));

        Assert.Contains(outcomes, outcome => outcome is null);
        foreach (var (receiptId, operationKey) in new[]
        {
            (firstReceiptId, "concurrent-register-first"),
            (secondReceiptId, "concurrent-register-second")
        })
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (await TryRegisterAsync(factory.Services, receiptId, operationKey) is null)
                {
                    break;
                }
            }
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
        var registered = await queries.SearchByRegistrationAsync("AB12CDE", CancellationToken.None);
        Assert.Equal(2, registered.Count);
        Assert.Collection(
            registered
                .Select(intake => intake.ImageIntakeReference)
                .OrderBy(reference => reference, StringComparer.Ordinal),
            reference => Assert.Equal("AB12CDE-01", reference),
            reference => Assert.Equal("AB12CDE-02", reference));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GroupRegistrationAndInterruptedPairingPreserveEveryMember(bool reverseSibling, bool staffOverride)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var captureActor = IntakeActorIdentity.PhotoCapture(Guid.NewGuid());
        var submissionToken = $"photo-capture-group:{Guid.NewGuid():N}";
        Guid groupId;
        await using (var submissionScope = factory.Services.CreateAsyncScope())
        {
            var submissionServices = submissionScope.ServiceProvider;
            var receivedAtUtc = submissionServices.GetRequiredService<TimeProvider>().GetUtcNow();
            // A photo link's batch group, with the registration its sender
            // typed, is seeded the way its settle writes it: the one
            // non-manual group production makes.
            var groupStore = submissionServices.GetRequiredService<IIntakeSubmissionGroupStore>();
            var submission = submissionServices.GetRequiredService<IIntakeSubmission>();
            var groupContextFactory = submissionServices.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using (var groupContext = await groupContextFactory.CreateDbContextAsync())
            {
                var submittedGroup = await EfIntakeSubmissionGroupStore.GetOrAddGroupAsync(
                    groupContext,
                    Guid.NewGuid(),
                    IntakeSourceChannel.PhotoCapture,
                    submissionToken,
                    2,
                    captureActor,
                    receivedAtUtc,
                    parentReceiptId: null,
                    declaredRegistration: "AB12CDE",
                    declaredIncidentDate: null,
                    CancellationToken.None);
                await groupContext.SaveChangesAsync();
                groupId = submittedGroup.Id;
            }

            foreach (var (ordinal, fileName) in new[] { (0, "overview.png"), (1, "close-up.png") })
            {
                var received = await submission.ExecuteAsync(
                    new(fileName, "image/png", Convert.FromBase64String(TinyPngBase64),
                        receivedAtUtc, captureActor,
                        new(IntakeSourceChannel.PhotoCapture, GroupedIntakeMemberToken.Create(submissionToken, ordinal))),
                    $"photo-capture:{submissionToken}:{ordinal}",
                    CancellationToken.None);
                await groupStore.AddMemberAsync(groupId, ordinal, received, CancellationToken.None);
            }
        }

        Guid[] stagedReceiptIds;
        await using (var lookupScope = factory.Services.CreateAsyncScope())
        {
            var groups = lookupScope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            var group = await groups.GetAsync(groupId);
            stagedReceiptIds = group!.Members
                .OrderBy(member => member.Ordinal)
                .Select(member => member.StagedReceiptId)
                .ToArray();
        }

        var memberReceiptIds = new Guid[stagedReceiptIds.Length];
        for (var index = 0; index < stagedReceiptIds.Length; index++)
        {
            await using var drainScope = factory.Services.CreateAsyncScope();
            var evaluation = await IntakeWebDriver.DrainStagedAsync(
                drainScope.ServiceProvider,
                stagedReceiptIds[index]);
            memberReceiptIds[index] = evaluation.ProcessedReceiptId;
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var resolver = services.GetRequiredService<IImageIntakeOriginResolver>();
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        // Processing the batch's last member registered the whole group once,
        // from its lowest-ordinal member, with the typed registration; it
        // associated nothing in that pass.
        var record = (await queries.GetByOriginReceiptAsync(memberReceiptIds[0], CancellationToken.None))!.Record;
        Assert.Equal("AB12CDE-01", record.ImageIntakeReference);
        Assert.Equal(groupId, record.SubmissionGroupId);
        Assert.Equal(memberReceiptIds[0], record.Origin.ReceiptId);

        // Every member receipt moved to the registered decision against the
        // ONE reference, in the registration transaction itself.
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        foreach (var memberReceiptId in memberReceiptIds)
        {
            var receipt = await receipts.GetAsync(memberReceiptId, CancellationToken.None);
            Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt!.Decision);
            Assert.Contains("AB12CDE-01", receipt.DecisionReason);
        }

        // The group-aware lookup reaches the one registration from a
        // non-origin member's receipt.
        var fromSibling = await queries.GetByOriginReceiptAsync(
            memberReceiptIds[1],
            CancellationToken.None);
        Assert.Equal(record.Id, fromSibling!.Record.Id);

        // The set lookup answers the same for a group's members: each reaches
        // the one registration, an unknown receipt reaches none, and the full
        // detail is the first asked receipt's that does.
        var unknownReceiptId = Guid.NewGuid();
        var fromSet = await queries.GetByOriginReceiptsAsync(
            [unknownReceiptId, memberReceiptIds[1], memberReceiptIds[0]],
            CancellationToken.None);
        Assert.Equal(memberReceiptIds.Take(2).ToHashSet(), fromSet.ReceiptIds);
        Assert.Equal(record.Id, fromSet.First!.Record.Id);
        Assert.Empty((await queries.GetByOriginReceiptsAsync([unknownReceiptId], CancellationToken.None)).ReceiptIds);

        // A second registration for the same group — different operation key,
        // different member origin, exactly a racing sibling's attempt —
        // returns the one existing row instead of allocating a second
        // reference.
        var siblingOrigin = await resolver.ResolveOriginAsync(
            memberReceiptIds[1],
            CancellationToken.None);
        var replayed = await register.ExecuteAsync(
            new(
                siblingOrigin!,
                "AB12CDE",
                StaffActor(),
                "image-intake-register-group-second-attempt",
                "A sibling's racing registration attempt.",
                SubmissionGroupId: groupId),
            CancellationToken.None);
        Assert.Equal(record.Id, replayed.Id);
        var registered = await queries.SearchByRegistrationAsync("AB12CDE", CancellationToken.None);
        Assert.Single(registered);

        var caseOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        var caseId = await SeedCaseAsync(services, caseOrigin, "IMG26011",
            nameof(CaseLifecycleState.Review), staffOverride ? "XY34ZZZ" : "AB12CDE");
        var mutations = services.GetRequiredService<IIntakeMutationStore>();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var systemActor = ActionActor.SystemWorker(ImageIntakeAutomation.ActorId);
        if (staffOverride)
        {
            var originLease = await ClaimLeaseAsync(services, caseId, StaffActor(), "staff-group-origin-lease");
            var originReceipt = await receipts.GetAsync(memberReceiptIds[0], CancellationToken.None);
            await mutations.LinkAsync(new(memberReceiptIds[0], caseId, originReceipt!.Version, 0,
                originLease.Token, StaffActor(), "staff-group-origin", "Staff confirmed this group belongs to the instruction Case."),
                DateTimeOffset.UtcNow, CancellationToken.None);
            var observed = await store.GetAsync(record.Id, CancellationToken.None);
            Assert.Equal(1, observed!.AssociatedCaseVersion);
            var reverseLease = await ClaimLeaseAsync(services, caseId, StaffActor(), "staff-group-revise-lease");
            originReceipt = await receipts.GetAsync(memberReceiptIds[0], CancellationToken.None);
            await mutations.ReverseLinkAsync(new(memberReceiptIds[0], caseId, originReceipt!.Version, 1,
                reverseLease.Token, StaffActor(), "staff-group-revise", "Reconsider this group decision."),
                DateTimeOffset.UtcNow, CancellationToken.None);
            var relinkLease = await ClaimLeaseAsync(services, caseId, StaffActor(), "staff-group-relink-lease");
            originReceipt = await receipts.GetAsync(memberReceiptIds[0], CancellationToken.None);
            await mutations.LinkAsync(new(memberReceiptIds[0], caseId, originReceipt!.Version, 2,
                relinkLease.Token, StaffActor(), "staff-group-relink", "Staff confirmed this group belongs to the instruction Case."),
                DateTimeOffset.UtcNow, CancellationToken.None);
            // The target ID is unchanged and the supplied Case version is
            // current. The stale ORIGIN decision version must still refuse.
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
                new(memberReceiptIds[1], caseId, 3, systemActor, "stale-staff-group-completion",
                    "Complete the current reasoned staff group association.", ExpectedStaffOriginAssociationVersion: 0),
                DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.Null((await receipts.GetAsync(memberReceiptIds[1], CancellationToken.None))!.CurrentCaseId);
        }
        else
        {
            await mutations.AutoLinkAsync(new(memberReceiptIds[0], caseId, 0, systemActor,
                $"image-intake-associate:{memberReceiptIds[0]:N}",
                "Automatic association: unambiguous registration match."),
                DateTimeOffset.UtcNow, CancellationToken.None);
        }

        // Simulate interruption after the first link: merging now must fail,
        // leaving the second member and the lifecycle available for recovery.
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.MergeAsync(
            new(record.Id, caseId, systemActor, "interrupted-group-merge", "Resume the linked group.", 0),
            CancellationToken.None));
        if (reverseSibling)
        {
            var completionRequest = new AutomaticIntakeLinkRequest(memberReceiptIds[1], caseId, staffOverride ? 3 : 1, systemActor,
                $"image-intake-associate:{memberReceiptIds[1]:N}",
                "Automatic association: unambiguous registration match.",
                ExpectedStaffOriginAssociationVersion: staffOverride ? 2 : null);
            // The link returns the Case version it recorded, which is the next member's expected version.
            var recordedVersion = await mutations.AutoLinkAsync(completionRequest, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(staffOverride ? 4 : 2, recordedVersion);
            var afterCompletion = await receipts.GetAsync(memberReceiptIds[1], CancellationToken.None);
            Assert.Equal(recordedVersion, await mutations.AutoLinkAsync(completionRequest, DateTimeOffset.UtcNow, CancellationToken.None));
            await Assert.ThrowsAsync<IntakeOperationConflictException>(() => mutations.AutoLinkAsync(
                completionRequest with { ExpectedStaffOriginAssociationVersion = staffOverride ? 3 : 0 },
                DateTimeOffset.UtcNow, CancellationToken.None));
            var afterReplay = await receipts.GetAsync(memberReceiptIds[1], CancellationToken.None);
            Assert.Equal(afterCompletion!.Version, afterReplay!.Version);
            Assert.Equal(afterCompletion.ManualAssociationVersion, afterReplay.ManualAssociationVersion);
            Assert.Equal(caseId, afterReplay.CurrentCaseId);
            await using (var replayContext = await contextFactory.CreateDbContextAsync())
            {
                Assert.Equal(staffOverride ? 4 : 2, await replayContext.CaseWorkflows
                    .Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync());
                Assert.Equal(1, await replayContext.IntakeMutationHistory.CountAsync(item =>
                    item.OperationKey == completionRequest.OperationKey));
            }
            if (staffOverride)
            {
                await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.MergeAsync(
                    new(record.Id, caseId, systemActor, "stale-staff-group-merge", "Resume the linked group.", 0,
                        ExpectedStaffOriginAssociationVersion: 0), CancellationToken.None));
            }
            var lease = await ClaimLeaseAsync(services, caseId, StaffActor(), "reverse-group-lease");
            var sibling = await receipts.GetAsync(memberReceiptIds[1], CancellationToken.None);
            await mutations.ReverseLinkAsync(new(memberReceiptIds[1], caseId, sibling!.Version, staffOverride ? 4 : 2,
                lease.Token, StaffActor(), "reverse-group-member", "This member belongs elsewhere."),
                DateTimeOffset.UtcNow, CancellationToken.None);
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
                new(memberReceiptIds[1], caseId, staffOverride ? 5 : 3, systemActor, "do-not-revive-group-member",
                    "Complete the registered group.", ExpectedStaffOriginAssociationVersion: staffOverride ? 2 : null),
                DateTimeOffset.UtcNow, CancellationToken.None));
            // A changed queue decision cannot hide the reversed group member.
            await using var context = await contextFactory.CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeReceipts SET Decision = {"needs_sorting"} WHERE Id = {memberReceiptIds[1]}");
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.MergeAsync(
                new(record.Id, caseId, systemActor, "reversed-group-merge", "Resume the linked group.", 0),
                CancellationToken.None));
        }

        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        await StagedArtifactReconciliationFunctionIntegrationTests.RunPairingTimerAsync(pairing, contextFactory);
        await StagedArtifactReconciliationFunctionIntegrationTests.RunPairingTimerAsync(pairing, contextFactory);
        var final = await queries.GetAsync(record.Id, CancellationToken.None);
        Assert.Equal(reverseSibling ? ImageInitiatedCaseState.AwaitingInstruction
            : ImageInitiatedCaseState.MergedIntoInstructionCase, final!.State);
        Assert.Equal(reverseSibling ? 0 : 1, final.LifecycleVersion);
        var galleryByIntake = await queries.ListImagesAsync(
            [record.Id, record.Id, Guid.NewGuid()],
            CancellationToken.None);
        Assert.Equal([record.Id], galleryByIntake.Keys);
        Assert.Equal(memberReceiptIds, galleryByIntake[record.Id]
            .Select(image => image.ReceiptId));
        Assert.Empty(await queries.ListImagesAsync([], CancellationToken.None));
        foreach (var memberId in memberReceiptIds)
        {
            var member = await receipts.GetAsync(memberId, CancellationToken.None);
            Assert.Equal(reverseSibling && memberId == memberReceiptIds[1] ? (Guid?)null : caseId,
                member!.CurrentCaseId);
        }
        await using var assertions = await contextFactory.CreateDbContextAsync();
        Assert.Equal(reverseSibling ? 0 : 1, await assertions.ExternalWorkItems.CountAsync(item =>
            item.ImageIntakeId == record.Id && item.Kind == ExternalWorkKinds.MergeImageCaseCustody));
        Assert.Equal(reverseSibling ? 0 : 1, await assertions.ImageIntakeLifecycleEvents.CountAsync(item =>
            item.ImageIntakeId == record.Id));
        if (staffOverride)
        {
            var completion = await assertions.IntakeMutationHistory.SingleAsync(item =>
                item.IntakeReceiptId == memberReceiptIds[1] && item.EventType == "intake_case_auto_linked");
            Assert.Equal(nameof(ActorKind.SystemWorker), completion.ActorKind);
            using var evidence = JsonDocument.Parse(Assert.IsType<string>(completion.AfterJson));
            var decision = evidence.RootElement.GetProperty("StaffGroupDecision");
            Assert.Equal(memberReceiptIds[0], decision.GetProperty("OriginReceiptId").GetGuid());
            Assert.Equal(2, decision.GetProperty("Version").GetInt64());
            Assert.Equal(nameof(ActorKind.Staff), decision.GetProperty("ActorKind").GetString());
            Assert.Equal(StaffActor().SubjectId, decision.GetProperty("ActorSubjectId").GetString());
            Assert.Equal("staff-group-relink", decision.GetProperty("LastOperationKey").GetString());
            Assert.Equal("Staff confirmed this group belongs to the instruction Case.", decision.GetProperty("Reason").GetString());
        }
    }

    [Fact]
    public async Task TimerRecoversLinkedImageAfterOlderNonmatchWithoutAnotherAcceptance()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var older = await UploadImageAsync(factory, client);
        var matching = await UploadImageAsync(factory, client);
        var origin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, older, "XY34ZZZ", "older-nonmatching-image");
        await RegisterAsync(services, matching, "AB12CDE", "recover-linked-image");
        var caseId = await SeedCaseAsync(services, origin, "IMG26011",
            nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        var store = services.GetRequiredService<IImageIntakeStore>();
        var mutations = services.GetRequiredService<IIntakeMutationStore>();
        await mutations.AutoLinkAsync(new(matching, caseId, 0,
            ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
            $"image-intake-associate:{matching:N}", "Automatic association: unambiguous registration match."),
            DateTimeOffset.UtcNow, CancellationToken.None);
        var pending = Assert.Single(await store.ListPendingPairingAsync(1, null, CancellationToken.None));
        Assert.Equal(matching, pending.OriginReceiptId);
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, pending.State);

        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await StagedArtifactReconciliationFunctionIntegrationTests.RunPairingTimerAsync(pairing, contextFactory);
        await StagedArtifactReconciliationFunctionIntegrationTests.RunPairingTimerAsync(pairing, contextFactory);
        var merged = await store.GetByOriginReceiptAsync(matching, CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged!.State);
        Assert.Equal(caseId, merged.MergedIntoCaseId);
        Assert.Equal(1, merged.LifecycleVersion);
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction,
            (await store.GetByOriginReceiptAsync(older, CancellationToken.None))!.State);
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Equal(1, await context.IntakeManualAssociations.CountAsync(item => item.IntakeReceiptId == matching));
        Assert.Equal(1, await context.ImageIntakeLifecycleEvents.CountAsync(item => item.ImageIntakeId == pending.Id));
        Assert.Equal(1, await context.ExternalWorkItems.CountAsync(item =>
            item.ImageIntakeId == pending.Id && item.Kind == ExternalWorkKinds.MergeImageCaseCustody));
    }

    /// <summary>
    /// The pairing sweep runs every minute and usually finds nothing awaiting
    /// an instruction. That costs one read: no Case, lease, archive or association
    /// read follows it.
    /// </summary>
    [Fact]
    public async Task APairingSweepWithNothingAwaitingReadsOnce()
    {
        var statements = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageIntakeStore>();

        statements.Reset();
        var pending = await store.ListPendingPairingAsync(50, null, CancellationToken.None);

        Assert.Empty(pending);
        Assert.Equal(1, statements.Count);
    }

    /// <summary>
    /// The top search suggestion read caps vehicle-images matches at the
    /// requested limit in SQL and reads only identity, reference, registration
    /// and lifecycle state (never assets, submission groups or associations).
    /// </summary>
    [Fact]
    public async Task QuickMatchesCapsRegistrationSearchAtLimitWithoutAssetOrGroupQueries()
    {
        var statements = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: statements);
        using var client = IntakeWebDriver.CreateClient(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var resolver = services.GetRequiredService<IImageIntakeOriginResolver>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var actor = StaffActor();

        for (var i = 1; i <= 9; i++)
        {
            var receiptId = await UploadImageAsync(factory, client);
            var origin = await resolver.ResolveOriginAsync(receiptId, CancellationToken.None);
            Assert.NotNull(origin);
            await register.ExecuteAsync(
                new RegisterImageIntakeRequest(
                    origin!,
                    "AB12CDE",
                    actor,
                    $"quick-matches-seed-{i}",
                    "Fixture image registration."),
                CancellationToken.None);
        }

        statements.Reset();
        var byVrm = await queries.SearchQuickMatchesAsync(null, "AB12CDE", 8, CancellationToken.None);

        Assert.Equal(8, byVrm.Count);
        var vrmRead = Assert.Single(statements.Reads);
        Assert.Equal(8, vrmRead.Rows);
        Assert.Contains("TOP", vrmRead.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IntakeAssets", vrmRead.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IntakeSubmissionGroups", vrmRead.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IntakeManualAssociations", vrmRead.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CaseIntakeLinks", vrmRead.CommandText, StringComparison.OrdinalIgnoreCase);

        statements.Reset();
        var byRef = await queries.SearchQuickMatchesAsync("AB12CDE-01", null, 8, CancellationToken.None);

        var matched = Assert.Single(byRef);
        Assert.Equal("AB12CDE-01", matched.ImageIntakeReference);
        var refRead = Assert.Single(statements.Reads);
        Assert.Equal(1, refRead.Rows);
        Assert.DoesNotContain("IntakeAssets", refRead.CommandText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IntakeSubmissionGroups", refRead.CommandText, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// An Unidentified resolve names an Image Intake destination and asks only
    /// whether it exists: one statement, where the detail read sends more.
    /// </summary>
    [Fact]
    public async Task AnImageIntakeExistsByOneStatement()
    {
        var statements = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: statements);
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "exists-one-statement");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var registered = Assert.IsType<ImageIntakeDetail>(
            await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None));

        statements.Reset();
        Assert.True(await store.ExistsAsync(registered.Record.Id, CancellationToken.None));
        Assert.Equal(1, statements.Count);

        statements.Reset();
        Assert.False(await store.ExistsAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(1, statements.Count);
    }

    /// <summary>
    /// The reconciliation sweep needs only the record a receipt resolves to: one
    /// statement for the receipt's own registration, the same record the detail
    /// read resolves, where the detail sends the association and group reads
    /// besides.
    /// </summary>
    [Fact]
    public async Task AReceiptResolvesToItsImageIntakeRecordByOneStatement()
    {
        var statements = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: statements);
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "record-one-statement");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var registered = Assert.IsType<ImageIntakeDetail>(
            await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None));

        statements.Reset();
        var record = Assert.IsType<ImageIntakeRecord>(
            await store.GetRecordByOriginReceiptAsync(imageReceipt, CancellationToken.None));
        Assert.Equal(1, statements.Count);
        Assert.Equal(registered.Record, record);

        Assert.Null(await store.GetRecordByOriginReceiptAsync(Guid.NewGuid(), CancellationToken.None));
    }

    /// <summary>
    /// With records waiting, the Case read covers only the Cases their reads can
    /// match: a Case none of them can match is not read, and while no waiting
    /// record has a target no lease is read. Once a Case matches, the lease read
    /// covers that Case alone, not the other Case a member of staff is editing.
    /// </summary>
    [Fact]
    public async Task APairingSweepReadsOnlyTheCasesAndLeasesItsWaitingRecordsCanUse()
    {
        var statements = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: statements);
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var otherOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        var matchingOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-02");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "bounded-case-read-image");
        var otherCase = await SeedCaseAsync(services, otherOrigin, "IMG26041",
            nameof(CaseLifecycleState.Review), "XY34ZZZ");
        await ClaimLeaseAsync(services, otherCase, StaffActor(), "bounded-case-read-lease");
        var store = services.GetRequiredService<IImageIntakeStore>();

        statements.Reset();
        Assert.Empty(await store.ListPendingPairingAsync(50, null, CancellationToken.None));

        Assert.Equal(0, CaseReadRows(statements));
        Assert.DoesNotContain(statements.Reads, IsLeaseRead);

        await SeedCaseAsync(services, matchingOrigin, "IMG26042",
            nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        statements.Reset();
        Assert.Equal(imageReceipt,
            Assert.Single(await store.ListPendingPairingAsync(50, null, CancellationToken.None)).OriginReceiptId);

        Assert.Equal(1, CaseReadRows(statements));
        Assert.Equal(0, Assert.Single(statements.Reads, IsLeaseRead).Rows);
    }

    /// <summary>
    /// The bound on the Case read keeps every Case the near-miss rule accepts
    /// for a waiting read (the exact registration, a registration the read is
    /// one character short of, and the retry without a fifth-position '1') and
    /// reads no other. A read's own LIKE characters are literal.
    /// </summary>
    [Fact]
    public async Task TheCaseReadKeepsEveryCaseTheWaitingReadsCanMatchAndNoOther()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var context = await database.CreateContextAsync();
        string?[] registrations =
            ["AB12CDE", "XAB12CDE", "AB12CD", "AB1CDE", "ABZ2CDE", "PK20YHR", "PK20YHRZ", "PK21YHR", "XY34ZZZ", null];
        for (var index = 0; index < registrations.Length; index++)
        {
            await SeedEligibleCaseAsync(context, $"BND{index:D5}", registrations[index]);
        }
        string[] reads = ["AB12CDE", "PK201YHR", "AB_2CDE"];

        var bounded = await EfImageIntakeCaseCandidates.EligibleQuery(context, reads).ToArrayAsync();
        var everyEligible = await EfImageIntakeCaseCandidates.EligibleQuery(context).ToArrayAsync();

        Assert.Equal(registrations.Length, everyEligible.Length);
        Assert.Equal(
            everyEligible.Where(candidate => reads.Any(read =>
                VrmRegistrationMatching.IsMatch(read, candidate.ConfirmedRegistration))),
            bounded.Where(candidate => reads.Any(read =>
                VrmRegistrationMatching.IsMatch(read, candidate.ConfirmedRegistration))));
        Assert.Equal(
            ["AB12CDE", "PK20YHR", "PK20YHRZ", "XAB12CDE"],
            bounded.Select(candidate => candidate.ConfirmedRegistration).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The single-registration lookup returns the Cases the unbounded scan
    /// would keep after the match rule, for an exact, one-missing-character,
    /// lower-case and underscore read.
    /// </summary>
    [Theory]
    [InlineData("AB12CDE")]
    [InlineData("AB12CD")]
    [InlineData("ab12cde")]
    [InlineData("AB_2CDE")]
    public async Task TheSingleRegistrationLookupEqualsTheUnboundedScanAfterTheMatchRule(string read)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var context = await database.CreateContextAsync();
        string?[] registrations = ["AB12CDE", "XAB12CDE", "AB12CD", "AB1CDE", "ABZ2CDE", "PK20YHR", null];
        for (var index = 0; index < registrations.Length; index++)
        {
            await SeedEligibleCaseAsync(context, $"LKP{index:D5}", registrations[index]);
        }

        var found = await EfImageIntakeCaseCandidates.FindEligibleByRegistrationAsync(
            context, read, CancellationToken.None);
        var expected = (await EfImageIntakeCaseCandidates.EligibleQuery(context).ToArrayAsync())
            .Where(candidate => VrmRegistrationMatching.IsMatch(read, candidate.ConfirmedRegistration));

        Assert.Equal(
            expected.Select(candidate => candidate.CaseId).Order(),
            found.Select(candidate => candidate.CaseId).Order());
    }

    [Fact]
    public async Task AnActiveCurrentWorkMarkExcludesAReturnedCaseFromImageCandidatesUntilUndo()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        Guid caseId;
        var generationId = Guid.NewGuid();
        var declarationId = Guid.NewGuid();
        var markedAt = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        await using (var context = await database.CreateContextAsync())
        {
            await SeedEligibleCaseAsync(context, "MARK", "AB12CDE");
            caseId = await context.Cases.Where(item => item.Reference == "MARK")
                .Select(item => item.Id).SingleAsync();
            await context.CaseWorkflows.Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.State, nameof(CaseLifecycleState.ReportPreparation)));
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
                GeneratedAtUtc = markedAt,
                Version = 1
            });
            context.CaseDeclaredReportSends.Add(new CaseDeclaredReportSendEntity
            {
                Id = declarationId,
                WorkId = caseId,
                GenerationId = generationId,
                Channel = nameof(Pegasus.Core.Cases.ReportSendChannel.WhatsApp),
                MarkedAtUtc = markedAt,
                MarkedByKind = nameof(ActorKind.Staff),
                MarkedBySubjectId = Guid.NewGuid().ToString("D"),
                CreditedEngineerId = Guid.NewGuid()
            });
            await context.CaseWorkflows.Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.State, nameof(CaseLifecycleState.ReportPreparation)));
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var candidates = scope.ServiceProvider.GetRequiredService<IImageIntakeCaseCandidates>();
        Assert.Empty(await candidates.FindEligibleByRegistrationAsync("AB12CDE", CancellationToken.None));
        await using (var markedContext = await database.CreateContextAsync())
        {
            var guard = await CaseMutationGuard.LoadAsync(markedContext, caseId, CancellationToken.None);
            Assert.False(guard!.IsEligibleForAutomaticAssociation());
        }

        await using (var context = await database.CreateContextAsync())
        {
            await context.CaseDeclaredReportSends.Where(item => item.Id == declarationId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.UndoneAtUtc, markedAt.AddMinutes(1)));
        }
        Assert.Equal(caseId, Assert.Single(await candidates.FindEligibleByRegistrationAsync(
            "AB12CDE", CancellationToken.None)).CaseId);
        await using (var undoneContext = await database.CreateContextAsync())
        {
            var guard = await CaseMutationGuard.LoadAsync(undoneContext, caseId, CancellationToken.None);
            Assert.True(guard!.IsEligibleForAutomaticAssociation());
        }
    }

    [Fact]
    public async Task PrimaryOnlyMarkLeavesAnUnsentAuditEligibleForAutomaticImageAssociation()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var origin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "primary-mark-unsent-audit");
        var caseId = await SeedCaseAsync(services, origin, "IMG26132",
            nameof(CaseLifecycleState.ReportPreparation), "AB12CDE", CreatedAfterRegistration);
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            await context.Cases.Where(item => item.Id == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.Type, CaseTypeCodes.InspectionAndAudit));
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                Kind = CaseWorkKinds.Audit,
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }
        await AddActivePrimaryDeclarationAsync(contextFactory, caseId);
        await using var read = await contextFactory.CreateDbContextAsync();
        var caseVersion = await read.CaseWorkflows.Where(item => item.CaseId == caseId)
            .Select(item => item.Version).SingleAsync();
        var request = new AutomaticIntakeLinkRequest(
            imageReceiptId, caseId, caseVersion,
            ActionActor.SystemWorker(ImageIntakeAutomation.ActorId), "primary-mark-unsent-audit-link",
            "Automatic association: unambiguous registration match.");

        await services.GetRequiredService<IIntakeMutationStore>().AutoLinkAsync(
            request, DateTimeOffset.UtcNow, CancellationToken.None);

        var linked = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(imageReceiptId, CancellationToken.None);
        Assert.Equal(caseId, linked!.CurrentCaseId);
        Assert.Equal(1, await read.CaseDeclaredReportSends.CountAsync(item => item.WorkId == caseId && item.UndoneAtUtc == null));
        var auditWorkId = await read.CaseWorks.Where(item => item.CaseId == caseId && item.Kind == CaseWorkKinds.Audit)
            .Select(item => item.Id).SingleAsync();
        Assert.False(await read.CaseDeclaredReportSends.AnyAsync(item => item.WorkId == auditWorkId && item.UndoneAtUtc == null));
        Assert.Null(await read.CaseWorks.Where(item => item.Id == auditWorkId)
            .Select(item => item.ReportSentEvidenceId).SingleAsync());
    }

    private static async Task AddActivePrimaryDeclarationAsync(
        IDbContextFactory<PegasusDbContext> contextFactory,
        Guid caseId)
    {
        await using var context = await contextFactory.CreateDbContextAsync();
        var generationId = Guid.NewGuid();
        var markedAtUtc = DateTimeOffset.UtcNow;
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
            GeneratedAtUtc = markedAtUtc,
            Version = 1
        });
        context.CaseDeclaredReportSends.Add(new CaseDeclaredReportSendEntity
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            GenerationId = generationId,
            Channel = nameof(Pegasus.Core.Cases.ReportSendChannel.WhatsApp),
            MarkedAtUtc = markedAtUtc,
            MarkedByKind = nameof(ActorKind.Staff),
            MarkedBySubjectId = Guid.NewGuid().ToString("D"),
            CreditedEngineerId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
    }

    private static int CaseReadRows(SqlStatementCounter statements) =>
        Assert.Single(statements.Reads, read =>
            read.CommandText.Contains("[CaseMatchIndex]", StringComparison.Ordinal)
            && read.CommandText.Contains(" LIKE ", StringComparison.Ordinal)).Rows;

    private static bool IsLeaseRead(SqlRead read) =>
        read.CommandText.Contains("[EditLeaseExpiresAtUtc]", StringComparison.Ordinal);

    /// <summary>
    /// An eligible Case with no origin receipt, and a match-index row only when
    /// <paramref name="registration"/> is given.
    /// </summary>
    private static async Task SeedEligibleCaseAsync(
        PegasusDbContext context,
        string reference,
        string? registration)
    {
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var now = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Bound provider {reference}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {now})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({principalId}, {organizationId}, {reference}, {lineageId}, {true}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2031}, {1}, {reference}, {"inspection"}, {"not_ready"}, {"pending"}, {true}, {true}, {now}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({caseId}, {nameof(CaseLifecycleState.Review)}, {0L}, {Guid.NewGuid()})");
        if (registration is not null)
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseMatchIndex (CaseId, PrincipalCode, NormalizedVrm, MatchPolicyKey, MatchPolicyVersion, UpdatedAtUtc) VALUES ({caseId}, {reference}, {registration}, {"image-intake-fixture"}, {1}, {now})");
        }
    }

    /// <summary>
    /// The Case bound and the lease check are in the reads: a record that would
    /// pair with a Case is offered for that Case only, and not while it is being
    /// edited.
    /// </summary>
    [Fact]
    public async Task PendingPairingIsBoundedToTheCaseAndWaitsForItsEditor()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var origin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "bounded-pairing-image");
        var caseId = await SeedCaseAsync(services, origin, "IMG26031",
            nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        var store = services.GetRequiredService<IImageIntakeStore>();

        Assert.Equal(imageReceipt,
            Assert.Single(await store.ListPendingPairingAsync(50, null, CancellationToken.None)).OriginReceiptId);
        Assert.Equal(imageReceipt,
            Assert.Single(await store.ListPendingPairingAsync(50, caseId, CancellationToken.None)).OriginReceiptId);
        Assert.Empty(await store.ListPendingPairingAsync(50, Guid.NewGuid(), CancellationToken.None));

        await ClaimLeaseAsync(services, caseId, StaffActor(), "bounded-pairing-lease");
        Assert.Empty(await store.ListPendingPairingAsync(50, null, CancellationToken.None));
        Assert.Empty(await store.ListPendingPairingAsync(50, caseId, CancellationToken.None));
    }

    /// <summary>
    /// A staff link reaches a Case in any state except an archived one. The
    /// archive check reads only the Cases the waiting records are linked to.
    /// </summary>
    [Fact]
    public async Task PendingPairingSkipsARecordStaffLinkedToAnArchivedCase()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var origin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "archived-link-image");
        var caseId = await SeedCaseAsync(services, origin, "IMG26032",
            nameof(CaseLifecycleState.Review), "XY34ZZZ");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var lease = await ClaimLeaseAsync(services, caseId, StaffActor(), "archived-link-lease");
        var receipt = await receipts.GetAsync(imageReceipt, CancellationToken.None);
        await services.GetRequiredService<IIntakeMutationStore>().LinkAsync(new(
            imageReceipt, caseId, receipt!.Version, 0, lease.Token, StaffActor(), "archived-link",
            "Staff confirmed this source belongs with this instruction."),
            DateTimeOffset.UtcNow, CancellationToken.None);
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET EditLeaseExpiresAtUtc = {DateTimeOffset.UtcNow.AddMinutes(-1)} WHERE CaseId = {caseId}");
        Assert.Equal(imageReceipt,
            Assert.Single(await store.ListPendingPairingAsync(50, null, CancellationToken.None)).OriginReceiptId);

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET ArchivedAtUtc = {DateTimeOffset.UtcNow}, ArchivedByKind = {nameof(ActorKind.Staff)}, ArchivedBySubjectId = {Guid.NewGuid().ToString()}, ArchivedByRolesJson = {"[\"Administrator\"]"}, ArchiveReason = {"Archived for the test."} WHERE CaseId = {caseId}");

        Assert.Empty(await store.ListPendingPairingAsync(50, null, CancellationToken.None));
    }

    /// <summary>
    /// Issue 905 (operator, 28 September 2026): manually uploaded images wait
    /// for staff over any Case that existed when they registered, and pair by
    /// themselves with a Case created afterwards. The pairing is on the Case
    /// timeline and in Needs attention until a member of staff changes the Case.
    /// </summary>
    [Fact]
    public async Task ManualUploadPairsOnlyWithACaseCreatedAfterItRegisteredAndRaisesAttention()
    {
        var statements = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: statements);
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var olderOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        var laterOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-02");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "manual-later-case-image");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var registered = await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None);
        var olderCase = await SeedCaseAsync(services, olderOrigin, "IMG26021",
            nameof(CaseLifecycleState.Review), "AB12CDE", registered!.RegisteredAtUtc.AddMinutes(-3));
        var mutations = services.GetRequiredService<IIntakeMutationStore>();
        var dashboard = services.GetRequiredService<Pegasus.Core.Operations.IDashboardQueries>();
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var systemActor = ActionActor.SystemWorker(ImageIntakeAutomation.ActorId);

        Assert.Empty(await store.ListPendingPairingAsync(50, null, CancellationToken.None));
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
            new(imageReceipt, olderCase, 0, systemActor, "manual-older-case-link",
                "Automatic association: unambiguous registration match."),
            DateTimeOffset.UtcNow, CancellationToken.None));

        var laterCase = await SeedCaseAsync(services, laterOrigin, "IMG26022",
            nameof(CaseLifecycleState.ReportPreparation), "AB12CDE", CreatedAfterRegistration);
        Assert.Empty(await store.ListPendingPairingAsync(50, null, CancellationToken.None));

        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {olderCase}");
        Assert.Equal(imageReceipt,
            Assert.Single(await store.ListPendingPairingAsync(50, null, CancellationToken.None)).OriginReceiptId);
        await StagedArtifactReconciliationFunctionIntegrationTests.RunPairingTimerAsync(
            services.GetRequiredService<IImageIntakeCasePairing>(), contextFactory);

        var merged = await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged!.State);
        Assert.Equal(laterCase, merged.MergedIntoCaseId);
        var pairedEvent = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == laterCase && item.EventType == "image_initiated_case_merged");
        Assert.Equal(nameof(ActorKind.SystemWorker), pairedEvent.ActorKind);
        Assert.Equal(1, pairedEvent.BeforeVersion);
        Assert.Equal(2, pairedEvent.AfterVersion);
        Assert.Equal(2, await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == laterCase).Select(item => item.Version).SingleAsync());
        Assert.Contains(
            await services.GetRequiredService<ICaseQueryStore>().ListHistoryAsync(laterCase, CancellationToken.None),
            entry => entry.EventType == "image_initiated_case_merged");

        // A later version wins even when its event time is earlier. The
        // filtered unique index permits only one version-advancing event at
        // each AfterVersion, so this is a valid synthetic ordering edge.
        var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == laterCase);
        workflow.Version = 3;
        var laterVersionPairedAt = pairedEvent.OccurredAtUtc.AddMinutes(-1);
        context.CaseWorkflowEvents.Add(new CaseWorkflowEventEntity
        {
            Id = Guid.NewGuid(),
            CaseId = laterCase,
            Workflow = workflow,
            EventType = "image_initiated_case_merged",
            OperationKey = "synthetic-later-pair-version",
            RequestHash = new string('0', 64),
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = ImageIntakeAutomation.ActorId,
            ActorRolesJson = "[]",
            Reason = "Synthetic later pairing event for query-shape coverage.",
            OccurredAtUtc = laterVersionPairedAt,
            BeforeVersion = 2,
            AfterVersion = 3
        });
        await context.SaveChangesAsync();

        statements.Reset();
        var paired = Assert.Single(await dashboard.ListPairedVehicleImagesAwaitingStaffAsync(CancellationToken.None));
        Assert.Equal(laterCase, paired.CaseId);
        Assert.Equal("IMG26022", paired.Reference);
        Assert.Equal("AB12CDE-01", paired.ImageReference);
        Assert.Equal(laterVersionPairedAt, paired.PairedAtUtc);
        Assert.Equal(registered.RegisteredAtUtc, paired.ImagesRegisteredAtUtc);
        Assert.InRange(statements.Count, 1, 3);
        var candidateRead = Assert.Single(statements.Reads, read =>
            read.CommandText.Contains("[CaseWorkflows]", StringComparison.Ordinal)
            && read.CommandText.Contains("[CaseWorkflowEvents]", StringComparison.Ordinal));
        Assert.Single(Regex.Matches(
            candidateRead.CommandText,
            @"CROSS\s+APPLY\s*\(\s*SELECT\s+TOP\s*\(1\)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        Assert.DoesNotContain("MAX(", candidateRead.CommandText, StringComparison.Ordinal);

        var generationId = Guid.NewGuid();
        var declarationId = Guid.NewGuid();
        var markedAtUtc = DateTimeOffset.UtcNow;
        await using (var markContext = await contextFactory.CreateDbContextAsync())
        {
            markContext.Set<CaseReportGenerationEntity>().Add(new CaseReportGenerationEntity
            {
                Id = generationId,
                CaseId = laterCase,
                WorkId = laterCase,
                CaseVersion = 2,
                SnapshotHash = string.Concat(generationId.ToString("N"), generationId.ToString("N")),
                SnapshotJson = "{}",
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(Pegasus.Core.Reports.CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = markedAtUtc,
                Version = 1
            });
            markContext.CaseDeclaredReportSends.Add(new CaseDeclaredReportSendEntity
            {
                Id = declarationId,
                WorkId = laterCase,
                GenerationId = generationId,
                Channel = nameof(Pegasus.Core.Cases.ReportSendChannel.WhatsApp),
                MarkedAtUtc = markedAtUtc,
                MarkedByKind = nameof(ActorKind.Staff),
                MarkedBySubjectId = Guid.NewGuid().ToString("D"),
                CreditedEngineerId = Guid.NewGuid()
            });
            await markContext.SaveChangesAsync();
        }
        Assert.Empty(await dashboard.ListPairedVehicleImagesAwaitingStaffAsync(CancellationToken.None));
        await using (var undoContext = await contextFactory.CreateDbContextAsync())
        {
            await undoContext.CaseDeclaredReportSends.Where(item => item.Id == declarationId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.UndoneAtUtc, markedAtUtc.AddMinutes(1)));
        }
        Assert.Equal(laterCase, Assert.Single(await dashboard.ListPairedVehicleImagesAwaitingStaffAsync(
            CancellationToken.None)).CaseId);
        await using (var restoreContext = await contextFactory.CreateDbContextAsync())
        {
            await restoreContext.CaseWorkflows.Where(item => item.CaseId == laterCase)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.State, nameof(CaseLifecycleState.Review)));
        }

        // A note moves no version: the pairing still needs attention.
        await services.GetRequiredService<IAddCaseNote>().ExecuteAsync(
            new(laterCase, StaffActor(), "note-after-pairing", "Images seen."), CancellationToken.None);
        Assert.Single(await dashboard.ListPairedVehicleImagesAwaitingStaffAsync(CancellationToken.None));

        var lease = await ClaimLeaseAsync(services, laterCase, StaffActor(), "hold-after-pairing-lease");
        await services.GetRequiredService<IPutCaseOnHold>().ExecuteAsync(
            new(laterCase, 3, StaffActor(), "hold-after-pairing", "Waiting for the repairer.", lease.Token),
            CancellationToken.None);
        Assert.Empty(await dashboard.ListPairedVehicleImagesAwaitingStaffAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AutomaticWriteRechecksCurrentIdentityAndPrincipalBeforeAssociation()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var origin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "current-identity-image");
        var caseId = await SeedCaseAsync(services, origin, "IMG26011",
            nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        var candidates = services.GetRequiredService<IImageIntakeCaseCandidates>();
        var selected = Assert.Single(await candidates.FindEligibleByRegistrationAsync("AB12CDE", CancellationToken.None));
        var mutations = services.GetRequiredService<IIntakeMutationStore>();
        var request = new AutomaticIntakeLinkRequest(imageReceipt, selected.CaseId, selected.CaseVersion,
            ActionActor.SystemWorker(ImageIntakeAutomation.ActorId), "current-identity-link",
            "Automatic association: unambiguous registration match.");
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        // A pre-query is not authority for the later automatic write.
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseMatchIndex SET NormalizedVrm = {"XY34ZZZ"} WHERE CaseId = {caseId}");
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
            request, DateTimeOffset.UtcNow, CancellationToken.None));
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseMatchIndex SET NormalizedVrm = {"AB12CDE"} WHERE CaseId = {caseId}");
        var secondOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-02");
        var secondCase = await SeedCaseAsync(services, secondOrigin, "IMG26012",
            nameof(CaseLifecycleState.ReportSent), "AB12CDE");
        var otherPrincipal = await context.Cases.Where(item => item.Id == secondCase)
            .Select(item => item.PrincipalId).SingleAsync();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var image = await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None);
        await store.SetPrincipalAsync(new(image!.Record.Id, otherPrincipal, StaffActor(), 0)
        {
            EditLeaseToken = await ClaimImageEditLeaseAsync(services, image.Record.Id, 0, StaffActor(), "auto-link-other")
        }, CancellationToken.None);
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
            request, DateTimeOffset.UtcNow, CancellationToken.None));
        await store.SetPrincipalAsync(new(image.Record.Id, selected.PrincipalId, StaffActor(), 1)
        {
            EditLeaseToken = await ClaimImageEditLeaseAsync(services, image.Record.Id, 1, StaffActor(), "auto-link-selected")
        }, CancellationToken.None);
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => mutations.AutoLinkAsync(
            request with { ExpectedCaseVersion = 1 }, DateTimeOffset.UtcNow, CancellationToken.None));
        await ClaimLeaseAsync(services, caseId, StaffActor(), "image-current-lease");
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
            request, DateTimeOffset.UtcNow, CancellationToken.None));
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET EditLeaseExpiresAtUtc = {DateTimeOffset.UtcNow.AddMinutes(-1)}, State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {caseId}");
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
            request, DateTimeOffset.UtcNow, CancellationToken.None));
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.Review)} WHERE CaseId = {caseId}");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.Review)} WHERE CaseId = {secondCase}");
        // An unknown Principal leaves the full candidate set: two eligible
        // Cases with the registration are a tie.
        await store.SetPrincipalAsync(new(image.Record.Id, null, StaffActor(), 2)
        {
            EditLeaseToken = await ClaimImageEditLeaseAsync(services, image.Record.Id, 2, StaffActor(), "auto-link-cleared")
        }, CancellationToken.None);
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => mutations.AutoLinkAsync(
            request, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.False(await context.IntakeManualAssociations.AnyAsync(item => item.IntakeReceiptId == imageReceipt));
        // A known Principal is a hard scope: the other Principal's Case is no
        // candidate, so the tie is gone and the write associates.
        await store.SetPrincipalAsync(new(image.Record.Id, selected.PrincipalId, StaffActor(), 3)
        {
            EditLeaseToken = await ClaimImageEditLeaseAsync(services, image.Record.Id, 3, StaffActor(), "auto-link-scoped")
        }, CancellationToken.None);
        await mutations.AutoLinkAsync(request, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(caseId, (await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(imageReceipt, CancellationToken.None))!.CurrentCaseId);
    }

    [Fact]
    public async Task MergeRechecksCurrentStaffDestinationAndPreservesItsReasonedOverride()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var firstOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        var secondOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-02");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "staff-override-image");
        var firstCase = await SeedCaseAsync(services, firstOrigin, "IMG26011",
            nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        var secondCase = await SeedCaseAsync(services, secondOrigin, "IMG26012",
            nameof(CaseLifecycleState.Review), "XY34ZZZ");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var mutations = services.GetRequiredService<IIntakeMutationStore>();
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var image = await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None);
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var firstPrincipal = await context.Cases.Where(item => item.Id == firstCase)
            .Select(item => item.PrincipalId).SingleAsync();
        await store.SetPrincipalAsync(new(image!.Record.Id, firstPrincipal, StaffActor(), 0)
        {
            EditLeaseToken = await ClaimImageEditLeaseAsync(services, image.Record.Id, 0, StaffActor(), "stale-merge-principal")
        }, CancellationToken.None);
        await mutations.AutoLinkAsync(new(imageReceipt, firstCase, 0,
            ActionActor.SystemWorker(ImageIntakeAutomation.ActorId), "before-staff-reversal",
            "Automatic association: unambiguous registration match."), DateTimeOffset.UtcNow, CancellationToken.None);
        var oldMerge = new MergeImageInitiatedCaseRequest(image.Record.Id, firstCase,
            ActionActor.SystemWorker(ImageIntakeAutomation.ActorId), "stale-destination-merge",
            "Resume the linked image.", 1);
        var lease = await ClaimLeaseAsync(services, firstCase, StaffActor(), "unlink-before-merge-lease");
        var receipt = await receipts.GetAsync(imageReceipt, CancellationToken.None);
        await mutations.ReverseLinkAsync(new(imageReceipt, firstCase, receipt!.Version, 1, lease.Token,
            StaffActor(), "unlink-before-merge", "The image belongs to another Case."),
            DateTimeOffset.UtcNow, CancellationToken.None);
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.MergeAsync(oldMerge, CancellationToken.None));
        Assert.Empty(await store.ListPendingPairingAsync(1, null, CancellationToken.None));
        var secondLease = await ClaimLeaseAsync(services, secondCase, StaffActor(), "relink-before-merge-lease");
        receipt = await receipts.GetAsync(imageReceipt, CancellationToken.None);
        await mutations.LinkAsync(new(imageReceipt, secondCase, receipt!.Version, 0, secondLease.Token,
            StaffActor(), "relink-before-merge", "Staff confirmed this source belongs with this instruction."),
            DateTimeOffset.UtcNow, CancellationToken.None);
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.MergeAsync(oldMerge, CancellationToken.None));
        Assert.Equal(1, (await store.GetAsync(image.Record.Id, CancellationToken.None))!.LifecycleVersion);

        var currentMerge = oldMerge with { CaseId = secondCase, OperationKey = "staff-destination-merge",
            ExpectedStaffOriginAssociationVersion = 2 };
        await ClaimLeaseAsync(services, secondCase, StaffActor(), "edit-during-image-merge");
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.MergeAsync(currentMerge, CancellationToken.None));
        // A staff decision reaches a Case in any lifecycle state (operator,
        // 24 September 2026): the Case moving past its report does not strand
        // the images staff linked to it.
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET EditLeaseExpiresAtUtc = {DateTimeOffset.UtcNow.AddMinutes(-1)}, State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {secondCase}");

        // The timer is a SystemWorker, but the CURRENT recorded decision is
        // Staff's: its intentional VRM/principal override remains authoritative.
        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        Assert.Equal(new ImageIntakePairingResult(1, 1, 0), await pairing.ReconcileAsync(1, CancellationToken.None));
        Assert.Equal(new ImageIntakePairingResult(0, 0, 0), await pairing.ReconcileAsync(1, CancellationToken.None));
        var merged = await store.GetAsync(image.Record.Id, CancellationToken.None);
        Assert.Equal(secondCase, merged!.MergedIntoCaseId);
        Assert.Equal(firstPrincipal, merged.Record.PrincipalId);
        Assert.Equal("AB12CDE", merged.Record.NormalizedVehicleRegistration);
        var association = await context.IntakeManualAssociations.AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == imageReceipt);
        Assert.Equal(nameof(ActorKind.Staff), association.ActorKind);
        Assert.Equal("Staff confirmed this source belongs with this instruction.", association.Reason);
        var work = Assert.Single(await context.ExternalWorkItems.Where(item =>
            item.ImageIntakeId == image.Record.Id && item.Kind == ExternalWorkKinds.MergeImageCaseCustody).ToArrayAsync());
        Assert.Equal(secondCase, work.CaseId);
    }

    private static async Task<Exception?> TryRegisterAsync(
        IServiceProvider services,
        Guid receiptId,
        string operationKey)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            await RegisterAsync(scope.ServiceProvider, receiptId, "AB12CDE", operationKey);
            return null;
        }
        catch (Exception exception)
        {
            // Never a replay conflict: the race loses on the sequence row,
            // not on the operation key.
            Assert.IsNotType<ImageIntakeOperationConflictException>(exception);
            return exception;
        }
    }

    [Theory]
    [InlineData(null, "AB12CDE")]
    [InlineData("", "")]
    [InlineData("XY34ZZZ", "XY34ZZZ")]
    public async Task AStaffLinkSuppliesOnlyAMissingRegistration(string? held, string expected)
    {
        var (factory, services, detail) = await RegisteredRecordAsync("registration-merge");
        using var host = factory;
        var caseId = await AssociatedMailEvidenceIntegrationTests.SeedCaseAsync(factory);
        var token = CancellationToken.None;
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        void Field(string name, string value, bool confirmed)
        {
            context.CaseDataFields.Add(new()
            {
                WorkId = caseId, FieldName = name, ValueType = CaseDataCodes.Text, Value = value,
                ValueKind = confirmed ? CaseDataCodes.Confirmed : CaseDataCodes.Fact,
                SourceKind = CaseDataCodes.IntakeEvidence, SourceIdentity = "case", SourceLabel = "Fixture",
                PolicyKey = "fixture", PolicyVersion = 1,
                ConfirmedByActor = confirmed ? "staff" : null,
                ConfirmedAtUtc = confirmed ? CreatedAfterRegistration : null
            });
        }

        Field(CaseDataFieldNames.PrincipalCode, "QDOS", false);
        if (held is null)
        {
            // Registration is the last vehicle fact holding this Case.
            Field(CaseDataFieldNames.VehicleMake, "Ford", false);
            Field(CaseDataFieldNames.VehicleModel, "Focus", false);
            var destination = await context.Cases.SingleAsync(item => item.Id == caseId, token);
            destination.ImagesComplete = true;
        }
        else
        {
            Field(CaseDataFieldNames.VehicleRegistration, held, held.Length == 0);
        }
        await context.SaveChangesAsync(token);
        var actor = StaffActor();
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(detail.Record.Origin.ReceiptId, token);
        var lease = await ClaimLeaseAsync(services, caseId, actor, "registration-lease");
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(receipt!.Id, caseId, receipt.Version, lease.Version, lease.Token, actor, "registration-link",
                "Staff confirmed the destination."), token);

        var registration = await context.CaseDataFields.AsNoTracking().SingleAsync(
            row => row.WorkId == caseId && row.FieldName == CaseDataFieldNames.VehicleRegistration, token);
        Assert.Equal(expected, registration.Value);
        if (held is null)
        {
            Assert.Equal(nameof(CaseLifecycleState.Review), await context.CaseWorkflows.AsNoTracking()
                .Where(row => row.CaseId == caseId).Select(row => row.State).SingleAsync(token));
            Assert.Equal(detail.Record.Id.ToString("D"), registration.SourceIdentity);
            Assert.Equal(expected, await context.CaseMatchIndex.AsNoTracking().Where(row => row.CaseId == caseId)
                .Select(row => row.NormalizedVrm).SingleAsync(token));
        }
        else
        {
            Assert.Equal("case", registration.SourceIdentity);
        }
    }

    [Fact]
    public async Task ReceiptLinkMergesTheImageIntakeAndReversalKeepsItsRegistration()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var unrelatedImageReceiptId = await UploadImageAsync(factory, client);
        var caseOriginReceiptId = await UploadCaseOriginAsync(factory, client, "CASE-LINK-01");
        var eligibleCaseId = await SeedCaseAsync(
            factory.Services,
            caseOriginReceiptId,
            "IMG26001",
            nameof(CaseLifecycleState.Review),
            "AB12CDE");
        var actor = StaffActor();

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "link-eligibility-register");
        await RegisterAsync(services, unrelatedImageReceiptId, "XY34ZZZ", "link-unrelated-image");
        var link = services.GetRequiredService<ILinkIntake>();
        var reverse = services.GetRequiredService<IReverseIntakeLink>();
        var receipts = services.GetRequiredService<IIntakeReceiptQueries>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();

        var lease = await ClaimLeaseAsync(
            factory.Services,
            eligibleCaseId,
            actor,
            "claim-eligible-lease");
        var receipt = await receipts.GetAsync(imageReceiptId, CancellationToken.None);
        await link.ExecuteAsync(
            new(
                imageReceiptId,
                eligibleCaseId,
                receipt!.Version,
                0,
                lease.Token,
                actor,
                "link-eligible-case",
                "The registration matches this pre-report case."),
            CancellationToken.None);

        var associated = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.Equal(eligibleCaseId, associated!.AssociatedCaseId);
        Assert.Equal("IMG26001", associated.AssociatedCaseReference);
        // The manual link path shares the one lifecycle transition owner with
        // the automatic pairing paths: a staff-linked record must not stay
        // AwaitingInstruction.
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, associated.State);
        Assert.Equal(eligibleCaseId, associated.MergedIntoCaseId);
        Assert.Equal("IMG26001", associated.MergedIntoCaseReference);
        var forCase = await queries.ListForCaseAsync(eligibleCaseId, CancellationToken.None);
        Assert.Collection(forCase, intake => Assert.Equal(associated.Record.Id, intake.Id));

        // The list filters by current Case and lifecycle state before it
        // projects, and agrees with the projected association.
        var unrelated = await queries.GetByOriginReceiptAsync(unrelatedImageReceiptId, CancellationToken.None);
        Assert.Null(unrelated!.AssociatedCaseId);
        Assert.Equal(
            [associated.Record.Id],
            (await queries.ListAsync(associated: true, state: null, CancellationToken.None)).Select(item => item.Id));
        Assert.Equal(
            [associated.Record.Id],
            (await queries.ListAsync(
                associated: true,
                ImageInitiatedCaseState.MergedIntoInstructionCase,
                CancellationToken.None)).Select(item => item.Id));
        Assert.Empty(await queries.ListAsync(
            associated: true,
            ImageInitiatedCaseState.AwaitingInstruction,
            CancellationToken.None));
        Assert.Equal(
            [unrelated.Record.Id],
            (await queries.ListAsync(associated: false, state: null, CancellationToken.None)).Select(item => item.Id));
        Assert.Equal(
            [unrelated.Record.Id],
            (await queries.ListAsync(
                associated: null,
                ImageInitiatedCaseState.AwaitingInstruction,
                CancellationToken.None)).Select(item => item.Id));
        Assert.Equal(2, (await queries.ListAsync(associated: null, state: null, CancellationToken.None)).Count);

        var unlinkLease = await ClaimLeaseAsync(
            factory.Services,
            eligibleCaseId,
            actor,
            "claim-unlink-lease");
        receipt = await receipts.GetAsync(imageReceiptId, CancellationToken.None);
        await reverse.ExecuteAsync(
            new(
                imageReceiptId,
                eligibleCaseId,
                receipt!.Version,
                2,
                unlinkLease.Token,
                actor,
                "unlink-eligible-case",
                "Reasoned reversal of the association."),
            CancellationToken.None);

        var afterUnlink = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.Null(afterUnlink!.AssociatedCaseId);
        // After the reasoned reversal the record has no current Case.
        Assert.Empty(await queries.ListAsync(associated: true, state: null, CancellationToken.None));
        Assert.Contains(
            await queries.ListAsync(associated: false, state: null, CancellationToken.None),
            item => item.Id == afterUnlink.Record.Id);
        Assert.Equal("AB12CDE-01", afterUnlink.Record.ImageIntakeReference);
        // The merge survives reversal, including the source in Case Files.
        var source = Assert.Single(await queries.ListForCaseAsync(eligibleCaseId, CancellationToken.None));
        Assert.Equal(afterUnlink.Record.Id, source.Id);
        Assert.Null(source.AssociatedCaseId);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, source.State);
        Assert.Equal("vehicle.png", source.MergedSource?.OriginalFileName);
        Assert.False(source.PhotographsAreCaseImages); // Custody has not folded them yet.
    }

    /// <summary>
    /// The Cases page pages the Awaiting list: a window shares the list's
    /// filter and newest-first order, so windows of any size concatenate to
    /// the list, a record with a current Case is in none of them, and the
    /// position read names each record's place in that order.
    /// </summary>
    [Fact]
    public async Task AwaitingWindowsExcludeALinkedRecordAndPartitionTheListNewestFirst()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        string[] registrations = ["AA11AAA", "BB22BBB", "CC33CCC", "DD44DDD", "EE55EEE"];
        var receiptIds = new List<Guid>();
        for (var index = 0; index < registrations.Length; index++)
        {
            receiptIds.Add(await UploadImageAsync(factory, client));
        }
        var linkedReceiptId = await UploadImageAsync(factory, client);
        var caseId = await SeedCaseAsync(
            factory.Services,
            await UploadCaseOriginAsync(factory, client, "CASE-WINDOW-01"),
            "IMG26002",
            nameof(CaseLifecycleState.Review),
            "AB12CDE");
        var actor = StaffActor();

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        for (var index = 0; index < registrations.Length; index++)
        {
            await RegisterAsync(services, receiptIds[index], registrations[index], $"window-register-{index}");
        }
        await RegisterAsync(services, linkedReceiptId, "AB12CDE", "window-register-linked");
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var lease = await ClaimLeaseAsync(factory.Services, caseId, actor, "claim-window-lease");
        var linkedReceipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(linkedReceiptId, CancellationToken.None);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(
                linkedReceiptId,
                caseId,
                linkedReceipt!.Version,
                0,
                lease.Token,
                actor,
                "link-window-case",
                "The registration matches this pre-report case."),
            CancellationToken.None);
        var linkedId = (await queries.GetByOriginReceiptAsync(linkedReceiptId, CancellationToken.None))!.Record.Id;

        // Neighbouring records share a timestamp, so the Id tie-break decides
        // them; the linked record is the newest of all.
        var firstRegisteredAtUtc = new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            for (var index = 0; index < registrations.Length; index++)
            {
                var recordId = (await queries.GetByOriginReceiptAsync(receiptIds[index], CancellationToken.None))!.Record.Id;
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE ImageIntakes SET CreatedAtUtc = {firstRegisteredAtUtc.AddHours(index / 2)} WHERE Id = {recordId}");
            }
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ImageIntakes SET CreatedAtUtc = {firstRegisteredAtUtc.AddHours(3)} WHERE Id = {linkedId}");
        }

        var awaiting = ImageInitiatedCaseState.AwaitingInstruction;
        var list = await queries.ListAsync(associated: false, awaiting, CancellationToken.None);
        Assert.Equal(registrations.Length, list.Count);
        Assert.DoesNotContain(list, item => item.Id == linkedId);
        Assert.Equal(
            list.Select(item => item.RegisteredAtUtc).OrderByDescending(at => at),
            list.Select(item => item.RegisteredAtUtc));
        var expected = list.Select(item => item.Id).ToArray();

        foreach (var size in new[] { 1, 2, registrations.Length })
        {
            var windows = new List<ImageIntakeSummary>();
            for (var skip = 0; skip < registrations.Length; skip += size)
            {
                windows.AddRange(await queries.ListWindowAsync(
                    associated: false, awaiting, skip, size, CancellationToken.None));
            }

            Assert.Equal(expected, windows.Select(item => item.Id));
        }
        Assert.Empty(await queries.ListWindowAsync(
            associated: false, awaiting, registrations.Length, 2, CancellationToken.None));

        for (var place = 0; place < expected.Length; place++)
        {
            Assert.Equal(
                place,
                await queries.ListPositionAsync(associated: false, awaiting, expected[place], CancellationToken.None));
        }
        Assert.Null(await queries.ListPositionAsync(associated: false, awaiting, linkedId, CancellationToken.None));
        Assert.Null(await queries.ListPositionAsync(associated: false, awaiting, Guid.NewGuid(), CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queries.ListWindowAsync(
            associated: false, awaiting, -1, 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queries.ListWindowAsync(
            associated: false, awaiting, 0, 0, CancellationToken.None));
    }

    /// <summary>
    /// Staff "Link to Case" reaches every Case in any lifecycle state
    /// (operator, 24 September 2026): the Vehicle images record it links is
    /// merged into a Report sent or closed Case and its evidence folded into
    /// that Case's folder, not left awaiting instruction.
    /// </summary>
    [Theory]
    [InlineData(nameof(CaseLifecycleState.ReportSent))]
    [InlineData(nameof(CaseLifecycleState.PrincipalCancelled))]
    public async Task StaffLinkMergesVehicleImagesIntoACaseInAnyState(string workflowState)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var caseOriginReceiptId = await UploadCaseOriginAsync(factory, client, "CASE-LINK-02");
        var caseId = await SeedCaseAsync(
            factory.Services,
            caseOriginReceiptId,
            "IMG26002",
            workflowState,
            "AB12CDE");

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "link-any-state-register");
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var registered = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        await ProcessCustodyWorkAsync(
            services, ExternalWorkKinds.CreateImageCaseCustody, imageIntakeId: registered!.Record.Id);
        var caseRoot = await services.GetRequiredService<ICaseCustody>().CreateCaseRootAsync(
            caseId, "IMG26002", $"img-case-root:{caseId:N}", CancellationToken.None);
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Cases SET CustodyRootRemoteId = {caseRoot.RemoteId}, CustodyState = {"confirmed"} WHERE Id = {caseId}");
        }

        var lease = await ClaimLeaseAsync(services, caseId, StaffActor(), "link-any-state-lease");
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(imageReceiptId, CancellationToken.None);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(
                imageReceiptId,
                caseId,
                receipt!.Version,
                lease.Version,
                lease.Token,
                StaffActor(),
                "link-any-state",
                "Staff confirmed these images belong with this Case."),
            CancellationToken.None);

        var merged = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged!.State);
        Assert.Equal(caseId, merged.MergedIntoCaseId);
        Assert.Equal("IMG26002", merged.MergedIntoCaseReference);

        await ProcessCustodyWorkAsync(
            services, ExternalWorkKinds.MergeImageCaseCustody, imageIntakeId: merged.Record.Id);
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            Assert.Equal("merged", await context.ImageIntakes.AsNoTracking()
                .Where(item => item.Id == merged.Record.Id)
                .Select(item => item.CustodyState)
                .SingleAsync());
            Assert.Equal(1, await context.CaseHistory.CountAsync(item =>
                item.CaseId == caseId && item.EventType == "image_custody_merged"));
            // The link and the fold leave the Case in the state it was in.
            Assert.Equal(workflowState, await context.CaseWorkflows.AsNoTracking()
                .Where(item => item.CaseId == caseId)
                .Select(item => item.State)
                .SingleAsync());
        }
    }

    /// <summary>
    /// A Triage Case is a staff link destination too (operator, 24 September
    /// 2026). It has no Case workflow: the link answers through its Triage
    /// version and edit scope, the Vehicle images record is merged into it and
    /// its evidence folded into the Triage Case's folder, and neither system
    /// step moves the Triage version.
    /// </summary>
    [Fact]
    public async Task StaffLinkMergesVehicleImagesIntoATriageCase()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "link-triage-register");
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var registered = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        await ProcessCustodyWorkAsync(
            services, ExternalWorkKinds.CreateImageCaseCustody, imageIntakeId: registered!.Record.Id);
        var triage = await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(
                StaffActor(),
                "manual-triage-for-images",
                "QDOS",
                CaseType.Triage,
                new(VehicleRegistration: "AB12CDE")),
            CancellationToken.None);
        await ProcessCustodyWorkAsync(services, ExternalWorkKinds.CreateCaseCustody, caseId: triage.CaseId);

        // Staff crop and tag the photograph on the record, before the Triage
        // Case has it.
        var photographId = Assert.Single(await queries.ListImagesAsync(
            registered.Record.Id, CancellationToken.None)).AssetId!.Value;
        await RecordEditTestDriver.EditOnceAsync(
            services, EditScopeKind.ImageIntake, registered.Record.Id, StaffActor(),
            token => services.GetRequiredService<ISavePreCaseImageCrop>().ExecuteAsync(
                new(
                    photographId,
                    0,
                    CaseAssetRotation.Clockwise90,
                    new CaseAssetCrop(0.1m, 0.2m, 0.5m, 0.6m),
                    StaffActor(),
                    $"triage-record-crop:{Guid.NewGuid():N}")
                {
                    EditLeaseToken = token
                },
                CancellationToken.None));
        await RecordEditTestDriver.EditOnceAsync(
            services, EditScopeKind.ImageIntake, registered.Record.Id, StaffActor(),
            token => services.GetRequiredService<ITagPreCaseImage>().ExecuteAsync(
                new(
                    photographId,
                    ImageTagVocabulary.OverviewId,
                    true,
                    StaffActor(),
                    $"triage-record-tag:{Guid.NewGuid():N}")
                {
                    EditLeaseToken = token
                },
                CancellationToken.None));

        var triageScope = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Triage, triage.CaseId, 0, StaffActor(), "link-images-triage-edit"),
            CancellationToken.None);
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(imageReceiptId, CancellationToken.None);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(
                imageReceiptId,
                triage.CaseId,
                receipt!.Version,
                0,
                triageScope.Token,
                StaffActor(),
                "link-images-triage",
                "Staff confirmed these images belong with the Triage."),
            CancellationToken.None);

        var merged = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged!.State);
        Assert.Equal(triage.CaseId, merged.MergedIntoCaseId);
        Assert.Equal(triage.Reference, merged.MergedIntoCaseReference);
        Assert.Equal(triage.CaseId, merged.AssociatedCaseId);
        Assert.Equal(triage.Reference, merged.AssociatedCaseReference);
        // The staff link advanced the Triage version; the merge did not.
        Assert.Equal(1, merged.AssociatedCaseVersion);

        await ProcessCustodyWorkAsync(
            services, ExternalWorkKinds.MergeImageCaseCustody, imageIntakeId: merged.Record.Id);
        await using var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        Assert.Equal("merged", await context.ImageIntakes.AsNoTracking()
            .Where(item => item.Id == merged.Record.Id)
            .Select(item => item.CustodyState)
            .SingleAsync());
        Assert.Equal(1, await context.CaseHistory.CountAsync(item =>
            item.CaseId == triage.CaseId && item.EventType == "image_custody_merged"));
        Assert.Equal(1, await context.Triage.AsNoTracking()
            .Where(item => item.CaseId == triage.CaseId)
            .Select(item => item.Version)
            .SingleAsync());
        Assert.False(await context.CaseWorkflows.AnyAsync(item => item.CaseId == triage.CaseId));

        // A Triage Case takes the photograph as a Case image the same way
        // (operator, 27 September 2026), and its Triage version stays put.
        var filed = Assert.Single(await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == triage.CaseId
                    && occurrence.SemanticRole == DocumentSemanticRole.Image
                select new { Occurrence = occurrence, version.FileName, version.CustodyStatus })
            .ToListAsync());
        Assert.Equal("vehicle.png", filed.FileName);
        Assert.Equal(DocumentCustodyStatus.Confirmed, filed.CustodyStatus);
        Assert.True(filed.Occurrence.InReport);
        // The crop, the rotation and the tag made on the record came with it.
        Assert.Equal(90, filed.Occurrence.RotationDegrees);
        Assert.Equal(0.1m, filed.Occurrence.CropLeft);
        Assert.Equal(0.2m, filed.Occurrence.CropTop);
        Assert.Equal(0.5m, filed.Occurrence.CropWidth);
        Assert.Equal(0.6m, filed.Occurrence.CropHeight);
        var tag = Assert.Single(await context.Set<DocumentOccurrenceTagEntity>().AsNoTracking()
            .Where(item => item.OccurrenceId == filed.Occurrence.Id)
            .ToListAsync());
        Assert.Equal(ImageTagVocabulary.OverviewId, tag.TagId);
        var forTriage = Assert.Single(await queries.ListForCaseAsync(triage.CaseId, CancellationToken.None));
        Assert.True(forTriage.PhotographsAreCaseImages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HoldingJustTheTriageDuringCopyLetsTheDestinationTakeTheUntouchedPicture(bool expiredLease)
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(IntakeWebApplicationFactory.FixedUtcNow);
        var conflict = new CopyReleaseConflict();
        using var factory = new IntakeWebApplicationFactory("Development", true, timeProvider: clock,
            commandInterceptor: conflict);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var create = services.GetRequiredService<ICreateManualCase>();
        var source = await create.ExecuteAsync(new(StaffActor(), "hold-source", "QDOS", CaseType.Triage,
            new(VehicleRegistration: "AB12CDE")), default);
        var target = await create.ExecuteAsync(new(StaffActor(), "hold-target", "QDOS", CaseType.Inspection,
            new(VehicleRegistration: "XY34ZZZ", ClaimantName: "Test", ClaimNumber: "HOLD-2732")), default);
        await ProcessCustodyWorkAsync(services, ExternalWorkKinds.CreateCaseCustody, caseId: source.CaseId);
        await ProcessCustodyWorkAsync(services, ExternalWorkKinds.CreateCaseCustody, caseId: target.CaseId);
        var custody = services.GetRequiredService<ICaseArtifactCustody>();
        var first = Convert.FromBase64String(TinyPngBase64);
        byte[] second = [.. first, 2];
        await AddAsync(source.CaseId, "first", first);
        await AddAsync(source.CaseId, "second", second);
        var contexts = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        var workId = Guid.NewGuid();
        db.ExternalWorkItems.Add(new ExternalWorkItemEntity
        {
            Id = workId, CaseId = target.CaseId, SourceCaseId = source.CaseId,
            Kind = ExternalWorkKinds.CopyTriageCaseFiles, OperationKey = $"triage-case-files:{source.CaseId:N}:1",
            State = "pending", DueAtUtc = clock.GetUtcNow()
        });
        await db.SaveChangesAsync();
        var hold = new EfCaseFolderHold(contexts, () => services.GetRequiredService<ICaseCustody>(),
            clock, NullLogger<EfCaseFolderHold>.Instance);
        var root = await hold.RecordedRootAsync(source.CaseId, default);
        Assert.NotNull(root);
        var copy = new EfTriageCaseFilesCopy(contexts, services.GetRequiredService<IExternalWorkStore>(),
            services.GetRequiredService<IDocumentContentStore>(),
            new HoldSourceAfterCopy(custody, hold, source.CaseId, root), clock, hold);
        await copy.ExecuteAsync(workId, default);
        var parked = await db.ExternalWorkItems.AsNoTracking().SingleAsync(row => row.Id == workId);
        Assert.Equal(EfCaseFolderHold.ParkedUntil, parked.DueAtUtc);
        Assert.Equal(0, parked.AttemptCount);
        Assert.False(await hold.IsHeldAsync(target.CaseId, default));
        var owners = db.Set<CaseImageFilingEntity>().AsNoTracking().Where(row => row.CaseId == target.CaseId && row.OwnsHash);
        var bound = Assert.Single(await owners.ToListAsync());
        Assert.NotNull(bound.VersionId);
        Assert.Equal(EfDocumentCustodyStore.ComputeSha256(first), bound.Sha256);

        // The worker stopped either before deferral (its lease has since
        // expired) or between deferral and cleanup. Neither gets another
        // delivery during the hold.
        var sourceId = await db.Set<DocumentOccurrenceEntity>().Where(row => row.CaseId == source.CaseId
            && row.OperationKey == "second").Select(row => row.Id).SingleAsync();
        var copyKey = EfTriageCaseFilesCopy.FileKeyPrefix(source.CaseId) + sourceId.ToString("N");
        await using (var transaction = await db.Database.BeginReadCommittedAsync(default))
        {
            var claim = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, target.CaseId,
                [new(copyKey, DocumentSemanticRole.Image, "image/png", EfDocumentCustodyStore.ComputeSha256(second))],
                clock.GetUtcNow(), default);
            Assert.True(claim[copyKey].OwnsHash);
            await transaction.CommitAsync();
        }
        if (expiredLease)
        {
            await db.ExternalWorkItems.Where(row => row.Id == workId).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.State, "processing").SetProperty(row => row.LeaseToken, "lost")
                .SetProperty(row => row.LeaseExpiresAtUtc, clock.GetUtcNow().AddSeconds(-1)));
        }

        // One copy can exhaust its retries without aborting dispatch.
        var dispatch = services.GetRequiredService<IExternalWorkStore>();
        conflict.Enabled = true;
        await dispatch.PrepareDispatchAsync(clock.GetUtcNow(), default);
        Assert.Equal(3, conflict.Attempts);
        Assert.True(await owners.AnyAsync(row => row.OperationKey == copyKey && row.VersionId == null));
        conflict.Enabled = false;
        await dispatch.PrepareDispatchAsync(clock.GetUtcNow(), default);
        Assert.Equal(bound.Id, Assert.Single(await owners.ToListAsync()).Id);
        await AddAsync(target.CaseId, "hand-add", second);
        var sourceHold = await EfCaseFolderHold.Active(db).SingleAsync();
        clock.Advance(EfCaseFolderHold.RecheckInterval);
        await hold.ExecuteAsync(sourceHold.Id, default);
        Assert.False(await hold.IsHeldAsync(source.CaseId, default));
        await copy.ExecuteAsync(workId, default);
        Assert.Equal("completed", await db.ExternalWorkItems.Where(row => row.Id == workId).Select(row => row.State).SingleAsync());
        Assert.Equal(2, await db.Set<DocumentOccurrenceEntity>().CountAsync(row => row.CaseId == target.CaseId));
        Assert.True(await owners.AnyAsync(row => row.Id == bound.Id && row.VersionId == bound.VersionId));
        Assert.Single(await db.CaseWorkflowEvents.Where(row => row.CaseId == target.CaseId
            && row.EventType == CaseImageFiling.DuplicateEvent).ToListAsync());

        async Task AddAsync(Guid caseId, string key, byte[] picture)
        {
            await using var content = new MemoryStream(picture);
            var added = await custody.RetainAsync(new(StaffActor(), caseId, null, key, key, key + ".png", "image/png",
                picture.Length, EfDocumentCustodyStore.ComputeSha256(picture), content,
                DocumentSemanticRole.Image, DocumentSource.StaffUpload), default);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, added.Disposition);
        }
    }

    private sealed class CopyReleaseConflict : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.Contains("[CaseWorkflows] WITH (UPDLOCK, HOLDLOCK)", StringComparison.Ordinal))
            {
                Attempts++;
                throw new DbUpdateConcurrencyException("Simulated conflict releasing a parked copy.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class HoldSourceAfterCopy(
        ICaseArtifactCustody inner, EfCaseFolderHold hold, Guid source, string root) : ICaseArtifactCustody
    {
        private bool held;

        public async Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request, CancellationToken cancellationToken)
        {
            var result = await inner.RetainAsync(request, cancellationToken);
            if (!held)
            {
                held = await hold.HoldAsync(source, root, cancellationToken);
                Assert.True(held);
            }
            return result;
        }
    }

    /// <summary>
    /// DN63WGG-01, t.QDOS26118 and QDOS26119 (#1686, #1687): registered
    /// vehicle images merge into the open Triage Case by themselves, and the
    /// Triage Case's link to its instruction Case closes it and copies its
    /// photographs, crop and tags included, onto that Case, completing its
    /// images (operator, 26 October 2026).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task VehicleImagesReachTheInstructionCaseThroughTheirTriageCase(bool held, bool failedFold)
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(IntakeWebApplicationFactory.FixedUtcNow);
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            timeProvider: clock,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "chain-register");
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var registered = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        await ProcessCustodyWorkAsync(
            services, ExternalWorkKinds.CreateImageCaseCustody, imageIntakeId: registered!.Record.Id);
        var photographId = Assert.Single(await queries.ListImagesAsync(
            registered.Record.Id, CancellationToken.None)).AssetId!.Value;
        await RecordEditTestDriver.EditOnceAsync(
            services, EditScopeKind.ImageIntake, registered.Record.Id, StaffActor(),
            token => services.GetRequiredService<ITagPreCaseImage>().ExecuteAsync(
                new(photographId, ImageTagVocabulary.OverviewId, true, StaffActor(), $"chain-tag:{Guid.NewGuid():N}")
                {
                    EditLeaseToken = token
                },
                CancellationToken.None));

        // A manually uploaded record pairs by itself only with a Case created
        // after it registered, so the Triage Case is created a minute
        // later, as the seeded Cases of the tests above are.
        clock.Advance(TimeSpan.FromMinutes(1));
        var triage = await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(StaffActor(), "chain-triage", "QDOS", CaseType.Triage, new(VehicleRegistration: "AB12CDE")),
            CancellationToken.None);
        await ProcessCustodyWorkAsync(services, ExternalWorkKinds.CreateCaseCustody, caseId: triage.CaseId);

        // No member of staff links them: the open Triage Case is the one
        // eligible Case for the registration.
        var pairing = await services.GetRequiredService<IImageIntakeCasePairing>()
            .PairAcceptedCaseAsync(triage.CaseId, CancellationToken.None);
        Assert.Equal(new ImageIntakePairingResult(1, 1, 0), pairing);
        var merged = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged!.State);
        Assert.Equal(triage.CaseId, merged.MergedIntoCaseId);
        await ProcessCustodyWorkAsync(
            services, ExternalWorkKinds.MergeImageCaseCustody, imageIntakeId: merged.Record.Id);

        // The Triage Case page shows the merged photograph in its Images tab,
        // though the Triage request carried none.
        using (var page = await client.GetAsync($"/Cases/{triage.CaseId}"))
        {
            page.EnsureSuccessStatusCode();
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("data-file-tab-panel=\"images\"", html, StringComparison.Ordinal);
            Assert.Contains("vehicle.png", html, StringComparison.Ordinal);
        }

        var instruction = await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(
                StaffActor(),
                "chain-instruction",
                "QDOS",
                CaseType.Inspection,
                new(VehicleRegistration: "AB12CDE", ClaimantName: "Chain Claimant", ClaimNumber: "CHAIN-26119")),
            CancellationToken.None);
        await ProcessCustodyWorkAsync(services, ExternalWorkKinds.CreateCaseCustody, caseId: instruction.CaseId);

        var contexts = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        long triageVersion;
        await using (var read = await contexts.CreateDbContextAsync())
        {
            triageVersion = await read.Triage.AsNoTracking()
                .Where(item => item.CaseId == triage.CaseId)
                .Select(item => item.Version)
                .SingleAsync();
        }
        var caseLease = await ClaimLeaseAsync(services, instruction.CaseId, StaffActor(), "chain-link-case");
        var triageScope = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Triage, triage.CaseId, triageVersion, StaffActor(), "chain-link-triage"),
            CancellationToken.None);
        await services.GetRequiredService<Pegasus.Core.Triage.ILinkTriageCase>().ExecuteAsync(
            new(triage.CaseId, instruction.CaseId, triageVersion, caseLease.Version, StaffActor(),
                "chain-link", "The full instruction for the Triage's vehicle.", caseLease.Token)
            {
                EditLeaseToken = triageScope.Token
            },
            CancellationToken.None);

        Guid copyWorkId;
        await using (var read = await contexts.CreateDbContextAsync())
        {
            var closed = await read.Triage.AsNoTracking().SingleAsync(item => item.CaseId == triage.CaseId);
            Assert.Equal("cancelled", closed.State);
            Assert.Equal(instruction.CaseId, closed.LinkedInstructionCaseId);
            Assert.Equal(
                $"Cancelled: linked to {instruction.Reference} before a finding was recorded.",
                await read.TriageHistory.AsNoTracking()
                    .Where(item => item.TriageCaseId == triage.CaseId && item.EventType == "triage_state_cancelled")
                    .Select(item => item.Reason)
                    .SingleAsync());
            copyWorkId = await read.ExternalWorkItems.AsNoTracking()
                .Where(item => item.Kind == ExternalWorkKinds.CopyTriageCaseFiles
                    && item.CaseId == instruction.CaseId
                    && item.SourceCaseId == triage.CaseId)
                .Select(item => item.Id)
                .SingleAsync();
        }

        if (held)
        {
            var picture = Convert.FromBase64String(TinyPngBase64);
            await using var bytes = new MemoryStream(picture);
            var result = await services.GetRequiredService<ICaseArtifactCustody>().RetainAsync(
                new(StaffActor(), instruction.CaseId, null, "earlier", "earlier", "earlier.png", "image/png",
                    picture.Length, EfDocumentCustodyStore.ComputeSha256(picture), bytes,
                    DocumentSemanticRole.Image, DocumentSource.StaffUpload), CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        }
        var copy = services.GetRequiredService<Pegasus.Core.Triage.IProcessQueuedTriageCaseFiles>();
        if (failedFold)
        {
            // The first photograph has the same bytes as the Triage photograph.
            var (record, members) = await ImageCaseCustodyIntegrationTests.RegisterTwoPhotographsAsync(factory, client, services);
            await ProcessCustodyWorkAsync(services, ExternalWorkKinds.CreateImageCaseCustody, imageIntakeId: record.Id);
            var mergeId = await ImageCaseCustodyIntegrationTests.LinkAndMergeAsync(services, record, members, instruction.CaseId);
            await ImageCaseCustodyIntegrationTests.FailWithUnansweredMovesAsync(services, mergeId);
            await using var waiting = await contexts.CreateDbContextAsync();
            Assert.Equal("failed", await waiting.ExternalWorkItems.Where(row => row.Id == mergeId)
                .Select(row => row.State).SingleAsync());
            await copy.ExecuteAsync(copyWorkId, default);
            var deferred = await waiting.ExternalWorkItems.AsNoTracking().SingleAsync(row => row.Id == copyWorkId);
            Assert.Equal("pending", deferred.State);
            Assert.Equal(0, deferred.AttemptCount);
            Assert.False(await waiting.Set<DocumentOccurrenceEntity>().AnyAsync(row =>
                row.CaseId == instruction.CaseId && row.SemanticRole == DocumentSemanticRole.Image));

            var failures = new List<Guid>();
            await services.GetRequiredService<ICaseFilingReplayStore>().ResolveFailedImageMovesAsync(
                clock.GetUtcNow(), 10, (id, _) => failures.Add(id), default);
            Assert.Empty(failures);
            Assert.Equal(2, await waiting.Set<CaseImageFilingEntity>().CountAsync(row =>
                row.CaseId == instruction.CaseId && row.ReleasedAtUtc != null));
            clock.Advance(ImageCustodyRetryPolicy.FolderWait);
        }
        await copy.ExecuteAsync(copyWorkId, CancellationToken.None);
        // A replay of completed work copies nothing again.
        await copy.ExecuteAsync(copyWorkId, CancellationToken.None);

        await using var context = await contexts.CreateDbContextAsync();
        var copied = Assert.Single(await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == instruction.CaseId
                    && occurrence.SemanticRole == DocumentSemanticRole.Image
                select new { Occurrence = occurrence, version.FileName, version.CustodyStatus })
            .ToListAsync());
        if (held)
        {
            Assert.Equal("earlier.png", copied.FileName);
            Assert.Single(await context.CaseWorkflowEvents.Where(item =>
                item.CaseId == instruction.CaseId && item.EventType == CaseImageFiling.DuplicateEvent).ToListAsync());
            Assert.False(await context.Cases.Where(item => item.Id == instruction.CaseId)
                .Select(item => item.ImagesComplete).SingleAsync());
            Assert.Equal("completed", await context.ExternalWorkItems.Where(item => item.Id == copyWorkId)
                .Select(item => item.State).SingleAsync());
            return;
        }
        Assert.Equal("vehicle.png", copied.FileName);
        Assert.Equal(DocumentCustodyStatus.Confirmed, copied.CustodyStatus);
        Assert.Equal(ImageTagVocabulary.OverviewId, Assert.Single(await context.Set<DocumentOccurrenceTagEntity>()
            .AsNoTracking()
            .Where(item => item.OccurrenceId == copied.Occurrence.Id)
            .ToListAsync()).TagId);
        // The Triage Case keeps its own photograph and its own folder.
        Assert.Equal(1, await context.Set<DocumentOccurrenceEntity>().CountAsync(item =>
            item.CaseId == triage.CaseId && item.SemanticRole == DocumentSemanticRole.Image));
        Assert.True(await context.Cases.AsNoTracking()
            .Where(item => item.Id == instruction.CaseId)
            .Select(item => item.ImagesComplete)
            .SingleAsync());
        Assert.Equal(1, await context.CaseHistory.CountAsync(item =>
            item.CaseId == instruction.CaseId && item.EventType == "triage_case_files_copied"));
        Assert.Equal("completed", await context.ExternalWorkItems.AsNoTracking()
            .Where(item => item.Id == copyWorkId)
            .Select(item => item.State)
            .SingleAsync());
    }

    [Fact]
    public async Task AutomaticAssociationWritesTheSameAssociationWithSystemAttribution()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var caseOriginReceiptId = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        var caseId = await SeedCaseAsync(
            factory.Services,
            caseOriginReceiptId,
            "IMG26011",
            nameof(CaseLifecycleState.Review),
            "AB12CDE",
            CreatedAfterRegistration);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "auto-link-register");
        var mutationStore = services.GetRequiredService<IIntakeMutationStore>();
        var systemActor = ActionActor.SystemWorker("image-intake-automation");
        var request = new AutomaticIntakeLinkRequest(
            imageReceiptId,
            caseId,
            0,
            systemActor,
            "image-intake-associate-test",
            "Automatic association: unambiguous registration match.");

        await mutationStore.AutoLinkAsync(request, DateTimeOffset.UtcNow, CancellationToken.None);
        await mutationStore.AutoLinkAsync(request, DateTimeOffset.UtcNow, CancellationToken.None);
        await Assert.ThrowsAsync<IntakeOperationConflictException>(
            () => mutationStore.AutoLinkAsync(
                request with { Reason = "Altered automatic request" },
                DateTimeOffset.UtcNow,
                CancellationToken.None));

        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var detail = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.Equal(caseId, detail!.AssociatedCaseId);

        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var workflowEvent = await context.Database
            .SqlQuery<string>(
                $"SELECT EventType AS Value FROM CaseWorkflowEvents WHERE CaseId = {caseId}")
            .ToListAsync();
        Assert.Contains("intake_case_auto_linked", workflowEvent);
        var actorKind = await context.Database
            .SqlQuery<string>(
                $"SELECT ActorKind AS Value FROM IntakeMutationHistory WHERE OperationKey = {"image-intake-associate-test"}")
            .SingleAsync();
        Assert.Equal(nameof(ActorKind.SystemWorker), actorKind);
    }

    [Fact]
    public async Task CloseValidatesBeforePersistingAndReplayRejectsAMismatchedCommand()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var actor = StaffActor();

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "close-validate-register");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var detail = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.NotNull(detail);

        // Registering an Image intake with no matching Case never inserts a
        // formal Cases row — the Image-initiated Case is a projection, not a
        // second allocator.
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            Assert.Equal(0, await context.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM Cases")
                .SingleAsync());
        }

        // A validator failure — never a raw SQL truncation error — for a
        // reason over the 500-character bound the Core policy enforces.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CloseAsync(
            new(
                detail.Record.Id,
                actor,
                "close-over-length",
                new string('r', 501),
                detail.LifecycleVersion),
            CancellationToken.None));

        var reason = "Instructions never arrived for this vehicle.";
        var operationKey = $"close-replay:{imageReceiptId:N}";
        var closeRequest = new CloseImageInitiatedCaseRequest(
            detail.Record.Id,
            actor,
            operationKey,
            reason,
            detail.LifecycleVersion)
        {
            EditLeaseToken = await ClaimImageEditLeaseAsync(
                services,
                detail.Record.Id,
                detail.LifecycleVersion,
                actor,
                "close-replay-lease")
        };
        var closed = await store.CloseAsync(
            closeRequest,
            CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.StaffClosed, closed.State);

        // The exact same command replays (idempotent retry) ...
        var replayed = await store.CloseAsync(
            closeRequest,
            CancellationToken.None);
        Assert.Equal(ImageInitiatedCaseState.StaffClosed, replayed.State);

        // ... but the same operation key with a different reason is a
        // conflicting reuse, not a silent second success.
        await Assert.ThrowsAsync<ImageIntakeOperationConflictException>(() => store.CloseAsync(
            new(detail.Record.Id, actor, operationKey, "A different reason.", detail.LifecycleVersion),
            CancellationToken.None));
    }

    /// <summary>
    /// The known principal end to end through the store: absent, set,
    /// replaced, re-submitted, cleared — and never a lifecycle event, because
    /// recording who the work is for is not a lifecycle transition and nothing
    /// about it is inferred from a registration match or a linked Case.
    /// </summary>
    [Fact]
    public async Task PrincipalAssignmentRoundTripsWithoutLifecycleHistoryOrInference()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var actor = StaffActor();
        var alpha = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "ALPHA");
        var beta = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "BETA");
        var retired = await ImageIntakeTestData.SeedPrincipalAsync(
            factory.Services,
            "GAMMA",
            isActive: false);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "principal-register");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var detail = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.NotNull(detail);
        var imageIntakeId = detail.Record.Id;
        var historyCount = (await store.ListHistoryAsync(imageIntakeId, CancellationToken.None)).Count;

        // Absent to begin with, and the options list offers only the active
        // principals, ordered by code.
        Assert.Null(detail.Record.PrincipalId);
        Assert.Null(detail.PrincipalCode);
        var options = await queries.ListActivePrincipalsAsync(CancellationToken.None);
        Assert.Contains(options, principal => principal.Id == alpha);
        Assert.Contains(options, principal => principal.Id == beta);
        Assert.DoesNotContain(options, principal => principal.Id == retired);
        Assert.Equal(
            options.Select(principal => principal.Code).OrderBy(code => code, StringComparer.Ordinal),
            options.Select(principal => principal.Code));
        // Search's Principal filter reads the same active set as codes alone (v41 W2).
        Assert.Equal(
            options.Select(principal => principal.Code),
            await queries.ListActivePrincipalCodesAsync(CancellationToken.None));

        // Set.
        var set = await store.SetPrincipalAsync(
            new(imageIntakeId, alpha, actor, detail.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(services, imageIntakeId, detail.LifecycleVersion, actor, "principal-set")
            },
            CancellationToken.None);
        Assert.Equal(alpha, set.PrincipalId);
        Assert.Equal(detail.LifecycleVersion + 1, set.LifecycleVersion);
        var afterSet = Assert.IsType<ImageIntakeDetail>(
            await queries.GetAsync(imageIntakeId, CancellationToken.None));
        Assert.Equal("ALPHA", afterSet.PrincipalCode);
        Assert.Equal(
            "ALPHA",
            Assert.Single(
                await queries.SearchByRegistrationAsync("AB12CDE", CancellationToken.None))
                .PrincipalCode);

        // Re-submitting the same value is a no-op that leaves the version
        // alone, so it can never invalidate an open form by itself.
        var repeated = await store.SetPrincipalAsync(
            new(imageIntakeId, alpha, actor, set.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(services, imageIntakeId, set.LifecycleVersion, actor, "principal-repeat")
            },
            CancellationToken.None);
        Assert.Equal(set.LifecycleVersion, repeated.LifecycleVersion);

        // A stale expected version is refused and overwrites nothing.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => store.SetPrincipalAsync(
            new(imageIntakeId, beta, actor, detail.LifecycleVersion),
            CancellationToken.None));
        Assert.Equal(
            alpha,
            Assert.IsType<ImageIntakeDetail>(
                await queries.GetAsync(imageIntakeId, CancellationToken.None)).Record.PrincipalId);

        // A principal that is not active cannot be recorded.
        var retiredLease = await ClaimImageEditLeaseAsync(
            services, imageIntakeId, set.LifecycleVersion, actor, "principal-retired");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetPrincipalAsync(
            new(imageIntakeId, retired, actor, set.LifecycleVersion)
            {
                EditLeaseToken = retiredLease
            },
            CancellationToken.None));
        await services.GetRequiredService<IEditScopeLeases>().ReleaseAsync(
            new(EditScopeKind.ImageIntake, imageIntakeId, actor, "principal-retired-release", retiredLease),
            CancellationToken.None);

        // Replace, then clear back to `Not known`.
        var replaced = await store.SetPrincipalAsync(
            new(imageIntakeId, beta, actor, set.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(services, imageIntakeId, set.LifecycleVersion, actor, "principal-replace")
            },
            CancellationToken.None);
        Assert.Equal(beta, replaced.PrincipalId);
        Assert.Equal(
            "BETA",
            Assert.IsType<ImageIntakeDetail>(
                await queries.GetAsync(imageIntakeId, CancellationToken.None)).PrincipalCode);

        var cleared = await store.SetPrincipalAsync(
            new(imageIntakeId, null, actor, replaced.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(services, imageIntakeId, replaced.LifecycleVersion, actor, "principal-clear")
            },
            CancellationToken.None);
        Assert.Null(cleared.PrincipalId);
        var afterClear = Assert.IsType<ImageIntakeDetail>(
            await queries.GetAsync(imageIntakeId, CancellationToken.None));
        Assert.Null(afterClear.PrincipalCode);
        Assert.Null(afterClear.Record.PrincipalId);

        // Not one lifecycle event was written by any of it.
        Assert.Equal(
            historyCount,
            (await store.ListHistoryAsync(imageIntakeId, CancellationToken.None)).Count);
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, afterClear.State);
    }

    /// <summary>
    /// The system worker records the known Principal as the pairing does for a
    /// chat's Principal: with no edit lease, no lifecycle event, the version
    /// advanced once and a same-value re-submission leaving it alone. A stale
    /// expected version still overwrites nothing.
    /// </summary>
    [Fact]
    public async Task TheSystemRecordsTheKnownPrincipalWithoutALeaseAndWithNoLifecycleEvent()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceiptId = await UploadImageAsync(factory, client);
        var alpha = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "ALPHA");

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceiptId, "AB12CDE", "system-principal-register");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var detail = await queries.GetByOriginReceiptAsync(imageReceiptId, CancellationToken.None);
        Assert.NotNull(detail);
        var historyCount = (await store.ListHistoryAsync(detail.Record.Id, CancellationToken.None)).Count;
        var system = ActionActor.SystemWorker("image-intake-automation");

        var set = await store.SetPrincipalAsync(
            new(detail.Record.Id, alpha, system, detail.LifecycleVersion),
            CancellationToken.None);

        Assert.Equal(alpha, set.PrincipalId);
        Assert.Equal(detail.LifecycleVersion + 1, set.LifecycleVersion);
        Assert.Equal(
            set.LifecycleVersion,
            (await store.SetPrincipalAsync(
                new(detail.Record.Id, alpha, system, set.LifecycleVersion),
                CancellationToken.None)).LifecycleVersion);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => store.SetPrincipalAsync(
            new(detail.Record.Id, null, system, detail.LifecycleVersion),
            CancellationToken.None));
        Assert.Equal(
            historyCount,
            (await store.ListHistoryAsync(detail.Record.Id, CancellationToken.None)).Count);
        Assert.Equal(
            "ALPHA",
            Assert.IsType<ImageIntakeDetail>(
                await queries.GetAsync(detail.Record.Id, CancellationToken.None)).PrincipalCode);
    }

    /// <summary>
    /// A WhatsApp record whose burst is published but its messages not yet
    /// marked still reads its chat: the chat is resolved through the first
    /// message the receipt's token names, kept and unrevoked, whether or not
    /// the running sweep has marked it or still collects the chat's files. So
    /// a chat confirmed to one Principal is recorded before any candidate is
    /// counted, and with only another Principal's Case carrying the plate
    /// nothing merges; once the Principal's own Case exists the record merges
    /// there, never into the other. A record from an identified chat with no
    /// confirmed contact pairs unscoped, as before.
    /// </summary>
    [Fact]
    public async Task ARecordFromAPublishedBurstRecordsTheChatsPrincipalAndMergesWithinIt()
    {
        const string principalChat = "447700900131@s.whatsapp.net";
        const string unlinkedChat = "120363043077428499@g.us";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageReceipt = await UploadImageAsync(factory, client);
        var unlinkedReceipt = await UploadImageAsync(factory, client);
        var otherPrincipalOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-51");
        var principalOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-52");
        var unlinkedOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-53");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, imageReceipt, "AB12CDE", "whatsapp-token-image");
        await RegisterAsync(services, unlinkedReceipt, "CD62EFG", "whatsapp-unlinked-image");
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        // The bursts are published: each chat holds its first message, kept and
        // unrevoked, and the sweep has not marked either; the first chat no longer
        // collects files, so it never will.
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                null,
                [
                    new WhatsAppChatInput(principalChat, "A garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false),
                    new WhatsAppChatInput(unlinkedChat, "Oakwood group", true, null, null, null, null, null, false, at, 0, 0, null, false, false)
                ],
                null,
                [
                    Message("m-principal", principalChat, at, "Sam"),
                    Message("just-before", principalChat, at.AddMinutes(-15), "Sam"),
                    Message("marked-nearby", principalChat, at.AddMinutes(15), "Sam"),
                    Message("standing", principalChat, at.AddMinutes(6), "Sam"),
                    Message("outside", principalChat, at.AddMinutes(15).AddSeconds(1), "Sam"),
                    Message("m-unlinked", unlinkedChat, at, "Pat")
                ],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);
        string token;
        string unlinkedToken;
        Guid principalChatId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var firstMessageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-principal")
                .Select(message => message.Id)
                .SingleAsync();
            var unlinkedFirstId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-unlinked")
                .Select(message => message.Id)
                .SingleAsync();
            token = WhatsAppBurstIntake.GroupToken(firstMessageId);
            unlinkedToken = WhatsAppBurstIntake.GroupToken(unlinkedFirstId);
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE Id = {imageReceipt}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {unlinkedToken} WHERE Id = {unlinkedReceipt}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE OriginReceiptId = {imageReceipt}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {unlinkedToken} WHERE OriginReceiptId = {unlinkedReceipt}");
            principalChatId = await context.Set<WhatsAppChatEntity>()
                .Where(chat => chat.ChatJid == principalChat)
                .Select(chat => chat.Id)
                .SingleAsync();
            await context.Database.ExecuteSqlAsync(
                $"UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0 WHERE Id = {principalChatId}");
        }

        // So far only another Principal's Case carries each plate.
        var otherPrincipalsCase = await SeedCaseAsync(
            services, otherPrincipalOrigin, "IMG26051", nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        var unlinkedChatCase = await SeedCaseAsync(
            services, unlinkedOrigin, "IMG26053", nameof(CaseLifecycleState.Review), "CD62EFG", CreatedAfterRegistration);

        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var ids = await context.Set<RetainedWhatsAppMessageEntity>()
                .ToDictionaryAsync(message => message.ProviderMessageId, message => message.Id);
            await services.GetRequiredService<IWhatsAppCaseAssociationStore>().LinkAsync(
                new(StaffActor(), otherPrincipalsCase, [ids["standing"]], null, "standing-link"), at, CancellationToken.None);
            await new EfWhatsAppTriageStore(contextFactory).MarkAsync(
                new(StaffActor(), [ids["marked-nearby"]], WhatsAppTriageDecision.NoCaseNeeded, null, "marked-before-merge"),
                at, CancellationToken.None);
        }

        // The first chat is confirmed to a Principal of its own, whose Case does
        // not carry the plate yet.
        var principalsCase = await SeedCaseAsync(
            services, principalOrigin, "IMG26052", nameof(CaseLifecycleState.Review), "ZZ99ZZZ", CreatedAfterRegistration);
        Guid principalId;
        Guid organizationId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            principalId = await context.Cases.Where(item => item.Id == principalsCase).Select(item => item.PrincipalId).SingleAsync();
            organizationId = await context.Principals.Where(item => item.Id == principalId).Select(item => item.OrganizationId).SingleAsync();
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = principalChatId, OrganizationId = organizationId,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = at, OperationKey = "whatsapp-token-" + imageReceipt.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
        }

        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        var store = services.GetRequiredService<IImageIntakeStore>();

        // Only the other Principal's Case carries the plate: the chat's Principal is
        // recorded first, and the unscoped match into it is refused.
        Assert.Equal(new ImageIntakePairingResult(2, 1, 0), await pairing.ReconcileAsync(10, CancellationToken.None));
        var recorded = (await store.GetByOriginReceiptAsync(imageReceipt, CancellationToken.None))!;
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, recorded.State);
        Assert.Equal(principalId, recorded.Record.PrincipalId);
        Assert.Null(recorded.MergedIntoCaseId);
        var unscoped = (await store.GetByOriginReceiptAsync(unlinkedReceipt, CancellationToken.None))!;
        Assert.Equal(unlinkedChatCase, unscoped.MergedIntoCaseId);
        Assert.Null(unscoped.Record.PrincipalId);

        // The Principal's own Case now carries the plate: the record merges there,
        // and the timer lists it although two Principals' Cases share the plate.
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE CaseMatchIndex SET NormalizedVrm = N'AB12CDE' WHERE CaseId = {principalsCase}");
        }

        Assert.Contains(
            await store.ListPendingPairingAsync(10, null, CancellationToken.None),
            pending => pending.Id == recorded.Record.Id);
        Assert.Equal(new ImageIntakePairingResult(1, 1, 0), await pairing.ReconcileAsync(10, CancellationToken.None));
        var merged = (await store.GetAsync(recorded.Record.Id, CancellationToken.None))!;
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged.State);
        Assert.Equal(principalsCase, merged.MergedIntoCaseId);
        Assert.NotEqual(otherPrincipalsCase, merged.MergedIntoCaseId);
        var summary = Assert.Single(await store.ListForCaseAsync(principalsCase, CancellationToken.None));
        var source = Assert.IsType<ImageIntakeSource>(summary.MergedSource?.Chat);
        Assert.Equal("A garage", source.ChatName);
        Assert.Equal("Sam", Assert.Single(source.Senders));
        Assert.Equal(organizationId, Assert.Single(source.Contacts).OrganizationId);
        Assert.Equal(principalId, Assert.Single(source.SuggestedPrincipals).Id);

        // The real links exist at commit, before the association sweep runs.
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var links = await (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                join link in context.Set<WhatsAppMessageCaseLinkEntity>() on message.Id equals link.MessageId
                where message.ChatId == principalChatId
                select new { message.ProviderMessageId, link.CaseId, link.LinkReason, message.TriageDisposition })
                .ToDictionaryAsync(row => row.ProviderMessageId);
            Assert.Equal(4, links.Count);
            Assert.Equal(principalsCase, links["m-principal"].CaseId);
            Assert.Equal("image_on_case", links["m-principal"].LinkReason);
            Assert.Equal("image_correspondence", links["just-before"].LinkReason);
            Assert.Equal(principalsCase, links["marked-nearby"].CaseId);
            Assert.Equal("NoCaseNeeded", links["marked-nearby"].TriageDisposition);
            Assert.Equal(otherPrincipalsCase, links["standing"].CaseId);
            Assert.DoesNotContain("outside", links.Keys);
        }
        Assert.Equal(new ImageIntakePairingResult(0, 0, 0), await pairing.ReconcileAsync(10, CancellationToken.None));
    }

    /// <summary>
    /// The timer lists a tied WhatsApp record only when its chat names a
    /// Principal to record, so records whose chat cannot settle them never take
    /// the batch from those a pass can resolve.
    /// </summary>
    [Fact]
    public async Task ATiedRecordIsListedByTheTimerOnlyWhenItsChatNamesAPrincipal()
    {
        const string principalChat = "447700900151@s.whatsapp.net";
        const string strangerChat = "447700900152@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var principaledReceipt = await UploadImageAsync(factory, client);
        var strangerReceipt = await UploadImageAsync(factory, client);
        var otherOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-71");
        var principalOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-72");
        var strangerAOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-73");
        var strangerBOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-74");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, principaledReceipt, "IJ34KLM", "whatsapp-tie-principaled");
        await RegisterAsync(services, strangerReceipt, "MN56PQR", "whatsapp-tie-stranger");
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                null,
                [
                    new WhatsAppChatInput(principalChat, "A garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false),
                    new WhatsAppChatInput(strangerChat, "Another garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false)
                ],
                null,
                [Message("m-principaled", principalChat, at, "Sam"), Message("m-stranger", strangerChat, at, "Pat")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);
        string principaledToken;
        string strangerToken;
        Guid principalChatId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var firstIds = (await context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(message => message.ProviderMessageId == "m-principaled" || message.ProviderMessageId == "m-stranger")
                    .Select(message => new { message.ProviderMessageId, message.Id })
                    .ToListAsync(CancellationToken.None))
                .ToDictionary(message => message.ProviderMessageId!, message => message.Id);
            principaledToken = WhatsAppBurstIntake.GroupToken(firstIds["m-principaled"]);
            strangerToken = WhatsAppBurstIntake.GroupToken(firstIds["m-stranger"]);
            foreach (var (receiptId, receiptToken) in new[] { (principaledReceipt, principaledToken), (strangerReceipt, strangerToken) })
            {
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {receiptToken} WHERE Id = {receiptId}");
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {receiptToken} WHERE OriginReceiptId = {receiptId}");
            }

            principalChatId = await context.Set<WhatsAppChatEntity>()
                .Where(chat => chat.ChatJid == principalChat)
                .Select(chat => chat.Id)
                .SingleAsync();
        }

        // Two Principals' Cases share each plate; only the first record's chat is
        // confirmed to a Principal, and that Principal owns one of its plate's Cases.
        await SeedCaseAsync(services, otherOrigin, "IMG26071", nameof(CaseLifecycleState.Review), "IJ34KLM", CreatedAfterRegistration);
        var principalsCase = await SeedCaseAsync(
            services, principalOrigin, "IMG26072", nameof(CaseLifecycleState.Review), "IJ34KLM", CreatedAfterRegistration);
        await SeedCaseAsync(services, strangerAOrigin, "IMG26073", nameof(CaseLifecycleState.Review), "MN56PQR", CreatedAfterRegistration);
        await SeedCaseAsync(services, strangerBOrigin, "IMG26074", nameof(CaseLifecycleState.Review), "MN56PQR", CreatedAfterRegistration);
        Guid principalId;
        Guid organizationId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            principalId = await context.Cases.Where(item => item.Id == principalsCase).Select(item => item.PrincipalId).SingleAsync();
            organizationId = await context.Principals.Where(item => item.Id == principalId).Select(item => item.OrganizationId).SingleAsync();
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = principalChatId, OrganizationId = organizationId,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = at, OperationKey = "whatsapp-tie-" + principaledReceipt.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
        }

        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var principaled = (await store.GetByOriginReceiptAsync(principaledReceipt, CancellationToken.None))!;
        var stranger = (await store.GetByOriginReceiptAsync(strangerReceipt, CancellationToken.None))!;

        var listed = await store.ListPendingPairingAsync(10, null, CancellationToken.None);
        Assert.Contains(listed, pending => pending.Id == principaled.Record.Id);
        Assert.DoesNotContain(listed, pending => pending.Id == stranger.Record.Id);

        Assert.Equal(new ImageIntakePairingResult(1, 1, 0), await pairing.ReconcileAsync(10, CancellationToken.None));
        var merged = (await store.GetAsync(principaled.Record.Id, CancellationToken.None))!;
        Assert.Equal(principalsCase, merged.MergedIntoCaseId);
        Assert.Equal(principalId, merged.Record.PrincipalId);
        var waiting = (await store.GetByOriginReceiptAsync(strangerReceipt, CancellationToken.None))!;
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, waiting.State);
        Assert.Null(waiting.Record.PrincipalId);
        Assert.Null(waiting.MergedIntoCaseId);
    }

    /// <summary>
    /// A tie whose chat's Principal has two active Principals can never be
    /// settled by a pass, so the timer does not list it: with a batch of one, a
    /// younger tie whose chat names a single Principal is reached and merges on
    /// the first pass, and the older one waits for staff.
    /// </summary>
    [Fact]
    public async Task ATieWhoseChatNamesSeveralPrincipalsTakesNoBatchSlotFromASolvableTie()
    {
        const string ambiguousChat = "447700900171@s.whatsapp.net";
        const string singleChat = "447700900172@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var ambiguousReceipt = await UploadImageAsync(factory, client);
        var singleReceipt = await UploadImageAsync(factory, client);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, ambiguousReceipt, "QR71STU", "whatsapp-ambiguous-tie");
        await RegisterAsync(services, singleReceipt, "VW82STU", "whatsapp-single-tie");
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                null,
                [
                    new WhatsAppChatInput(ambiguousChat, "Ambiguous garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false),
                    new WhatsAppChatInput(singleChat, "Single garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false)
                ],
                null,
                [Message("m-ambiguous", ambiguousChat, at, "Sam"), Message("m-single", singleChat, at, "Pat")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);
        string ambiguousToken;
        string singleToken;
        Guid ambiguousChatId;
        Guid singleChatId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var ambiguousFirst = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-ambiguous")
                .Select(message => message.Id)
                .SingleAsync();
            var singleFirst = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-single")
                .Select(message => message.Id)
                .SingleAsync();
            ambiguousToken = WhatsAppBurstIntake.GroupToken(ambiguousFirst);
            singleToken = WhatsAppBurstIntake.GroupToken(singleFirst);
            foreach (var (receiptId, token) in new[] { (ambiguousReceipt, ambiguousToken), (singleReceipt, singleToken) })
            {
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE Id = {receiptId}");
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE OriginReceiptId = {receiptId}");
            }

            ambiguousChatId = await context.Set<WhatsAppChatEntity>().Where(chat => chat.ChatJid == ambiguousChat).Select(chat => chat.Id).SingleAsync();
            singleChatId = await context.Set<WhatsAppChatEntity>().Where(chat => chat.ChatJid == singleChat).Select(chat => chat.Id).SingleAsync();
        }

        // Two Principals' Cases share each plate; each record's chat is confirmed to
        // the Principal of one of its plate's Cases, the older record's to one
        // with a second active Principal behind it.
        var ambiguousOtherOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-91");
        var ambiguousOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-92");
        var singleOtherOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-93");
        var singleOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-94");
        await SeedCaseAsync(services, ambiguousOtherOrigin, "IMG26091", nameof(CaseLifecycleState.Review), "QR71STU", CreatedAfterRegistration);
        var ambiguousCase = await SeedCaseAsync(
            services, ambiguousOrigin, "IMG26092", nameof(CaseLifecycleState.Review), "QR71STU", CreatedAfterRegistration);
        await SeedCaseAsync(services, singleOtherOrigin, "IMG26093", nameof(CaseLifecycleState.Review), "VW82STU", CreatedAfterRegistration);
        var singleCase = await SeedCaseAsync(
            services, singleOrigin, "IMG26094", nameof(CaseLifecycleState.Review), "VW82STU", CreatedAfterRegistration);
        Guid singlePrincipalId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var ambiguousPrincipal = await context.Principals.AsNoTracking()
                .Where(principal => principal.Cases.Any(item => item.Id == ambiguousCase))
                .Select(principal => new { principal.Id, principal.OrganizationId, principal.SequenceLineageId })
                .SingleAsync();
            var singlePrincipal = await context.Principals.AsNoTracking()
                .Where(principal => principal.Cases.Any(item => item.Id == singleCase))
                .Select(principal => new { principal.Id, principal.OrganizationId })
                .SingleAsync();
            singlePrincipalId = singlePrincipal.Id;
            // A second active Principal behind the older record's chat contact.
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({Guid.NewGuid()}, {ambiguousPrincipal.OrganizationId}, {"IMG26092B"}, {ambiguousPrincipal.SequenceLineageId}, {true}, {0L})");
            context.AddRange(
                new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = ambiguousChatId, OrganizationId = ambiguousPrincipal.OrganizationId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "whatsapp-ambiguous-" + ambiguousReceipt.ToString("N"), Version = 1
                },
                new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = singleChatId, OrganizationId = singlePrincipal.OrganizationId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "whatsapp-single-" + singleReceipt.ToString("N"), Version = 1
                });
            await context.SaveChangesAsync();
        }

        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var ambiguous = (await store.GetByOriginReceiptAsync(ambiguousReceipt, CancellationToken.None))!;
        var single = (await store.GetByOriginReceiptAsync(singleReceipt, CancellationToken.None))!;

        // The older, unsolvable tie is not listed; the younger, solvable one is.
        var listed = await store.ListPendingPairingAsync(10, null, CancellationToken.None);
        Assert.DoesNotContain(listed, pending => pending.Id == ambiguous.Record.Id);
        Assert.Contains(listed, pending => pending.Id == single.Record.Id);

        // With a batch of one, the younger tie is reached and merges on the first pass.
        Assert.Equal(new ImageIntakePairingResult(1, 1, 0), await pairing.ReconcileAsync(1, CancellationToken.None));
        var merged = (await store.GetAsync(single.Record.Id, CancellationToken.None))!;
        Assert.Equal(singleCase, merged.MergedIntoCaseId);
        Assert.Equal(singlePrincipalId, merged.Record.PrincipalId);
        var waiting = (await store.GetByOriginReceiptAsync(ambiguousReceipt, CancellationToken.None))!;
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, waiting.State);
        Assert.Null(waiting.Record.PrincipalId);
        Assert.Null(waiting.MergedIntoCaseId);
    }

    /// <summary>
    /// When the first message the receipt's token names is gone or revoked, the
    /// chat cannot be read, and the record pairs as an unlinked chat would:
    /// unscoped into the only Case carrying its plate.
    /// </summary>
    [Fact]
    public async Task ARecordWhoseBurstCannotBeReadPairsAsAnUnlinkedChatWould()
    {
        const string chat = "447700900141@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var revokedReceipt = await UploadImageAsync(factory, client);
        var prunedReceipt = await UploadImageAsync(factory, client);
        var revokedOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-61");
        var prunedOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-62");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, revokedReceipt, "EF71LMN", "whatsapp-revoked-image");
        await RegisterAsync(services, prunedReceipt, "GH82OPQ", "whatsapp-gone-image");
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                null,
                [new WhatsAppChatInput(chat, "A garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false)],
                null,
                [Message("m-revoked", chat, at, "Sam")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);
        string revokedToken;
        string prunedToken;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var revokedMessageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-revoked")
                .Select(message => message.Id)
                .SingleAsync();
            revokedToken = WhatsAppBurstIntake.GroupToken(revokedMessageId);
            // No message ever carried the pruned record's token.
            prunedToken = WhatsAppBurstIntake.GroupToken(Guid.NewGuid());
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = {at.AddMinutes(1)} WHERE Id = {revokedMessageId}");
            foreach (var (receiptId, receiptToken) in new[] { (revokedReceipt, revokedToken), (prunedReceipt, prunedToken) })
            {
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {receiptToken} WHERE Id = {receiptId}");
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {receiptToken} WHERE OriginReceiptId = {receiptId}");
            }
        }

        // Another Principal's Case carries each plate alone: the chat is confirmed
        // to that other Principal for the revoked record only to show it makes no
        // difference; neither record can read a chat, so both pair unscoped.
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var chatId = await context.Set<WhatsAppChatEntity>().Where(item => item.ChatJid == chat).Select(item => item.Id).SingleAsync();
            var qdos = await SeededPrincipals.QdosAsync(context);
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = chatId, OrganizationId = qdos.OrganizationId,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = at, OperationKey = "whatsapp-revoked-" + revokedReceipt.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
        }

        var revokedCase = await SeedCaseAsync(
            services, revokedOrigin, "IMG26061", nameof(CaseLifecycleState.Review), "EF71LMN", CreatedAfterRegistration);
        var prunedCase = await SeedCaseAsync(
            services, prunedOrigin, "IMG26062", nameof(CaseLifecycleState.Review), "GH82OPQ", CreatedAfterRegistration);
        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        var store = services.GetRequiredService<IImageIntakeStore>();

        Assert.Equal(new ImageIntakePairingResult(2, 2, 0), await pairing.ReconcileAsync(10, CancellationToken.None));
        var revoked = (await store.GetByOriginReceiptAsync(revokedReceipt, CancellationToken.None))!;
        Assert.Equal(revokedCase, revoked.MergedIntoCaseId);
        Assert.Null(revoked.Record.PrincipalId);
        var pruned = (await store.GetByOriginReceiptAsync(prunedReceipt, CancellationToken.None))!;
        Assert.Equal(prunedCase, pruned.MergedIntoCaseId);
        Assert.Null(pruned.Record.PrincipalId);
    }

    /// <summary>
    /// A record whose chat cannot be read neither waits nor starves the batch:
    /// each pairs into the one Case carrying its plate and leaves the pending
    /// list, so an eligible record registered behind a full batch is reached on
    /// a later pass. A staff-chosen Case already linked is completed through the
    /// real link, which runs the same pairing.
    /// </summary>
    [Fact]
    public async Task ARecordWhoseChatCannotBeReadNeitherWaitsNorStarvesTheBatchAndAStaffChosenCaseIsCompleted()
    {
        const string chat = "447700900161@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var actor = StaffActor();
        var plates = new[] { "ST34UVW", "ST34UWX", "ST34UVY", "ST34UVZ" };
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        // Four records whose first message was never kept, registered before the rest.
        var unreadable = new Guid[plates.Length];
        for (var index = 0; index < plates.Length; index++)
        {
            unreadable[index] = await UploadImageAsync(factory, client);
            await RegisterAsync(services, unreadable[index], plates[index], $"whatsapp-unreadable-{index}");
        }

        var behindReceipt = await UploadImageAsync(factory, client);
        await RegisterAsync(services, behindReceipt, "ST34UVA", "whatsapp-behind");
        var staffReceipt = await UploadImageAsync(factory, client);
        await RegisterAsync(services, staffReceipt, "ST34UVB", "whatsapp-staff");
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                null,
                [new WhatsAppChatInput(chat, "A garage", false, null, null, null, null, null, false, at, 0, 0, null, false, false)],
                null,
                [Message("m-behind", chat, at, "Sam")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);
        string behindToken;
        Guid chatId;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            behindToken = WhatsAppBurstIntake.GroupToken(await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-behind")
                .Select(message => message.Id)
                .SingleAsync());
            chatId = await context.Set<WhatsAppChatEntity>()
                .Where(item => item.ChatJid == chat)
                .Select(item => item.Id)
                .SingleAsync();
            foreach (var receiptId in unreadable.Append(staffReceipt))
            {
                // No message ever carried this token: the chat cannot be read.
                var token = WhatsAppBurstIntake.GroupToken(Guid.NewGuid());
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE Id = {receiptId}");
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE OriginReceiptId = {receiptId}");
            }

            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {behindToken} WHERE Id = {behindReceipt}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {behindToken} WHERE OriginReceiptId = {behindReceipt}");
        }

        // Each unreadable record's plate is carried by one Case of another Principal;
        // the record behind the batch comes from a chat confirmed to a Principal
        // whose own Case carries its plate.
        for (var index = 0; index < plates.Length; index++)
        {
            var origin = await UploadCaseOriginAsync(factory, client, $"AUTO-LINK-8{index}");
            await SeedCaseAsync(
                services, origin, $"IMG2608{index}", nameof(CaseLifecycleState.Review), plates[index], CreatedAfterRegistration);
        }

        var behindOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-84");
        var behindCase = await SeedCaseAsync(
            services, behindOrigin, "IMG26084", nameof(CaseLifecycleState.Review), "ST34UVA", CreatedAfterRegistration);
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var principalId = await context.Cases.Where(item => item.Id == behindCase).Select(item => item.PrincipalId).SingleAsync();
            var organizationId = await context.Principals.Where(item => item.Id == principalId).Select(item => item.OrganizationId).SingleAsync();
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = chatId, OrganizationId = organizationId,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = at, OperationKey = "whatsapp-behind-" + behindReceipt.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
        }

        var pairing = services.GetRequiredService<IImageIntakeCasePairing>();
        var store = services.GetRequiredService<IImageIntakeStore>();

        // A full batch of two: the unreadable records leave the pending list as they
        // pair, so the record behind them is reached on the third pass.
        Assert.Equal(new ImageIntakePairingResult(2, 2, 0), await pairing.ReconcileAsync(2, CancellationToken.None));
        Assert.Equal(new ImageIntakePairingResult(2, 2, 0), await pairing.ReconcileAsync(2, CancellationToken.None));
        Assert.Equal(new ImageIntakePairingResult(1, 1, 0), await pairing.ReconcileAsync(2, CancellationToken.None));
        Assert.Equal(new ImageIntakePairingResult(0, 0, 0), await pairing.ReconcileAsync(2, CancellationToken.None));
        foreach (var receiptId in unreadable)
        {
            var merged = (await store.GetByOriginReceiptAsync(receiptId, CancellationToken.None))!;
            Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged.State);
            Assert.Null(merged.Record.PrincipalId);
        }

        var behind = (await store.GetByOriginReceiptAsync(behindReceipt, CancellationToken.None))!;
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, behind.State);
        Assert.Equal(behindCase, behind.MergedIntoCaseId);

        // A staff-chosen Case that carries another plate, linked through the real
        // link: the pairing the link runs completes the merge although the record's
        // chat cannot be read.
        var staffOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-85");
        var staffCase = await SeedCaseAsync(
            services, staffOrigin, "IMG26085", nameof(CaseLifecycleState.Review), "ST34UVC", CreatedAfterRegistration);
        var lease = await ClaimLeaseAsync(factory.Services, staffCase, actor, "claim-staff-lease");
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(staffReceipt, CancellationToken.None);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(
                staffReceipt,
                staffCase,
                receipt!.Version,
                0,
                lease.Token,
                actor,
                "link-staff-case",
                "Staff chose this Case for the photographs."),
            CancellationToken.None);

        var completed = (await store.GetByOriginReceiptAsync(staffReceipt, CancellationToken.None))!;
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, completed.State);
        Assert.Equal(staffCase, completed.MergedIntoCaseId);
        Assert.Null(completed.Record.PrincipalId);
    }

    /// <summary>
    /// A corrected registration is recorded in the record's history under the
    /// same Image reference, and the registration that was first read still
    /// answers: a replay of the original registration returns the record and
    /// conflicts with nothing.
    /// </summary>
    [Fact]
    public async Task ACorrectedRegistrationKeepsTheReferenceRecordsItAndStillAnswersTheOriginalReplay()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await UploadImageAsync(factory, client);
        var actor = StaffActor();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var origin = await services.GetRequiredService<IImageIntakeOriginResolver>()
            .ResolveOriginAsync(receiptId, CancellationToken.None);
        var registration = new RegisterImageIntakeRequest(
            origin!,
            "XY34ZZZ",
            actor,
            "correction-register",
            "Staff confirmed the registration from the retained image.");
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var registered = await register.ExecuteAsync(registration, CancellationToken.None);
        var store = services.GetRequiredService<IImageIntakeStore>();
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var correct = services.GetRequiredService<CorrectImageIntakeRegistration>();

        var corrected = await correct.ExecuteAsync(
            new(registered.Id, "AB12CDE", actor, registered.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(
                    services, registered.Id, registered.LifecycleVersion, actor, "correction-lease-1")
            },
            CancellationToken.None);

        Assert.Equal("AB12CDE", corrected.NormalizedVehicleRegistration);
        Assert.Equal(registered.ImageIntakeReference, corrected.ImageIntakeReference);
        Assert.Equal(registered.LifecycleVersion + 1, corrected.LifecycleVersion);
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, corrected.State);
        var entry = Assert.Single(await store.ListHistoryAsync(registered.Id, CancellationToken.None));
        Assert.Equal("image_intake_registration_corrected", entry.EventType);
        Assert.Equal("Registration corrected from XY34ZZZ to AB12CDE.", entry.Reason);
        Assert.Equal(registered.LifecycleVersion, entry.BeforeVersion);
        Assert.Equal(corrected.LifecycleVersion, entry.AfterVersion);
        Assert.Equal(actor.SubjectId, entry.Actor.SubjectId);
        Assert.Equal(
            registered.Id,
            Assert.Single(await queries.SearchByRegistrationAsync("AB12CDE", CancellationToken.None)).Id);
        Assert.Empty(await queries.SearchByRegistrationAsync("XY34ZZZ", CancellationToken.None));

        var replayed = await register.ExecuteAsync(registration, CancellationToken.None);
        Assert.Equal(registered.Id, replayed.Id);
        Assert.Equal("AB12CDE", replayed.NormalizedVehicleRegistration);
        Assert.Single(await store.ListHistoryAsync(registered.Id, CancellationToken.None));

        // The same registration again is a no-op that leaves the version alone.
        var repeated = await correct.ExecuteAsync(
            new(registered.Id, "AB12CDE", actor, corrected.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(
                    services, registered.Id, corrected.LifecycleVersion, actor, "correction-lease-2")
            },
            CancellationToken.None);
        Assert.Equal(corrected.LifecycleVersion, repeated.LifecycleVersion);
        Assert.Single(await store.ListHistoryAsync(registered.Id, CancellationToken.None));

        // A stale version, a missing edit scope and an unnormalised value are refused.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => correct.ExecuteAsync(
            new(registered.Id, "QR56STU", actor, registered.LifecycleVersion),
            CancellationToken.None));
        await Assert.ThrowsAsync<EditScopeExpiredException>(() => correct.ExecuteAsync(
            new(registered.Id, "QR56STU", actor, corrected.LifecycleVersion),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => correct.ExecuteAsync(
            new(registered.Id, "QR-56", actor, corrected.LifecycleVersion),
            CancellationToken.None));
        Assert.Equal(
            "AB12CDE",
            Assert.IsType<ImageIntakeDetail>(
                await queries.GetAsync(registered.Id, CancellationToken.None)).Record.NormalizedVehicleRegistration);
    }

    [Fact]
    public async Task ARegistrationOfAClosedRecordCannotBeCorrected()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await UploadImageAsync(factory, client);
        var actor = StaffActor();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, receiptId, "XY34ZZZ", "closed-correction-register");
        var store = services.GetRequiredService<IImageIntakeStore>();
        var detail = Assert.IsType<ImageIntakeDetail>(await services.GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        var closed = await store.CloseAsync(
            new(detail.Record.Id, actor, "closed-correction-close", "Formal instructions will not arrive.",
                detail.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(
                    services, detail.Record.Id, detail.LifecycleVersion, actor, "closed-correction-lease-1")
            },
            CancellationToken.None);

        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{detail.Record.Id:D}");
        Assert.Contains(">Closed</span>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-note-form", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-precase-tools", page, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=Principal", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit record", page, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ClaimImageEditLeaseAsync(
            services, detail.Record.Id, closed.LifecycleVersion, actor, "closed-correction-lease-2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetPrincipalAsync(
            new(detail.Record.Id, Guid.NewGuid(), actor, closed.LifecycleVersion),
            CancellationToken.None));
        var assetId = Assert.Single(await store.ListImagesAsync(detail.Record.Id, CancellationToken.None)).AssetId!.Value;
        await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<ISavePreCaseImageCrop>()
            .ExecuteAsync(new(assetId, 0, CaseAssetRotation.Clockwise90, CaseAssetCrop.Full, actor, "closed-crop"),
                CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<ITagPreCaseImage>()
            .ExecuteAsync(new(assetId, ImageTagVocabulary.OverviewId, true, actor, "closed-tag"),
                CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => services
            .GetRequiredService<CorrectImageIntakeRegistration>().ExecuteAsync(
                new(detail.Record.Id, "AB12CDE", actor, closed.LifecycleVersion),
                CancellationToken.None));
        Assert.Equal(
            "XY34ZZZ",
            Assert.IsType<ImageIntakeDetail>(
                await store.GetAsync(detail.Record.Id, CancellationToken.None)).Record.NormalizedVehicleRegistration);
    }

    /// <summary>
    /// Pairing runs again on the corrected registration: a record that read a
    /// Case's plate wrongly joins the Case once staff correct it.
    /// </summary>
    [Fact]
    public async Task ACorrectedRegistrationPairsWithTheCaseItNowMatches()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await UploadImageAsync(factory, client);
        var caseOrigin = await UploadCaseOriginAsync(factory, client, "AUTO-LINK-01");
        var actor = StaffActor();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, receiptId, "XY34ZZZ", "pairing-correction-register");
        var caseId = await SeedCaseAsync(services, caseOrigin, "IMG26011",
            nameof(CaseLifecycleState.Review), "AB12CDE", CreatedAfterRegistration);
        var store = services.GetRequiredService<IImageIntakeStore>();
        var detail = Assert.IsType<ImageIntakeDetail>(
            await store.GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, detail.State);
        Assert.Null(detail.AssociatedCaseId);

        await services.GetRequiredService<CorrectImageIntakeRegistration>().ExecuteAsync(
            new(detail.Record.Id, "AB12CDE", actor, detail.LifecycleVersion)
            {
                EditLeaseToken = await ClaimImageEditLeaseAsync(
                    services, detail.Record.Id, detail.LifecycleVersion, actor, "pairing-correction-lease")
            },
            CancellationToken.None);

        var paired = Assert.IsType<ImageIntakeDetail>(
            await store.GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        Assert.Equal(caseId, paired.AssociatedCaseId);
    }

    [Fact]
    public async Task StaffImageIntakeMutationRequiresItsOwnLiveEditScope()
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(IntakeWebApplicationFactory.FixedUtcNow);
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            timeProvider: clock,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await UploadImageAsync(factory, client);
        var principalId = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "ALPHA");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, receiptId, "AB12CDE", "edit-scope-registration");
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var leases = services.GetRequiredService<IEditScopeLeases>();
        var detail = Assert.IsType<ImageIntakeDetail>(
            await queries.GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        var owner = StaffActor();

        await Assert.ThrowsAsync<EditScopeExpiredException>(() => store.SetPrincipalAsync(
            new(detail.Record.Id, principalId, owner, detail.LifecycleVersion),
            CancellationToken.None));

        var lease = await leases.ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, owner,
                "image-intake-scope-owner"),
            CancellationToken.None);
        var other = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, other,
                "image-intake-scope-other"),
            CancellationToken.None));

        // A colleague's scope is asked for: taking it over needs an unanswered request, so a
        // take-over before the request is made, or before its window closes, is refused.
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, other, "image-intake-scope-early-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None));
        var requests = services.GetRequiredService<IEditScopeRequests>();
        var raised = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, other,
                "image-intake-scope-takeover"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Pending, raised.Outcome);
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, other, "image-intake-scope-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None));
        clock.Advance(CaseEditAuthority.RequestAnswerWindow + TimeSpan.FromSeconds(1));
        var takeover = await leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, other, "image-intake-scope-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None);
        Assert.NotEqual(lease.Token, takeover.Token);
        Assert.Contains(await store.ListHistoryAsync(detail.Record.Id, CancellationToken.None),
            entry => entry.EventType == "edit_lease_taken_over");
        await Assert.ThrowsAsync<EditScopeConflictException>(() => store.SetPrincipalAsync(
            new(detail.Record.Id, principalId, owner, detail.LifecycleVersion)
            {
                EditLeaseToken = lease.Token
            },
            CancellationToken.None));
        var saved = await store.SetPrincipalAsync(
            new(detail.Record.Id, principalId, other, detail.LifecycleVersion)
            {
                EditLeaseToken = takeover.Token
            },
            CancellationToken.None);
        Assert.Equal(principalId, saved.PrincipalId);
        // The save kept the colleague's scope, so the earlier token is refused by it.
        await Assert.ThrowsAsync<EditScopeConflictException>(() => store.SetPrincipalAsync(
            new(detail.Record.Id, null, owner, saved.LifecycleVersion)
            {
                EditLeaseToken = lease.Token
            },
            CancellationToken.None));
    }

    /// <summary>
    /// A member of staff takes over an Image Intake scope the Automation Actor holds, and the
    /// history line names the Actor as AI, never by its grant id (operator, 15 and 16 October
    /// 2026).
    /// </summary>
    [Fact]
    public async Task StaffTakeOverOfAnAutomationHeldImageScopeNamesTheAutomationActorInHistory()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await UploadImageAsync(factory, client);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await RegisterAsync(services, receiptId, "AB12CDE", "automation-scope-registration");
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var leases = services.GetRequiredService<IEditScopeLeases>();
        var detail = Assert.IsType<ImageIntakeDetail>(
            await queries.GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        var automation = ActionActor.Automation($"grant:{Guid.NewGuid():N}");
        var staff = StaffActor();

        var held = await leases.ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, automation,
                "image-intake-scope-automation"),
            CancellationToken.None);
        var taken = await leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, staff, "image-intake-scope-staff-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None);

        Assert.NotEqual(held.Token, taken.Token);
        var history = Assert.Single(
            await store.ListHistoryAsync(detail.Record.Id, CancellationToken.None),
            entry => entry.EventType == "edit_lease_taken_over");
        Assert.Equal(ActorKind.Staff, history.Actor.Kind);
        Assert.Equal(staff.SubjectId, history.Actor.SubjectId);
        Assert.Equal("Edit lease taken over from AI.", history.Reason);
    }

    /// <summary>
    /// A colleague asks the member of staff holding a Vehicle images record's scope; the holder's
    /// Accept hands it over under a new token, in the record's history, and the old token is
    /// refused. A second colleague is refused while the first is being answered.
    /// </summary>
    [Fact]
    public async Task AcceptingARequestHandsTheImageScopeOverAndRecordsIt()
    {
        var (factory, services, detail) = await RegisteredRecordAsync("accept-request");
        using var _ = factory;
        var leases = services.GetRequiredService<IEditScopeLeases>();
        var requests = services.GetRequiredService<IEditScopeRequests>();
        var store = services.GetRequiredService<IImageIntakeStore>();
        var owner = StaffActor();
        var asker = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var third = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        var held = await leases.ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, owner, "accept-request-owner"),
            CancellationToken.None);
        var raised = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, asker, "accept-request-ask"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Pending, raised.Outcome);
        var request = Assert.IsType<CaseEditRequestSnapshot>(raised.Request);

        var again = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, asker, "accept-request-ask"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Pending, again.Outcome);
        Assert.Equal(request.Id, again.Request!.Id);
        var refused = await Assert.ThrowsAsync<EditScopeRequestRefusedException>(() => requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, third, "accept-request-third"),
            CancellationToken.None));
        Assert.Equal(CaseEditRequestRefusal.AlreadyAsked, refused.Refusal);

        // Only the holder, by their own token, answers.
        await Assert.ThrowsAnyAsync<Exception>(() => requests.AnswerRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, asker, request.Id,
                CaseEditRequestAnswer.Accepted, held.Token),
            CancellationToken.None));
        await requests.AnswerRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, owner, request.Id,
                CaseEditRequestAnswer.Accepted, held.Token),
            CancellationToken.None);

        var handed = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, asker, "accept-request-ask"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Accepted, handed.Outcome);
        var lease = Assert.IsType<EditScopeLease>(handed.Lease);
        Assert.NotEqual(held.Token, lease.Token);
        Assert.Equal(asker.SubjectId, lease.Holder);
        var history = Assert.Single(
            await store.ListHistoryAsync(detail.Record.Id, CancellationToken.None),
            entry => entry.EventType == "edit_lease_taken_over");
        Assert.StartsWith("Edit lease handed over to ", history.Reason, StringComparison.Ordinal);
        Assert.EndsWith(" at their request.", history.Reason, StringComparison.Ordinal);
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.HeartbeatAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, owner, held.Token),
            CancellationToken.None));
        await leases.HeartbeatAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, asker, lease.Token),
            CancellationToken.None);
    }

    /// <summary>
    /// A declined request ends the matter: the asker gets the refusal on asking again and cannot
    /// take the scope over, and a request the asker withdrew leaves nothing to take over by.
    /// </summary>
    [Fact]
    public async Task ADeclinedOrWithdrawnRequestNeverLetsTheAskerTakeOver()
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(IntakeWebApplicationFactory.FixedUtcNow);
        var (factory, services, detail) = await RegisteredRecordAsync("decline-request", clock);
        using var _ = factory;
        var leases = services.GetRequiredService<IEditScopeLeases>();
        var requests = services.GetRequiredService<IEditScopeRequests>();
        var owner = StaffActor();
        var asker = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var held = await leases.ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, owner, "decline-request-owner"),
            CancellationToken.None);

        var raised = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, asker, "decline-request-ask"),
            CancellationToken.None);
        await requests.AnswerRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, owner, raised.Request!.Id,
                CaseEditRequestAnswer.Declined, held.Token),
            CancellationToken.None);
        var declined = await Assert.ThrowsAsync<EditScopeRequestRefusedException>(() => requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, asker, "decline-request-ask"),
            CancellationToken.None));
        Assert.Equal(CaseEditRequestRefusal.Declined, declined.Refusal);
        clock.Advance(CaseEditAuthority.RequestAnswerWindow + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, asker, "decline-request-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None));

        // A new ask under a new key is a new request; withdrawing it leaves it unanswerable.
        var second = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, asker, "withdraw-request-ask"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Pending, second.Outcome);
        await requests.AnswerRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, asker, second.Request!.Id,
                CaseEditRequestAnswer.Withdrawn, LeaseToken: null),
            CancellationToken.None);
        clock.Advance(CaseEditAuthority.RequestAnswerWindow + TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, asker, "withdraw-request-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None));
    }

    /// <summary>
    /// Nobody is asked for a free scope or one the Automation Actor holds: the first is free to
    /// claim and the second is taken by staff at once.
    /// </summary>
    [Fact]
    public async Task ARequestOnAFreeOrAutomationHeldScopeIsAnsweredWithoutAsking()
    {
        var (factory, services, detail) = await RegisteredRecordAsync("free-request");
        using var _ = factory;
        var leases = services.GetRequiredService<IEditScopeLeases>();
        var requests = services.GetRequiredService<IEditScopeRequests>();
        var staff = StaffActor();
        var automation = ActionActor.Automation($"grant:{Guid.NewGuid():N}");

        var free = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, staff, "free-request-ask"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Free, free.Outcome);
        Assert.Null(free.Request);

        await leases.ClaimAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, automation, "free-request-automation"),
            CancellationToken.None);
        var automationHeld = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, staff, "free-request-automation-ask"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.AutomationHeld, automationHeld.Outcome);
        var taken = await leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, staff, "free-request-staff-takeover")
            {
                TakeOver = true
            },
            CancellationToken.None);
        Assert.Equal(staff.SubjectId, taken.Holder);

        // The Automation Actor asks the member of staff who now holds it, and never forces.
        var asked = await requests.RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, detail.Record.Id, detail.LifecycleVersion, automation, "free-request-automation-asks"),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Pending, asked.Outcome);
        await Assert.ThrowsAsync<EditScopeConflictException>(() => leases.ClaimAsync(
            new ClaimEditScopeRequest(EditScopeKind.ImageIntake, detail.Record.Id,
                detail.LifecycleVersion, automation, "free-request-automation-force")
            {
                TakeOver = true
            },
            CancellationToken.None));
    }

    internal static async Task<(IntakeWebApplicationFactory Factory, IServiceProvider Services, ImageIntakeDetail Detail)>
        RegisteredRecordAsync(string key, TimeProvider? clock = null)
    {
        var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            timeProvider: clock,
            recognitionEngine: new FakeVrmRecognitionEngine());
        var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await UploadImageAsync(factory, client);
        var services = factory.Services.CreateAsyncScope().ServiceProvider;
        await RegisterAsync(services, receiptId, "AB12CDE", $"{key}-registration");
        var detail = Assert.IsType<ImageIntakeDetail>(
            await services.GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        return (factory, services, detail);
    }

    private static async Task<Guid> UploadImageAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        return IntakeWebDriver.ReceiptId(upload);
    }

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string sender) =>
        new(
            id, null, chatJid, false, null, sender, null, at, "chat", null, null, false, "photos of the car", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static async Task<Guid> UploadCaseOriginAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client,
        string claimNumber)
    {
        var email = IntakeTestEvidence.CreateEmail(
            $"{claimNumber}.eml",
            $"QDOS instruction\r\nClaim Number: {claimNumber}\r\nVehicle Registration: AB12 CDE");
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            email.FileName,
            email.MediaType,
            email.Content);
        return IntakeWebDriver.ReceiptId(upload);
    }

    private static async Task RegisterAsync(
        IServiceProvider services,
        Guid receiptId,
        string registration,
        string operationKey)
    {
        var resolver = services.GetRequiredService<IImageIntakeOriginResolver>();
        var register = services.GetRequiredService<IRegisterImageIntake>();
        var origin = await resolver.ResolveOriginAsync(receiptId, CancellationToken.None);
        await register.ExecuteAsync(
            new(
                origin!,
                registration,
                StaffActor(),
                operationKey,
                "Staff confirmed the registration from the retained image."),
            CancellationToken.None);
    }

    internal static async Task<CaseEditLease> ClaimLeaseAsync(
        IServiceProvider services,
        Guid caseId,
        ActionActor actor,
        string operationKey)
    {
        await using var scope = services.CreateAsyncScope();
        var workflows = scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>();
        var workflow = await workflows.GetAsync(caseId, CancellationToken.None);
        return await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new ClaimCaseEditLeaseRequest(
                caseId,
                workflow!.Version,
                actor,
                operationKey),
            CancellationToken.None);
    }

    /// <summary>
    /// Runs one queued custody operation as the Worker would: the test host
    /// discards the queue publication.
    /// </summary>
    private static async Task ProcessCustodyWorkAsync(
        IServiceProvider services,
        string kind,
        Guid? imageIntakeId = null,
        Guid? caseId = null)
    {
        Guid workId;
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            workId = await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.Kind == kind
                    && (imageIntakeId == null || item.ImageIntakeId == imageIntakeId)
                    && (caseId == null || item.CaseId == caseId))
                .Select(item => item.Id)
                .SingleAsync();
        }

        await services.GetRequiredService<IProcessQueuedCustody>().ExecuteAsync(workId, CancellationToken.None);
    }

    private static async Task<string> ClaimImageEditLeaseAsync(
        IServiceProvider services,
        Guid imageIntakeId,
        long expectedVersion,
        ActionActor actor,
        string operationKey)
    {
        var lease = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.ImageIntake, imageIntakeId, expectedVersion, actor, operationKey) { TakeOver = true },
            CancellationToken.None);
        return lease.Token;
    }

    private static async Task<Guid> SeedCaseAsync(
        IServiceProvider services,
        Guid originReceiptId,
        string reference,
        string workflowState,
        string draftRegistration,
        DateTimeOffset? createdAtUtc = null)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory =
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var now = createdAtUtc ?? new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Image intake provider {reference}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {now})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({principalId}, {organizationId}, {reference}, {lineageId}, {true}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, OriginIntakeReceiptId, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2031}, {1}, {reference}, {"inspection"}, {"not_ready"}, {"pending"}, {originReceiptId}, {true}, {true}, {now}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({caseId}, {workflowState}, {0L}, {Guid.NewGuid()})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseDataSnapshots (WorkId, OriginIntakeReceiptId, OriginSourceChannel, OriginExternalReceiptToken, OriginSourceHash, OriginReceivedAtUtc, SourceReaderKey, SourceReaderVersion, ExtractionPolicyKey, ExtractionPolicyVersion, CompletenessPolicyKey, CompletenessPolicyVersion, CompletenessPolicySatisfied, AcceptedAtUtc) VALUES ({caseId}, {originReceiptId}, {"manual_upload"}, {reference}, {1.ToString("X64", CultureInfo.InvariantCulture)}, {now}, {"image-intake-test-reader"}, {"1"}, {"image-intake-fixture"}, {1}, {reference}, {1}, {true}, {now})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseMatchIndex (CaseId, PrincipalCode, NormalizedVrm, MatchPolicyKey, MatchPolicyVersion, UpdatedAtUtc) VALUES ({caseId}, {reference}, {draftRegistration}, {"image-intake-fixture"}, {1}, {now})");
        return caseId;
    }
}
