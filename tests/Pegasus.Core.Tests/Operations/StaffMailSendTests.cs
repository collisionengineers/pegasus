using Pegasus.Core.AiWork;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Operations;

public sealed class StaffMailSendTests
{
    /// <summary>The AI job ports of a send that names no AI job.</summary>
    private static readonly Jobs NoJobs = new();
    private static readonly ConfirmAiJob NoConfirm = new(NoJobs);

    /// <summary>
    /// The Automation Actor sends as staff do: the same
    /// engine, the same attachment bytes, the same Submitted outcome. Its
    /// current-sender check is its client registration's kill switch, read
    /// at every step a staff send re-reads the staff account.
    /// </summary>
    [Fact]
    public async Task AutomationSendsLikeStaffWhileItsRegistrationIsEnabled()
    {
        var actor = ActionActor.Automation("pegasus-automation");
        var bytes = new byte[] { 5, 6, 7 };
        var attachment = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var command = Command(actor) with { Attachments = [attachment] };
        var store = new Store();
        var transport = new Transport();
        var ingress = new Ingress(enabled: true);
        var send = new StaffMailSend(
            store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader(bytes, attachment),
            transport,
            TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm,
            ingress);

        var result = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Submitted, result.State);
        Assert.Equal(1, transport.SendCount);
        Assert.Equal(bytes, Assert.Single(transport.Attached));
        Assert.Equal(4, ingress.Checks);
        Assert.Equal(0, store.CurrentStaffChecks);
    }

    [Fact]
    public async Task DisabledAutomationCannotPrepareOrCallProvider()
    {
        var command = Command(ActionActor.Automation("pegasus-automation"));
        var store = new Store();
        var transport = new Transport();
        var send = new StaffMailSend(
            store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            null!,
            transport,
            TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm,
            new Ingress(enabled: false));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            send.SendAsync(command, CancellationToken.None));

        Assert.Null(store.Operation);
        Assert.Equal(0, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    /// <summary>A host that composes no Automation ingress reads the Automation Actor as disabled.</summary>
    [Fact]
    public async Task AutomationIsRefusedWhereNoIngressIsComposed()
    {
        var command = Command(ActionActor.Automation("pegasus-automation"));
        var store = new Store();
        var send = new StaffMailSend(
            store, null!, null!, new Transport(), TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            send.SendAsync(command, CancellationToken.None));

        Assert.Null(store.Operation);
    }

    [Fact]
    public async Task AutomationReadsTheLatestOperationForAnOriginal()
    {
        var actor = ActionActor.Automation("pegasus-automation");
        var store = new Store();
        var expected = await store.PrepareAsync(
            Command(actor), new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
        var ingress = new Ingress(enabled: true);
        var send = new StaffMailSend(
            store, null!, null!, null!, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm, ingress);

        var result = await send.GetLatestForOriginalAsync(actor, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(expected, result);
        Assert.Equal(1, ingress.Checks);
        Assert.Equal(0, store.CurrentStaffChecks);
    }

    [Theory]
    [InlineData("system-worker")]
    [InlineData("principal")]
    public async Task OnlyStaffAndTheAutomationActorSendStaffMail(string sender)
    {
        var actor = sender == "principal"
            ? ActionActor.Principal(Guid.NewGuid())
            : ActionActor.SystemWorker("sent-evidence-poll");
        var store = new Store();
        var send = new StaffMailSend(
            store, null!, null!, new Transport(), TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm,
            new Ingress(enabled: true));

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            send.SendAsync(Command(actor), CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            send.GetLatestForOriginalAsync(actor, Guid.NewGuid(), CancellationToken.None));

        Assert.Null(store.Operation);
    }

    [Fact]
    public async Task GenericSendCannotBypassCaseReportReadiness()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor) with { Purpose = StaffMailPurpose.CaseReport };
        var transport = new Transport();
        var send = new StaffMailSend(null!, null!, null!, transport, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            send.SendAsync(command, CancellationToken.None));

        Assert.Equal(0, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    [Fact]
    public async Task NewMailCannotBorrowAnOriginalMessageIdentity()
    {
        var send = new StaffMailSend(null!, null!, null!, null!, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with
        {
            OriginalMessage = new(
                Guid.NewGuid(), Guid.NewGuid(), "immutable", "<message@example.invalid>", "conversation")
        };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            send.SendAsync(command, CancellationToken.None));
    }

    [Fact]
    public void SubmittedCannotBePresentedAsSentWithoutObservation()
    {
        Assert.Throws<InvalidOperationException>(() =>
            StaffMailStatePolicy.RequireTransition(
                StaffMailState.Prepared,
                StaffMailState.Sent));
        StaffMailStatePolicy.RequireTransition(
            StaffMailState.Submitted,
            StaffMailState.Sent);
    }

    [Fact]
    public void KnownProviderRejectionCanBecomeFailedButAmbiguousWorkCannotRetry()
    {
        StaffMailStatePolicy.RequireTransition(
            StaffMailState.Sending,
            StaffMailState.Failed);
        Assert.Throws<InvalidOperationException>(() =>
            StaffMailStatePolicy.RequireTransition(
                StaffMailState.Unknown,
                StaffMailState.Sending));
    }

    [Theory]
    [InlineData("Body")]
    [InlineData("")]
    [InlineData(" ")]
    public async Task FreshOperationCreatesOnceAttachesExactBytesAndBecomesSubmitted(string body)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var bytes = new byte[] { 1, 2, 3, 4 };
        var attachment = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var command = Command(actor) with { Body = body, Attachments = [attachment] };
        var store = new Store();
        var transport = new Transport();
        var reader = new Reader(bytes, attachment);
        var mailboxes = new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration);
        var send = new StaffMailSend(
            store,
            mailboxes,
            reader,
            transport,
            TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        var result = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Submitted, result.State);
        Assert.Equal(1, transport.CreateCount);
        Assert.Equal(1, transport.SendCount);
        Assert.Equal(bytes, Assert.Single(transport.Attached));
        // Before anything is recorded and just before the send; and, in the
        // mailbox's own read, before the draft and before the attachment.
        Assert.Equal(2, store.CurrentStaffChecks);
        Assert.Equal(2, mailboxes.CurrentStaffChecks);
        // A correspondence send is filed under the Case its command names:
        // the execution is read only to find a report's Case.
        Assert.Equal(0, store.ExecutionReads);
        // Any send but a report's reads filed files only.
        Assert.False(Assert.Single(reader.Requests).PendingCopy);
    }

    /// <summary>
    /// The sender and the mailbox are checked before the draft and before each
    /// attachment, not once for them all: a member of staff who loses the
    /// right to send, or a mailbox switched off, after the first of two files
    /// is attached stops the second and the send.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAuthorityLostBetweenTwoAttachmentsStopsTheSecondAndTheSend(bool senderLost)
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var first = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), hash, bytes.Length, "report.pdf", "application/pdf");
        var second = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), hash, bytes.Length, "fee-note.pdf", "application/pdf");
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with { Attachments = [first, second] };
        var transport = new Transport();
        // The draft is the first check, the first file the second.
        var mailboxes = new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration)
        {
            SenderLostFromCheck = senderLost ? 3 : null,
            ClosedFromCheck = senderLost ? null : 3
        };
        var send = new StaffMailSend(
            new Store(), mailboxes, new Reader(bytes, first, second), transport,
            TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        var result = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, result.State);
        Assert.Equal("staff_send_authorization_lost", result.FailureCode);
        Assert.Equal(3, mailboxes.CurrentStaffChecks);
        Assert.Equal(1, transport.CreateCount);
        Assert.Equal("report.pdf", Assert.Single(transport.AttachedNames));
        Assert.Equal(0, transport.SendCount);
    }

    [Fact]
    public async Task IntakeAttachmentIsOpenedByItsAuthorizedReceiptIdentity()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var bytes = new byte[] { 1, 2, 3 };
        var attachment = new StaffMailAttachment(
            null, null,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "instruction.eml", "message/rfc822", assetId, receiptId);
        var command = Command(actor) with { Attachments = [attachment] };
        var reader = new CapturingReader(bytes);
        var send = new StaffMailSend(
            new Store(),
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            reader,
            new Transport(),
            TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        await send.SendAsync(command, CancellationToken.None);

        Assert.Null(reader.Request!.DocumentId);
        Assert.Null(reader.Request.VersionId);
        Assert.Null(reader.Request.CaseId);
        Assert.Equal(assetId, reader.Request.IntakeAssetId);
        Assert.Equal(receiptId, reader.Request.IntakeReceiptId);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task EmptyMailWithoutAttachmentsRefusesBeforePersistenceOrTransport(string body)
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with { Body = body };
        var store = new Store();
        var transport = new Transport();
        var send = new StaffMailSend(store, null!, null!, transport, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        await Assert.ThrowsAsync<ArgumentException>(() => send.SendAsync(command, CancellationToken.None));

        Assert.Null(store.Operation);
        Assert.Equal(0, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    [Fact]
    public async Task DisabledStaffCannotPrepareOrCallProvider()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor);
        var store = new Store { RejectCurrentStaff = true };
        var transport = new Transport();
        var send = new StaffMailSend(
            store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")),
            transport,
            TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            send.SendAsync(command, CancellationToken.None));

        Assert.Equal(0, transport.SendCount);
        Assert.Null(store.Operation);
    }

    [Fact]
    public async Task LatestOriginalRequiresCurrentStaffBeforeReadingTheOperation()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var retainedMessageId = Guid.NewGuid();
        var store = new Store();
        var expected = await store.PrepareAsync(
            Command(actor), new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
        var send = new StaffMailSend(
            store, null!, null!, null!, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        var result = await send.GetLatestForOriginalAsync(
            actor, retainedMessageId, CancellationToken.None);

        Assert.Equal(expected, result);
        Assert.Equal(1, store.CurrentStaffChecks);
        Assert.Equal(retainedMessageId, store.LatestOriginalMessageId);
        Assert.Equal(1, store.LatestOriginalReads);
    }

    [Fact]
    public async Task DisabledStaffCannotReadTheLatestOriginalOperation()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var store = new Store { RejectCurrentStaff = true };
        var send = new StaffMailSend(
            store, null!, null!, null!, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            send.GetLatestForOriginalAsync(actor, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(0, store.LatestOriginalReads);
    }

    /// <summary>
    /// An attachment whose version Box no longer holds is a known refusal, not
    /// an unknown outcome: nothing reaches the provider, and the code names
    /// the version.
    /// </summary>
    [Fact]
    public async Task AnAttachmentVersionBoxNoLongerHoldsIsReturnedFailedAndNothingIsSent()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor) with
        {
            Attachments = [new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "report.pdf", "application/pdf")]
        };
        var store = new Store();
        var transport = new Transport();
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new VersionNotHeldReader(), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(0, transport.SendCount);
        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("retained_version_unavailable_3", operation.FailureCode);
        Assert.Equal(3, StaffMailFailureCodes.RetainedVersion(operation.FailureCode));
        Assert.Null(StaffMailFailureCodes.RetainedVersion("graph_rejected_403"));
    }

    private sealed class VersionNotHeldReader : IReadLogicalDocumentVersion
    {
        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken) =>
            throw new RetainedVersionUnavailableException(3);
    }

    [Fact]
    public async Task FinalReadinessFailureOccursBeforeSendingAndIsReturnedFailed()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor);
        var store = new Store();
        var transport = new Transport();
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        var operation = await send.SendValidatedAsync(
            command, _ => throw new ReportSendNotReadyException("report changed"), CancellationToken.None);

        Assert.Equal(0, transport.SendCount);
        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("report_not_ready", operation.FailureCode);
        Assert.Equal(StaffMailState.Failed, store.Operation!.State);
        Assert.Equal(StaffMailAttemptStage.Attach, store.Operation.AttemptStage);
    }

    [Fact]
    public async Task ScheduledDeadlineRefusalAtTransportBoundaryMarksSendingFailed()
    {
        var checks = 0;
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with
        {
            ScheduleId = Guid.NewGuid(),
            CheckSchedule = _ => ++checks == 1
                ? Task.CompletedTask
                : throw new ReportSendNotReadyException("expired")
        };
        var store = new Store();
        var transport = new Transport();
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        var operation = await send.SendAsync(command, CancellationToken.None);
        Assert.Equal(2, checks);
        Assert.Equal(0, transport.SendCount);
        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal(StaffMailAttemptStage.Send, operation.AttemptStage);
        Assert.Equal("report_not_ready", operation.FailureCode);
    }

    [Fact]
    public async Task ATransportRefusalAfterSendingIsRecordedAsAFailure()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var store = new Store();
        var transport = new Transport { RejectSend = new StaffMailTransportRejectedException("graph_rejected_403") };
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);
        var operation = await send.SendAsync(command, CancellationToken.None);
        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal(StaffMailAttemptStage.Send, operation.AttemptStage);
        Assert.Equal("graph_rejected_403", operation.FailureCode);
    }

    /// <summary>
    /// A provider refusal (a Graph 4xx such as a missing mailbox grant) is an
    /// outcome: the operation is recorded Failed with the exact code and
    /// returned, so every caller shows it as a failure rather than a fault.
    /// </summary>
    [Fact]
    public async Task AProviderRefusalIsReturnedAsAFailedOperation()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor);
        var store = new Store();
        var transport = new Transport
        {
            RejectCreate = new StaffMailTransportRejectedException("graph_rejected_403")
        };
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("graph_rejected_403", operation.FailureCode);
        Assert.Equal(StaffMailAttemptStage.CreateDraft, operation.AttemptStage);
        Assert.Equal(0, transport.SendCount);
        Assert.Equal(operation, store.Operation);
    }

    /// <summary>
    /// An ambiguous provider answer to the send itself (a Graph server error or
    /// a timeout) is recorded Unknown and thrown named, carrying that operation and the
    /// provider's fault, so the page the send came from shows the state.
    /// A replay under the same key returns the Unknown operation
    /// and asks the provider nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAmbiguousProviderAnswerIsRecordedUnknownAndThrownNamed(bool timedOut)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor);
        var store = new Store();
        Exception fault = timedOut
            ? new TaskCanceledException("The request timed out.", new TimeoutException())
            : new HttpRequestException(
                "Microsoft Graph returned 503.", null, System.Net.HttpStatusCode.ServiceUnavailable);
        var transport = new Transport { RejectSend = fault };
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        var unknown = await Assert.ThrowsAsync<StaffMailOutcomeUnknownException>(() =>
            send.SendAsync(command, CancellationToken.None));

        Assert.Same(fault, unknown.InnerException);
        Assert.Equal(StaffMailState.Unknown, unknown.Operation.State);
        Assert.Equal("provider_outcome_unknown", unknown.Operation.FailureCode);
        Assert.Equal(unknown.Operation, store.Operation);
        var replay = await send.SendAsync(command, CancellationToken.None);
        Assert.Equal(unknown.Operation, replay);
        Assert.Equal(1, transport.CreateCount);
        Assert.Equal(1, transport.SendCount);
    }

    private static StaffMailSend PreSendSend(
        StaffMailSendCommand command, Store store, Transport transport,
        List<(string Code, Exception Fault, StaffMailAttemptStage? Stage)>? logged = null,
        TimeProvider? clock = null) => new(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, clock ?? new ImmediateClock(),
            new ExecutionLock(), NoJobs, NoConfirm,
            preSendFaultLog: (operation, code, fault) => logged?.Add((code, fault, operation.AttemptStage)));

    /// <summary>
    /// A fault before the send (here the draft request) is a stop proved to be
    /// before it: Failed with the step it stopped at, logged once with the
    /// original fault, and replayed under the same key as Failed; the send is
    /// never reached.
    /// </summary>
    [Fact]
    public async Task PreSendFaultFailsWithoutSubmit()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var store = new Store();
        var fault = new HttpRequestException("Microsoft Graph returned 503.", null, System.Net.HttpStatusCode.ServiceUnavailable);
        var transport = new Transport { RejectCreate = fault };
        var logged = new List<(string Code, Exception Fault, StaffMailAttemptStage? Stage)>();
        var send = PreSendSend(command, store, transport, logged);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("staff_mail_pre_send_failed", operation.FailureCode);
        Assert.Equal(StaffMailAttemptStage.CreateDraft, operation.AttemptStage);
        Assert.Null(operation.SubmittedAtUtc);
        Assert.Equal(0, transport.SendCount);
        var entry = Assert.Single(logged);
        Assert.Same(fault, entry.Fault);
        Assert.Equal("staff_mail_pre_send_failed", entry.Code);
        Assert.Equal(StaffMailAttemptStage.CreateDraft, entry.Stage);
        var replay = await send.SendAsync(command, CancellationToken.None);
        Assert.Equal(operation, replay);
        Assert.Equal(1, transport.CreateCount);
        Assert.Single(logged);
    }

    /// <summary>
    /// A message too large for the mailbox is refused before any draft, with
    /// the code staff and Automation read, and logged once with what it
    /// carried and the mailbox's limit.
    /// </summary>
    [Fact]
    public async Task AContentRefusalFailsBeforeTheDraftAndIsLoggedOnce()
    {
        var bytes = "report"u8.ToArray();
        var attachment = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with { Attachments = [attachment] };
        var fault = new InvalidDataException("The encoded message exceeds the approved mailbox message-size limit.");
        var transport = new Transport { RejectSize = fault };
        var logged = new List<(Guid ContextId, int Count, long Bytes, long? Limit, Exception Fault)>();
        var send = new StaffMailSend(new Store(),
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader(bytes, attachment), transport, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm,
            contentRefusalLog: (refused, count, total, limit, exception) =>
                logged.Add((refused.ContextId, count, total, limit, exception)));

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("staff_send_content_invalid", operation.FailureCode);
        Assert.Equal(0, transport.CreateCount);
        var entry = Assert.Single(logged);
        Assert.Equal((command.ContextId, 1, (long)bytes.Length, (long?)25_000_000, (Exception)fault), entry);
        Assert.Equal(operation, await send.SendAsync(command, CancellationToken.None));
        Assert.Single(logged);
    }

    /// <summary>An attachment that could not be added stops the send at Attach, still before it, and keeps the draft it made.</summary>
    [Fact]
    public async Task AnAttachmentFaultFailsAtAttachWithTheDraftKept()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var attachment = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with { Attachments = [attachment] };
        var store = new Store();
        var transport = new Transport { RejectAttach = new IOException("The connection was reset.") };
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader(bytes, attachment), transport, new ImmediateClock(),
            new ExecutionLock(), NoJobs, NoConfirm);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("staff_mail_pre_send_failed", operation.FailureCode);
        Assert.Equal(StaffMailAttemptStage.Attach, operation.AttemptStage);
        Assert.Equal(1, transport.AttachCount);
        Assert.Equal(0, transport.SendCount);
    }

    /// <summary>The caller leaving before the send is Failed too, saved without the caller's token, and its cancellation propagates.</summary>
    [Fact]
    public async Task ACallerLeavingBeforeTheSendIsFailedAndPropagates()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var store = new Store();
        using var abandoned = new CancellationTokenSource();
        await abandoned.CancelAsync();
        var transport = new Transport { RejectCreate = new OperationCanceledException(abandoned.Token) };
        var send = PreSendSend(command, store, transport);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            send.SendAsync(command, abandoned.Token));

        Assert.Equal(StaffMailState.Failed, store.Operation!.State);
        Assert.Equal("staff_mail_pre_send_cancelled", store.Operation.FailureCode);
        Assert.Equal(0, transport.SendCount);
    }

    /// <summary>A resumed send whose drafts could not all be read stops Failed, as no send has left.</summary>
    [Fact]
    public async Task AnIncompleteDraftLookupFailsWithoutSubmit()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var store = new Store { InitialState = StaffMailState.DraftCreating };
        var transport = new Transport { IncompleteLookup = true };
        var send = PreSendSend(command, store, transport);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("staff_mail_draft_lookup_incomplete", operation.FailureCode);
        Assert.Equal(0, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    /// <summary>
    /// A request Microsoft refused with 429 is tried again: the wait is a
    /// quarter of a second, then half, or the wait Microsoft asked for; a third
    /// attempt spent, a wait over 10 seconds, or nothing left to wait for stops
    /// the step with the fault it had. The send is made once.
    /// </summary>
    [Fact]
    public async Task AThrottledPreparationStepIsTriedAgainAfterItsWait()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var transport = new Transport();
        transport.CreateFaults.Enqueue(new StaffMailThrottledException(null));
        transport.CreateFaults.Enqueue(new StaffMailThrottledException(TimeSpan.FromSeconds(3)));
        var clock = new ImmediateClock();
        var send = PreSendSend(command, new Store(), transport, clock: clock);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Submitted, operation.State);
        Assert.Equal(3, transport.CreateCount);
        Assert.Equal(1, transport.SendCount);
        Assert.Equal(2, clock.Waits.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.Waits[0]);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Waits[1]);
    }

    /// <summary>
    /// The third attempt's fault stops the step; so does a wait Microsoft asks
    /// for beyond 10 seconds, at the first.
    /// </summary>
    [Theory]
    [InlineData(null, 3)]
    [InlineData(11, 1)]
    public async Task ASpentOrTooLongPreparationStepStops(int? retryAfterSeconds, int creates)
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var transport = new Transport();
        for (var count = 0; count < 3; count++)
        {
            transport.CreateFaults.Enqueue(new StaffMailThrottledException(
                retryAfterSeconds is { } asked ? TimeSpan.FromSeconds(asked) : null));
        }
        var send = PreSendSend(command, new Store(), transport);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal("staff_mail_pre_send_failed", operation.FailureCode);
        Assert.Equal(creates, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    /// <summary>A scheduled send stops trying once it is outside its booked minute.</summary>
    [Fact]
    public async Task AScheduledSendStopsTryingOutsideItsMinute()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor) with
        {
            ScheduleId = Guid.NewGuid(),
            CheckSchedule = _ => throw new ReportSendNotReadyException("expired")
        };
        var transport = new Transport();
        transport.CreateFaults.Enqueue(new StaffMailThrottledException(null));
        var send = PreSendSend(command, new Store(), transport);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal(1, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    /// <summary>The booked minute can pass after the wait, before the write is repeated: the engine says no to the check and nothing is repeated.</summary>
    [Fact]
    public async Task AMinuteThatPassesBeforeTheRepeatedWriteStopsIt()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with
        {
            ScheduleId = Guid.NewGuid()
        };
        var checks = 0;
        command = command with
        {
            CheckSchedule = _ => ++checks == 1
                ? Task.CompletedTask
                : throw new ReportSendNotReadyException("expired")
        };
        var transport = new Transport { RecheckBeforeRepeat = true };
        transport.CreateFaults.Enqueue(new StaffMailThrottledException(null));
        var send = PreSendSend(command, new Store(), transport);

        var operation = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Failed, operation.State);
        Assert.Equal(2, checks);
        Assert.Equal(1, transport.CreateCount);
        Assert.Equal(0, transport.SendCount);
    }

    [Theory]
    [InlineData(1, null, 250)]
    [InlineData(2, null, 500)]
    [InlineData(3, null, null)]
    [InlineData(1, 3000, 3000)]
    [InlineData(2, 10000, 10000)]
    [InlineData(1, 10001, null)]
    public void PreparationWaitsFollowTheOperatorsRule(int attemptsMade, int? retryAfterMilliseconds, int? expectedMilliseconds)
    {
        var delay = StaffMailPreparationRetry.DelayAfter(
            attemptsMade, retryAfterMilliseconds is { } asked ? TimeSpan.FromMilliseconds(asked) : null);

        Assert.Equal(expectedMilliseconds is { } expected ? TimeSpan.FromMilliseconds(expected) : null, delay);
    }

    /// <summary>
    /// A send the caller abandoned at the send itself is recorded Unknown and
    /// its cancellation propagates as it is: no one is left to show the state to.
    /// </summary>
    [Fact]
    public async Task ACallerCancellationIsRecordedUnknownAndPropagates()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor);
        var store = new Store();
        using var abandoned = new CancellationTokenSource();
        await abandoned.CancelAsync();
        var transport = new Transport { RejectSend = new OperationCanceledException(abandoned.Token) };
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            send.SendAsync(command, abandoned.Token));

        Assert.Equal(StaffMailState.Unknown, store.Operation!.State);
        Assert.Equal("provider_outcome_unknown", store.Operation.FailureCode);
    }

    [Fact]
    public async Task StaffReportSendAcceptsThePreparedAssessmentReportRenamedForDelivery()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var bytes = new byte[] { 1, 2, 3, 4 };
        var custodyAttachment = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "AssessmentReport.pdf", "application/pdf");
        var deliveryAttachment = custodyAttachment with
        {
            FileName = "QDOS26001 PK12TMZ Repairable report.pdf"
        };
        var mail = Command(actor) with
        {
            Purpose = StaffMailPurpose.CaseReport,
            Attachments = [deliveryAttachment]
        };
        var report = new ReportSendReadinessRequest(
            actor, Guid.NewGuid(), mail.ContextId, mail.ExpectedContextVersion,
            [custodyAttachment]);
        var readiness = new Readiness();
        var transport = new Transport();
        var store = new Store();
        var reader = new Reader(bytes, custodyAttachment);
        var send = new StaffMailSend(
            store,
            new Mailboxes(mail.ApprovedMailboxId, mail.ExpectedMailboxGeneration),
            reader,
            transport,
            TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);

        var result = await new StaffReportSend(readiness, send).SendAsync(
            new(mail, report), CancellationToken.None);

        Assert.Equal(StaffMailState.Submitted, result.State);
        Assert.Equal(1, readiness.Calls);
        // A report send may carry a report recorded on its way to Box: its
        // version is read from Pegasus's own copy when Box has not confirmed it.
        var read = Assert.Single(reader.Requests);
        Assert.True(read.PendingCopy);
        Assert.Equal(custodyAttachment.VersionId, read.VersionId);
        Assert.Equal(custodyAttachment.Sha256, read.ExpectedSha256);
        // A report send keeps its execution read: the generations name its Case.
        Assert.Equal(1, store.ExecutionReads);
        Assert.Equal(bytes, Assert.Single(transport.Attached));
        Assert.Equal([deliveryAttachment.FileName], transport.AttachedNames);

        // The report and the mail name the same sender, kind included.
        await Assert.ThrowsAsync<ArgumentException>(() => new StaffReportSend(
            readiness, send).SendAsync(
                new(mail, report with { Actor = ActionActor.Automation(actor.SubjectId) }),
                CancellationToken.None));

        var changedCustody = deliveryAttachment with { VersionId = Guid.NewGuid() };
        await Assert.ThrowsAsync<ArgumentException>(() => new StaffReportSend(
            readiness, send).SendAsync(new(mail with { Attachments = [changedCustody] }, report),
            CancellationToken.None));

        var changedContent = deliveryAttachment with { Sha256 = new string('b', 64) };
        await Assert.ThrowsAsync<ArgumentException>(() => new StaffReportSend(
            readiness, send).SendAsync(new(mail with { Attachments = [changedContent] }, report),
            CancellationToken.None));

        // A delivery name keeps custody's bound,.pdf included.
        var overLong = deliveryAttachment with
        {
            FileName = new string('n', CaseReportDeliveryNaming.MaximumFileNameLength - 3) + ".pdf"
        };
        await Assert.ThrowsAsync<ArgumentException>(() => new StaffReportSend(
            readiness, send).SendAsync(new(mail with { Attachments = [overLong] }, report),
            CancellationToken.None));

        var companion = custodyAttachment with
        {
            DocumentId = Guid.NewGuid(),
            VersionId = Guid.NewGuid(),
            Sha256 = new string('c', 64),
            FileName = "CE_100_fee_note.pdf"
        };
        // A companion travels under a name staff gave it too (v48 item E),
        // the same bytes under a .pdf name; a name that is not one is refused.
        var filedCompanion = companion with { Sha256 = custodyAttachment.Sha256 };
        var renamedCompanion = filedCompanion with { FileName = "renamed-fee-note.pdf" };
        var companionTransport = new Transport();
        var companionSend = new StaffMailSend(
            new Store(),
            new Mailboxes(mail.ApprovedMailboxId, mail.ExpectedMailboxGeneration),
            new Reader(bytes, custodyAttachment, filedCompanion),
            companionTransport,
            TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);
        var withCompanion = await new StaffReportSend(readiness, companionSend).SendAsync(
            new(mail with { OperationKey = "op-companion", Attachments = [deliveryAttachment, renamedCompanion] },
                report with { Artifacts = [custodyAttachment, filedCompanion] }),
            CancellationToken.None);
        Assert.Equal(StaffMailState.Submitted, withCompanion.State);
        Assert.Equal([deliveryAttachment.FileName, "renamed-fee-note.pdf"], companionTransport.AttachedNames);

        await Assert.ThrowsAsync<ArgumentException>(() => new StaffReportSend(
            readiness, send).SendAsync(
                new(mail with { Attachments = [deliveryAttachment, companion with { FileName = ".pdf" }] },
                    report with { Artifacts = [custodyAttachment, companion] }),
                CancellationToken.None));

        // A Case file staff renamed travels under its own extension;
        // one that drops it is refused.
        var photo = filedCompanion with { FileName = "invoice.jpg", MediaType = "image/jpeg" };
        var photoReport = report with { Artifacts = [custodyAttachment, photo] };
        var photoTransport = new Transport();
        var photoSend = new StaffMailSend(
            new Store(),
            new Mailboxes(mail.ApprovedMailboxId, mail.ExpectedMailboxGeneration),
            new Reader(bytes, custodyAttachment, photo),
            photoTransport,
            TimeProvider.System,
            new ExecutionLock(), NoJobs, NoConfirm);
        var withPhoto = await new StaffReportSend(readiness, photoSend).SendAsync(
            new(mail with { OperationKey = "op-photo", Attachments = [deliveryAttachment, photo with { FileName = "Repair invoice.jpg" }] },
                photoReport),
            CancellationToken.None);
        Assert.Equal(StaffMailState.Submitted, withPhoto.State);
        Assert.Equal([deliveryAttachment.FileName, "Repair invoice.jpg"], photoTransport.AttachedNames);
        await Assert.ThrowsAsync<ArgumentException>(() => new StaffReportSend(
            readiness, send).SendAsync(
                new(mail with { OperationKey = "op-photo-gif", Attachments = [deliveryAttachment, photo with { FileName = "Repair invoice.gif" }] },
                    photoReport),
                CancellationToken.None));
    }

    /// <summary>
    /// A send that carries the other work's report too (operator, 12 October
    /// 2026) is checked report by report: the mail and its readiness name the
    /// same second generation, and each report's attachments follow in turn,
    /// renamed only at each report's own first place. Only a new Case report
    /// send carries one, and a send without it keeps its payload unchanged.
    /// </summary>
    [Fact]
    public async Task AReportSendCarryingTheOtherReportIsCheckedReportByReport()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var report = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), 4, "AssessmentReport.pdf", "application/pdf");
        var other = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), new string('b', 64), 4, "AssessmentReport.pdf", "application/pdf");
        var secondId = Guid.NewGuid();
        var mail = Command(actor) with
        {
            Purpose = StaffMailPurpose.CaseReport,
            Attachments =
            [
                report with { FileName = "a.QDOS26001 Repairable report.pdf" },
                other with { FileName = "QDOS26001 Repairable report.pdf" }
            ],
            SecondReport = new(secondId, 2)
        };
        var first = new ReportSendReadinessRequest(actor, Guid.NewGuid(), mail.ContextId, mail.ExpectedContextVersion, [report]);
        var second = new ReportSendReadinessRequest(actor, first.CaseId, secondId, 2, [other]);
        var reportSend = new StaffReportSend(new Readiness(), new StaffMailSend(
            new Store(), new Mailboxes(mail.ApprovedMailboxId, mail.ExpectedMailboxGeneration),
            new Reader([1], report), new Transport(), TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm));

        // The mail names a second report its readiness does not, or the other way round.
        await Assert.ThrowsAsync<ArgumentException>(() => reportSend.SendAsync(new(mail, first), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => reportSend.SendAsync(
            new(mail with { SecondReport = null }, first, second), CancellationToken.None));
        // The readiness names another generation or version.
        await Assert.ThrowsAsync<ArgumentException>(() => reportSend.SendAsync(
            new(mail, first, second with { ExpectedGenerationVersion = 3 }), CancellationToken.None));
        // The reports' attachments come in turn, the viewed report's first.
        await Assert.ThrowsAsync<ArgumentException>(() => reportSend.SendAsync(
            new(mail with { Attachments = [mail.Attachments[1], mail.Attachments[0]] }, first, second),
            CancellationToken.None));

        // Only a Case report send carries a second, distinct report.
        await Assert.ThrowsAsync<ArgumentException>(() => reportSend.SendAsync(
            new(mail with { SecondReport = new(mail.ContextId, 1) }, first, second with { GenerationId = mail.ContextId, ExpectedGenerationVersion = 1 }),
            CancellationToken.None));
        var send = new StaffMailSend(
            new Store(), new Mailboxes(mail.ApprovedMailboxId, mail.ExpectedMailboxGeneration),
            new Reader([1], report), new Transport(), TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);
        await Assert.ThrowsAsync<ArgumentException>(() => send.SendAsync(
            Command(actor) with { SecondReport = new(secondId, 1) }, CancellationToken.None));

        // A send without a second report serialises as it always did.
        Assert.DoesNotContain(
            "secondReport",
            System.Text.Json.JsonSerializer.Serialize(Command(actor), System.Text.Json.JsonSerializerOptions.Web),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The Delete case correspondence tick rides only on a report send,
    /// a reply or reply-all to Case correspondence and the Triage outcome
    /// reply. Every pair sends without the tick, so a refusal is the tick's.
    /// </summary>
    [Theory]
    [InlineData(StaffMailPurpose.CaseReport, StaffMailComposeMode.New, true)]
    [InlineData(StaffMailPurpose.CaseReport, StaffMailComposeMode.Reply, true)]
    [InlineData(StaffMailPurpose.CaseReport, StaffMailComposeMode.ReplyAll, true)]
    [InlineData(StaffMailPurpose.CaseReport, StaffMailComposeMode.Forward, true)]
    [InlineData(StaffMailPurpose.GeneralCorrespondence, StaffMailComposeMode.New, false)]
    [InlineData(StaffMailPurpose.GeneralCorrespondence, StaffMailComposeMode.Reply, true)]
    [InlineData(StaffMailPurpose.GeneralCorrespondence, StaffMailComposeMode.ReplyAll, true)]
    [InlineData(StaffMailPurpose.GeneralCorrespondence, StaffMailComposeMode.Forward, false)]
    [InlineData(StaffMailPurpose.TriageChaser, StaffMailComposeMode.New, false)]
    [InlineData(StaffMailPurpose.TriageChaser, StaffMailComposeMode.Reply, false)]
    [InlineData(StaffMailPurpose.TriageChaser, StaffMailComposeMode.ReplyAll, false)]
    [InlineData(StaffMailPurpose.TriageChaser, StaffMailComposeMode.Forward, false)]
    [InlineData(StaffMailPurpose.TriageOutcomeReply, StaffMailComposeMode.New, true)]
    [InlineData(StaffMailPurpose.TriageOutcomeReply, StaffMailComposeMode.Reply, true)]
    [InlineData(StaffMailPurpose.TriageOutcomeReply, StaffMailComposeMode.ReplyAll, true)]
    [InlineData(StaffMailPurpose.TriageOutcomeReply, StaffMailComposeMode.Forward, true)]
    [InlineData(StaffMailPurpose.CaseChaser, StaffMailComposeMode.New, false)]
    [InlineData(StaffMailPurpose.CaseChaser, StaffMailComposeMode.Reply, false)]
    [InlineData(StaffMailPurpose.CaseChaser, StaffMailComposeMode.ReplyAll, false)]
    [InlineData(StaffMailPurpose.CaseChaser, StaffMailComposeMode.Forward, false)]
    [InlineData(StaffMailPurpose.PhotoLink, StaffMailComposeMode.New, false)]
    [InlineData(StaffMailPurpose.PhotoLink, StaffMailComposeMode.Reply, false)]
    [InlineData(StaffMailPurpose.PhotoLink, StaffMailComposeMode.ReplyAll, false)]
    [InlineData(StaffMailPurpose.PhotoLink, StaffMailComposeMode.Forward, false)]
    public async Task OnlyAReportSendACorrespondenceReplyAndATriageOutcomeReplyCanDeleteCaseCorrespondence(
        StaffMailPurpose purpose, StaffMailComposeMode mode, bool mayTidy)
    {
        var plain = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with
        {
            Purpose = purpose,
            ComposeMode = mode
        };
        // A forward leaves from the mailbox that holds the original; new mail names none.
        plain = plain with
        {
            OriginalMessage = mode == StaffMailComposeMode.New
                ? null
                : new(Guid.NewGuid(), plain.ApprovedMailboxId, "immutable", null, null)
        };
        var ticked = plain with { TidiesCaseCorrespondence = true };

        Assert.Equal(mayTidy, StaffMailSendCommand.MayTidyCaseCorrespondence(purpose, mode));
        Assert.Equal(StaffMailState.Submitted, (await SendThroughItsBoundaryAsync(plain)).State);
        if (mayTidy)
        {
            Assert.Equal(StaffMailState.Submitted, (await SendThroughItsBoundaryAsync(ticked)).State);
        }
        else
        {
            var refusal = await Assert.ThrowsAsync<ArgumentException>(() => SendThroughItsBoundaryAsync(ticked));
            Assert.Contains("can delete case correspondence", refusal.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// An unticked send serialises, and so hashes, as it did before the tick
    /// existed; a ticked one carries it.
    /// </summary>
    [Fact]
    public void AnUntickedSendLeavesTheTickOutOfItsPayload()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));

        Assert.DoesNotContain(
            "tidiesCaseCorrespondence",
            System.Text.Json.JsonSerializer.Serialize(command, System.Text.Json.JsonSerializerOptions.Web),
            StringComparison.Ordinal);
        Assert.Contains(
            "\"tidiesCaseCorrespondence\":true",
            System.Text.Json.JsonSerializer.Serialize(
                command with { TidiesCaseCorrespondence = true }, System.Text.Json.JsonSerializerOptions.Web),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentLoserCannotMutateWinnerWhileExecutionLockIsHeld()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = Command(actor);
        var store = new Store();
        var transport = new Transport { BlockSend = true };
        var gate = new ContendedExecutionLock();
        var send = new StaffMailSend(store,
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            new Reader([], new(Guid.NewGuid(), Guid.NewGuid(), new string('A', 64), 1,
                "unused", "application/octet-stream")), transport, TimeProvider.System, gate, NoJobs, NoConfirm);

        var winner = send.SendAsync(command, CancellationToken.None);
        await transport.SendEntered.Task;
        var versionWhileWinnerHeld = store.Operation!.Version;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            send.SendAsync(command, CancellationToken.None));
        Assert.Equal(versionWhileWinnerHeld, store.Operation!.Version);
        Assert.Equal(StaffMailState.Sending, store.Operation.State);

        transport.ReleaseSend.SetResult();
        Assert.Equal(StaffMailState.Submitted, (await winner).State);
    }

    [Fact]
    public async Task FirstAttemptCreatesTheDraftWithoutLookingForOne()
    {
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));
        var transport = new Transport();
        var send = new StaffMailSend(
            new Store(),
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            null!, transport, TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);

        var result = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(StaffMailState.Submitted, result.State);
        Assert.Equal(0, transport.FindCount);
        Assert.Equal(1, transport.CreateCount);
    }

    /// <summary>
    /// A reply composed on an AI draft makes the one confirm once the provider
    /// has the send. A confirm refused because the job moved on is
    /// carried on the sent operation with its reason (operator, 16 October
    /// 2026); the send's own confirmation read back on a replay is not a
    /// refusal, and a refusal that leaves the job as it was propagates.
    /// </summary>
    [Fact]
    public async Task ARefusedJobConfirmIsOnTheSentOperation()
    {
        var messageId = Guid.NewGuid();
        var command = Command(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])) with
        {
            ComposeMode = StaffMailComposeMode.Reply,
            OriginalMessage = new(messageId, Guid.NewGuid(), "immutable", null, null)
        };
        var ready = new AiJobRecord(
            Guid.NewGuid(), AiJobKind.QueryResponse, AiJobSubjectKind.Case, command.ContextId, "QDOS260001",
            messageId.ToString("D"), null, null, AiJobState.DraftReady, ActorKind.Staff, "starter",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + AiJobPolicy.DefaultExpiry, "client", null, null, null,
            AiJobResultKind.DraftReply, null, "Dear Ms Patel.", null, null, 3);

        async Task<(StaffMailOperation Operation, Jobs Jobs)> SendOnAsync(
            AiJobRecord job, Func<AiJobRecord, AiJobRecord>? refuseAs = null)
        {
            var jobs = new Jobs { Job = job, RefuseAs = refuseAs };
            var send = new StaffMailSend(
                new Store(), new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
                null!, new Transport(), TimeProvider.System, new ExecutionLock(), jobs, new ConfirmAiJob(jobs));
            return (await send.SendAsync(command with { AiJobId = job.JobId }, CancellationToken.None), jobs);
        }

        var (completed, completedJobs) = await SendOnAsync(ready);
        Assert.Equal(StaffMailState.Submitted, completed.State);
        Assert.Null(completed.AiJobRefusal);
        var confirm = Assert.Single(completedJobs.Transitions);
        Assert.Equal(AiJobState.Completed, confirm.TargetState);
        Assert.Equal(ready.Version, confirm.ExpectedVersion);
        Assert.Equal("operation-key:job", confirm.OperationKey);

        // The job moved on under the confirm: the mail has gone and says why.
        Assert.Equal(AiJobConfirmRefusal.Cancelled, (await SendOnAsync(
            ready, job => job with { State = AiJobState.Cancelled, Version = 4 })).Operation.AiJobRefusal);
        Assert.Equal(AiJobConfirmRefusal.Changed, (await SendOnAsync(
            ready, job => job with { Version = 4 })).Operation.AiJobRefusal);
        // Another act completed it before the send: nothing is confirmed.
        var (byHand, byHandJobs) = await SendOnAsync(
            ready with { State = AiJobState.Completed, Version = 4, LastOperationKey = "by-hand" });
        Assert.Equal(StaffMailState.Submitted, byHand.State);
        Assert.Equal(AiJobConfirmRefusal.AlreadyCompleted, byHand.AiJobRefusal);
        Assert.Empty(byHandJobs.Transitions);
        // This send completed it on an earlier run under the same key.
        Assert.Null((await SendOnAsync(
            ready with { State = AiJobState.Completed, Version = 4, LastOperationKey = "operation-key:job" }))
            .Operation.AiJobRefusal);
        // A refusal that leaves the job as it was is not the job moving on.
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendOnAsync(ready, job => job));
    }

    private static StaffMailSendCommand Command(ActionActor actor) => new(
        actor,
        Guid.NewGuid(),
        1,
        StaffMailPurpose.GeneralCorrespondence,
        Guid.NewGuid(),
        1,
        StaffMailComposeMode.New,
        null,
        [new("recipient@example.invalid", null)],
        [],
        "Subject",
        "Body",
        [],
        "operation-key");

    /// <summary>
    /// Sends through the boundary its purpose takes: a report send through
    /// <see cref="StaffReportSend"/> with a readiness that names the same
    /// generation and no artifacts, any other through the generic send.
    /// </summary>
    private static Task<StaffMailOperation> SendThroughItsBoundaryAsync(StaffMailSendCommand command)
    {
        var send = new StaffMailSend(
            new Store(),
            new Mailboxes(command.ApprovedMailboxId, command.ExpectedMailboxGeneration),
            null!, new Transport(), TimeProvider.System, new ExecutionLock(), NoJobs, NoConfirm);
        return command.Purpose == StaffMailPurpose.CaseReport
            ? new StaffReportSend(new Readiness(), send).SendAsync(
                new(command, new ReportSendReadinessRequest(
                    command.Actor, Guid.NewGuid(), command.ContextId, command.ExpectedContextVersion, [])),
                CancellationToken.None)
            : send.SendAsync(command, CancellationToken.None);
    }

    private sealed class Mailboxes(Guid id, long generation) : IApprovedStaffSendMailboxQueries
    {
        /// <summary>How many times the staff account was checked in the mailbox's own read.</summary>
        public int CurrentStaffChecks { get; private set; }

        /// <summary>The check from which the sender may no longer send, counted from one.</summary>
        public int? SenderLostFromCheck { get; init; }

        /// <summary>The check from which the mailbox can no longer send, counted from one.</summary>
        public int? ClosedFromCheck { get; init; }

        public Task<ApprovedStaffSendMailbox?> GetForCurrentStaffAsync(
            string actorSubjectId, Guid mailboxId, CancellationToken cancellationToken)
        {
            CurrentStaffChecks++;
            if (CurrentStaffChecks >= SenderLostFromCheck)
            {
                return Task.FromException<ApprovedStaffSendMailbox?>(new UnauthorizedAccessException());
            }
            return CurrentStaffChecks >= ClosedFromCheck
                ? Task.FromResult<ApprovedStaffSendMailbox?>(null)
                : GetAsync(mailboxId, cancellationToken);
        }

        public Task<ApprovedStaffSendMailbox?> GetAsync(Guid mailboxId, CancellationToken cancellationToken) =>
            Task.FromResult<ApprovedStaffSendMailbox?>(mailboxId == id
                ? new(id, "graph-mailbox", generation, 25_000_000)
                : null);
    }

    private sealed class Readiness : IReportSendReadiness
    {
        public int Calls { get; private set; }

        public Task RequireReadyAsync(
            ReportSendReadinessRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class Reader(byte[] bytes, StaffMailAttachment attachment, StaffMailAttachment? companion = null) : IReadLogicalDocumentVersion
    {
        public List<ReadLogicalDocumentVersionRequest> Requests { get; } = [];

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var source = companion is not null && companion.DocumentId == request.DocumentId ? companion : attachment;
            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(bytes, writable: false), source.DocumentId,
                source.VersionId, null, source.Sha256, bytes.Length,
                source.FileName, source.MediaType));
        }
    }

    private sealed class Transport : IStaffMailTransport
    {
        public int CreateCount { get; private set; }
        public int FindCount { get; private set; }
        public int SendCount { get; private set; }
        public bool BlockSend { get; init; }
        public Exception? RejectCreate { get; init; }
        public Exception? RejectAttach { get; init; }
        public Exception? RejectSend { get; init; }
        public bool IncompleteLookup { get; init; }
        /// <summary>Asks the engine once more, with no wait, just before a repeated write, as the Graph adapter does after any I/O in between.</summary>
        public bool RecheckBeforeRepeat { get; init; }
        /// <summary>Faults the draft request meets in turn; after each the transport asks whether to try again, as the Graph adapter does.</summary>
        public Queue<Exception> CreateFaults { get; } = [];
        public int AttachCount { get; private set; }
        public List<(int AttemptsMade, TimeSpan? RetryAfter)> RetryAsks { get; } = [];
        public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<byte[]> Attached { get; } = [];
        public List<string> AttachedNames { get; } = [];
        public Exception? RejectSize { get; init; }
        public Task ValidateEncodedSizeAsync(ApprovedStaffSendMailbox mailbox, StaffMailOperation operation, StaffMailSendCommand command, IReadOnlyList<StaffMailAttachmentContent> attachments, CancellationToken cancellationToken) =>
            RejectSize is null ? Task.CompletedTask : Task.FromException(RejectSize);
        public Task<StaffMailDraftLookupResult> FindDraftAsync(ApprovedStaffSendMailbox mailbox, StaffMailOperation operation, CancellationToken cancellationToken)
        {
            FindCount++;
            return Task.FromResult(new StaffMailDraftLookupResult(null, null, !IncompleteLookup));
        }
        public async Task<StaffMailDraftResult> CreateDraftAsync(ApprovedStaffSendMailbox mailbox, StaffMailOperation operation, StaffMailSendCommand command, CancellationToken cancellationToken, StaffMailMayRetry? mayRetry = null)
        {
            for (var attempts = 1; ; attempts++)
            {
                CreateCount++;
                if (RejectCreate is { } rejection)
                {
                    throw rejection;
                }
                if (!CreateFaults.TryDequeue(out var fault))
                {
                    return new StaffMailDraftResult("draft");
                }
                var retryAfter = (fault as StaffMailThrottledException)?.RetryAfter;
                RetryAsks.Add((attempts, retryAfter));
                if (mayRetry is null || !await mayRetry(attempts, retryAfter, cancellationToken)
                    || (RecheckBeforeRepeat && !await mayRetry(0, null, cancellationToken)))
                {
                    throw fault;
                }
            }
        }
        public async Task AttachAsync(ApprovedStaffSendMailbox mailbox, Guid operationId, string immutableDraftId, StaffMailAttachment attachment, Stream content, CancellationToken cancellationToken, StaffMailMayRetry? mayRetry = null)
        {
            AttachCount++;
            if (RejectAttach is { } rejection)
            {
                throw rejection;
            }
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            AttachedNames.Add(attachment.FileName);
            Attached.Add(buffer.ToArray());
        }
        public async Task<StaffMailSubmitResult> SendDraftAsync(ApprovedStaffSendMailbox mailbox, string immutableDraftId, CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSend = null)
        {
            if (beforeSend is not null) await beforeSend(cancellationToken);
            SendCount++;
            SendEntered.SetResult();
            if (RejectSend is { } rejection)
            {
                throw rejection;
            }
            if (BlockSend) await ReleaseSend.Task.WaitAsync(cancellationToken);
            return new StaffMailSubmitResult(DateTimeOffset.UtcNow);
        }
    }

    private sealed class CapturingReader(byte[] bytes) : IReadLogicalDocumentVersion
    {
        public ReadLogicalDocumentVersionRequest? Request { get; private set; }

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(bytes, writable: false),
                request.DocumentId, request.VersionId, request.IntakeAssetId,
                request.ExpectedSha256, bytes.Length, "instruction.eml", "message/rfc822"));
        }
    }

    private sealed class Ingress(bool enabled) : IAutomationIngressStatusQueries
    {
        public int Checks { get; private set; }

        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken)
        {
            Checks++;
            return Task.FromResult(enabled);
        }
    }

    /// <summary>
    /// The AI job ledger holding one job. A confirm completes it, unless
    /// <see cref="RefuseAs"/> is set: then the ledger refuses and the job
    /// reads as that returns.
    /// </summary>
    private sealed class Jobs : IAiJobStore
    {
        public AiJobRecord? Job { get; set; }
        public Func<AiJobRecord, AiJobRecord>? RefuseAs { get; init; }
        public List<AiJobTransition> Transitions { get; } = [];

        public Task<AiJobRecord> CreateAsync(NewAiJob job, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AiJobRecord?> GetAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(Job?.JobId == jobId ? Job : null);

        public Task<IReadOnlyDictionary<Guid, AiJobSubjectReference>> ListSubjectReferencesAsync(
            IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AiJobRecord> TransitionAsync(AiJobTransition transition, CancellationToken cancellationToken)
        {
            Transitions.Add(transition);
            var current = Job!;
            if (RefuseAs is { } refuse)
            {
                Job = refuse(current);
                throw new InvalidOperationException("The AI job changed concurrently; reload and retry.");
            }
            Job = current with
            {
                State = transition.TargetState,
                Version = current.Version + 1,
                LastOperationKey = transition.OperationKey
            };
            return Task.FromResult(Job);
        }
    }

    private sealed class ExecutionLock : IStaffMailExecutionLock
    {
        public Task<IAsyncDisposable> AcquireAsync(Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult<IAsyncDisposable>(new Lease());
        private sealed class Lease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ContendedExecutionLock : IStaffMailExecutionLock
    {
        private int held;
        public Task<IAsyncDisposable> AcquireAsync(Guid operationId, CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref held, 1, 0) != 0)
                throw new InvalidOperationException("busy");
            return Task.FromResult<IAsyncDisposable>(new Lease(this));
        }
        private sealed class Lease(ContendedExecutionLock owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Exchange(ref owner.held, 0);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Store : IStaffMailSendStore
    {
        private StaffMailOperation? operation;
        public StaffMailOperation? Operation => operation;
        public bool RejectCurrentStaff { get; init; }
        /// <summary>The state a prepared operation is found in, for a send resumed after a crash.</summary>
        public StaffMailState InitialState { get; init; } = StaffMailState.Prepared;
        public int CurrentStaffChecks { get; private set; }
        public int ExecutionReads { get; private set; }
        public int LatestOriginalReads { get; private set; }
        public Guid? LatestOriginalMessageId { get; private set; }
        public Task<StaffMailOperation> PrepareAsync(StaffMailSendCommand command, string payloadHash, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            operation ??= new(Guid.NewGuid(), InitialState, null, 1, nowUtc,
                null, null, null, command.ApprovedMailboxId, command.ExpectedMailboxGeneration,
                payloadHash, null, null, command.Purpose, command.ContextId,
                command.ExpectedContextVersion, command.OriginalMessage?.RetainedMessageId);
            return Task.FromResult(operation);
        }
        public Task<StaffMailOperation?> GetAsync(string actorSubjectId, Guid operationId, CancellationToken cancellationToken) => Task.FromResult(operation);
        public Task<StaffMailOperation?> GetLatestForOriginalAsync(string actorSubjectId, Guid retainedMessageId, CancellationToken cancellationToken)
        {
            LatestOriginalReads++;
            LatestOriginalMessageId = retainedMessageId;
            return Task.FromResult(operation);
        }
        public Task<StaffMailExecution?> GetExecutionAsync(string actorSubjectId, Guid operationId, CancellationToken cancellationToken)
        {
            ExecutionReads++;
            return Task.FromResult<StaffMailExecution?>(operation is null ? null : new(
                actorSubjectId, operation, operation.State is StaffMailState.DraftReady or StaffMailState.Sending ? "draft" : null,
                [], StaffMailPurpose.GeneralCorrespondence, Guid.NewGuid(), 1, Guid.NewGuid()));
        }
        public Task<StaffMailExecution?> GetExecutionForObservationAsync(ActionActor systemActor, Guid operationId, CancellationToken cancellationToken) => Task.FromResult<StaffMailExecution?>(null);
        public Task RequireCurrentStaffAsync(string actorSubjectId, CancellationToken cancellationToken) { CurrentStaffChecks++; return RejectCurrentStaff ? Task.FromException(new UnauthorizedAccessException()) : Task.CompletedTask; }
        public Task<StaffMailOperation> TransitionAsync(string actorSubjectId, Guid operationId, long expectedVersion, StaffMailState state, StaffMailAttemptStage? stage, string? draftImmutableId, DateTimeOffset? submittedAtUtc, DateTimeOffset? observedSentAtUtc, string? failureCode, CancellationToken cancellationToken, ScheduledMailFence? schedule = null)
        {
            var current = operation!;
            StaffMailStatePolicy.RequireTransition(current.State, state);
            operation = current with { State = state, AttemptStage = stage, Version = current.Version + 1, SubmittedAtUtc = submittedAtUtc ?? current.SubmittedAtUtc, ObservedSentAtUtc = observedSentAtUtc ?? current.ObservedSentAtUtc, FailureCode = failureCode };
            return Task.FromResult(operation);
        }
        public Task<StaffMailOperation> SetReconciliationContinuationAsync(string actorSubjectId, Guid operationId, long expectedVersion, string? continuation, CancellationToken cancellationToken)
        {
            operation = operation! with
            {
                ReconciliationContinuation = continuation,
                Version = operation.Version + 1
            };
            return Task.FromResult(operation);
        }
        public Task TransitionObservedSentAsync(ActionActor systemActor, Guid operationId, long expectedVersion, string immutableMessageId, DateTimeOffset providerSentAtUtc, DateTimeOffset observedAtUtc, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>A clock whose delays end at once and are recorded, so a retry's wait is read without being waited out.</summary>
    private sealed class ImmediateClock : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waits.Add(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
