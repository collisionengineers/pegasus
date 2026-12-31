using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Core.Documents;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Persistence;
using Pegasus.IntegrationTests.Support;
using Xunit.Abstractions;

namespace Pegasus.IntegrationTests.Reports;

/// <summary>
/// The durable half of the one-step report send (operator, 6 October 2026):
/// the generation store re-reads the Case, its lease and the generation's
/// rows for one delivery, the dispatch facts are read from the Case, its
/// Principal's report sending rules and its instruction, and the send
/// boundary re-reads the confirmed artifacts and filed estimates by exact
/// identity, hash and length. The transport is a recording double; nothing
/// here sends or records a Sent state.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseReportDeliveryPersistenceTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset StartUtc = new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    private const string RouteSender = "origin-sender@principal.example";
    private const string ChosenMailboxAddress = "reports@collisionengineers.example";
    private const string InstructionMailboxAddress = "engineers@collisionengineers.example";
    private const string InstructionMailboxGraphId = "delivery-instruction-mailbox";
    private static readonly Guid ChosenMailboxId = Guid.Parse("6f0d6a43-4a8e-4c55-9d4e-1f7a0d2c9b01");
    private static readonly Guid InstructionMailboxId = TestMailboxId.From(InstructionMailboxGraphId);

    private const string HoldText = "Authorise the garage.";
    private const string StopText = "Images must come from the assessor.";

    [Fact]
    public async Task ACaseWithoutAWorkRowHasNoReportSendHistory()
    {
        await using var harness = await Harness.CreateAsync(PreviousJobRules);
        var history = await new EfCaseReportSendHistoryQueries(harness.Factory)
            .GetAsync(Guid.NewGuid(), CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(CaseReportSendHistory.None, history);
    }

    /// <summary>
    /// A Principal whose rules hold every send until the garage is
    /// authorised, remind staff to send the WhatsApp, and stop the send of an
    /// Inspection report, which every Case here is.
    /// </summary>
    private static readonly PrincipalReportSendingRules HeldRules = Held(HoldText, "Inspection");

    /// <summary>The same rules with a Stop no Case here meets: its rule names the Audit report.</summary>
    private static readonly PrincipalReportSendingRules HeldRulesWithNoStop = Held(HoldText, "Audit");

    /// <summary>A Principal whose one rule removes a copy on a previous job (Report Sending SOP v8).</summary>
    private static readonly PrincipalReportSendingRules PreviousJobRules = PrincipalReportSendingRules.Default with
    {
        Rules =
        [
            new(
                [[new(ReportSendingFact.PreviousJob, [])]],
                [new(ReportSendingActionKind.NeverCc, Addresses: ["repairs@garage.example"])])
        ]
    };

    /// <summary>
    /// The default actions, a Hold of <paramref name="hold"/> and a task on
    /// every Case, and one rule on the Case type that adds a task and a Stop.
    /// </summary>
    private static PrincipalReportSendingRules Held(string hold, string caseType) => new(
        [
            .. PrincipalReportSendingRules.Default.EveryCase,
            new(ReportSendingActionKind.Hold, Text: hold),
            new(ReportSendingActionKind.Task, Text: "Send the WhatsApp.")
        ],
        [
            new(
                [[new(ReportSendingFact.CaseType, [caseType])]],
                [
                    new(ReportSendingActionKind.Task, Text: "Chase the images."),
                    new(ReportSendingActionKind.Stop, Text: StopText)
                ])
        ]);

    /// <summary>The default actions and <paramref name="actions"/> on every Case.</summary>
    private static PrincipalReportSendingRules EveryCase(params ReportSendingAction[] actions) =>
        PrincipalReportSendingRules.Default with
        {
            EveryCase = [.. PrincipalReportSendingRules.Default.EveryCase, .. actions]
        };

    [Fact]
    public async Task SendHandsTheTransportTheConfirmedArtifactAndTheReviewedRecipients()
    {
        await using var harness = await Harness.CreateAsync();

        var command = await harness.SendAsync(harness.Request());

        Assert.Equal(harness.GenerationId, command.Mail.ContextId);
        Assert.Equal(1, command.Mail.ExpectedContextVersion);
        Assert.Equal(StaffMailPurpose.CaseReport, command.Mail.Purpose);
        // No registration is recorded and no instruction is replied to, so
        // the subject names the Case's reference.
        Assert.Equal(
            ("handler@principal.example", "DVR-31001 Report", "Please find attached our report."),
            (Assert.Single(command.Mail.To).Address, command.Mail.Subject, command.Mail.Body));
        var pinned = Assert.Single(command.Report.Artifacts);
        Assert.Equal(
            (harness.Artifact.DocumentId, harness.Artifact.VersionId, harness.Artifact.Sha256, harness.Artifact.ContentLength),
            (pinned.DocumentId!.Value, pinned.VersionId!.Value, pinned.Sha256, pinned.ContentLength));
        // Custody keeps "report.pdf"; the mail names the report for its readers.
        Assert.Equal("report.pdf", pinned.FileName);
        var sent = Assert.Single(command.Mail.Attachments);
        Assert.StartsWith("DVR-31001 ", sent.FileName, StringComparison.Ordinal);
        Assert.EndsWith(" report.pdf", sent.FileName, StringComparison.Ordinal);
        await harness.Readiness().RequireReadyAsync(command.Report, CancellationToken.None);
    }

    /// <summary>
    /// Without reviewed recipients the plan addresses the delivery: under the
    /// default rules, the effective sender of the instruction that opened the
    /// Case.
    /// </summary>
    [Fact]
    public async Task SendWithoutReviewedRecipientsAddressesThePlansRecipients()
    {
        await using var harness = await Harness.CreateAsync();

        var command = await harness.SendAsync(harness.Request() with { ReviewedRecipients = null });

        Assert.Equal(RouteSender, Assert.Single(command.Mail.To).Address);
        Assert.Empty(command.Mail.Cc);
    }

    [Theory]
    [InlineData(ScheduledMailState.Pending, ScheduledReportConflictException.Booked)]
    [InlineData(ScheduledMailState.Review, ScheduledReportConflictException.Booked)]
    [InlineData(ScheduledMailState.Dispatching, ScheduledReportConflictException.Sending)]
    [InlineData(ScheduledMailState.Unknown, ScheduledReportConflictException.Unknown)]
    public async Task OutstandingBookingBlocksTheSameGeneratedReport(ScheduledMailState state, string expected)
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var store = new EfScheduledMailStore(harness.Factory);
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail, report.Report);
        await store.BookAsync(item, CancellationToken.None);
        await store.BookAsync(item with { Id = Guid.NewGuid() }, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state));
        var other = report.Mail with { Actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            ApprovedMailboxId = Guid.NewGuid(), OperationKey = "other-report-send" };
        var refusal = await Assert.ThrowsAsync<ScheduledReportConflictException>(() =>
            new EfStaffMailSendStore(harness.Factory).PrepareAsync(other, new string('A', 64), StartUtc, CancellationToken.None));
        Assert.Equal(expected, refusal.Message);
        var booking = item with { Id = Guid.NewGuid(), Mail = other };
        var duplicate = await Assert.ThrowsAsync<ScheduledReportConflictException>(() => store.BookAsync(booking, CancellationToken.None));
        Assert.Equal(expected, duplicate.Message);
    }

    [Fact]
    public async Task AnUnreadableBookingBlocksReportsButNotOrdinaryMail()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var store = new EfScheduledMailStore(harness.Factory);
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail, report.Report);
        await store.BookAsync(item, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ScheduledMail SET Payload = {'{'} WHERE Id = {item.Id}");
        var other = report.Mail with { OperationKey = "unreadable-report" };
        var refusal = await Assert.ThrowsAsync<ScheduledReportConflictException>(() =>
            new EfStaffMailSendStore(harness.Factory).PrepareAsync(other, new string('A', 64), StartUtc, CancellationToken.None));
        Assert.Equal(ScheduledReportConflictException.Unreadable, refusal.Message);
        var ordinary = other with { Purpose = StaffMailPurpose.GeneralCorrespondence, ContextId = harness.CaseId,
            OperationKey = "ordinary-mail", SecondReport = null };
        var prepared = await new EfStaffMailSendStore(harness.Factory).PrepareAsync(ordinary, new string('B', 64), StartUtc, CancellationToken.None);
        Assert.Equal(StaffMailState.Prepared, prepared.State);
        var otherGeneration = await harness.SeedOtherGenerationAsync();
        var otherCaseReport = report.Mail with { ContextId = otherGeneration, OperationKey = "other-case-report" };
        var otherPrepared = await new EfStaffMailSendStore(harness.Factory).PrepareAsync(
            otherCaseReport, new string('C', 64), StartUtc, CancellationToken.None);
        Assert.Equal(StaffMailState.Prepared, otherPrepared.State);
    }

    [Theory]
    [InlineData(StaffMailState.Prepared)]
    [InlineData(StaffMailState.DraftCreating)]
    [InlineData(StaffMailState.DraftReady)]
    [InlineData(StaffMailState.Sending)]
    [InlineData(StaffMailState.Submitted)]
    public async Task BookingIsRefusedWhileAnImmediateReportSendIsOutstanding(StaffMailState state)
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var operation = await new EfStaffMailSendStore(harness.Factory).PrepareAsync(
            report.Mail, new string('A', 64), StartUtc, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<StaffMailSendOperationEntity>().Where(row => row.Id == operation.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state));
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail with { OperationKey = "later-booking" }, report.Report);
        var refusal = await Assert.ThrowsAsync<ScheduledReportConflictException>(() =>
            new EfScheduledMailStore(harness.Factory).BookAsync(item, CancellationToken.None));
        Assert.Equal(ScheduledReportConflictException.Sending, refusal.Message);
    }

    [Theory]
    [InlineData(StaffMailState.Failed)]
    [InlineData(StaffMailState.Cancelled)]
    [InlineData(StaffMailState.Sent)]
    [InlineData(StaffMailState.Unknown)]
    public async Task SettledOrImmediateUnknownReportDoesNotBlockBooking(StaffMailState state)
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var operation = await new EfStaffMailSendStore(harness.Factory).PrepareAsync(
            report.Mail, new string('A', 64), StartUtc, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<StaffMailSendOperationEntity>().Where(row => row.Id == operation.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state));
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail with { OperationKey = "new-booking" }, report.Report);
        await new EfScheduledMailStore(harness.Factory).BookAsync(item, CancellationToken.None);
        await using var verify = await harness.Factory.CreateDbContextAsync();
        Assert.True(await verify.Set<ScheduledMailEntity>().AnyAsync(row => row.Id == item.Id));
    }

    [Fact]
    public async Task CancellingABookingUnblocksReportPreparationAndRebooking()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var store = new EfScheduledMailStore(harness.Factory);
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail, report.Report);
        await store.BookAsync(item, CancellationToken.None);
        Assert.True(await store.ChangeAsync(item.CaseId, item.Id, item.Version, null, CancellationToken.None));
        var immediate = report.Mail with { OperationKey = "after-cancel-immediate" };
        var prepared = await new EfStaffMailSendStore(harness.Factory).PrepareAsync(immediate, new string('A', 64), StartUtc, CancellationToken.None);
        Assert.Equal(StaffMailState.Prepared, prepared.State);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<StaffMailSendOperationEntity>().Where(row => row.Id == prepared.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, StaffMailState.Failed));
        var next = item with { Id = Guid.NewGuid(), Mail = report.Mail with { OperationKey = "after-cancel-booking" } };
        await store.BookAsync(next, CancellationToken.None);
    }

    [Fact]
    public async Task SentJournalUnblocksTheBookingWhileSubmittedStillBlocks()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var store = new EfScheduledMailStore(harness.Factory);
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail, report.Report);
        await store.BookAsync(item, CancellationToken.None);
        Assert.True(await store.ClaimAsync(item, CancellationToken.None));
        var journal = new EfStaffMailSendStore(harness.Factory);
        var operation = await journal.PrepareAsync(report.Mail with { ScheduleId = item.Id, ScheduleVersion = 2 },
            new string('A', 64), StartUtc, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
        {
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, ScheduledMailState.Unknown));
            await db.Set<StaffMailSendOperationEntity>().Where(row => row.Id == operation.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, StaffMailState.Submitted));
        }
        var other = report.Mail with { OperationKey = "after-observation" };
        var refusal = await Assert.ThrowsAsync<ScheduledReportConflictException>(() =>
            journal.PrepareAsync(other, new string('B', 64), StartUtc, CancellationToken.None));
        Assert.Equal(ScheduledReportConflictException.Sending, refusal.Message);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<StaffMailSendOperationEntity>().Where(row => row.Id == operation.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, StaffMailState.Sent));
        var prepared = await journal.PrepareAsync(other, new string('B', 64), StartUtc, CancellationToken.None);
        Assert.Equal(StaffMailState.Prepared, prepared.State);
    }

    [Fact]
    public async Task ABookingAndImmediateSendOfTheSameReportCannotBothPrepare()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail with { OperationKey = "racing-booking" }, report.Report);
        async Task<Exception?> Attempt(Func<Task> action)
        {
            try { await action(); return null; }
            catch (Exception error) { return error; }
        }
        var outcomes = await Task.WhenAll(
            Attempt(() => new EfScheduledMailStore(harness.Factory).BookAsync(item, CancellationToken.None)),
            Attempt(async () => { await new EfStaffMailSendStore(harness.Factory).PrepareAsync(
                report.Mail with { OperationKey = "racing-send" }, new string('A', 64), StartUtc, CancellationToken.None); }));
        Assert.Single(outcomes, outcome => outcome is null);
        Assert.Single(outcomes, outcome => outcome is ScheduledReportConflictException);
    }

    [Fact]
    public async Task FreshGenerationIsDistinctButEitherReportInAPairIsBlocked()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        Guid freshId;
        await using (var db = await harness.Factory.CreateDbContextAsync())
        {
            var fresh = await db.Set<CaseReportGenerationEntity>().IgnoreAutoIncludes().AsNoTracking()
                .SingleAsync(row => row.Id == harness.GenerationId);
            fresh.Id = Guid.NewGuid();
            fresh.SnapshotHash = new string('F', 64);
            freshId = fresh.Id;
            db.Add(fresh);
            await db.SaveChangesAsync();
        }
        var store = new EfScheduledMailStore(harness.Factory);
        var booked = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail, report.Report);
        await store.BookAsync(booked, CancellationToken.None);
        var journal = new EfStaffMailSendStore(harness.Factory);
        var freshMail = report.Mail with { ContextId = freshId, OperationKey = "fresh-generation" };
        var prepared = await journal.PrepareAsync(freshMail, new string('A', 64), StartUtc, CancellationToken.None);
        Assert.Equal(StaffMailState.Prepared, prepared.State);
        var paired = freshMail with { OperationKey = "paired-generation", SecondReport = new(harness.GenerationId, 1) };
        var refusal = await Assert.ThrowsAsync<ScheduledReportConflictException>(() =>
            journal.PrepareAsync(paired, new string('B', 64), StartUtc, CancellationToken.None));
        Assert.Equal(ScheduledReportConflictException.Booked, refusal.Message);
    }

    [Fact]
    public async Task ReschedulingRequiresTheFrozenReportAndAttachmentToRemainReady()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        await using (var db = await harness.Factory.CreateDbContextAsync())
        {
            var staffId = Guid.Parse(harness.Staff.SubjectId);
            var role = await db.Roles.SingleAsync(value => value.NormalizedName == "USER");
            db.Users.Add(new PegasusIdentityUser { Id = staffId, UserName = "report.reschedule",
                NormalizedUserName = "REPORT.RESCHEDULE", IsEnabled = true });
            db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = staffId, RoleId = role.Id });
            db.ApprovedMailboxes.Add(new ApprovedMailboxEntity { Id = report.Mail.ApprovedMailboxId,
                Address = ChosenMailboxAddress, AllowOutgoing = true, MailboxGeneration = report.Mail.ExpectedMailboxGeneration,
                MailboxIdentity = "report-reschedule", SentFolderIdentity = "sent", ActivatedAtUtc = StartUtc });
            await db.SaveChangesAsync();
        }
        var store = new EfScheduledMailStore(harness.Factory);
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Review, report.Mail, report.Report);
        await store.BookAsync(item, CancellationToken.None);
        Assert.True(Assert.Single(await store.ListAsync(harness.CaseId, CancellationToken.None)).CanReschedule);
        await harness.SetGenerationVersionAsync(2);
        Assert.False(Assert.Single(await store.ListAsync(harness.CaseId, CancellationToken.None)).CanReschedule);
        Assert.False(await store.ChangeAsync(harness.CaseId, item.Id, 1, StartUtc.AddDays(2), CancellationToken.None));
        await harness.SetGenerationVersionAsync(1);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<DocumentVersionEntity>().Where(row => row.Id == harness.ArtifactVersionId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsLogicallyRemoved, true));
        Assert.False(Assert.Single(await store.ListAsync(harness.CaseId, CancellationToken.None)).CanReschedule);
    }

    [Fact]
    public async Task ScheduledReportRechecksMatchedInstructionAddressButKeepsTypedAddressLiteral()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var store = new EfScheduledMailStore(harness.Factory);
        var command = report.Mail with { To = [new(RouteSender, null)], Cc = [new("typed@example.invalid", null)] };
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, command, report.Report);
        await store.BookAsync(item, CancellationToken.None);
        var ordinary = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, command with { Purpose = StaffMailPurpose.GeneralCorrespondence,
                ContextId = harness.CaseId, To = [new("typed@example.invalid", null)], Cc = [],
                OperationKey = "literal-address", SecondReport = null });
        await store.BookAsync(ordinary, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
        {
            var receiptId = await db.Cases.Where(row => row.Id == harness.CaseId).Select(row => row.OriginIntakeReceiptId).SingleAsync();
            await db.IntakeMailRouteDecisions.Where(row => row.IntakeReceiptId == receiptId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.EffectiveSenderAddress, "changed@example.invalid"));
        }
        Assert.Contains(ScheduledMailReasons.Recipients, await store.HoldReasonsAsync(item, CancellationToken.None));
        Assert.DoesNotContain(ScheduledMailReasons.Recipients, await store.HoldReasonsAsync(ordinary, CancellationToken.None));
    }

    [Fact]
    public async Task ScheduledReportHoldsWhenASelectedGeneratedCompanionStopsBeingConfirmed()
    {
        await using var harness = await Harness.CreateAsync();
        var report = await harness.SendAsync(harness.Request());
        var companion = await harness.SeedCaseFileAsync(DocumentSemanticRole.Other);
        await using (var db = await harness.Factory.CreateDbContextAsync())
        {
            db.Set<GeneratedCaseArtifactEntity>().Add(new GeneratedCaseArtifactEntity
            {
                Id = Guid.NewGuid(), GenerationId = harness.GenerationId, VersionId = companion.Attachment.VersionId,
                Kind = nameof(CaseReportArtifactKind.RepairSpecification), Sha256 = companion.Attachment.Sha256,
                State = nameof(CaseReportArtifactStatus.Confirmed), OperationKey = "companion-hold"
            });
            await db.SaveChangesAsync();
        }
        var request = report.Report with { Artifacts = [.. report.Report.Artifacts, companion.Attachment] };
        var mail = report.Mail with { Attachments = [.. report.Mail.Attachments, companion.Attachment] };
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, mail, request);
        var store = new EfScheduledMailStore(harness.Factory);
        await store.BookAsync(item, CancellationToken.None);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<GeneratedCaseArtifactEntity>().Where(row => row.GenerationId == harness.GenerationId
                && row.Kind == nameof(CaseReportArtifactKind.RepairSpecification))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, nameof(CaseReportArtifactStatus.Failed)));
        Assert.Contains(ScheduledMailReasons.Report, await store.HoldReasonsAsync(item, CancellationToken.None));
    }

    /// <summary>
    /// A send booked while its report is recorded on its way to Box is held
    /// neither for its report nor for its attachments, before or after Box
    /// files it, so it is sent at its time and can be rescheduled; it is held
    /// once the report's filing reads failed.
    /// </summary>
    [Fact]
    public async Task AScheduledSendOfAReportOnItsWayToBoxIsNotHeldForItsReport()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.RecordOnItsWayToBoxAsync();
        var report = await harness.SendAsync(harness.Request());
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, report.Mail, report.Report);
        var store = new EfScheduledMailStore(harness.Factory);
        await store.BookAsync(item, CancellationToken.None);

        var storing = await store.HoldReasonsAsync(item, CancellationToken.None);
        Assert.DoesNotContain(ScheduledMailReasons.Report, storing);
        Assert.DoesNotContain(ScheduledMailReasons.Attachments, storing);
        await harness.FileVersionInBoxAsync();
        var filed = await store.HoldReasonsAsync(item, CancellationToken.None);
        Assert.DoesNotContain(ScheduledMailReasons.Report, filed);
        Assert.DoesNotContain(ScheduledMailReasons.Attachments, filed);

        await harness.SetArtifactStateAsync(nameof(CaseReportArtifactStatus.Failed));
        Assert.Contains(ScheduledMailReasons.Report, await store.HoldReasonsAsync(item, CancellationToken.None));
    }

    /// <summary>
    /// Only the booked generation's own documents may go while still on their
    /// way to Box: a Case file the send attaches that is still pending, even
    /// with a copy kept for filing, holds the send for its attachments.
    /// </summary>
    [Fact]
    public async Task AScheduledReportSendIsHeldForACaseFileStillOnItsWayToBox()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.RecordOnItsWayToBoxAsync();
        var report = await harness.SendAsync(harness.Request());
        var file = await harness.SeedCaseFileAsync(DocumentSemanticRole.Other, custody: DocumentCustodyStatus.Pending);
        await using (var db = await harness.Factory.CreateDbContextAsync())
            await db.Set<DocumentVersionEntity>().Where(row => row.Id == file.Attachment.VersionId)
                .ExecuteUpdateAsync(set => set.SetProperty(
                    row => row.PendingContentStorageKey, "sha256/EE/" + new string('E', 64)));
        var request = report.Report with { Artifacts = [.. report.Report.Artifacts, file.Attachment] };
        var mail = report.Mail with { Attachments = [.. report.Mail.Attachments, file.Attachment] };
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, 1, StartUtc.AddDays(1), 1,
            ScheduledMailState.Pending, mail, request);
        var store = new EfScheduledMailStore(harness.Factory);
        await store.BookAsync(item, CancellationToken.None);

        Assert.Contains(ScheduledMailReasons.Attachments, await store.HoldReasonsAsync(item, CancellationToken.None));
    }

    [Fact]
    public async Task SendRefusesAStaleSupersededOrOtherVersionGeneration()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SetGenerationStateAsync(nameof(CaseReportGenerationState.Stale));
        await harness.RefusalAsync(harness.Request());

        await harness.SetGenerationStateAsync(nameof(CaseReportGenerationState.Confirmed));
        await harness.SupersedeGenerationAsync();
        await harness.RefusalAsync(harness.Request());

        await using var fresh = await Harness.CreateAsync();
        await fresh.SetGenerationVersionAsync(7);
        await fresh.RefusalAsync(fresh.Request(expectedGenerationVersion: 1));
    }

    [Fact]
    public async Task SendRefusesAGenerationWhoseReportFailed()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SetGenerationStateAsync(nameof(CaseReportGenerationState.Pending));
        await harness.SetArtifactStateAsync(nameof(CaseReportArtifactStatus.Failed));

        await harness.RefusalAsync(harness.Request());
    }

    /// <summary>
    /// A report recorded on its way to Box (the generation and its report
    /// Pending, the version Pending with Pegasus's own copy) is sent with the
    /// version's identity and hash, the same attachment it is once Box
    /// confirms it. The send boundary's re-check passes while it is on its way,
    /// once Box has filed the version before the report's record is settled,
    /// and is refused once its filing reads failed.
    /// </summary>
    [Fact]
    public async Task AReportRecordedOnItsWayToBoxIsSentAsTheStoredReportIs()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.RecordOnItsWayToBoxAsync();

        var command = await harness.SendAsync(harness.Request());

        var attachment = Assert.Single(command.Report.Artifacts);
        Assert.Equal(harness.Artifact.DocumentId, attachment.DocumentId);
        Assert.Equal(harness.ArtifactVersionId, attachment.VersionId);
        Assert.Equal(harness.Artifact.Sha256, attachment.Sha256);
        Assert.Equal(harness.Artifact.ContentLength, attachment.ContentLength);
        await harness.Readiness().RequireReadyAsync(command.Report, CancellationToken.None);

        await harness.FileVersionInBoxAsync();
        await harness.Readiness().RequireReadyAsync(command.Report, CancellationToken.None);

        await harness.SetArtifactStateAsync(nameof(CaseReportArtifactStatus.Failed));
        await Assert.ThrowsAsync<ReportSendNotReadyException>(
            () => harness.Readiness().RequireReadyAsync(command.Report, CancellationToken.None));
    }

    /// <summary>
    /// A report recorded on its way to Box is sent through the real staff-mail
    /// journal and engine: the send is linked to its Case by the hash its
    /// version carries, and the file is asked for from Pegasus's own copy.
    /// </summary>
    [Fact]
    public async Task AReportStillStoringIsSentThroughTheMailJournal()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedSendingStaffAsync();
        await harness.RecordOnItsWayToBoxAsync();
        var reader = new EchoingVersionReader();
        var transport = new AcceptingTransport();

        var operation = await harness.SendThroughJournalAsync(harness.Request(), reader, transport);

        Assert.Null(operation.FailureCode);
        Assert.Equal(StaffMailState.Submitted, operation.State);
        Assert.Equal(harness.ArtifactVersionId, Assert.Single(transport.Attached).VersionId);
        Assert.True(Assert.Single(reader.Requests).PendingCopy);
    }

    [Fact]
    public async Task AStoringFeeNoteBesideAStoredReportIsSentThroughTheMailJournal()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedSendingStaffAsync();
        var feeNote = await harness.SeedFeeNoteAsync();
        var transport = new AcceptingTransport();

        var operation = await harness.SendThroughJournalAsync(
            harness.Request() with
            {
                Attach = [CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.FeeNote]
            },
            new EchoingVersionReader(),
            transport);

        Assert.Null(operation.FailureCode);
        Assert.Equal(StaffMailState.Submitted, operation.State);
        Assert.Collection(
            transport.Attached,
            report => Assert.Equal(harness.ArtifactVersionId, report.VersionId),
            note => Assert.Equal(feeNote.VersionId, note.VersionId));
    }

    /// <summary>
    /// The statements one Send report press makes from its prepare to the
    /// accepted send, for a report and its fee note that answer the
    /// instruction e-mail: the use case, journal, upload progress and Graph
    /// sender are the real ones, and only Graph and the files' bytes are
    /// doubles. The three application locks are not counted (they are not
    /// Entity Framework commands), nor is the one read that opens each file.
    /// </summary>
    [Fact]
    public async Task ASendOfAReportAndItsFeeNoteStaysWithinItsStatements()
    {
        const int ceiling = 89;
        await using var harness = await Harness.CreateAsync();
        await harness.SeedSendingStaffAsync();
        await harness.SeedRetainedInstructionAsync([]);
        await harness.SeedFeeNoteAsync();
        var counter = new SqlStatementCounter();

        var operation = await harness.PressSendAsync(
            harness.Request() with
            {
                Attach = [CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.FeeNote]
            },
            counter);

        output.WriteLine($"{counter.Count} statements");
        output.WriteLine(counter.Describe());
        Assert.Null(operation.FailureCode);
        Assert.Equal(StaffMailState.Submitted, operation.State);
        Assert.True(counter.Count <= ceiling, $"{counter.Count} statements:{Environment.NewLine}{counter.Describe()}");
    }

    [Fact]
    public async Task AStoringReportNamedWithAnotherHashIsNotLinkedToItsCase()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.RecordOnItsWayToBoxAsync();
        var command = await harness.SendAsync(harness.Request());
        var attachment = Assert.Single(command.Mail.Attachments);
        var row = await harness.PrepareAsync(command with
        {
            Mail = command.Mail with { Attachments = [attachment with { Sha256 = new string('f', 64) }] }
        });

        var execution = await new EfStaffMailSendStore(harness.Factory).GetExecutionAsync(
            harness.Staff.SubjectId, row.Id, CancellationToken.None);

        Assert.NotNull(execution);
        Assert.Null(execution.CaseId);
    }

    [Fact]
    public async Task SendRequiresTheHeldLeaseAndRefusesACaseVersionFromTheFuture()
    {
        await using var harness = await Harness.CreateAsync();

        await Assert.ThrowsAsync<CaseVersionConflictException>(
            () => harness.SendAsync(harness.Request(expectedCaseVersion: 2)));
        await AssertThrowsAsyncAny<CaseEditLeaseExpiredException, CaseEditLeaseConflictException>(
            () => harness.SendAsync(harness.Request(leaseToken: "foreign-lease")));
    }

    /// <summary>
    /// System work never ends a member of staff's edit session (operator,
    /// 6 October 2026), so a Case it moved after the page was read does not
    /// refuse the send made under the lease, at the store or at the send
    /// boundary.
    /// </summary>
    [Fact]
    public async Task SystemWorkThatMovedTheCaseDoesNotRefuseTheSend()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.MoveCaseVersionAsync(3);

        var command = await harness.SendAsync(harness.Request(expectedCaseVersion: 1));

        await harness.Readiness().RequireReadyAsync(command.Report, CancellationToken.None);
    }

    [Fact]
    public async Task ReadinessRefusesWhenAConfirmedArtifactChangedUnderneath()
    {
        await using var harness = await Harness.CreateAsync();
        var command = await harness.SendAsync(harness.Request());
        var readiness = harness.Readiness();

        // The attachment still matches its confirmed row: ready.
        await readiness.RequireReadyAsync(command.Report, CancellationToken.None);

        await harness.TamperVersionAsync(harness.ArtifactVersionId);
        await Assert.ThrowsAsync<ReportSendNotReadyException>(
            () => readiness.RequireReadyAsync(command.Report, CancellationToken.None));
    }

    [Fact]
    public async Task ReadinessRefusesAGenerationThatWentStaleAfterTheSendBegan()
    {
        await using var harness = await Harness.CreateAsync();
        var command = await harness.SendAsync(harness.Request());

        await harness.SetGenerationStateAsync(nameof(CaseReportGenerationState.Stale));

        await Assert.ThrowsAsync<ReportSendNotReadyException>(
            () => harness.Readiness().RequireReadyAsync(command.Report, CancellationToken.None));
    }

    /// <summary>
    /// The Inspection report of a Case that has its Audit is sent on its own
    /// work, and once sent it is sent again when needed (operator, 2 and
    /// 6 October 2026). It is not the current work's report.
    /// </summary>
    [Fact]
    public async Task TheInspectionReportIsSentOnItsOwnWorkOnceTheAuditExistsAndAgainOnceSent()
    {
        await using var harness = await Harness.CreateAsync();
        await CaseReportGenerationPersistenceTests.GiveAuditAsync(harness.Factory, harness.CaseId, StartUtc);
        var request = harness.Request() with { Work = CaseWorkSelector.Primary };

        await harness.SendAsync(request);
        await CaseReportGenerationPersistenceTests.LinkInspectionSentEvidenceAsync(harness.Factory, harness.CaseId, StartUtc);
        await harness.SendAsync(request with { OperationKey = "send-report-2" });

        await harness.RefusalAsync(request with { Work = CaseWorkSelector.Current });
    }

    /// <summary>
    /// The facts carry the work whose report is being sent, which a Case
    /// type rule compares (operator, 13 October 2026): the Inspection report
    /// before the Audit exists, then the Audit report on the current work and
    /// the Inspection report on its own.
    /// </summary>
    [Fact]
    public async Task TheDispatchFactsCarryTheWorkWhoseReportIsBeingSent()
    {
        await using var harness = await Harness.CreateAsync();

        Assert.Equal(CaseWorkKind.Primary, (await harness.FactsAsync())!.ReportWork);

        await CaseReportGenerationPersistenceTests.GiveAuditAsync(harness.Factory, harness.CaseId, StartUtc);

        Assert.Equal(CaseWorkKind.Audit, (await harness.FactsAsync())!.ReportWork);
        Assert.Equal(CaseWorkKind.Primary, (await harness.FactsAsync(CaseWorkSelector.Primary))!.ReportWork);
    }

    /// <summary>
    /// A Case opened from an uploaded file holds no retained instruction: the
    /// facts carry the Principal's rules and the route decision's effective
    /// sender, and nothing to reply to.
    /// </summary>
    [Fact]
    public async Task TheDispatchFactsOfACaseWithNoRetainedInstructionCarryTheRouteSenderAndNothingToReplyTo()
    {
        await using var harness = await Harness.CreateAsync();

        var facts = await harness.FactsAsync();

        Assert.NotNull(facts);
        Assert.Equal("DVR-31001", facts.CaseReference);
        Assert.Equal("Report delivery test", facts.PrincipalName);
        Assert.Equal(PrincipalReportSendingRules.Default, facts.Rules);
        Assert.Null(facts.Instruction);
        Assert.Equal(RouteSender, facts.OriginalSender);
        Assert.Equal(RouteSender, facts.Sender);
        Assert.Null(facts.Registration);
        Assert.Empty(facts.FiledEstimates);
    }

    /// <summary>
    /// The instruction is the retained message of the Case's origin receipt,
    /// held in the approved mailbox it is replied from. Its sender is the
    /// route decision's effective sender, never the retained row's own
    /// sender.
    /// </summary>
    [Fact]
    public async Task TheDispatchFactsJoinTheRetainedInstructionAndTheMailboxHoldingIt()
    {
        await using var harness = await Harness.CreateAsync();
        var messageId = await harness.SeedRetainedInstructionAsync(cc: ["copy@principal.example"]);

        var facts = await harness.FactsAsync();

        Assert.NotNull(facts);
        var instruction = Assert.IsType<ReportInstructionMessage>(facts.Instruction);
        Assert.Equal(messageId, instruction.RetainedMessageId);
        Assert.Equal(InstructionMailboxId, instruction.MailboxId);
        Assert.Equal(InstructionMailboxAddress, instruction.MailboxAddress);
        Assert.Equal("immutable-instruction", instruction.ImmutableMessageId);
        Assert.Equal("<instruction@principal.example>", instruction.InternetMessageId);
        Assert.Equal("conversation-instruction", instruction.ConversationId);
        Assert.Equal(RouteSender, instruction.EffectiveSender);
        Assert.Equal(["copy@principal.example"], instruction.Cc);
        Assert.Equal("Claim for AB12 CDE", instruction.Subject);
        Assert.Equal(RouteSender, facts.Sender);
    }

    /// <summary>
    /// A route decision that could not resolve the sender gives the report
    /// no sender at all, even though the retained message names one.
    /// </summary>
    [Fact]
    public async Task AnUnresolvedRouteSenderGivesNoSenderEvenWhenTheRetainedMessageNamesOne()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedRetainedInstructionAsync(cc: []);
        await harness.UnresolveRouteSenderAsync();

        var facts = await harness.FactsAsync();

        Assert.NotNull(facts);
        Assert.NotNull(facts.Instruction);
        Assert.Null(facts.Instruction.EffectiveSender);
        Assert.Null(facts.OriginalSender);
        Assert.Null(facts.Sender);
    }

    /// <summary>
    /// An uploaded e-mail sits in no mailbox: it gives nothing to reply to.
    /// </summary>
    [Fact]
    public async Task AnUploadedEmailGivesNothingToReplyTo()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedUploadedInstructionAsync();

        var facts = await harness.FactsAsync();

        Assert.NotNull(facts);
        Assert.Null(facts.Instruction);
        Assert.Equal(RouteSender, facts.Sender);
    }

    /// <summary>
    /// The registration is the accepted value: the confirmed one, else the
    /// intake fact, never a suggestion.
    /// </summary>
    [Fact]
    public async Task TheRegistrationIsTheConfirmedValueElseTheIntakeFact()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedRegistrationAsync(fact: "AB12 CDE", suggestion: "ZZ99 ZZZ");

        Assert.Equal("AB12 CDE", (await harness.FactsAsync())!.Registration);

        await harness.ConfirmRegistrationAsync("AB12CDE");

        Assert.Equal("AB12CDE", (await harness.FactsAsync())!.Registration);
        var command = await harness.SendAsync(harness.Request());
        Assert.Equal("AB12CDE Report", command.Mail.Subject);
    }

    /// <summary>
    /// "Previous job" (operator, 16 October 2026) is another Case of the same
    /// Principal whose accepted registration is this vehicle's, compared
    /// without spaces or case, with a report send that left. The Case's own
    /// send, a send still being prepared, another registration and another
    /// Principal's Case do not count.
    /// </summary>
    [Fact]
    public async Task APreviousJobIsAnotherCaseOfThePrincipalForTheVehicleWithASentReport()
    {
        await using var harness = await Harness.CreateAsync(PreviousJobRules);
        await harness.SeedRegistrationAsync(fact: "AB12 CDE", suggestion: "ZZ99 ZZZ");
        var later = await harness.SeedOtherCaseAsync(2, "ab12cde");
        var otherVehicle = await harness.SeedOtherCaseAsync(3, "XY34 ZZZ");
        var otherPrincipal = await harness.SeedOtherCaseAsync(4, "AB12 CDE", samePrincipal: false);

        Assert.False((await harness.FactsOfAsync(later)).PreviousJob);

        await harness.SeedReportSendAsync(StaffMailState.Prepared);
        Assert.False((await harness.FactsOfAsync(later)).PreviousJob);

        await harness.SeedReportSendAsync(StaffMailState.Sent);
        Assert.True((await harness.FactsOfAsync(later)).PreviousJob);
        Assert.False((await harness.FactsOfAsync(harness.CaseId)).PreviousJob);
        Assert.False((await harness.FactsOfAsync(otherVehicle)).PreviousJob);
        Assert.False((await harness.FactsOfAsync(otherPrincipal)).PreviousJob);
    }

    [Fact]
    public async Task AnActiveDeclaredSendMakesAnotherSamePrincipalVehicleCaseAPreviousJobUntilUndo()
    {
        await using var harness = await Harness.CreateAsync(PreviousJobRules);
        await harness.SeedRegistrationAsync(fact: "AB12 CDE", suggestion: "ZZ99 ZZZ");
        var otherCaseId = await harness.SeedOtherCaseAsync(2, "ab12cde");
        var generationId = Guid.NewGuid();
        var declarationId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.Set<CaseReportGenerationEntity>().Add(new CaseReportGenerationEntity
            {
                Id = generationId,
                CaseId = otherCaseId,
                WorkId = otherCaseId,
                CaseVersion = 1,
                SnapshotHash = new string('a', 64),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(otherCaseId, "declared-previous-job"),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = StartUtc,
                Version = 1
            });
            context.CaseDeclaredReportSends.Add(new CaseDeclaredReportSendEntity
            {
                Id = declarationId,
                WorkId = otherCaseId,
                GenerationId = generationId,
                Channel = nameof(ReportSendChannel.WhatsApp),
                MarkedAtUtc = StartUtc.AddDays(1),
                MarkedByKind = "Staff",
                MarkedBySubjectId = Guid.NewGuid().ToString("D"),
                CreditedEngineerId = Guid.NewGuid()
            });
            await context.SaveChangesAsync();
        }

        Assert.True((await harness.FactsOfAsync(harness.CaseId)).PreviousJob);

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var declaration = await context.CaseDeclaredReportSends.SingleAsync(item => item.Id == declarationId);
            declaration.UndoneAtUtc = StartUtc.AddDays(2);
            await context.SaveChangesAsync();
        }

        Assert.False((await harness.FactsOfAsync(harness.CaseId)).PreviousJob);
    }

    /// <summary>
    /// An initial report's send makes no Previous job and is left out of the
    /// work's accepted sends; the same send of any other report is both.
    /// </summary>
    [Fact]
    public async Task AnInitialReportsSendIsNoPreviousJobAndNoAcceptedSend()
    {
        await using var harness = await Harness.CreateAsync(PreviousJobRules);
        await harness.SeedRegistrationAsync(fact: "AB12 CDE", suggestion: "ZZ99 ZZZ");
        var later = await harness.SeedOtherCaseAsync(2, "ab12cde");
        await harness.SeedReportSendAsync(StaffMailState.Sent);

        foreach (var initial in new[] { true, false })
        {
            await using (var context = await harness.Factory.CreateDbContextAsync())
            {
                var generation = await context.Set<CaseReportGenerationEntity>()
                    .SingleAsync(item => item.CaseId == harness.CaseId);
                generation.IsInitial = initial;
                await context.SaveChangesAsync();
            }
            var history = await new EfCaseReportSendHistoryQueries(harness.Factory)
                .GetAsync(harness.CaseId, CaseWorkSelector.Current, CancellationToken.None);

            Assert.Equal(!initial, (await harness.FactsOfAsync(later)).PreviousJob);
            Assert.Equal(initial ? 0 : 1, history.AcceptedCount);
        }
    }

    /// <summary>
    /// The In hire fact reaches the dispatch facts as staff set it: true, false,
    /// or not told when the Case holds none or staff emptied the box.
    /// </summary>
    [Fact]
    public async Task TheInHireFactReachesTheDispatchFactsAsStaffSetIt()
    {
        await using var harness = await Harness.CreateAsync();
        Assert.Null((await harness.FactsOfAsync(harness.CaseId)).InHire);

        await harness.SeedInHireAsync("true");
        Assert.True((await harness.FactsOfAsync(harness.CaseId)).InHire);

        await harness.SetInHireAsync("false");
        Assert.False((await harness.FactsOfAsync(harness.CaseId)).InHire);

        await harness.SetInHireAsync(string.Empty);
        Assert.Null((await harness.FactsOfAsync(harness.CaseId)).InHire);
    }

    /// <summary>
    /// The send history (v41 K5) counts every accepted send of the work's
    /// report and keeps the newest observed send's To and Cc apart, as the
    /// send recorded them.
    /// </summary>
    [Fact]
    public async Task TheSendHistoryKeepsTheNewestSendsToAndCcApart()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedReportSendAsync(
            StaffMailState.Sent, StartUtc, ["first@principal.example"], ["first-copy@principal.example"]);
        await harness.SeedReportSendAsync(
            StaffMailState.Sent,
            StartUtc.AddHours(1),
            ["handler@principal.example", "claims@principal.example"],
            ["office@principal.example"]);
        await harness.SeedReportSendAsync(StaffMailState.Submitted);

        var history = await new EfCaseReportSendHistoryQueries(harness.Factory)
            .GetAsync(harness.CaseId, CaseWorkSelector.Current, CancellationToken.None);

        Assert.Equal(
            (2, 3, (DateTimeOffset?)StartUtc.AddHours(1)),
            (history.SentCount, history.AcceptedCount, history.LastSentAtUtc));
        Assert.Equal(["handler@principal.example", "claims@principal.example"], history.LastTo);
        Assert.Equal(["office@principal.example"], history.LastCc);
    }

    [Fact]
    public async Task NextActionCountsOnlySubmissionsSinceTheLatestReturnEvenIfThePollRanLater()
    {
        await using var harness = await Harness.CreateAsync();
        var history = new EfCaseReportSendHistoryQueries(harness.Factory);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            foreach (var version in new[] { 2, 4 })
            {
                context.CaseWorkflowEvents.Add(new()
                {
                    Id = Guid.NewGuid(),
                    CaseId = harness.CaseId,
                    EventType = "case_returned_to_engineer",
                    OperationKey = $"return:{version}",
                    RequestHash = new string('c', 64),
                    ActorKind = nameof(ActorKind.Staff),
                    ActorSubjectId = Guid.NewGuid().ToString("D"),
                    ActorRolesJson = "[]",
                    OccurredAtUtc = StartUtc.AddHours(version),
                    BeforeVersion = version - 1,
                    AfterVersion = version
                });
            }
            await context.SaveChangesAsync();
        }
        await harness.SeedReportSendAsync(StaffMailState.Sent,
            observedAtUtc: StartUtc.AddHours(5), submittedAtUtc: StartUtc.AddHours(3));
        var earlier = await history.GetAsync(harness.CaseId, CaseWorkSelector.Current, default);
        Assert.False(earlier.Accepted);
        Assert.Equal(1, earlier.SentCount);

        await harness.SeedReportSendAsync(StaffMailState.Submitted, submittedAtUtc: StartUtc.AddHours(6));
        var revised = await history.GetAsync(harness.CaseId, CaseWorkSelector.Current, default);
        Assert.True(revised.Accepted);
        Assert.Equal(1, revised.AcceptedCount);
        Assert.Equal(1, revised.SentCount);
        Assert.Equal(earlier.LastSentAtUtc, revised.LastSentAtUtc);
    }

    /// <summary>
    /// Only a filed estimate the Worker recognised is listed: confirmed in
    /// custody, current, not removed and not generated by Pegasus, with the
    /// format it was read in.
    /// </summary>
    [Fact]
    public async Task OnlyARecognisedCurrentConfirmedFiledEstimateIsListedWithItsFormat()
    {
        await using var harness = await Harness.CreateAsync();
        var filed = await harness.SeedCaseFileAsync(
            DocumentSemanticRole.Other, recognised: true, provider: Pegasus.Core.Assessment.EstimateFormats.AudatexProvider);
        await harness.SeedFiledEstimateAsync(recognised: false, provider: null);
        await harness.SeedFiledEstimateAsync(recognised: null, provider: null);
        await harness.SeedFiledEstimateAsync(removed: true);
        await harness.SeedFiledEstimateAsync(current: false);
        await harness.SeedFiledEstimateAsync(custody: DocumentCustodyStatus.Pending);
        await harness.SeedFiledEstimateAsync(source: DocumentSource.Generated);

        var listed = await new EfFiledEstimateAttachmentQueries(harness.Factory)
            .ListAsync(harness.CaseId, CancellationToken.None);
        var facts = await harness.FactsAsync();

        // Each with its occurrence, which the Send report dialog opens and
        // renames it by.
        Assert.Equal(
            [new FiledEstimateAttachment(filed.Attachment, Pegasus.Core.Assessment.EstimateFormats.AudatexProvider, filed.OccurrenceId)],
            listed);
        Assert.Equal(listed, facts!.FiledEstimates);
    }

    /// <summary>
    /// With a retained instruction and no From chosen, the report replies in
    /// its thread from the mailbox that holds it, the default, under
    /// its subject, to the plan's recipients; the operation the send prepares
    /// names the message it answers.
    /// </summary>
    [Fact]
    public async Task AReportRepliesInTheInstructionsThreadFromTheMailboxThatHoldsIt()
    {
        await using var harness = await Harness.CreateAsync();
        var messageId = await harness.SeedRetainedInstructionAsync(cc: ["copy@principal.example"]);

        var command = await harness.SendAsync(harness.Request() with { ReviewedRecipients = null, FromMailboxId = null });

        Assert.Equal(StaffMailComposeMode.Reply, command.Mail.ComposeMode);
        Assert.Equal(InstructionMailboxId, command.Mail.ApprovedMailboxId);
        Assert.Equal(
            new StaffMailOriginalMessage(
                messageId,
                InstructionMailboxId,
                "immutable-instruction",
                "<instruction@principal.example>",
                "conversation-instruction"),
            command.Mail.OriginalMessage);
        Assert.Equal("Re: Claim for AB12 CDE", command.Mail.Subject);
        Assert.Equal(RouteSender, Assert.Single(command.Mail.To).Address);
        Assert.Equal("copy@principal.example", Assert.Single(command.Mail.Cc).Address);

        var row = await harness.PrepareAsync(command);

        Assert.Equal(messageId, row.OriginalRetainedMessageId);
        Assert.Equal(StaffMailComposeMode.Reply, row.ComposeMode);
        Assert.Equal(InstructionMailboxId, row.MailboxId);
    }

    /// <summary>
    /// With no instruction to reply to, a new message leaves from the
    /// Outgoing mailbox staff chose (operator, 12 October 2026). The
    /// Principal's Send from only chooses it first on the form; the send
    /// follows the choice staff submitted.
    /// </summary>
    [Fact]
    public async Task ANewMessageLeavesFromTheChosenOutgoingMailbox()
    {
        await using var harness = await Harness.CreateAsync(sendFromMailbox: InstructionMailboxAddress);

        var command = await harness.SendAsync(harness.Request());

        Assert.Equal(StaffMailComposeMode.New, command.Mail.ComposeMode);
        Assert.Null(command.Mail.OriginalMessage);
        Assert.Equal(ChosenMailboxId, command.Mail.ApprovedMailboxId);
        Assert.Equal(3, command.Mail.ExpectedMailboxGeneration);
    }

    /// <summary>
    /// A Case with no Claim Source meets a rule's "Claim Source is not"
    /// condition, so the copy the rule adds is made, labelled by its
    /// rule; the every-Case Cc is labelled "On every Case".
    /// </summary>
    [Fact]
    public async Task ACaseWithNoClaimSourceMeetsAnIsNotCondition()
    {
        var claimSource = Guid.NewGuid().ToString("D");
        await using var harness = await Harness.CreateAsync(new PrincipalReportSendingRules(
            [
                .. PrincipalReportSendingRules.Default.EveryCase,
                new(ReportSendingActionKind.Cc, Addresses: ["always@principal.example"])
            ],
            [
                new(
                    [[new(ReportSendingFact.ClaimSource, [claimSource], Not: true)]],
                    [new(ReportSendingActionKind.Cc, Addresses: ["carclaims@principal.example"])])
            ]));
        await harness.SeedRetainedInstructionAsync(cc: []);

        var facts = (await harness.FactsAsync())!;
        var plan = ReportDispatchPolicy.Plan(facts, StartUtc);
        var command = await harness.SendAsync(harness.Request() with { ReviewedRecipients = null });

        Assert.Null(facts.ClaimSourceId);
        Assert.Equal(
            [("always@principal.example", ReportDispatchPolicy.EveryCaseSource), ("carclaims@principal.example", $"Rule 1: Claim Source not {claimSource}")],
            plan.Cc.Select(recipient => (recipient.Address, recipient.Source)).ToArray());
        Assert.Equal(
            ["always@principal.example", "carclaims@principal.example"],
            command.Mail.Cc.Select(recipient => recipient.Address).ToArray());
    }

    /// <summary>
    /// The send records what staff decided on the form with its operation:
    /// the holds they ticked, the Stop they overrode with its reason, and the
    /// after-send list, which the prepared operation stores as its report
    /// dispatch. It holds no answers: the rules ask none.
    /// </summary>
    [Fact]
    public async Task TheSendRecordsTheHoldsTheOverriddenStopAndTheAfterSendTasks()
    {
        await using var harness = await Harness.CreateAsync(HeldRules);

        var command = await harness.SendAsync(harness.Request() with
        {
            AcknowledgedHolds = [HoldText],
            StopOverrideReason = "  Agreed by phone.  "
        });

        var dispatch = command.Mail.ReportDispatch!;
        Assert.Equal([HoldText], dispatch.Holds);
        Assert.Equal(StopText, dispatch.StopOverridden);
        Assert.Equal("Agreed by phone.", dispatch.StopOverrideReason);
        Assert.Equal(["Send the WhatsApp.", "Chase the images."], dispatch.AfterSendTasks);

        var row = await harness.PrepareAsync(command);

        using var stored = JsonDocument.Parse(row.ReportDispatchJson!);
        var root = stored.RootElement;
        Assert.False(root.TryGetProperty("decisions", out _));
        Assert.Equal(HoldText, Assert.Single(root.GetProperty("holds").EnumerateArray()).GetString());
        Assert.Equal(StopText, root.GetProperty("stopOverridden").GetString());
        Assert.Equal("Agreed by phone.", root.GetProperty("stopOverrideReason").GetString());
        Assert.Equal(
            ["Send the WhatsApp.", "Chase the images."],
            root.GetProperty("afterSendTasks").EnumerateArray().Select(item => item.GetString()!).ToArray());
    }

    /// <summary>
    /// A send that does not apply the rule's Stop records no override, even
    /// when the form posted a reason.
    /// </summary>
    [Fact]
    public async Task AStopThatDoesNotApplyRecordsNoOverride()
    {
        await using var harness = await Harness.CreateAsync(HeldRulesWithNoStop);

        var command = await harness.SendAsync(harness.Request() with
        {
            AcknowledgedHolds = [HoldText],
            StopOverrideReason = "Agreed by phone."
        });

        var dispatch = command.Mail.ReportDispatch!;
        Assert.Null(dispatch.StopOverridden);
        Assert.Null(dispatch.StopOverrideReason);
        Assert.Equal(["Send the WhatsApp."], dispatch.AfterSendTasks);
    }

    /// <summary>
    /// Core refuses the send, and the transport is never reached, when the
    /// form was drawn from rules that have since changed, a Stop that applies
    /// has no reason, or a hold is not ticked.
    /// </summary>
    [Fact]
    public async Task TheSendIsRefusedUntilTheFormIsCurrentOverriddenAndTicked()
    {
        await using var harness = await Harness.CreateAsync(HeldRules);
        var complete = harness.Request() with
        {
            AcknowledgedHolds = [HoldText],
            StopOverrideReason = "Agreed by phone."
        };

        Assert.StartsWith(
            $"This delivery is stopped: {StopText}",
            await harness.RefusalAsync(complete with { StopOverrideReason = " " }),
            StringComparison.Ordinal);
        Assert.StartsWith(
            "Tick Done against every hold",
            await harness.RefusalAsync(complete with { AcknowledgedHolds = [] }),
            StringComparison.Ordinal);

        var drawn = complete with { DispatchFingerprint = await harness.FingerprintAsync() };
        await harness.SetRulesAsync(Held("Check the WhatsApp group.", "Inspection"));

        Assert.Equal(CaseReportDeliveryPolicy.DispatchChanged, await harness.RefusalAsync(drawn));
    }

    [Fact]
    public async Task ARequiredCompanionThatIsNotGeneratedRefusesTheSend()
    {
        await using var harness = await Harness.CreateAsync(
            EveryCase(new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.VehicleImagesDocument)));

        Assert.Contains(
            CaseReportDeliveryPolicy.CompanionWords(CaseReportArtifactKind.ImagePack),
            await harness.RefusalAsync(harness.Request()),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A filed estimate goes with the report when the Principal's rules
    /// attach its format, and is re-read from its document version at the
    /// send boundary like every other attachment.
    /// </summary>
    [Fact]
    public async Task AFiledEstimateTheRulesAttachGoesWithTheReportAndMustStillMatchItsVersion()
    {
        await using var harness = await Harness.CreateAsync(
            EveryCase(new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.Audatex)));
        var filed = await harness.SeedFiledEstimateAsync();

        var command = await harness.SendAsync(harness.Request());

        Assert.Equal(2, command.Mail.Attachments.Count);
        Assert.Equal(filed, command.Mail.Attachments[1]);
        Assert.Contains(filed, command.Report.Artifacts);
        var readiness = harness.Readiness();
        await readiness.RequireReadyAsync(command.Report, CancellationToken.None);

        await harness.TamperVersionAsync(filed.VersionId!.Value);
        await Assert.ThrowsAsync<ReportSendNotReadyException>(
            () => readiness.RequireReadyAsync(command.Report, CancellationToken.None));
    }

    private static readonly PrincipalReportSendingRules OfferingRules = EveryCase(
        new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.OfferExternalEstimates),
        new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.OfferRepairInvoices));

    /// <summary>
    /// The files a send may offer are the Case's External estimates and
    /// Repair invoices as the garage facts read them: not generated, current,
    /// not removed and confirmed in custody; and its CE estimates, current,
    /// not removed and confirmed, a Glass's session's generated ones
    /// included; in the Case's file order. The dispatch facts carry them only
    /// while the Principal's rules can offer them.
    /// </summary>
    [Fact]
    public async Task OnlyAConfirmedCurrentKeptExternalEstimateRepairInvoiceOrCeEstimateIsOfferable()
    {
        await using var harness = await Harness.CreateAsync(OfferingRules);
        var estimate = await harness.SeedCaseFileAsync(DocumentSemanticRole.ExternalEstimate);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.Other);
        var typedCe = await harness.SeedCaseFileAsync(DocumentSemanticRole.CeEstimate);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.ExternalEstimate, removed: true);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.RepairInvoice, current: false);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.RepairInvoice, custody: DocumentCustodyStatus.Pending);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.ExternalEstimate, source: DocumentSource.Generated);
        var glassCe = await harness.SeedCaseFileAsync(DocumentSemanticRole.CeEstimate, source: DocumentSource.Generated);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.CeEstimate, removed: true);
        var invoice = await harness.SeedCaseFileAsync(DocumentSemanticRole.RepairInvoice);

        var listed = await new EfFiledEstimateAttachmentQueries(harness.Factory)
            .ListOfferableAsync(harness.CaseId, CancellationToken.None);

        Assert.Equal([estimate, typedCe, glassCe, invoice], listed);
        Assert.Equal(listed, (await harness.FactsAsync())!.OfferableFiles);

        // Rules that offer nothing do not read them.
        await harness.SetRulesAsync(PrincipalReportSendingRules.Default);
        Assert.Empty((await harness.FactsAsync())!.OfferableFiles);
    }

    /// <summary>
    /// A ticked offered file goes with the report after its
    /// documents, under its filed name, is recorded with the send, links
    /// the send to the Case, and is re-read from its document version at the
    /// send boundary like every other attachment.
    /// </summary>
    [Fact]
    public async Task ATickedOfferedFileGoesWithTheReportAndMustStillMatchItsVersion()
    {
        await using var harness = await Harness.CreateAsync(OfferingRules);
        await harness.SeedCaseFileAsync(DocumentSemanticRole.ExternalEstimate);
        var invoice = await harness.SeedCaseFileAsync(DocumentSemanticRole.RepairInvoice);

        var command = await harness.SendAsync(harness.Request() with { OfferedFileIds = [invoice.OccurrenceId] });

        Assert.Equal(2, command.Mail.Attachments.Count);
        Assert.Equal(invoice.Attachment, command.Mail.Attachments[1]);
        Assert.Contains(invoice.Attachment, command.Report.Artifacts);
        var row = await harness.PrepareAsync(command);
        Assert.Contains(invoice.Attachment.FileName, row.AttachmentsJson, StringComparison.Ordinal);
        var execution = await new EfStaffMailSendStore(harness.Factory)
            .GetExecutionAsync(harness.Staff.SubjectId, row.Id, CancellationToken.None);
        Assert.Equal(harness.CaseId, execution!.CaseId);
        Assert.False(execution.InitialReport);

        var readiness = harness.Readiness();
        await readiness.RequireReadyAsync(command.Report, CancellationToken.None);
        await harness.TamperVersionAsync(invoice.Attachment.VersionId!.Value);
        await Assert.ThrowsAsync<ReportSendNotReadyException>(
            () => readiness.RequireReadyAsync(command.Report, CancellationToken.None));

        // A send carrying an initial report says so to the Sent-evidence poll,
        // which links nothing for it.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var generation = await context.Set<CaseReportGenerationEntity>()
                .SingleAsync(item => item.Id == row.ContextId);
            generation.IsInitial = true;
            await context.SaveChangesAsync();
        }
        var initial = await new EfStaffMailSendStore(harness.Factory)
            .GetExecutionAsync(harness.Staff.SubjectId, row.Id, CancellationToken.None);
        Assert.True(initial!.InitialReport);
    }

    /// <summary>
    /// A send naming a file the plan does not offer is refused as an
    /// attachment no longer available and sends nothing: a file of
    /// a type the Principal's rules do not offer, a removed file, another
    /// Case's file, or a file the Estimate tick already attaches.
    /// </summary>
    [Fact]
    public async Task ASendNamingAFileThatIsNotOfferedIsRefusedAndSendsNothing()
    {
        await using var harness = await Harness.CreateAsync(EveryCase(
            new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.Audatex),
            new ReportSendingAction(ReportSendingActionKind.Attach, File: ReportSendingFile.OfferExternalEstimates)));
        var invoice = await harness.SeedCaseFileAsync(DocumentSemanticRole.RepairInvoice);
        var removed = await harness.SeedCaseFileAsync(DocumentSemanticRole.ExternalEstimate, removed: true);
        var attached = await harness.SeedCaseFileAsync(
            DocumentSemanticRole.ExternalEstimate,
            recognised: true,
            provider: Pegasus.Core.Assessment.EstimateFormats.AudatexProvider);
        var offered = await harness.SeedCaseFileAsync(DocumentSemanticRole.ExternalEstimate);

        var facts = (await harness.FactsAsync())!;
        Assert.Equal([invoice, attached, offered], facts.OfferableFiles);
        Assert.Equal([offered], ReportDispatchPolicy.Plan(facts, StartUtc).OfferedFiles);
        foreach (var id in new[] { invoice.OccurrenceId, removed.OccurrenceId, attached.OccurrenceId, Guid.NewGuid() })
        {
            Assert.Equal(
                StaffMailAttachmentResolver.SelectionChanged,
                await harness.SelectionRefusalAsync(harness.Request() with { OfferedFileIds = [offered.OccurrenceId, id] }));
        }

        // The file itself is sent once the form names only what is offered.
        var command = await harness.SendAsync(harness.Request() with { OfferedFileIds = [offered.OccurrenceId] });
        Assert.Equal(attached.Attachment, command.Mail.Attachments[1]);
        Assert.Equal(offered.Attachment, command.Mail.Attachments[2]);
    }

    private static async Task AssertThrowsAsyncAny<T1, T2>(Func<Task> action)
        where T1 : Exception
        where T2 : Exception
    {
        try
        {
            await action();
        }
        catch (Exception exception) when (exception is T1 or T2)
        {
            return;
        }

        Assert.Fail($"Expected {typeof(T1).Name} or {typeof(T2).Name}.");
    }

    /// <summary>
    /// Seeds one case at version 1 with an active staff edit lease, one
    /// Confirmed generation at version 1, and one Confirmed artifact joined
    /// to a real custody version row — the minimum a delivery re-reads — with
    /// its Principal's report sending rules.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly LocalDbTestDatabase database;

        private Harness(
            LocalDbTestDatabase database,
            PooledDbContextFactory<PegasusDbContext> factory,
            Guid caseId,
            ActionActor staff,
            CaseEditLease lease,
            SeededArtifact artifact)
        {
            this.database = database;
            Factory = factory;
            CaseId = caseId;
            Staff = staff;
            Lease = lease;
            GenerationId = artifact.GenerationId;
            ArtifactVersionId = artifact.VersionId;
            Artifact = artifact;
            // A delivery reads the generation's rows; it never freezes a
            // snapshot or opens a document, so neither source is reached.
            Store = new EfCaseReportGenerationStore(
                factory,
                new UnusedSnapshotSource(),
                RecordingLogicalDocumentVersionReader.Refusing(),
                new FixedTimeProvider(StartUtc));
        }

        public PooledDbContextFactory<PegasusDbContext> Factory { get; }

        public Guid CaseId { get; }

        public ActionActor Staff { get; }

        public CaseEditLease Lease { get; }

        public Guid GenerationId { get; }

        public Guid ArtifactVersionId { get; }

        public SeededArtifact Artifact { get; }

        public EfCaseReportGenerationStore Store { get; }

        public static async Task<Harness> CreateAsync(
            PrincipalReportSendingRules? rules = null, string? sendFromMailbox = null)
        {
            var database = await LocalDbTestDatabase.CreateAsync();
            try
            {
                var options = new DbContextOptionsBuilder<PegasusDbContext>()
                    .UseSqlServer(database.ConnectionString)
                    .Options;
                var factory = new PooledDbContextFactory<PegasusDbContext>(options);
                // Report delivery is a staff casework action. Keep this
                // persistence suite on a User actor so every positive and
                // stale/readiness refusal below exercises the broadened path.
                var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
                var caseId = await SeedCaseAsync(factory, rules ?? PrincipalReportSendingRules.Default, sendFromMailbox);
                var artifact = await SeedConfirmedGenerationAsync(factory, caseId);
                var lease = await new CaseEditLeases(
                        new EfCaseWorkflowStore(factory, new FixedTimeProvider(StartUtc)), new InProcessCaseEditSignal())
                    .ClaimAsync(new(caseId, 1, staff, "lease-send-report"), CancellationToken.None);
                return new(database, factory, caseId, staff, lease, artifact);
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// The form's fields as staff submit them. The dispatch fingerprint is
        /// left for <see cref="SendAsync"/> to read, as a form drawn now would
        /// carry it.
        /// </summary>
        public SendCaseReportRequest Request(
            long expectedCaseVersion = 1,
            long expectedGenerationVersion = 1,
            string leaseToken = "lease") => new(
            Staff,
            CaseId,
            expectedCaseVersion,
            leaseToken == "lease" ? Lease.Token : leaseToken,
            GenerationId,
            expectedGenerationVersion,
            "send-report-1",
            "Please find attached our report.",
            new(["handler@principal.example"], []),
            // The Case arrived by upload, so it has no instruction email to
            // reply to: the report is new from the chosen Outgoing mailbox.
            FromMailboxId: FixedMailboxes.Mailbox.Id);

        public Task<ReportDispatchFacts?> FactsAsync(CaseWorkSelector work = CaseWorkSelector.Current) =>
            new EfReportRecipientSuggestionQueries(Factory).GetAsync(CaseId, work, CancellationToken.None);

        public async Task<Guid> SeedOtherGenerationAsync()
        {
            var otherCase = await SeedCaseAsync(Factory, PrincipalReportSendingRules.Default, null, other: true);
            return (await SeedConfirmedGenerationAsync(Factory, otherCase, other: true)).GenerationId;
        }

        /// <summary>The dispatch facts of any Case in this database.</summary>
        public async Task<ReportDispatchFacts> FactsOfAsync(Guid caseId) =>
            (await new EfReportRecipientSuggestionQueries(Factory).GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None))!;

        /// <summary>The fingerprint a delivery form drawn now carries.</summary>
        public async Task<string> FingerprintAsync(CaseWorkSelector work = CaseWorkSelector.Current) =>
            (await FactsAsync(work))!.Fingerprint;

        /// <summary>
        /// One send through the real use case over this database: the real
        /// generation store, dispatch facts and send history, the approved
        /// mailboxes, and a transport that records the command it was handed
        /// and returns it.
        /// </summary>
        public async Task<StaffReportSendCommand> SendAsync(SendCaseReportRequest request)
        {
            var drawn = await DrawnAsync(request);
            var send = new RecordingSend();
            await UseCase(send).ExecuteAsync(drawn, CancellationToken.None);
            return Assert.Single(send.Commands);
        }

        /// <summary>A send Core refuses before the transport is reached; returns the refusal.</summary>
        public async Task<string> RefusalAsync(SendCaseReportRequest request)
        {
            var drawn = await DrawnAsync(request);
            var send = new RecordingSend();
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => UseCase(send).ExecuteAsync(drawn, CancellationToken.None));
            Assert.Empty(send.Commands);
            return refused.Message;
        }

        /// <summary>A send Core refuses as an attachment no longer available; nothing is sent.</summary>
        public async Task<string> SelectionRefusalAsync(SendCaseReportRequest request)
        {
            var drawn = await DrawnAsync(request);
            var send = new RecordingSend();
            var refused = await Assert.ThrowsAsync<StaffMailAttachmentSelectionException>(
                () => UseCase(send).ExecuteAsync(drawn, CancellationToken.None));
            Assert.Empty(send.Commands);
            return refused.Message;
        }

        /// <summary>
        /// One send through the real use case, report boundary, staff-mail
        /// engine and journal over this database; only the mailbox, the file
        /// bytes and the provider are doubles.
        /// </summary>
        public async Task<StaffMailOperation> SendThroughJournalAsync(
            SendCaseReportRequest request,
            IReadLogicalDocumentVersion reader,
            IStaffMailTransport transport)
        {
            var mail = new StaffMailSend(
                new EfStaffMailSendStore(Factory),
                new ChosenSendMailbox(),
                reader,
                transport,
                new FixedTimeProvider(StartUtc),
                new SqlStaffMailExecutionLock(Factory),
                null!,
                null!);
            return await UseCase(new StaffReportSend(Readiness(), mail))
                .ExecuteAsync(await DrawnAsync(request), CancellationToken.None);
        }

        /// <summary>
        /// One send with every store, the upload progress and the Graph sender
        /// real, over a context that reports its statements to
        /// <paramref name="counter"/>. What the form was drawn from is read first
        /// and not counted.
        /// </summary>
        public async Task<StaffMailOperation> PressSendAsync(
            SendCaseReportRequest request, SqlStatementCounter counter)
        {
            var drawn = await DrawnAsync(request);
            await using (var context = await Factory.CreateDbContextAsync())
            {
                context.ApprovedMailboxes.Add(new ApprovedMailboxEntity
                {
                    Id = ChosenMailboxId,
                    Address = ChosenMailboxAddress,
                    AllowOutgoing = true,
                    MailboxIdentity = "reports-mailbox",
                    SentFolderIdentity = "sent",
                    ActivatedAtUtc = StartUtc,
                    MailboxGeneration = 1,
                    Version = 1
                });
                await context.SaveChangesAsync();
            }

            var counted = new PooledDbContextFactory<PegasusDbContext>(
                new DbContextOptionsBuilder<PegasusDbContext>()
                    .UseSqlServer(database.ConnectionString)
                    .AddInterceptors(counter)
                    .Options);
            var clock = new FixedTimeProvider(StartUtc);
            var generations = new EfCaseReportGenerationStore(
                counted, new UnusedSnapshotSource(), RecordingLogicalDocumentVersionReader.Refusing(), clock);
            var sends = new EfStaffMailSendStore(counted);
            using var graph = new HttpClient(new AcceptingGraph());
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var mail = new StaffMailSend(
                sends,
                sends,
                new EchoingVersionReader(),
                new GraphStaffMailSender(
                    new GraphMailClient(new FixedCredential(), new Uri("https://graph.microsoft.com/v1.0/"), graph),
                    graph,
                    new EfStaffMailUploadProgress(counted, new EphemeralDataProtectionProvider())),
                clock,
                new SqlStaffMailExecutionLock(counted),
                null!,
                null!);
            return await new SendCaseReport(
                    generations,
                    new EfCaseReportSendHistoryQueries(counted),
                    new EfReportRecipientSuggestionQueries(counted),
                    new ResolveCaseMailSender(
                        new EfCaseInstructionEmailQueries(counted), new EfApprovedMailboxStore(counted, clock, cache)),
                    new StaffReportSend(
                        new ReportSendReadiness(generations, new EfFiledEstimateAttachmentQueries(counted)), mail),
                    clock,
                    new PlaceRepairInvoiceHold(new EfCaseWorkflowStore(counted, clock)))
                .ExecuteAsync(drawn, CancellationToken.None);
        }

        /// <summary>The sending member of staff as an enabled account, which a send re-checks.</summary>
        public async Task SeedSendingStaffAsync()
        {
            var staffId = Guid.Parse(Staff.SubjectId);
            await using var context = await Factory.CreateDbContextAsync();
            var role = await context.Roles.SingleAsync(item => item.NormalizedName == "USER");
            context.Users.Add(new PegasusIdentityUser
            {
                Id = staffId,
                UserName = "report.sender",
                NormalizedUserName = "REPORT.SENDER",
                IsEnabled = true,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = role.Id });
            await context.SaveChangesAsync();
        }

        /// <summary>
        /// The generation's separate fee note, as the press records it: its
        /// version Pending with the key of Pegasus's own copy, and no hash on
        /// its own record.
        /// </summary>
        public async Task<StaffMailAttachment> SeedFeeNoteAsync()
        {
            var file = await SeedCaseFileAsync(
                DocumentSemanticRole.Other,
                custody: DocumentCustodyStatus.Pending,
                source: DocumentSource.Generated);
            await using var context = await Factory.CreateDbContextAsync();
            var version = await context.Set<DocumentVersionEntity>()
                .SingleAsync(item => item.Id == file.Attachment.VersionId);
            version.PendingContentStorageKey = "sha256/EE/" + new string('E', 64);
            context.Set<GeneratedCaseArtifactEntity>().Add(new GeneratedCaseArtifactEntity
            {
                Id = Guid.NewGuid(),
                GenerationId = GenerationId,
                VersionId = file.Attachment.VersionId,
                Kind = nameof(CaseReportArtifactKind.FeeNote),
                State = nameof(CaseReportArtifactStatus.Pending),
                OperationKey = $"fee-note:{GenerationId:N}"
            });
            await context.SaveChangesAsync();
            return file.Attachment;
        }

        /// <summary>The send boundary's re-check over this database.</summary>
        public ReportSendReadiness Readiness() =>
            new(Store, new EfFiledEstimateAttachmentQueries(Factory));

        /// <summary>
        /// The staff-mail operation the send's command prepares, through the
        /// real store, read back as its row.
        /// </summary>
        public async Task<StaffMailSendOperationEntity> PrepareAsync(StaffReportSendCommand command)
        {
            var operation = await new EfStaffMailSendStore(Factory).PrepareAsync(
                command.Mail, new string('A', 64), StartUtc, CancellationToken.None);
            await using var context = await Factory.CreateDbContextAsync();
            return await context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                .SingleAsync(item => item.Id == operation.Id);
        }

        private async Task<SendCaseReportRequest> DrawnAsync(SendCaseReportRequest request) =>
            request.DispatchFingerprint is not null
                ? request
                : request with { DispatchFingerprint = await FingerprintAsync(request.Work) };

        private SendCaseReport UseCase(IStaffReportSend send) => new(
            Store,
            new EfCaseReportSendHistoryQueries(Factory),
            new EfReportRecipientSuggestionQueries(Factory),
            new ResolveCaseMailSender(new EfCaseInstructionEmailQueries(Factory), new FixedMailboxes()),
            send,
            new FixedTimeProvider(StartUtc),
            new PlaceRepairInvoiceHold(new EfCaseWorkflowStore(Factory, new FixedTimeProvider(StartUtc))));

        public async Task SetGenerationStateAsync(string state)
        {
            await database.ExecuteAsync(
                $"UPDATE CaseReportGenerations SET State = '{state}' WHERE Id = '{GenerationId:D}'");
        }

        public async Task SetGenerationVersionAsync(long version)
        {
            await database.ExecuteAsync(
                $"UPDATE CaseReportGenerations SET [Version] = {version} WHERE Id = '{GenerationId:D}'");
        }

        /// <summary>
        /// The generation as the press leaves it: the generation and its report
        /// Pending, the report's own record without its hash, and its version
        /// Pending with the key of Pegasus's own copy.
        /// </summary>
        public async Task RecordOnItsWayToBoxAsync()
        {
            await database.ExecuteAsync(
                $"UPDATE CaseReportGenerations SET State = 'Pending' WHERE Id = '{GenerationId:D}'");
            await database.ExecuteAsync(
                $"UPDATE GeneratedCaseArtifacts SET State = 'Pending', Sha256 = NULL WHERE GenerationId = '{GenerationId:D}'");
            await database.ExecuteAsync(
                $"UPDATE DocumentVersions SET CustodyStatus = 'Pending', PendingContentStorageKey = 'sha256/{Artifact.Sha256[..2].ToUpperInvariant()}/{Artifact.Sha256.ToUpperInvariant()}' WHERE Id = '{ArtifactVersionId:D}'");
        }

        /// <summary>The Worker's sweep has filed the version; the report's own record is not settled yet.</summary>
        public async Task FileVersionInBoxAsync()
        {
            await database.ExecuteAsync(
                $"UPDATE DocumentVersions SET CustodyStatus = 'Confirmed', PendingContentStorageKey = NULL WHERE Id = '{ArtifactVersionId:D}'");
        }

        public async Task SetArtifactStateAsync(string state)
        {
            await database.ExecuteAsync(
                $"UPDATE GeneratedCaseArtifacts SET State = '{state}'");
        }

        public async Task SupersedeGenerationAsync()
        {
            await database.ExecuteAsync(
                $"UPDATE CaseReportGenerations SET SupersededById = '{Guid.NewGuid():D}' WHERE Id = '{GenerationId:D}'");
        }

        /// <summary>
        /// Changes a confirmed version row's content length underneath the
        /// pinned attachment: the send boundary must refuse bytes that no
        /// longer match what the send named.
        /// </summary>
        public Task TamperVersionAsync(Guid versionId) => database.ExecuteAsync(
            $"UPDATE DocumentVersions SET ContentLength = 999 WHERE Id = '{versionId:D}'");

        /// <summary>A Case write after the page was read: the live version moves.</summary>
        public Task MoveCaseVersionAsync(long version) => database.ExecuteAsync(
            $"UPDATE CaseWorkflows SET [Version] = {version} WHERE CaseId = '{CaseId:D}'");

        /// <summary>An Administrator changes the Principal's report sending rules.</summary>
        public async Task SetRulesAsync(PrincipalReportSendingRules rules)
        {
            await using var context = await Factory.CreateDbContextAsync();
            var principal = await context.Principals.SingleAsync(item => item.Code == "DVRP");
            principal.ReportSendingRulesJson = EfOrganizationAdministration.ToReportSendingJson(rules);
            await context.SaveChangesAsync();
        }

        /// <summary>The route decision could not resolve who sent the instruction.</summary>
        public Task UnresolveRouteSenderAsync() => database.ExecuteAsync(
            "UPDATE IntakeMailRouteDecisions SET EffectiveSenderAddress = NULL, EffectiveSenderSourceLabel = NULL");

        /// <summary>
        /// The origin receipt becomes a polled-mailbox one, with its retained
        /// message held in an approved mailbox. The retained row names a
        /// sender of its own, which the route decision does not.
        /// </summary>
        public async Task<Guid> SeedRetainedInstructionAsync(
            IReadOnlyList<string> cc, string body = "Please inspect the vehicle.")
        {
            await database.ExecuteAsync("UPDATE IntakeReceipts SET SourceChannel = 'mailbox'");
            await using var context = await Factory.CreateDbContextAsync();
            var token = await context.IntakeReceipts.Select(item => item.ExternalReceiptToken).SingleAsync();
            var mailboxId = await TestMailboxId.EnsureApprovedAsync(
                context, InstructionMailboxGraphId, InstructionMailboxAddress, StartUtc.AddDays(-1));
            var message = Retained(
                mailboxId, InstructionMailboxAddress, "inbox", token, "Claim for AB12 CDE", body, cc);
            context.RetainedMailboxMessages.Add(message);
            await context.SaveChangesAsync();
            return message.Id;
        }

        /// <summary>The origin receipt's e-mail, uploaded by staff: retained in no mailbox.</summary>
        public async Task SeedUploadedInstructionAsync()
        {
            await using var context = await Factory.CreateDbContextAsync();
            var token = await context.IntakeReceipts.Select(item => item.ExternalReceiptToken).SingleAsync();
            context.RetainedMailboxMessages.Add(Retained(
                null, "uploaded@collisionengineers.example", "upload", token,
                "Uploaded claim", "Sent through the CarClaims portal.", []));
            await context.SaveChangesAsync();
        }

        private static RetainedMailboxMessageEntity Retained(
            Guid? mailboxId,
            string mailboxAddress,
            string folder,
            string token,
            string subject,
            string body,
            IReadOnlyList<string> cc) => new()
            {
                Id = Guid.NewGuid(),
                MailboxId = mailboxId,
                MailboxAddress = mailboxAddress,
                FolderScope = folder,
                FolderIdentity = folder,
                ImmutableMessageId = "immutable-instruction",
                InternetMessageIdentity = "<instruction@principal.example>",
                ConversationIdentity = "conversation-instruction",
                ExternalReceiptToken = token,
                SenderAddress = "someone-else@principal.example",
                ToAddressesJson = "[]",
                CcAddressesJson = JsonSerializer.Serialize(cc, SnapshotJsonOptions),
                Subject = subject,
                BodyPlainText = body,
                SourceLength = 1,
                SourceSha256 = new string('A', 64),
                ReceivedAtUtc = StartUtc,
                RetainedAtUtc = StartUtc
            };

        /// <summary>The intake read the registration as a fact and suggested another.</summary>
        /// <summary>Staff's confirmed In hire value on the Case (an empty value is a box staff emptied).</summary>
        public async Task SeedInHireAsync(string value)
        {
            await using var context = await Factory.CreateDbContextAsync();
            var field = Registration(CaseDataCodes.Confirmed, value);
            field.FieldName = CaseDataFieldNames.InHire;
            context.Set<CaseDataSnapshotEntity>().Add(new()
            {
                WorkId = CaseId,
                CompletenessPolicyKey = "delivery-test",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = true,
                AcceptedAtUtc = StartUtc,
                Fields = [field]
            });
            await context.SaveChangesAsync();
        }

        public async Task SetInHireAsync(string value)
        {
            await using var context = await Factory.CreateDbContextAsync();
            var field = await context.CaseDataFields.SingleAsync(item =>
                item.WorkId == CaseId && item.FieldName == CaseDataFieldNames.InHire);
            field.Value = value;
            await context.SaveChangesAsync();
        }

        public async Task SeedRegistrationAsync(string fact, string suggestion)
        {
            await using var context = await Factory.CreateDbContextAsync();
            context.Set<CaseDataSnapshotEntity>().Add(new()
            {
                WorkId = CaseId,
                CompletenessPolicyKey = "delivery-test",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = true,
                AcceptedAtUtc = StartUtc,
                Fields =
                [
                    Registration(CaseDataCodes.Fact, fact),
                    Registration(CaseDataCodes.Suggestion, suggestion)
                ]
            });
            await context.SaveChangesAsync();
        }

        /// <summary>Staff confirm the registration.</summary>
        public async Task ConfirmRegistrationAsync(string value)
        {
            await using var context = await Factory.CreateDbContextAsync();
            context.Set<CaseDataFieldEntity>().Add(Registration(CaseDataCodes.Confirmed, value));
            await context.SaveChangesAsync();
        }

        /// <summary>
        /// Another Case, of this Case's Principal or of one of its own with the
        /// same rules, whose intake fact is <paramref name="registration"/>.
        /// </summary>
        public async Task<Guid> SeedOtherCaseAsync(int sequence, string registration, bool samePrincipal = true)
        {
            await using var context = await Factory.CreateDbContextAsync();
            var principal = await context.Principals.AsNoTracking().SingleAsync(item => item.Code == "DVRP");
            var principalId = principal.Id;
            var lineageId = principal.SequenceLineageId;
            if (!samePrincipal)
            {
                var organizationId = Guid.NewGuid();
                principalId = Guid.NewGuid();
                lineageId = Guid.NewGuid();
                context.AddRange(
                    new OrganizationEntity { Role = "principal", Id = organizationId, Name = "Other delivery test", Version = 0 },
                    new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = StartUtc },
                    new PrincipalEntity
                    {
                        Id = principalId,
                        OrganizationId = organizationId,
                        SequenceLineageId = lineageId,
                        Code = "DVRQ",
                        IsActive = true,
                        ReportSendingRulesJson = principal.ReportSendingRulesJson,
                        Version = 0
                    });
            }
            var caseId = Guid.NewGuid();
            context.AddRange(
                new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principalId,
                    SequenceLineageId = lineageId,
                    Year = 2031,
                    Sequence = sequence,
                    Reference = $"DVR-3100{sequence}",
                    Type = "inspection",
                    InitialState = "NotReady",
                    CustodyState = "confirmed",
                    CreatedAtUtc = StartUtc,
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new CaseWorkflowEntity
                {
                    CaseId = caseId,
                    State = "ReportPreparation",
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new CaseDataSnapshotEntity
                {
                    WorkId = caseId,
                    CompletenessPolicyKey = "delivery-test",
                    CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = true,
                    AcceptedAtUtc = StartUtc,
                    Fields = [Registration(CaseDataCodes.Fact, registration, caseId)]
                });
            await context.SaveChangesAsync();
            return caseId;
        }

        /// <summary>
        /// A send of this Case's report in <paramref name="state"/>, to the
        /// given To and Cc, observed in the Sent folder at
        /// <paramref name="observedAtUtc"/> (the start) when it was sent.
        /// </summary>
        public async Task SeedReportSendAsync(
            StaffMailState state,
            DateTimeOffset? observedAtUtc = null,
            IReadOnlyList<string>? to = null,
            IReadOnlyList<string>? cc = null,
            DateTimeOffset? submittedAtUtc = null)
        {
            static StaffMailRecipient[] Recipients(IReadOnlyList<string>? addresses) =>
                [.. (addresses ?? []).Select(address => new StaffMailRecipient(address, null))];

            await using var context = await Factory.CreateDbContextAsync();
            var id = Guid.NewGuid();
            context.Set<StaffMailSendOperationEntity>().Add(new()
            {
                Id = id,
                ActorSubjectId = Staff.SubjectId,
                MailboxId = ChosenMailboxId,
                MailboxGeneration = 1,
                OperationKey = $"send:{id:N}",
                PayloadHash = new string('2', 64),
                Purpose = StaffMailPurpose.CaseReport,
                ContextId = GenerationId,
                ContextVersion = 1,
                ComposeMode = StaffMailComposeMode.New,
                // The shape the staff-mail store records a send's recipients in.
                RecipientsJson = JsonSerializer.Serialize(new { To = Recipients(to), Cc = Recipients(cc) }),
                Subject = "report",
                Body = "report",
                AttachmentsJson = "[]",
                State = state,
                CorrelationMarker = $"mail:{id:N}",
                CreatedAtUtc = StartUtc,
                RequestedAtUtc = StartUtc,
                SubmittedAtUtc = submittedAtUtc,
                ObservedSentAtUtc = state == StaffMailState.Sent ? observedAtUtc ?? StartUtc : null,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
            await context.SaveChangesAsync();
        }

        private CaseDataFieldEntity Registration(string kind, string value, Guid? workId = null) => new()
        {
            WorkId = workId ?? CaseId,
            FieldName = CaseDataFieldNames.VehicleRegistration,
            ValueKind = kind,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = kind == CaseDataCodes.Confirmed ? "staff_correction" : CaseDataCodes.IntakeEvidence,
            SourceIdentity = $"delivery-test:{kind}",
            SourceLabel = "Report delivery test",
            PolicyKey = "delivery-test",
            PolicyVersion = 1,
            ConfirmedByActor = kind == CaseDataCodes.Confirmed ? Staff.SubjectId : null,
            ConfirmedAtUtc = kind == CaseDataCodes.Confirmed ? StartUtc : null
        };

        /// <summary>
        /// A file filed on the Case, which the Worker did or did not read as
        /// an estimate. Each document takes the Case's next free ordinal.
        /// </summary>
        public async Task<StaffMailAttachment> SeedFiledEstimateAsync(
            bool? recognised = true,
            string? provider = Pegasus.Core.Assessment.EstimateFormats.AudatexProvider,
            bool removed = false,
            bool current = true,
            DocumentCustodyStatus custody = DocumentCustodyStatus.Confirmed,
            DocumentSource source = DocumentSource.Intake) =>
            (await SeedCaseFileAsync(DocumentSemanticRole.Other, recognised, provider, removed, current, custody, source)).Attachment;

        /// <summary>
        /// A file of <paramref name="role"/> filed on the Case, as the offered
        /// files read it: its occurrence and the attachment it sends as.
        /// </summary>
        public async Task<OfferedCaseFile> SeedCaseFileAsync(
            DocumentSemanticRole role,
            bool? recognised = null,
            string? provider = null,
            bool removed = false,
            bool current = true,
            DocumentCustodyStatus custody = DocumentCustodyStatus.Confirmed,
            DocumentSource source = DocumentSource.Intake)
        {
            await using var context = await Factory.CreateDbContextAsync();
            var ordinal = 1 + (await context.Set<CaseDocumentEntity>()
                .Where(item => item.CaseId == CaseId)
                .MaxAsync(item => (int?)item.Ordinal) ?? 0);
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var occurrenceId = Guid.NewGuid();
            var sha256 = new string('e', 64);
            var fileName = $"estimate-{documentId:N}.pdf";
            context.AddRange(
                new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = CaseId,
                    Ordinal = ordinal,
                    SourceOccurrenceIdentity = $"estimate:{documentId:N}"
                },
                new DocumentVersionEntity
                {
                    Id = versionId,
                    DocumentId = documentId,
                    Version = 1,
                    FileName = fileName,
                    MediaType = "application/pdf",
                    ContentLength = 500,
                    Sha256 = sha256,
                    CustodyStatus = custody,
                    CreatedAtUtc = StartUtc,
                    CreatedBy = "Intake",
                    IsCurrent = current,
                    IsLogicallyRemoved = removed,
                    RemovalReason = removed ? "Filed in error" : null,
                    RemovalOperationKey = removed ? $"remove-{versionId:N}" : null,
                    IsRecognisedEstimate = recognised,
                    RecognisedEstimateProvider = provider
                },
                new DocumentOccurrenceEntity
                {
                    Id = occurrenceId,
                    CaseId = CaseId,
                    DocumentId = documentId,
                    VersionId = versionId,
                    Ordinal = ordinal,
                    SemanticRole = role,
                    Source = source,
                    SourceOccurrenceIdentity = $"estimate:{occurrenceId:N}",
                    RecordedAtUtc = StartUtc,
                    OperationKey = $"seed:{occurrenceId:N}"
                });
            await context.SaveChangesAsync();
            return new OfferedCaseFile(
                occurrenceId, role, new StaffMailAttachment(documentId, versionId, sha256, 500, fileName, "application/pdf"));
        }

        public async ValueTask DisposeAsync() => await database.DisposeAsync();

        private static async Task<Guid> SeedCaseAsync(
            PooledDbContextFactory<PegasusDbContext> factory,
            PrincipalReportSendingRules rules,
            string? sendFromMailbox,
            bool other = false)
        {
            await using var context = await factory.CreateDbContextAsync();
            var organizationId = Guid.NewGuid();
            var lineageId = Guid.NewGuid();
            var principalId = Guid.NewGuid();
            var receiptId = Guid.NewGuid();
            var caseId = Guid.NewGuid();
            context.AddRange(
                new OrganizationEntity { Role = "principal", Id = organizationId, Name = other ? "Other report delivery test" : "Report delivery test", Version = 0 },
                new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = StartUtc },
                new PrincipalEntity
                {
                    Id = principalId,
                    OrganizationId = organizationId,
                    SequenceLineageId = lineageId,
                    Code = other ? "DVRO" : "DVRP",
                    IsActive = true,
                    ReportSendingRulesJson = EfOrganizationAdministration.ToReportSendingJson(rules),
                    SendFromMailbox = sendFromMailbox,
                    Version = 0
                },
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "delivery-origin.pdf",
                    MediaType = "application/pdf",
                    SourceLength = 1,
                    SourceHash = new string('0', 64),
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"delivery:{receiptId:N}",
                    ReceivedAtUtc = StartUtc,
                    ProcessedAtUtc = StartUtc,
                    SourceReaderKey = "delivery-test",
                    SourceReaderVersion = "1",
                    Version = 0,
                    Decision = "case_created",
                    DecisionReason = "Report delivery test",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                },
                new IntakeMailRouteDecisionEntity
                {
                    IntakeReceiptId = receiptId,
                    Disposition = "accepted",
                    PredicatesJson = "[]",
                    Reason = "Report delivery origin sender",
                    PolicyKey = "delivery-test",
                    PolicyVersion = 1,
                    TransportIdentitiesJson = "[]",
                    OriginalIdentitiesJson = "[]",
                    EffectiveSenderAddress = RouteSender,
                    EffectiveSenderSourceLabel = "original-header"
                },
                new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principalId,
                    SequenceLineageId = lineageId,
                    Year = 2031,
                    Sequence = 1,
                    Reference = other ? "DVO-31001" : "DVR-31001",
                    Type = "inspection",
                    InitialState = "NotReady",
                    CustodyState = "confirmed",
                    OriginIntakeReceiptId = receiptId,
                    CreatedAtUtc = StartUtc,
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new CaseWorkflowEntity
                {
                    CaseId = caseId,
                    State = "ReportPreparation",
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                });
            await context.SaveChangesAsync();
            return caseId;
        }

        private static async Task<SeededArtifact> SeedConfirmedGenerationAsync(
            PooledDbContextFactory<PegasusDbContext> factory,
            Guid caseId,
            bool other = false)
        {
            await using var context = await factory.CreateDbContextAsync();
            var generationId = Guid.NewGuid();
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var occurrenceId = Guid.NewGuid();
            var content = "report-delivery"u8.ToArray();
            var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
            var input = AssessmentReportDraftWebTests.ReadyInput(caseId);
            var report = AssessmentReportProjection.Project(input).Snapshot!;
            var snapshot = new CaseReportGenerationSnapshot(
                caseId, 1, other ? "DVO-31001" : "DVR-31001", "send-report-1", CaseReportActor.None, StartUtc,
                Guid.Empty, new string('0', 64), "image/png", input.CurrentEstimate!.SpecificationId, input.CurrentEstimate.Version,
                report.Costs, report.EngineerValue, Guid.Empty, report.Content, report.Guides,
                report.ReportDate, report.AgreedFee,
                report.FeeDescriptionLines, [], [], report.PayloadVersion, "renderer/v1", report with { Photos = [] })
            {
                CurrentEstimate = input.CurrentEstimate
            };
            context.AddRange(
                new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = 1,
                    SourceOccurrenceIdentity = $"delivery:{documentId:N}"
                },
                new DocumentVersionEntity
                {
                    Id = versionId,
                    DocumentId = documentId,
                    Version = 1,
                    FileName = "report.pdf",
                    MediaType = "application/pdf",
                    ContentLength = content.LongLength,
                    Sha256 = sha256,
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = StartUtc,
                    CreatedBy = "Staff:test",
                    IsCurrent = true
                },
                new DocumentOccurrenceEntity
                {
                    Id = occurrenceId,
                    CaseId = caseId,
                    DocumentId = documentId,
                    VersionId = versionId,
                    SemanticRole = DocumentSemanticRole.EngineerReport,
                    Source = DocumentSource.Generated,
                    SourceOccurrenceIdentity = $"delivery:{occurrenceId:N}",
                    RecordedAtUtc = StartUtc,
                    OperationKey = $"seed:{occurrenceId:N}"
                },
                new CaseReportGenerationEntity
                {
                    Id = generationId,
                    CaseId = caseId,
                    WorkId = caseId,
                    CaseVersion = 1,
                    SnapshotHash = new string('1', 64),
                    SnapshotJson = JsonSerializer.Serialize(snapshot, SnapshotJsonOptions),
                    TemplateVersion = "assessment-report/v1",
                    RendererVersion = "renderer/v1",
                    State = nameof(CaseReportGenerationState.Confirmed),
                    GeneratedAtUtc = StartUtc,
                    Version = 1
                },
                new GeneratedCaseArtifactEntity
                {
                    Id = Guid.NewGuid(),
                    GenerationId = generationId,
                    VersionId = versionId,
                    Kind = nameof(CaseReportArtifactKind.AssessmentReport),
                    Sha256 = sha256,
                    State = nameof(CaseReportArtifactStatus.Confirmed),
                    OperationKey = $"artifact:{generationId:N}"
                });
            await context.SaveChangesAsync();
            return new(generationId, versionId, documentId, sha256, content.LongLength);
        }

        internal sealed record SeededArtifact(
            Guid GenerationId, Guid VersionId, Guid DocumentId, string Sha256, long ContentLength);

        private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => utcNow;
        }
    }

    private sealed class UnusedSnapshotSource : ICaseReportSnapshotSource
    {
        public Task<CaseReportFreezeInputs?> GetAsync(
            Guid caseId,
            ActionActor actor,
            CaseWorkSelector work,
            ReportProjectionReuse? reuse,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("A delivery freezes no snapshot.");
    }

    /// <summary>
    /// The approved Outgoing mailboxes, each able to send: the one staff
    /// choose for a new message (<see cref="Mailbox"/>) and the one that holds
    /// the instruction a report replies to.
    /// </summary>
    private sealed class FixedMailboxes : IApprovedMailboxStore
    {
        public static readonly ApprovedMailbox Mailbox = Outgoing(ChosenMailboxId, ChosenMailboxAddress);

        private static readonly IReadOnlyList<ApprovedMailbox> Mailboxes =
        [
            Mailbox,
            Outgoing(InstructionMailboxId, InstructionMailboxAddress)
        ];

        private static ApprovedMailbox Outgoing(Guid id, string address) => new(
            id,
            address,
            [ApprovedMailboxRouteScope.Outgoing],
            "identity",
            "inbox",
            "sent",
            IdentityIsBound: true,
            ActivatedAtUtc: StartUtc,
            Version: 1,
            Generation: 3);

        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Mailboxes);

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsApprovedAsync(
            string mailboxAddress,
            ApprovedMailboxRouteScope routeScope,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class ChosenSendMailbox : IApprovedStaffSendMailboxQueries
    {
        public Task<ApprovedStaffSendMailbox?> GetForCurrentStaffAsync(
            string actorSubjectId, Guid mailboxId, CancellationToken cancellationToken) =>
            GetAsync(mailboxId, cancellationToken);

        public Task<ApprovedStaffSendMailbox?> GetAsync(
            Guid mailboxId, CancellationToken cancellationToken) =>
            Task.FromResult<ApprovedStaffSendMailbox?>(new(
                FixedMailboxes.Mailbox.Id,
                FixedMailboxes.Mailbox.Address,
                FixedMailboxes.Mailbox.Generation,
                ApprovedStaffSendMailbox.OutgoingEncodedMessageSizeLimit));
    }

    /// <summary>Answers every version asked for with the named hash and length.</summary>
    private sealed class EchoingVersionReader : IReadLogicalDocumentVersion
    {
        public List<ReadLogicalDocumentVersionRequest> Requests { get; } = [];

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(), request.DocumentId, request.VersionId, request.IntakeAssetId,
                request.ExpectedSha256, request.ExpectedContentLength, "report.pdf", "application/pdf"));
        }
    }

    private sealed class AcceptingTransport : IStaffMailTransport
    {
        public List<StaffMailAttachment> Attached { get; } = [];

        public Task ValidateEncodedSizeAsync(
            ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
            StaffMailSendCommand command, IReadOnlyList<StaffMailAttachmentContent> attachments,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<StaffMailDraftLookupResult> FindDraftAsync(
            ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
            CancellationToken cancellationToken) =>
            Task.FromResult(new StaffMailDraftLookupResult(null, null, true));

        public Task<StaffMailDraftResult> CreateDraftAsync(
            ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
            StaffMailSendCommand command, CancellationToken cancellationToken,
            StaffMailMayRetry? mayRetry = null) =>
            Task.FromResult(new StaffMailDraftResult("draft-id"));

        public Task AttachAsync(
            ApprovedStaffSendMailbox mailbox, Guid operationId, string immutableDraftId,
            StaffMailAttachment attachment, Stream content, CancellationToken cancellationToken,
            StaffMailMayRetry? mayRetry = null)
        {
            Attached.Add(attachment);
            return Task.CompletedTask;
        }

        public Task<StaffMailSubmitResult> SendDraftAsync(
            ApprovedStaffSendMailbox mailbox, string immutableDraftId,
            CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSend = null) =>
            Task.FromResult(new StaffMailSubmitResult(StartUtc));
    }

    /// <summary>Graph accepting everything: a draft created, each file attached, the draft sent.</summary>
    private sealed class AcceptingGraph : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/send", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Accepted)
                : new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{\"id\":\"draft-id\"}", Encoding.UTF8, "application/json")
                });
    }

    private sealed class FixedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class RecordingSend : IStaffReportSend
    {
        public List<StaffReportSendCommand> Commands { get; } = [];

        public Task<StaffMailOperation> SendAsync(
            StaffReportSendCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(new StaffMailOperation(
                Guid.NewGuid(),
                StaffMailState.Unknown,
                null,
                1,
                StartUtc,
                null,
                null,
                null,
                command.Mail.ApprovedMailboxId,
                command.Mail.ExpectedMailboxGeneration,
                new string('d', 64),
                null,
                null,
                command.Mail.Purpose,
                command.Mail.ContextId,
                command.Mail.ExpectedContextVersion,
                null));
        }
    }
}
