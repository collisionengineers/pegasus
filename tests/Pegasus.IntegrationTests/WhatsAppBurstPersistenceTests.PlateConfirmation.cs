using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Theory]
    [InlineData("AB12CDE", "linked", true)]
    [InlineData("AB12CD", "linked", true)]
    [InlineData("AB12CDE", "triage", true)]
    [InlineData("AB12CDE", "superseded-fact", false)]
    [InlineData("AB12CDF", "linked", false)]
    [InlineData("AB12CDE", "system", false)]
    [InlineData("AB12CDE", "automation", true)]
    [InlineData("AB12CDE", "other-chat", false)]
    [InlineData("AB12CDE", "unlinked", false)]
    [InlineData("AB12CDE", "ended-link", false)]
    [InlineData("AB12CDE", "future-link", false)]
    [InlineData("AB12CDE", "suggestion-only", false)]
    [InlineData("AB12CDE", "archived", false)]
    [InlineData("AB12CD", "ambiguous", false)]
    public async Task OnlyOneMatchingChatRegistrationCanConfirmTheLargestPlate(
        string read, string link, bool identifies)
    {
        var statements = new SqlStatementCounter();
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock,
            recognitionEngine: new ForegroundPlate(read), commandInterceptor: statements);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = link == "triage"
            ? (await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
                new(LinkActor(), "triage", "QDOS", CaseType.Triage, new(VehicleRegistration: "AB12CDE")), default)).CaseId
            : await CreateDestinationAsync(services, link == "superseded-fact" ? "XY34ZZZ" : "AB12CDE");
        await EarlierRequestAsync(database);
        if (link != "unlinked")
        {
            await LinkAsync(database, target, "request", ended: link == "ended-link");
        }
        await using var db = await database.CreateContextAsync();
        if (link == "archived")
        {
            var workflow = await db.CaseWorkflows.SingleAsync(row => row.CaseId == target);
            workflow.ArchivedAtUtc = At;
            workflow.ArchivedByKind = nameof(ActorKind.Staff);
            workflow.ArchivedBySubjectId = "staff-1";
            workflow.ArchivedByRolesJson = "[]";
            workflow.ArchiveReason = "test";
            await db.SaveChangesAsync();
        }
        else if (link == "system")
        {
            var automatic = await db.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync();
            automatic.LinkedByActor = WhatsAppCaseAssociationPolicy.SystemActorId;
            automatic.LinkReason = WhatsAppCaseAssociationPolicy.ImageCorrespondenceReason;
            await db.SaveChangesAsync();
        }
        else if (link == "automation")
        {
            var automatic = await db.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync();
            automatic.LinkedByActor = "pegasus-automation";
            await db.SaveChangesAsync();
        }
        else if (link == "other-chat")
        {
            // The burst arrives in the usual chat. Put the linked request
            // in a separate one before the burst is retained.
            var other = await db.Set<WhatsAppChatEntity>().SingleAsync();
            other.ChatJid = "447700900301@s.whatsapp.net";
            await db.SaveChangesAsync();
        }
        else if (link == "future-link")
        {
            var future = await db.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync();
            future.LinkedAtUtc = clock.GetUtcNow().AddMinutes(1);
            await db.SaveChangesAsync();
        }
        else if (link == "superseded-fact")
        {
            // Staff confirmed a different registration on the current work.
            // The older instruction fact alone matches the photograph.
            var confirmed = await db.CaseDataFields.SingleAsync(row => row.WorkId == target
                && row.FieldName == CaseDataFieldNames.VehicleRegistration && row.ValueKind == CaseDataCodes.Confirmed);
            Assert.Equal("XY34ZZZ", confirmed.Value);
            db.CaseDataFields.Add(new()
            {
                WorkId = target,
                FieldName = confirmed.FieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = confirmed.ValueType,
                Value = "AB12CDE",
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "instruction",
                SourceLabel = "Instruction",
                PolicyKey = "test",
                PolicyVersion = 1
            });
            await db.SaveChangesAsync();
        }
        else if (link == "suggestion-only")
        {
            // A matching index row by itself is insufficient evidence.
            var field = await db.CaseDataFields.SingleAsync(row => row.WorkId == target
                && row.FieldName == CaseDataFieldNames.VehicleRegistration);
            db.CaseDataFields.Remove(field);
            await db.SaveChangesAsync();
            field.ValueKind = CaseDataCodes.Suggestion;
            field.ConfirmedByActor = null;
            field.ConfirmedAtUtc = null;
            db.CaseDataFields.Add(field);
            await db.SaveChangesAsync();
        }
        else if (link == "ambiguous")
        {
            var second = await CreateDestinationAsync(services, "AB12CDF");
            await LinkAsync(database, second, "request", operationKey: "second-case");
        }

        statements.Reset();
        await SettlePicturesAsync(database, services);
        Assert.Equal(1, ChatRegistrationReads(statements));
        var suggestion = await db.ImageVrmSuggestions.SingleAsync(row => row.SuggestedRegistration != null);
        Assert.Equal(read, suggestion.SuggestedRegistration);
        Assert.Equal(0.74, suggestion.Confidence);
        Assert.Null(await db.Set<WhatsAppBurstClaimEntity>().Select(row => row.DeclaredCaseId).SingleAsync());
        if (identifies)
        {
            Assert.Empty(await db.UnidentifiedItems.ToListAsync());
            var images = await db.ImageIntakes.AsNoTracking().SingleAsync();
            Assert.Equal("AB12CDE", images.NormalizedVehicleRegistration);
            // A stale pass that saw the chat before the link cannot add
            // an Unidentified item after this registration has won.
            var groupId = images.SubmissionGroupId!.Value;
            var attempt = await services.GetRequiredService<IRegisterUnidentified>().ExecuteIfEligibleAsync(
                new(UnidentifiedOrigin.SubmissionGroup(groupId), UnidentifiedReasonCode.NoUsableIdentification,
                    "group_no_accepted_vrm", ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
                    $"unidentified:image-group:{groupId:N}", At), default);
            Assert.True(attempt.Suppressed);
            Assert.Empty(await db.UnidentifiedItems.ToListAsync());
            var pairing = await services.GetRequiredService<IImageIntakeCasePairing>().ReconcileAsync(10, default);
            Assert.Equal(0, pairing.Failures);
            Assert.Equal(target, await db.ImageIntakes.Select(row => row.MergedIntoCaseId).SingleAsync());
        }
        else
        {
            Assert.Empty(await db.ImageIntakes.ToListAsync());
            var item = await db.UnidentifiedItems.AsNoTracking().SingleAsync();
            Assert.Equal(nameof(UnidentifiedReasonCode.NoUsableIdentification), item.ReasonCode);
            if (link == "unlinked")
            {
                // A pass with two new confirmations would see a conflict.
                var stale = await services.GetRequiredService<IRegisterUnidentified>().ExecuteIfEligibleAsync(
                    new(UnidentifiedOrigin.SubmissionGroup(item.OriginId), UnidentifiedReasonCode.ConflictingIdentification,
                        "conflicting_vrms", ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
                        $"unidentified:image-group:{item.OriginId:N}", At), default);
                Assert.True(stale.Suppressed);
                // A late link to the earlier request cannot change the
                // burst's first outcome when a completed member is redelivered.
                await LinkAsync(database, target, "request");
                await IntakeWebDriver.ReplayCompletedWorkAsync(services, suggestion.IntakeReceiptId);
                Assert.Empty(await db.ImageIntakes.ToListAsync());
                Assert.Equal(item.Id, await db.UnidentifiedItems.Select(row => row.Id).SingleAsync());
            }
        }
    }

    [Fact]
    public async Task StaffChosenPicturesDoNotUseLinkedChatToConfirmAnUnsurePlate()
    {
        using var host = new IntakeWebApplicationFactory("Development", true, new SweepClock(),
            recognitionEngine: new ForegroundPlate("AB12CDE"));
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "AB12CDE");
        await EarlierRequestAsync(database);
        await LinkAsync(database, target, "request");
        await ApplyAsync(database, Image("shot-0", At), Image("shot-1", At.AddSeconds(10)));
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "shot-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "shot-1", MultiFormatFixture.Photograph(2), At.AddSeconds(10));
        var first = await MessageIdAsync(database, "shot-0");
        var second = await MessageIdAsync(database, "shot-1");
        var chosen = await StoreOf(database).ClaimChosenAsync(
            ChosenBy, "strict-upload", await ChatIdAsync(database), [first, second], At, default);
        Assert.All(chosen, item => Assert.Equal(WhatsAppSendOutcome.Sent, item.Outcome));
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var settle = new SettleWhatsAppMediaBursts(bursts, staging, services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)));
        Assert.Equal(2, (await settle.ExecuteAsync(5, default)).Images);
        await using var db = await database.CreateContextAsync();
        var staged = await db.IntakeSubmissionGroupMembers.Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.True(await db.Set<WhatsAppBurstClaimEntity>().Select(row => row.StaffChosen).SingleAsync());
        Assert.Empty(await db.ImageIntakes.ToListAsync());
        Assert.Equal(nameof(UnidentifiedReasonCode.NoUsableIdentification),
            (await db.UnidentifiedItems.SingleAsync()).ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIncompleteBurstCanFinishAfterTheSweepHasHeldItsFirstPicture(bool recognitionFails)
    {
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock,
            recognitionEngine: recognitionFails ? new FailedSecondPlate() : new FakeVrmRecognitionEngine("AB12CDE"));
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var staged = await SubmitPicturesAsync(database, services, separate: false);
        // Dispatch without draining. The sweep must run between the two
        // jobs, whichever order the queue would normally have picked.
        var dispatch = new DispatchPendingIntakeWork(services.GetRequiredService<IIntakeWorkStore>(),
            new IntakeWebDriver.NoOpIntakeWorkEnqueuer(), clock);
        await dispatch.ExecuteCommittedAsync(staged[0]);
        await dispatch.ExecuteCommittedAsync(staged[1]);
        var processor = IntakeWebDriver.CreateProcessor(services);
        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, await processor.ExecuteAsync(staged[0]));

        // The window uses SQL's clock, independent of the test clock.
        // Backdate the submission as for pictures arriving late from the reader.
        await using var db = await database.CreateContextAsync();
        var received = DateTimeOffset.UtcNow - IntakeEscapeWindow.Length - TimeSpan.FromMinutes(5);
        Assert.Equal(1, await db.IntakeSubmissionGroups.ExecuteUpdateAsync(update =>
            update.SetProperty(group => group.ReceivedAtUtc, received)));
        var sweep = ActivatorUtilities.CreateInstance<ReconcileGroupedImageIntake>(services, processor);
        var pass = await sweep.ExecuteAsync(10);
        Assert.Equal(0, pass.Failures);
        Assert.Equal(1, pass.Escaped);
        var timeout = await db.UnidentifiedItems.AsNoTracking().SingleAsync();
        Assert.Equal("group_processing_incomplete", timeout.SafeDetail);
        Assert.Equal(nameof(UnidentifiedState.Open), timeout.State);

        Assert.Equal(QueuedIntakeProcessingOutcome.Completed, await processor.ExecuteAsync(staged[1]));
        var reconciled = await services.GetRequiredService<ReconcileUnidentifiedDestinations>().ExecuteAsync(10);
        Assert.Equal(0, reconciled.Failures);
        var item = await db.UnidentifiedItems.AsNoTracking().SingleAsync();
        Assert.Equal(timeout.Id, item.Id);
        Assert.Equal(timeout.SafeDetail, item.SafeDetail);
        if (recognitionFails)
        {
            Assert.Empty(await db.ImageIntakes.ToListAsync());
            Assert.Equal(nameof(UnidentifiedState.Open), item.State);
            Assert.True(await db.ImageVrmSuggestions.AnyAsync(row =>
                row.Outcome == "technical_failure"));
        }
        else
        {
            var images = await db.ImageIntakes.SingleAsync();
            Assert.Equal(timeout.OriginId, images.SubmissionGroupId);
            Assert.Equal("AB12CDE", images.NormalizedVehicleRegistration);
            Assert.Equal(nameof(UnidentifiedState.Resolved), item.State);
            Assert.Equal(nameof(UnidentifiedResolutionTargetKind.ImageIntake), item.ResolutionTargetKind);
            Assert.Equal(images.Id.ToString("N"), item.ResolutionTargetId);
        }
    }

    [Theory]
    [InlineData(0.70, 1)]
    [InlineData(0.80, 0)]
    public async Task TheChatIsReadOnceForSeveralUnsurePhotographsAndNeverForConfidentOnes(
        double confidence, int reads)
    {
        var statements = new SqlStatementCounter();
        using var host = new IntakeWebApplicationFactory("Development", true, new SweepClock(),
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence), commandInterceptor: statements);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "XY34ZZZ");
        await EarlierRequestAsync(database);
        await LinkAsync(database, target, "request");
        statements.Reset();
        await SettlePicturesAsync(database, services);
        Assert.Equal(reads, ChatRegistrationReads(statements));
        await using var db = await database.CreateContextAsync();
        Assert.Equal(2, await db.ImageVrmSuggestions.CountAsync(row => row.SuggestedRegistration == "AB12CDE"));
        if (reads == 0)
        {
            Assert.Equal("AB12CDE", await db.ImageIntakes.Select(row => row.NormalizedVehicleRegistration).SingleAsync());
        }
        else
        {
            Assert.Empty(await db.ImageIntakes.ToListAsync());
        }
    }

    [Fact]
    public async Task ALinkedChatCannotConfirmTheSameUnsureReadInMailedPhotographs()
    {
        var statements = new SqlStatementCounter();
        using var host = new IntakeWebApplicationFactory("Development", true, new SweepClock(),
            recognitionEngine: new ForegroundPlate("AB12CDE"), commandInterceptor: statements);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "AB12CDE");
        await EarlierRequestAsync(database);
        await LinkAsync(database, target, "request");
        var email = IntakeTestEvidence.CreateEmail("photos.eml", "Vehicle photographs attached.",
            senderAddress: "unknown@example.invalid", subject: "Vehicle photographs",
            attachments: [
                ("vehicle-1.jpg", "image/jpeg", MultiFormatFixture.Photograph(1)),
                ("vehicle-2.jpg", "image/jpeg", MultiFormatFixture.Photograph(2))
            ]);
        statements.Reset();
        var id = await MailboxIntakeTestData.SubmitAndProcessAsync(services, email);
        Assert.Equal(0, ChatRegistrationReads(statements));
        await using var db = await database.CreateContextAsync();
        var suggestion = await db.ImageVrmSuggestions.SingleAsync(row => row.IntakeReceiptId == id
            && row.SuggestedRegistration != null);
        Assert.Equal("AB12CDE", suggestion.SuggestedRegistration);
        Assert.Equal(0.74, suggestion.Confidence);
        Assert.Empty(await db.ImageIntakes.ToListAsync());
        Assert.False(await db.IntakeManualAssociations.AnyAsync(row => row.IntakeReceiptId == id));
        Assert.False(await db.CaseIntakeLinks.AnyAsync(row => row.IntakeReceiptId == id));
    }

    private static int ChatRegistrationReads(SqlStatementCounter statements) =>
        statements.CountContaining("[WhatsAppBurstClaims]", "[WhatsAppMessageCaseLinks]", "[CaseDataFields]");

    private static Task EarlierRequestAsync(LocalDbTestDatabase database) =>
        ApplyAtAsync(database, At.AddDays(-3), Image("request", At.AddDays(-3)) with
        {
            MessageType = "chat", MimeType = null, FileSize = null, Body = "Pictures please."
        });

    private sealed class FailedSecondPlate : IVrmRecognitionEngine
    {
        public Task<VrmRecognitionResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken) =>
            imageBytes.Span.SequenceEqual(MultiFormatFixture.Photograph(2))
                ? Task.FromResult(new VrmRecognitionResult(VrmRecognitionOutcomeKind.TechnicalFailure,
                    [], "fake-engine", "1", "fake", "recognition_failure", "Test failure."))
                : new FakeVrmRecognitionEngine("AB12CDE").RecognizeAsync(imageBytes, cancellationToken);
    }

    private sealed class ForegroundPlate(string read) : IVrmRecognitionEngine
    {
        public Task<VrmRecognitionResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken) =>
            imageBytes.Span.SequenceEqual(MultiFormatFixture.Photograph(1))
                ? Task.FromResult(new VrmRecognitionResult(VrmRecognitionOutcomeKind.Suggested,
                    [new("ZZ99ZZZ", "ZZ99ZZZ", 0.828, new(0, 0, 73, 43)), new(read, read, 0.74, new(0, 0, 240, 104))],
                    "fake-engine", "1", "fake"))
                : new FakeVrmRecognitionEngine().RecognizeAsync(imageBytes, cancellationToken);
    }
}
