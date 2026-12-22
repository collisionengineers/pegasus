using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Core.Tests.Intake;

public sealed class AllocateDefinitiveIntakeTests
{
    [Fact]
    public async Task AutomaticAllocationUsesPersistedTypedCaseType()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);

        var result = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        Assert.Equal(CaseType.Inspection, Assert.Single(accept.Requests).CaseType);
        Assert.Equal(IntakeAllocationAttemptKind.Automatic, store.Current?.Kind);
    }

    [Fact]
    public async Task ManualUploadDoesNotAllocateBeforeStaffAcceptsTheProposal()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS") with
        {
            SourceIdentity = new(IntakeSourceChannel.ManualUpload, "manual-proposal")
        };
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);

        var result = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.Null(result);
        Assert.Null(store.Current);
        Assert.Empty(accept.Requests);
    }

    [Fact]
    public async Task FailedAutomaticAttemptIsDurableAndIsNotRetriedInBackground()
    {
        var receipt = Receipt(CaseType.Inspection, "MISSING");
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance(new PrincipalUnavailableException("MISSING"));
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);

        var first = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());
        var replay = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, first?.State.Status);
        Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, first?.State.FailureKind);
        Assert.True(replay?.IsSuppressed);
        Assert.Single(accept.Requests);
    }

    /// <summary>
    /// A staff create or retry is casework: a member of staff with
    /// a casework role or the Automation Actor, which holds casework without
    /// staff roles. A system worker and a Principal are refused before
    /// anything is attempted.
    /// </summary>
    [Fact]
    public async Task OnlyCaseworkActorsInvokeStaffCreateAndRetry()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var store = new RecordingAllocationStore();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            store,
            new RecordingAcceptance(),
            TimeProvider.System);

        foreach (var refused in new[]
        {
            ActionActor.SystemWorker("worker"),
            ActionActor.Principal(Guid.NewGuid())
        })
        {
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => sut.RetryAsync(new(
                receipt.Id,
                receipt.Version,
                Guid.NewGuid(),
                refused,
                "retry:test",
                "Controlled retry.")));
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => sut.AttemptStaffCreateAsync(new(
                receipt.Id,
                receipt.Version,
                refused,
                "create:test",
                CaseType.Inspection,
                "QDOS",
                new(InstructionComplete: true, ImagesComplete: false))));
        }

        Assert.Null(store.Current);
    }

    [Fact]
    public async Task TheAutomationActorCreatesACaseFromAReceivedItemInItsOwnName()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            accept,
            TimeProvider.System);

        var created = await sut.AttemptStaffCreateAsync(new(
            receipt.Id,
            receipt.Version,
            ActionActor.Automation("grant-1"),
            "mcp:accept-1",
            CaseType.Inspection,
            "qdos",
            new(InstructionComplete: true, ImagesComplete: false)));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, created.State.Status);
        var request = Assert.Single(accept.Requests);
        Assert.Equal(ActorKind.Automation, request.Actor.Kind);
        Assert.Equal("grant-1", request.Actor.SubjectId);
        Assert.Equal("QDOS", request.PrincipalCode);
    }

    [Fact]
    public async Task TheAutomationActorRetriesAFailedAllocationWithTheSameCommand()
    {
        var receipt = Receipt(CaseType.Audit, "QDOS");
        var evidenceId = Guid.NewGuid();
        var accept = new RecordingAcceptance(new InvalidOperationException("transient fault"));
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            accept,
            TimeProvider.System,
            new EvidenceQueries(receipt.Id, evidenceId));

        var failed = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());
        accept.Failure = null;
        var retried = await sut.RetryAsync(new(
            receipt.Id,
            receipt.Version,
            failed!.State.AttemptId,
            ActionActor.Automation("grant-1"),
            "mcp:retry-1",
            "Retry after the fault cleared."));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.Equal(ActorKind.Automation, accept.Requests[1].Actor.Kind);
        Assert.Equal(evidenceId, accept.Requests[1].StandaloneAuditEvidenceId);
    }

    /// <summary>
    /// A Principal API submission is accepted or rejected when it
    /// arrives, so neither a member of staff nor the Automation Actor creates
    /// its Case. Nothing is attempted and no note is written; the reasoned
    /// retry of its own allocation stays open (below).
    /// </summary>
    [Fact]
    public async Task AStaffCreateOfAPrincipalSubmissionIsRefused()
    {
        var receipt = PrincipalApiReceipt();
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance();
        var notes = new RecordingNotes();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            store,
            accept,
            TimeProvider.System,
            principalSubmissionBindings: new Bindings(receipt.SourceIdentity, Guid.NewGuid(), "Keys are in the office."),
            caseNotes: notes);

        foreach (var actor in new[] { ActionActor.Automation("grant-1"), ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]) })
        {
            await Assert.ThrowsAsync<PrincipalSubmissionNotSortableException>(() => sut.AttemptStaffCreateAsync(new(
                receipt.Id,
                receipt.Version,
                actor,
                "create:principal-submission",
                CaseType.Inspection,
                "OTHER",
                new(InstructionComplete: true, ImagesComplete: false))));
        }

        Assert.Null(store.Current);
        Assert.Empty(accept.Requests);
        Assert.Empty(notes.Requests);
    }

    [Fact]
    public async Task ARetriedAllocationOfAPrincipalSubmissionWritesThePrincipalsNoteOnce()
    {
        var receipt = PrincipalApiReceipt();
        var notes = new RecordingNotes();
        var accept = new RecordingAcceptance(new InvalidOperationException("transient fault"));
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            accept,
            TimeProvider.System,
            principalSubmissionBindings: new Bindings(receipt.SourceIdentity, Guid.NewGuid(), "Call before visiting."),
            caseNotes: notes);

        var failed = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());
        Assert.Empty(notes.Requests);
        accept.Failure = null;
        var retried = await sut.RetryAsync(new(
            receipt.Id,
            receipt.Version,
            failed!.State.AttemptId,
            ActionActor.Automation("grant-1"),
            "mcp:retry-note",
            "Retry after the fault cleared."));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        var note = Assert.Single(notes.Requests);
        Assert.Equal("Call before visiting.", note.Note);
        Assert.Equal($"principal-note:{receipt.Id:N}", note.OperationKey);
    }

    [Fact]
    public async Task AStaffCreatedCaseFromMailWritesNoPrincipalNote()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var notes = new RecordingNotes();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            new RecordingAcceptance(),
            TimeProvider.System,
            principalSubmissionBindings: new Bindings(receipt.SourceIdentity, Guid.NewGuid(), "Not for mail."),
            caseNotes: notes);

        await sut.AttemptStaffCreateAsync(new(
            receipt.Id,
            receipt.Version,
            ActionActor.Automation("grant-1"),
            "mcp:accept-mail",
            CaseType.Inspection,
            "QDOS",
            new(InstructionComplete: true, ImagesComplete: false)));

        Assert.Empty(notes.Requests);
    }

    [Fact]
    public async Task UnexpectedFailureIsSafeAndRecoverable()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var unexpectedSut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            new RecordingAcceptance(new InvalidDataException("private failure detail")),
            TimeProvider.System);

        var unexpected = await unexpectedSut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.Equal(IntakeAllocationFailureKind.Unexpected, unexpected?.State.FailureKind);
        Assert.Equal(IntakeAllocationRecoveryDisposition.ReloadThenRetry, unexpected?.State.RecoveryDisposition);
        Assert.Equal("The case could not be created. No reference was allocated.", unexpected?.State.SafeReason);
        Assert.DoesNotContain("private", unexpected?.State.SafeReason, StringComparison.OrdinalIgnoreCase);
    }

    // A standalone Audit that failed automatic allocation for an
    // unclassified reason has no manual creation route, so the failure must
    // be staff-retryable, and the retry must hand acceptance the identical
    // command — same receipt version, same retained evidence — rather than
    // anything the staff member could have reshaped.
    [Fact]
    public async Task UnexpectedAutomaticAuditFailureIsRetriedWithTheSameCommand()
    {
        var receipt = Receipt(CaseType.Audit, "QDOS");
        var evidenceId = Guid.NewGuid();
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance(new InvalidOperationException("transient fault"));
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            store,
            accept,
            TimeProvider.System,
            new EvidenceQueries(receipt.Id, evidenceId));

        var failed = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());
        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, failed?.State.Status);
        Assert.True(failed?.State.CanRetry);

        accept.Failure = null;
        var retried = await sut.RetryAsync(new(
            receipt.Id,
            receipt.Version,
            failed!.State.AttemptId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            "retry:unclassified-fault",
            "Retry after the fault cleared."));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.Equal(2, accept.Requests.Count);
        Assert.Equal(CaseType.Audit, accept.Requests[1].CaseType);
        Assert.Equal(evidenceId, accept.Requests[1].StandaloneAuditEvidenceId);
        Assert.Equal(accept.Requests[0].ExpectedVersion, accept.Requests[1].ExpectedVersion);
        Assert.Equal(accept.Requests[0].Completeness, accept.Requests[1].Completeness);
    }

    [Fact]
    public async Task CancellationIsRethrownAndDoesNotLeaveAnAttempt()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var store = new RecordingAllocationStore();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            store,
            new RecordingAcceptance(new OperationCanceledException()),
            TimeProvider.System);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.AttemptAutomaticAsync(receipt, Guid.NewGuid()));

        Assert.Null(store.Current);
    }

    [Fact]
    public async Task AutomaticAllocationRejectsMissingAcceptedRoute()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS") with
        {
            MailRouteDecision = null
        };
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            new RecordingAcceptance(),
            TimeProvider.System);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AttemptAutomaticAsync(receipt, Guid.NewGuid()));

        Assert.Contains("accepted principal route", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AutomaticAllocationRejectsRouteDraftPrincipalMismatch()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS") with
        {
            InstructionDraft = new("OTHER", null, null, null, null, null, null, null, null, null)
        };
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            new RecordingAcceptance(),
            TimeProvider.System);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AttemptAutomaticAsync(receipt, Guid.NewGuid()));

        Assert.Contains("does not match", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // Automatic allocation used to assert ImagesComplete: true as a
    // constant, so an audit with an instruction, a report and no photographs
    // was born Review-ready. These drive AttemptAutomaticAsync and assert on what
    // acceptance actually received, so they prove the wiring rather than
    // re-implementing it.
    [Fact]
    public async Task AnInstructionCarryingNoPhotographsIsNotImageComplete()
    {
        var receipt = Receipt(
            CaseType.Audit,
            "QDOS",
            Asset("49378_1_LtrtoAuditEngin.pdf", "application/pdf", IntakeAssetKind.Attachment, 82_000),
            Asset("Bodyshopreport119508-V1.pdf", "application/pdf", IntakeAssetKind.Attachment, 240_000));
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt), new RecordingAllocationStore(), accept, TimeProvider.System);

        await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        var completeness = Assert.Single(accept.Requests).Completeness;
        Assert.False(completeness.InstructionComplete);
        Assert.False(completeness.ImagesComplete);
    }

    [Fact]
    public async Task AnInstructionCarryingAGenuinePhotographIsImageComplete()
    {
        var receipt = Receipt(
            CaseType.Inspection,
            "QDOS",
            Asset("damage-1.jpg", "image/jpeg", IntakeAssetKind.Attachment, 1_400_000, 4032, 3024));
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt), new RecordingAllocationStore(), accept, TimeProvider.System);

        await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.True(Assert.Single(accept.Requests).Completeness.ImagesComplete);
    }

    [Fact]
    public async Task PhotographsSentInlineInTheBodyAreImageComplete()
    {
        // Operator, 26 October 2026: an inline image is judged by the same
        // photograph rule as an attachment, so a sender who puts the damage
        // photographs in the HTML body has sent the Case its images.
        var receipt = Receipt(
            CaseType.Inspection,
            "QDOS",
            Asset("inline-damage.jpg", "image/jpeg", IntakeAssetKind.InlineImage, 900_000, 3000, 2000));
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt), new RecordingAllocationStore(), accept, TimeProvider.System);

        await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.True(Assert.Single(accept.Requests).Completeness.ImagesComplete);
    }

    [Theory]
    [InlineData("PCH", CaseType.Inspection, CaseType.Inspection)]
    [InlineData("PCH", CaseType.Audit, CaseType.Inspection)]
    [InlineData("QDOS", CaseType.Inspection, CaseType.Inspection)]
    [InlineData("QDOS", CaseType.Audit, CaseType.Audit)]
    [InlineData("OTHER", CaseType.Inspection, CaseType.Inspection)]
    public async Task AutomaticAllocationStartsEveryPchInstructionWithAnInspection(
        string principalCode, CaseType classified, CaseType created)
    {
        var receipt = Receipt(classified, principalCode);
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance();
        var evidenceId = Guid.NewGuid();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System,
            new EvidenceQueries(receipt.Id, evidenceId));

        var result = await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        var request = Assert.Single(accept.Requests);
        Assert.Equal(created, request.CaseType);
        Assert.Equal(created == CaseType.Audit ? evidenceId : (Guid?)null, request.StandaloneAuditEvidenceId);
        Assert.Equal(created, result?.State.AttemptedCaseType);
        Assert.Equal(created, store.Current?.Command.CaseType);
    }

    [Theory]
    [InlineData("PCH", ActorKind.Automation, IntakeSourceChannel.Mailbox, CaseType.Audit, CaseType.Inspection)]
    [InlineData("PCH", ActorKind.Staff, IntakeSourceChannel.Mailbox, CaseType.Audit, CaseType.Audit)]
    [InlineData("PCH", ActorKind.Automation, IntakeSourceChannel.ManualUpload, CaseType.Audit, CaseType.Inspection)]
    [InlineData("PCH", ActorKind.Automation, IntakeSourceChannel.Mailbox, CaseType.Inspection, CaseType.Inspection)]
    [InlineData("QDOS", ActorKind.Automation, IntakeSourceChannel.Mailbox, CaseType.Audit, CaseType.Audit)]
    [InlineData("QDOS", ActorKind.Staff, IntakeSourceChannel.Mailbox, CaseType.Inspection, CaseType.Inspection)]
    [InlineData("QDOS", ActorKind.Automation, IntakeSourceChannel.ManualUpload, CaseType.Inspection, CaseType.Inspection)]
    public async Task ThePchRuleCoversMailAndUploadAndKeepsStaffsChoice(
        string principalCode, ActorKind kind, IntakeSourceChannel channel, CaseType requested, CaseType created)
    {
        var receipt = Receipt(CaseType.Audit, principalCode) with
        {
            SourceIdentity = new(channel, "source-token")
        };
        var evidenceId = Guid.NewGuid();
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt), new RecordingAllocationStore(), accept, TimeProvider.System);

        await sut.AttemptStaffCreateAsync(new(
            receipt.Id,
            receipt.Version,
            Chooser(kind),
            "create:pch",
            requested,
            principalCode,
            new(InstructionComplete: true, ImagesComplete: false),
            requested == CaseType.Audit || principalCode == "PCH" ? evidenceId : null));

        var request = Assert.Single(accept.Requests);
        Assert.Equal(created, request.CaseType);
        Assert.Equal(created == CaseType.Audit ? evidenceId : (Guid?)null, request.StandaloneAuditEvidenceId);
        // A reviewed request still leaves this registration-only draft incomplete.
        Assert.False(request.Completeness.InstructionComplete);
    }

    // "Keep PCH's declared type": the Principal API states its own.
    [Theory]
    [InlineData("PCH", CaseType.Inspection)]
    [InlineData("PCH", CaseType.Audit)]
    [InlineData("QDOS", CaseType.Inspection)]
    public async Task PrincipalApiKeepsItsDeclaredType(string principalCode, CaseType declared)
    {
        var receipt = Receipt(declared, principalCode) with
        {
            SourceIdentity = new(IntakeSourceChannel.PrincipalApi, "submission-token")
        };
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(receipt),
            new RecordingAllocationStore(),
            accept,
            TimeProvider.System,
            principalSubmissionBindings: new Bindings(receipt.SourceIdentity, Guid.NewGuid(), "Declared.", principalCode, declared));

        await sut.AttemptAutomaticAsync(receipt, Guid.NewGuid());

        Assert.Equal(declared, Assert.Single(accept.Requests).CaseType);
    }

    // The attempts seeded here recorded an Audit, as one made before
    // the rule did. The retry takes the rule of whoever chose the type.
    [Theory]
    [InlineData("PCH", IntakeAllocationAttemptKind.Automatic, ActorKind.SystemWorker, ActorKind.Staff, CaseType.Inspection)]
    [InlineData("PCH", IntakeAllocationAttemptKind.StaffCreate, ActorKind.Automation, ActorKind.Automation, CaseType.Inspection)]
    [InlineData("PCH", IntakeAllocationAttemptKind.StaffCreate, ActorKind.Staff, ActorKind.Automation, CaseType.Audit)]
    [InlineData("QDOS", IntakeAllocationAttemptKind.Automatic, ActorKind.SystemWorker, ActorKind.Staff, CaseType.Audit)]
    [InlineData("QDOS", IntakeAllocationAttemptKind.StaffCreate, ActorKind.Automation, ActorKind.Automation, CaseType.Audit)]
    [InlineData("QDOS", IntakeAllocationAttemptKind.StaffCreate, ActorKind.Staff, ActorKind.Automation, CaseType.Audit)]
    public async Task ARetriedAuditFollowsWhoeverChoseItsType(
        string principalCode, IntakeAllocationAttemptKind kind, ActorKind chosenBy, ActorKind retriedBy, CaseType created)
    {
        var receipt = Receipt(CaseType.Audit, principalCode);
        var store = new RecordingAllocationStore();
        var failed = store.SeedFailed(kind, PreviousAudit(receipt, principalCode), Chooser(chosenBy));
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);
        var request = new RetryIntakeAllocationRequest(
            receipt.Id, receipt.Version, failed.Id, Chooser(retriedBy), "retry:pch", "Retry.");

        var retried = await sut.RetryAsync(request);
        var replayed = await sut.RetryAsync(request);

        Assert.Equal(created, Assert.Single(accept.Requests).CaseType);
        Assert.Equal(created, retried.State.AttemptedCaseType);
        Assert.True(replayed.IsReplay);
    }

    [Fact]
    public async Task ARecordedRetryKeepsItsIdentityAfterItsWorkTypeIsConverted()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var (store, failed) = FailedAttemptOf(receipt);
        var staff = Chooser(ActorKind.Staff);
        var attempt = store.SeedFailed(
            IntakeAllocationAttemptKind.StaffRetry, PlainInspection(receipt), staff, "retry:converted");
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);
        var request = new RetryIntakeAllocationRequest(
            receipt.Id, receipt.Version, failed.Id, staff, attempt.OperationKey, attempt.Reason);

        var replayed = await sut.RetryAsync(request);

        Assert.True(replayed.IsReplay);
        Assert.Equal(attempt.Id, replayed.State.AttemptId);
        Assert.Equal(attempt.CommandHash, store.Current?.CommandHash);
        await Assert.ThrowsAsync<IntakeAllocationOperationConflictException>(
            () => sut.RetryAsync(request with { Reason = "Changed." }));
        await Assert.ThrowsAsync<IntakeAllocationOperationConflictException>(
            () => sut.RetryAsync(request with { Actor = Chooser(ActorKind.Staff) }));
        await Assert.ThrowsAsync<IntakeAllocationOperationConflictException>(() =>
            sut.RetryAsync(request with { Actor = ActionActor.Staff(Guid.Parse(staff.SubjectId), [StaffRole.Administrator]) }));
        Assert.Empty(accept.Requests);
    }

    [Fact]
    public async Task ARemovedTypeCannotStartOrReplayAStaffAllocation()
    {
        var receipt = Receipt(CaseType.Inspection, "PCH");
        var store = new RecordingAllocationStore();
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sut.AttemptStaffCreateAsync(
            new(receipt.Id, receipt.Version, Chooser(ActorKind.Automation), "mcp:accept", (CaseType)2, "PCH", new(true, false))));

        Assert.Null(store.Current);
        Assert.Empty(accept.Requests);
    }

    [Fact]
    public async Task TheFirstConnectorKeyStillIdentifiesTheRouteAfterTheGrantHasGone()
    {
        var receipt = Receipt(CaseType.Audit, "PCH");
        var store = new RecordingAllocationStore();
        var staff = Chooser(ActorKind.Staff);
        var first = store.SeedFailed(
            IntakeAllocationAttemptKind.StaffCreate, PreviousAudit(receipt, "PCH"), staff, "mcp:accepted");
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);

        await sut.RetryAsync(new(receipt.Id, receipt.Version, first.Id, staff, "retry:page", "Retry."));

        var created = Assert.Single(accept.Requests);
        Assert.Equal(CaseType.Inspection, created.CaseType);
        Assert.Null(created.StandaloneAuditEvidenceId);
        Assert.Equal(staff.SubjectId, created.Actor.SubjectId);
    }

    // A retry carries only a reason, so a failed one settles no work type.
    [Theory]
    [InlineData(IntakeAllocationAttemptKind.Automatic, ActorKind.SystemWorker, ActorKind.Staff, CaseType.Inspection)]
    [InlineData(IntakeAllocationAttemptKind.StaffCreate, ActorKind.Staff, ActorKind.Automation, CaseType.Audit)]
    public async Task AFailedRetryLeavesThePchWorkTypeToWhoeverFirstChoseIt(
        IntakeAllocationAttemptKind kind, ActorKind chosenBy, ActorKind retriedBy, CaseType created)
    {
        var receipt = Receipt(CaseType.Audit, "PCH");
        var store = new RecordingAllocationStore();
        store.SeedFailed(kind, PreviousAudit(receipt, "PCH"), Chooser(chosenBy));
        var failedRetry = store.SeedFailed(
            IntakeAllocationAttemptKind.StaffRetry, PreviousAudit(receipt, "PCH"), Chooser(retriedBy));
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(new ReceiptQueries(receipt), store, accept, TimeProvider.System);

        var retried = await sut.RetryAsync(new(
            receipt.Id, receipt.Version, failedRetry.Id, Chooser(retriedBy), "retry:pch-again", "Retry."));

        Assert.Equal(created, Assert.Single(accept.Requests).CaseType);
        Assert.Equal(created, retried.State.AttemptedCaseType);
    }

    private static IntakeAllocationCommand PreviousAudit(IntakeReceipt receipt, string principalCode) =>
        PlainInspection(receipt) with { CaseType = CaseType.Audit, PrincipalCode = principalCode, StandaloneAuditEvidenceId = Guid.NewGuid() };

    private static IntakeReceipt WithCreationLink(IntakeReceipt receipt) =>
        receipt with { AcceptedCaseId = Guid.NewGuid() };

    private static IntakeReceipt WithManualLink(IntakeReceipt receipt, bool active) =>
        receipt with
        {
            ManualAssociationVersion = active ? 1 : 2,
            ManualLinkedCaseId = active ? Guid.NewGuid() : null
        };

    private static (RecordingAllocationStore Store, IntakeAllocationAttempt Failed) FailedAttemptOf(
        IntakeReceipt receipt)
    {
        var store = new RecordingAllocationStore();
        var failed = store.SeedFailed(
            IntakeAllocationAttemptKind.Automatic, PlainInspection(receipt), Chooser(ActorKind.SystemWorker));
        return (store, failed);
    }

    private static RetryIntakeAllocationRequest RetryOf(
        IntakeReceipt receipt, IntakeAllocationAttempt failed, string key) =>
        new(receipt.Id, receipt.Version, failed.Id, Chooser(ActorKind.Staff), key, "Retry.");

    [Fact]
    public async Task ARetryIsRefusedWhenTheReceiptHasACreationLink()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var (store, failed) = FailedAttemptOf(receipt);
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(WithCreationLink(receipt)), store, accept, TimeProvider.System);

        await Assert.ThrowsAsync<IntakeReceiptBecameCaseException>(
            () => sut.RetryAsync(RetryOf(receipt, failed, "retry:linked")));

        Assert.Empty(accept.Requests);
    }

    [Fact]
    public async Task ARetryIsRefusedWhenTheReceiptHasAnActiveManualLink()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var (store, failed) = FailedAttemptOf(receipt);
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(WithManualLink(receipt, active: true)), store, accept, TimeProvider.System);

        var refused = await Assert.ThrowsAsync<IntakeAssociationConflictException>(
            () => sut.RetryAsync(RetryOf(receipt, failed, "retry:manual")));

        Assert.Equal(IntakeAssociationMessages.AlreadyHasCase, refused.Message);

        Assert.Empty(accept.Requests);
    }

    [Fact]
    public async Task AStaleVersionOnALinkedReceiptStaysAConcurrencyRefusal()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var (store, failed) = FailedAttemptOf(receipt);
        var sut = new AllocateIntake(
            new ReceiptQueries(WithManualLink(receipt, active: true) with { Version = receipt.Version + 1 }),
            store,
            new RecordingAcceptance(),
            TimeProvider.System);

        await Assert.ThrowsAsync<IntakeAllocationConcurrencyException>(
            () => sut.RetryAsync(RetryOf(receipt, failed, "retry:stale")));
    }

    [Fact]
    public async Task AReversedManualLinkDoesNotRefuseARetry()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var (store, failed) = FailedAttemptOf(receipt);
        var accept = new RecordingAcceptance();
        var sut = new AllocateIntake(
            new ReceiptQueries(WithManualLink(receipt, active: false)), store, accept, TimeProvider.System);

        var retried = await sut.RetryAsync(RetryOf(receipt, failed, "retry:reversed"));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.Single(accept.Requests);
    }

    [Fact]
    public async Task ACompletedRetryStillReplaysAfterALinkIsMade()
    {
        var receipt = Receipt(CaseType.Inspection, "QDOS");
        var (store, failed) = FailedAttemptOf(receipt);
        var accept = new RecordingAcceptance();
        var request = RetryOf(receipt, failed, "retry:replayed");
        var first = await new AllocateIntake(
            new ReceiptQueries(receipt), store, accept, TimeProvider.System).RetryAsync(request);

        var replayed = await new AllocateIntake(
            new ReceiptQueries(WithCreationLink(receipt)), store, accept, TimeProvider.System).RetryAsync(request);

        Assert.True(replayed.IsReplay);
        Assert.Equal(first.State.AttemptId, replayed.State.AttemptId);
        Assert.Single(accept.Requests);
    }

    [Fact]
    public void TheRetryRuleIsUnavailableOnceTheReceiptHasACaseTie()
    {
        var failed = new IntakeAllocationState(
            Guid.NewGuid(),
            IntakeAllocationProjectionStatus.FailedRecoverable,
            CaseType.Inspection,
            DateTimeOffset.UtcNow,
            IntakeAllocationFailureKind.Unexpected,
            IntakeAllocationRecoveryDisposition.ReloadThenRetry,
            "The case could not be created. No reference was allocated.");
        var caseId = Guid.NewGuid();

        Assert.True(IntakeAllocationRetryRule.IsAvailable(failed, null, null));
        Assert.False(IntakeAllocationRetryRule.IsAvailable(failed, caseId, null));
        Assert.False(IntakeAllocationRetryRule.IsAvailable(failed, null, caseId));
        Assert.False(IntakeAllocationRetryRule.IsAvailable(null, null, null));
    }

    private static IntakeAllocationCommand PlainInspection(IntakeReceipt receipt) => new(
        receipt.Id,
        receipt.Version,
        CaseType.Inspection,
        "PCH",
        new(InstructionComplete: true, ImagesComplete: false),
        null,
        null);

    private static ActionActor Chooser(ActorKind kind) => kind switch
    {
        ActorKind.Automation => ActionActor.Automation("grant-1"),
        ActorKind.SystemWorker => ActionActor.SystemWorker("worker"),
        _ => ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])
    };

    private static IntakeAssetRecord Asset(
        string fileName,
        string mediaType,
        IntakeAssetKind kind,
        long contentLength,
        int? width = null,
        int? height = null) =>
        new(
            Guid.NewGuid(),
            $"outer message, attachment {fileName}",
            fileName,
            mediaType,
            kind,
            kind == IntakeAssetKind.Attachment
                ? IntakeAssetDisposition.Attachment
                : IntakeAssetDisposition.Embedded,
            contentLength,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(fileName))),
            $"storage/{fileName}",
            null,
            null,
            width,
            height);

    private static IntakeReceipt Receipt(
        CaseType caseType,
        string principalCode,
        params IntakeAssetRecord[] assets) => new(
        Guid.NewGuid(),
        "retained-instruction.pdf",
        "application/pdf",
        100,
        new string('a', 64),
        new(IntakeSourceChannel.Mailbox, "source-token"),
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow,
        IntakeDecision.CaseCreated,
        "Eligible for case allocation.",
        [],
        [],
        new(principalCode, null, null, "AB12CDE", null, null, null, null, null, null),
        [],
        null,
        null,
        false,
        "test-reader",
        "1",
        "test-policy",
        1,
        assets,
        MailRouteDecision: new(
            MailRouteDisposition.Accepted,
            new(principalCode, MailRouteKind.DirectPrincipal, principalCode),
            [],
            "Accepted test route.",
            "test-route",
            1,
            [new($"instructions@{principalCode.ToLowerInvariant()}.example", "outer message")],
            [],
            new($"instructions@{principalCode.ToLowerInvariant()}.example", "outer message")),
        MailClassificationDecision: MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [],
            "Definitive instruction.",
            "test-classifier",
            1,
            caseType));

    private static IntakeReceipt PrincipalApiReceipt() =>
        Receipt(CaseType.Inspection, "QDOS") with
        {
            SourceIdentity = new(IntakeSourceChannel.PrincipalApi, "submission-token")
        };

    private sealed class Bindings(
        IntakeSourceIdentity identity, Guid principalId, string note, string principalCode = "QDOS", CaseType declared = CaseType.Inspection)
        : IPrincipalSubmissionBindings
    {
        public Task<PrincipalSubmissionBinding?> FindAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken) =>
            Task.FromResult<PrincipalSubmissionBinding?>(sourceIdentity == identity
                ? new(
                    Guid.NewGuid(),
                    principalId,
                    principalCode,
                    new(
                        declared,
                        null,
                        new InstructionDraft(
                            null, "Claimant", "12345/1", "AB12CDE", null, null, null, null, null, null,
                            Notes: note)))
                : null);
    }

    private sealed class RecordingNotes : IAddCaseNote
    {
        public List<AddCaseNoteRequest> Requests { get; } = [];

        public Task<Guid> ExecuteAsync(AddCaseNoteRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Guid.NewGuid());
        }
    }

    private sealed class ReceiptQueries(IntakeReceipt receipt) : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<IntakeReceipt?>(id == receipt.Id ? receipt : null);

    }

    private sealed class EvidenceQueries(Guid receiptId, Guid evidenceId) : IStandaloneAuditEvidenceQueries
    {
        public Task<StandaloneAuditEvidence?> GetForReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            Task.FromResult<StandaloneAuditEvidence?>(intakeReceiptId == receiptId
                ? new(
                    evidenceId,
                    receiptId,
                    Guid.NewGuid(),
                    AuditAssessment.Repairable,
                    Guid.Empty,
                    DateTimeOffset.UtcNow,
                    "The retained original report states Repairable.",
                    0,
                    false)
                : null);
    }

    private sealed class RecordingAcceptance(Exception? failure = null) : IAcceptIntake
    {
        public List<AcceptIntakeRequest> Requests { get; } = [];

        public Exception? Failure { get; set; } = failure;

        public Task<CaseAcceptanceOutcome> ExecuteAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Failure is not null)
            {
                return Task.FromException<CaseAcceptanceOutcome>(Failure);
            }

            return Task.FromResult(new CaseAcceptanceOutcome(
                new(Guid.NewGuid(), request.PrincipalCode, 2031, 1, "QDOS/2031/0001"),
                CaseInitialState.Review,
                CaseCustodyState.Pending,
                Guid.NewGuid(),
                false));
        }
    }

    private sealed class RecordingAllocationStore : IIntakeAllocationStore
    {
        private IntakeAllocationAttempt? original;

        public IntakeAllocationAttempt? Current { get; private set; }

        public IntakeAllocationAttempt SeedFailed(
            IntakeAllocationAttemptKind kind,
            IntakeAllocationCommand command,
            ActionActor actor,
            string operationKey = "seeded:attempt") =>
            Keep(new(
                Guid.NewGuid(),
                command.ReceiptId,
                kind,
                IntakeAllocationAttemptStatus.Failed,
                command,
                actor,
                operationKey,
                new string('b', 64),
                "Seeded.",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                IntakeAllocationFailureKind.Unexpected,
                IntakeAllocationRecoveryDisposition.ReloadThenRetry,
                "The case could not be created. No reference was allocated.",
                null,
                null,
                null));

        private IntakeAllocationAttempt Keep(IntakeAllocationAttempt attempt)
        {
            if (attempt.Kind != IntakeAllocationAttemptKind.StaffRetry)
            {
                original = attempt;
            }

            return Current = attempt;
        }

        public Task<IntakeAllocationAttempt?> GetCurrentAsync(
            Guid receiptId,
            CancellationToken cancellationToken) => Task.FromResult(Current);

        public Task<IntakeAllocationAttempt?> GetOriginalAsync(
            Guid receiptId,
            CancellationToken cancellationToken) => Task.FromResult(original);

        public Task<BeginIntakeAllocationResult> BeginAsync(
            BeginIntakeAllocationAttempt request,
            CancellationToken cancellationToken)
        {
            if (Current is not null && request.Kind == IntakeAllocationAttemptKind.Automatic)
            {
                return Task.FromResult(new BeginIntakeAllocationResult(Current, true, true));
            }

            var begun = Keep(new(
                Guid.NewGuid(),
                request.Command.ReceiptId,
                request.Kind,
                IntakeAllocationAttemptStatus.Pending,
                request.Command,
                request.Actor,
                request.OperationKey,
                request.CommandHash,
                request.Reason,
                request.StartedAtUtc,
                null,
                null,
                null,
                null,
                null,
                null,
                null));
            return Task.FromResult(new BeginIntakeAllocationResult(begun, false, false));
        }

        public Task<IntakeAllocationAttempt> CompleteFailureAsync(
            Guid attemptId,
            IntakeAllocationFailureKind failureKind,
            IntakeAllocationRecoveryDisposition recoveryDisposition,
            string safeReason,
            DateTimeOffset completedAtUtc,
            Exception exception,
            CancellationToken cancellationToken)
        {
            Current = Current! with
            {
                Status = IntakeAllocationAttemptStatus.Failed,
                CompletedAtUtc = completedAtUtc,
                FailureKind = failureKind,
                RecoveryDisposition = recoveryDisposition,
                SafeReason = safeReason
            };
            return Task.FromResult(Current);
        }

        public Task CancelPendingAsync(Guid attemptId, CancellationToken cancellationToken)
        {
            Current = null;
            return Task.CompletedTask;
        }
    }
}
