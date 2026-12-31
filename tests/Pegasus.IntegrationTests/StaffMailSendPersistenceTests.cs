using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Core.Documents;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure;
using Pegasus.IntegrationTests.Reports;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class StaffMailSendPersistenceTests
{
    private static readonly JsonSerializerOptions ReportSnapshotJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ADeadlockRecordingARefusedSendIsRetried()
    {
        var deadlock = new DeadlockOnceCommandInterceptor("UPDATE [StaffMailSendOperations]");
        var transport = new RecordingStaffMailTransport { RejectSendWith = "graph_rejected_403" };
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync(services =>
        {
            services.AddSingleton<IApprovedStaffSendMailboxQueries>(new ApprovedMailboxQueries(mailbox));
            services.AddSingleton<IReadLogicalDocumentVersion, UnusedLogicalDocumentReader>();
            services.AddSingleton<IStaffMailTransport>(transport);
            services.AddScoped<StaffMailSend>();
        }, options => { PegasusSqlServer.Configure(options, options.Options.Extensions.OfType<Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension>().Single().ConnectionString!); options.AddInterceptors(deadlock); });
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.deadlock.sender");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "deadlock-sender", true, "sent"));
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 1L));
            await db.SaveChangesAsync();
        }
        transport.BeforeSend = () => { deadlock.Armed = true; return Task.CompletedTask; };
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "deadlock-refusal");
        var result = await scope.ServiceProvider.GetRequiredService<StaffMailSend>().SendAsync(command, CancellationToken.None);
        Assert.Equal(1, deadlock.Thrown);
        Assert.Equal(StaffMailState.Failed, result.State);
        await using var check = await factory.CreateDbContextAsync();
        Assert.Equal(StaffMailState.Failed, (await check.Set<StaffMailSendOperationEntity>().SingleAsync()).State);
    }

    [Fact]
    public async Task ScheduledMessageKeepsTheOriginalStaffAndCannotAlsoBeSentImmediately()
    {
        var transport = new RecordingStaffMailTransport();
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync(services =>
        {
            services.AddSingleton<IApprovedStaffSendMailboxQueries>(new ApprovedMailboxQueries(mailbox));
            services.AddSingleton<IReadLogicalDocumentVersion, UnusedLogicalDocumentReader>();
            services.AddSingleton<IStaffMailTransport>(transport);
            services.AddScoped<StaffMailSend>();
        });
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.scheduled.sender");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 1L));
        db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "scheduled-sender", true, "sent"));
        await db.SaveChangesAsync();
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Reviewed subject", "Reviewed body", [], "scheduled-new");
        var token = CancellationToken.None;
        var store = new EfScheduledMailStore(factory);
        var clock = new ScheduleClock();
        await new ScheduleMail(store, clock).BookAsync(command, "2026-12-16T16:00", token);
        var engine = scope.ServiceProvider.GetRequiredService<StaffMailSend>();
        await Assert.ThrowsAsync<ArgumentException>(() => engine.SendAsync(command, token));
        var worker = new DispatchScheduledMail(store, engine, null!, clock);
        await worker.ExecuteAsync(token);
        Assert.Equal(0, transport.CreateDraftCount);
        clock.Now = clock.Now.AddMinutes(1);
        await worker.ExecuteAsync(token);
        await worker.ExecuteAsync(token);
        Assert.Equal(1, transport.SendDraftCount);
        var sent = await db.Set<StaffMailSendOperationEntity>().SingleAsync();
        Assert.Equal(actor.SubjectId, sent.ActorSubjectId);
        Assert.Equal(StaffMailState.Submitted, sent.State);
        var awaiting = Assert.Single(await store.ListAsync(fixture.CaseId, token));
        Assert.True(awaiting.AwaitingSent);
        Assert.Equal(ScheduledMailState.Dispatching, awaiting.State);
        var work = await store.ListWorkAsync("Reviewed subject", 1, token);
        var visible = Assert.Single(work.Items);
        Assert.Equal(fixture.CaseId, visible.CaseId);
        Assert.Equal(ScheduledMailState.Dispatching, visible.State);
        Assert.Equal(1, work.TotalCount);
        Assert.Empty((await store.ListWorkAsync("no such subject", 1, token)).Items);
        await db.Set<StaffMailSendOperationEntity>().Where(row => row.Id == sent.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, StaffMailState.Sent));
        Assert.Empty(await store.ListAsync(fixture.CaseId, token));
        Assert.Empty((await store.ListWorkAsync(null, 1, token)).Items);
        var original = await db.Set<ScheduledMailEntity>().SingleAsync();
        for (var i = 0; i < 26; i++)
        {
            var key = $"scheduled-page-{i}";
            db.Add(new ScheduledMailEntity { Id = Guid.NewGuid(), CaseId = original.CaseId,
                ActorSubjectId = original.ActorSubjectId, MailboxId = original.MailboxId, OperationKey = key,
                Payload = original.Payload.Replace("scheduled-new", key, StringComparison.Ordinal),
                DueUtc = original.DueUtc.AddDays(-30), Version = 1, State = ScheduledMailState.Pending });
        }
        await db.SaveChangesAsync(token);
        var secondPage = await store.ListWorkAsync("Reviewed", 2, token);
        Assert.Equal(26, secondPage.TotalCount);
        Assert.Equal(26, secondPage.FilteredCount);
        Assert.Equal(2, secondPage.PageCount);
        Assert.Single(secondPage.Items);
    }

    private sealed class ScheduleClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 15, 59, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public async Task CheckingSentEvidenceSettlesExactlyOnceAndPreservesThePoll(bool replay, bool mismatched, bool throttled, bool stale)
    {
        var mailboxId = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailboxId, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.check.exact");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPegasusInfrastructure((_, options) => options.UseSqlServer(database.ConnectionString));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddScoped<IStaffMailSendStore, EfStaffMailSendStore>();
        services.AddLocalApprovedSent(_ => new(LocalApprovedSentOptions.RequiredRuntimeProfile,
            "check-exact-mailbox", "check-exact@collisionengineers.co.uk", "sent", Path.GetTempPath()));
        var transport = new RecordingStaffMailTransport();
        services.AddSingleton<IStaffMailTransport>(transport);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var scoped = scope.ServiceProvider;
        var factory = scoped.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var schedules = new EfScheduledMailStore(factory);
        var journal = new EfStaffMailSendStore(factory);
        var now = DateTimeOffset.UtcNow;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var mailbox = StaffSendMailbox(mailboxId, "check-exact", true, "sent");
            mailbox.ActivatedAtUtc = now.AddMinutes(-5);
            db.ApprovedMailboxes.Add(mailbox);
            await db.SaveChangesAsync();
        }
        var command = new StaffMailSendCommand(actor, mailboxId, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "check-exact-operation");
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, now, 1, ScheduledMailState.Pending, command);
        await schedules.BookAsync(item, default);
        Assert.True(await schedules.ClaimAsync(item, default));
        var operation = await journal.PrepareAsync(command with { ScheduleId = item.Id, ScheduleVersion = 2 },
            new string('A', 64), now, default);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default, new(item.Id, 2));
        await using (var db = await factory.CreateDbContextAsync())
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, ScheduledMailState.Unknown));
        Assert.True(await schedules.RequestCheckAsync(item.CaseId, item.Id, 2, now, default));

        var pollStore = scoped.GetRequiredService<ISentEvidencePollStore>();
        var regular = Assert.IsType<ApprovedSentPollLease>(await pollStore.ClaimMailboxAsync(mailboxId, now, TimeSpan.FromMinutes(1), default));
        var observedId = mismatched ? Guid.NewGuid() : operation.Id;
        var sourceItem = new ApprovedSentItem("check-exact-occurrence", new string('B', 64), "sent",
            ApprovedSentItemObservationKind.Discovered,
            new("check-exact-mailbox", "check-exact@collisionengineers.co.uk", "sent", "immutable-check",
                $"<{StaffMailCorrelationHeaders.MessageId(observedId)}>", "conversation", "reply-chain", [], [],
                now, new string('C', 64), StaffMailOperationId: observedId), null, $"check:{operation.Id:D}");
        if (replay)
        {
            var material = $"{regular.MailboxId}\n{sourceItem.SourceOccurrenceIdentity}\n{sourceItem.SourceSha256}\n{sourceItem.ObservationKind}\n{sourceItem.CurrentLocationIdentity}\n{sourceItem.OriginalSourceSha256}\n{sourceItem.ObservedSourceSha256}\n{sourceItem.EvidenceMarker}";
            var key = "sent-poll:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
            var outcomeId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
            await pollStore.RecordOutcomeAsync(regular.MailboxId, regular.LeaseToken,
                new(outcomeId, SentEvidencePollOutcomeKind.Unmatched, sourceItem, null, null, now, key), default);
        }
        await pollStore.CompleteAsync(regular.MailboxId, regular.LeaseToken, "original-cursor", now, false, default);
        DateTimeOffset dueBefore;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var state = await db.ApprovedSentPollStates.SingleAsync(row => row.MailboxId == regular.MailboxId);
            state.LastFailureCode = "earlier-poll-failure";
            dueBefore = state.DueAtUtc;
            await db.SaveChangesAsync();
        }
        async Task ChangeJournalAsync(CancellationToken token)
        {
            await using var execution = await new SqlStaffMailExecutionLock(factory).AcquireAsync(operation.Id, token);
            await using var changed = await factory.CreateDbContextAsync(token);
            await changed.Set<StaffMailSendOperationEntity>().Where(row => row.Id == operation.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, row => row.Version + 1), token);
        }
        var source = new ExactCheckSource(sourceItem, throttled, stale ? ChangeJournalAsync : null);
        var check = new CheckScheduledMail(factory, schedules, (ISentEvidenceCheckLeaseStore)pollStore,
            source, scoped.GetRequiredService<PollSentEvidence>(), TimeProvider.System);
        if (mismatched)
            await Assert.ThrowsAsync<InvalidDataException>(() => check.ExecuteAsync(default));
        else
            await check.ExecuteAsync(default);
        if (!mismatched && !throttled && !stale) await check.ExecuteAsync(default);

        Assert.Equal(1, source.Calls);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var schedule = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleAsync(row => row.Id == item.Id);
            var storedOperation = await db.Set<StaffMailSendOperationEntity>().AsNoTracking().SingleAsync(row => row.Id == operation.Id);
            var state = await db.ApprovedSentPollStates.AsNoTracking().SingleAsync(row => row.MailboxId == regular.MailboxId);
            Assert.Equal(mismatched || throttled || stale ? ScheduledMailState.Unknown : ScheduledMailState.Accepted, schedule.State);
            Assert.Equal(mismatched || throttled || stale ? 3L : 4L, schedule.Version);
            if (throttled)
            {
                Assert.NotNull(schedule.CheckRequestedUtc);
                Assert.True(schedule.CheckNotBeforeUtc >= now.AddSeconds(120));
            }
            else Assert.Null(schedule.CheckRequestedUtc);
            Assert.Equal(mismatched || throttled || stale ? StaffMailState.Sending : StaffMailState.Sent, storedOperation.State);
            Assert.Equal("original-cursor", state.Cursor);
            Assert.Equal(dueBefore, state.DueAtUtc);
            Assert.Equal("earlier-poll-failure", state.LastFailureCode);
            Assert.Null(state.LeaseToken);
            Assert.Equal(mismatched || throttled || stale ? 0 : 1, await db.ActionHistory.CountAsync(row => row.AggregateId == operation.Id.ToString("D")
                && row.EventKind == "staff-mail-sent-observed"));
        }
        Assert.Equal(0, transport.CreateDraftCount);
        Assert.Equal(0, transport.SendDraftCount);
    }

    private sealed class ExactCheckSource(ApprovedSentItem item, bool throttled, Func<CancellationToken, Task>? onRead) : IApprovedSentCheckSource
    {
        public int Calls { get; private set; }
        public async Task<ApprovedSentItem?> FindExactAsync(ApprovedSentPollLease lease, Guid operationId,
            DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
        {
            Calls++;
            if (throttled) throw new ApprovedSentSourceThrottledException(TimeSpan.FromSeconds(120));
            if (onRead is not null) await onRead(cancellationToken);
            return item;
        }
    }

    [Fact]
    public async Task CheckingUnknownBookingsCoalescesAndRejectsStaleOrWrongCases()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.check.sender");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "check-sender", true, "sent"));
        await db.SaveChangesAsync();
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "check-operation");
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        var store = new EfScheduledMailStore(factory);
        await store.BookAsync(item, CancellationToken.None);
        Assert.False(await store.RequestCheckAsync(item.CaseId, item.Id, 1, due, CancellationToken.None));
        await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, ScheduledMailState.Unknown));
        Assert.False(await store.RequestCheckAsync(Guid.NewGuid(), item.Id, 1, due, CancellationToken.None));
        Assert.False(await store.RequestCheckAsync(item.CaseId, item.Id, 2, due, CancellationToken.None));
        Assert.True(await store.RequestCheckAsync(item.CaseId, item.Id, 1, due, CancellationToken.None));
        Assert.True(await store.RequestCheckAsync(item.CaseId, item.Id, 1, due.AddSeconds(1), CancellationToken.None));
        var queued = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleAsync(row => row.Id == item.Id);
        Assert.Equal(due, queued.CheckRequestedUtc);
        Assert.Equal(1, queued.Version);
        var clock = new ScheduleClock { Now = due };
        var worker = new CheckScheduledMail(factory, store, null!, null!, null!, clock);
        await worker.ExecuteAsync(CancellationToken.None);
        var settled = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleAsync(row => row.Id == item.Id);
        Assert.Equal(ScheduledMailState.Review, settled.State);
        Assert.Equal(ScheduledMailReasons.NotSent, settled.ReasonCode);
        Assert.Null(settled.CheckRequestedUtc);
    }

    [Fact]
    public async Task CheckingAnInterruptedPreparationSettlesWithoutConsultingGraph()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.check.preparation");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new EfScheduledMailStore(factory);
        var journal = new EfStaffMailSendStore(factory);
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "check-preparation");
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        await store.BookAsync(item, CancellationToken.None);
        Assert.True(await store.ClaimAsync(item, CancellationToken.None));
        var operation = await journal.PrepareAsync(command with { ScheduleId = item.Id, ScheduleVersion = 2 },
            new string('A', 64), due, CancellationToken.None);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, ScheduledMailState.Unknown));
        Assert.True(await store.RequestCheckAsync(item.CaseId, item.Id, 2, due, CancellationToken.None));
        await new CheckScheduledMail(factory, store, null!, null!, null!, new ScheduleClock { Now = due })
            .ExecuteAsync(CancellationToken.None);
        var settled = Assert.Single(await store.ListAsync(item.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Review, settled.State);
        Assert.Equal(ScheduledMailReasons.NotSent, settled.ReasonCode);
        Assert.Equal(StaffMailState.Failed, (await journal.GetAsync(actor.SubjectId, operation.Id, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task RuleChangeAfterDraftIsHeldBeforeTheProviderSend()
    {
        var transport = new RecordingStaffMailTransport();
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync(services =>
        {
            services.AddSingleton<IApprovedStaffSendMailboxQueries>(new ApprovedMailboxQueries(mailbox));
            services.AddSingleton<IReadLogicalDocumentVersion, UnusedLogicalDocumentReader>();
            services.AddSingleton<IStaffMailTransport>(transport);
            services.AddScoped<StaffMailSend>();
        });
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.hold.final");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "hold-final", true, "sent"));
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 1L));
            await db.SaveChangesAsync();
        }
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "hold-final");
        var store = new EfScheduledMailStore(factory);
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        await store.BookAsync(item, CancellationToken.None);
        transport.BeforeSend = async () =>
        {
            await using var db = await factory.CreateDbContextAsync();
            var principal = await db.Cases.Where(row => row.Id == fixture.CaseId).Select(row => row.PrincipalId).SingleAsync();
            var rules = PrincipalReportSendingRules.Default with
            {
                EveryCase = [.. PrincipalReportSendingRules.Default.EveryCase, new(ReportSendingActionKind.Hold, Text: "Changed rule")]
            };
            var json = EfOrganizationAdministration.ToReportSendingJson(rules);
            await db.Principals.Where(row => row.Id == principal)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReportSendingRulesJson, json));
        };
        var engine = scope.ServiceProvider.GetRequiredService<StaffMailSend>();
        await new DispatchScheduledMail(store, engine, null!, new ScheduleClock { Now = due })
            .ExecuteItemAsync(item, CancellationToken.None);
        Assert.Equal(1, transport.CreateDraftCount);
        Assert.Equal(0, transport.SendDraftCount);
        var held = Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Review, held.State);
        Assert.Contains(ScheduledMailReasons.Rules, held.HoldReasons);
    }

    [Fact]
    public async Task ScheduledHoldShowsAllApplicableReasonsAndClosedReplacesChanged()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.hold.reasons");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "hold-reasons", true, "sent"));
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 1L));
            await db.SaveChangesAsync();
        }
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("typed@example.invalid", null)],
            [], "Subject", "Body", [], "hold-reasons");
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, DateTimeOffset.UtcNow.AddMinutes(5), 1,
            ScheduledMailState.Pending, command);
        var store = new EfScheduledMailStore(factory);
        await store.BookAsync(item, CancellationToken.None);
        Assert.Empty(await store.HoldReasonsAsync(item, CancellationToken.None));
        string? evidence;
        await using (var db = await factory.CreateDbContextAsync())
        {
            evidence = await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .Select(row => row.BookingEvidenceJson).SingleAsync();
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.BookingEvidenceJson, (string?)null));
        }
        Assert.Contains(ScheduledMailReasons.Changed, await store.HoldReasonsAsync(item, CancellationToken.None));
        await using (var db = await factory.CreateDbContextAsync())
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.BookingEvidenceJson, evidence));
        await using (var db = await factory.CreateDbContextAsync())
        {
            var principal = await db.Cases.Where(row => row.Id == fixture.CaseId).Select(row => row.PrincipalId).SingleAsync();
            var rules = PrincipalReportSendingRules.Default with
            {
                EveryCase = [.. PrincipalReportSendingRules.Default.EveryCase, new(ReportSendingActionKind.Hold, Text: "Changed rule")]
            };
            var rulesJson = EfOrganizationAdministration.ToReportSendingJson(rules);
            await db.Principals.Where(row => row.Id == principal)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReportSendingRulesJson, rulesJson));
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, nameof(CaseLifecycleState.CollisionEngineersRejected))
                    .SetProperty(row => row.Version, 2L));
        }
        var reasons = await store.HoldReasonsAsync(item, CancellationToken.None);
        Assert.Contains(ScheduledMailReasons.Closed, reasons);
        Assert.Contains(ScheduledMailReasons.Rules, reasons);
        Assert.DoesNotContain(ScheduledMailReasons.Changed, reasons);
        await using (var db = await factory.CreateDbContextAsync())
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, nameof(CaseLifecycleState.Held)));
        var heldReasons = await store.HoldReasonsAsync(item, CancellationToken.None);
        Assert.Contains(ScheduledMailReasons.Held, heldReasons);
        Assert.Contains(ScheduledMailReasons.Rules, heldReasons);
        Assert.DoesNotContain(ScheduledMailReasons.Changed, heldReasons);
        await using (var db = await factory.CreateDbContextAsync())
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, nameof(CaseLifecycleState.CollisionEngineersRejected)));
        var clock = new ScheduleClock { Now = item.DueUtc };
        await new DispatchScheduledMail(store, null!, null!, clock).ExecuteItemAsync(item, CancellationToken.None);
        var held = Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Review, held.State);
        Assert.Contains(ScheduledMailReasons.Closed, held.HoldReasons);
        Assert.Contains(ScheduledMailReasons.Rules, held.HoldReasons);
    }

    [Fact]
    public async Task OnlyAPersonsChangeSinceBookingHoldsItAsChanged()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.hold.person");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        long booked;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "hold-person", true, "sent"));
            await db.SaveChangesAsync();
            booked = await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId).Select(row => row.Version).SingleAsync();
        }
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, booked, StaffMailComposeMode.New, null, [new("typed@example.invalid", null)],
            [], "Subject", "Body", [], "hold-person");
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, booked, DateTimeOffset.UtcNow.AddMinutes(5), 1,
            ScheduledMailState.Pending, command);
        var store = new EfScheduledMailStore(factory);
        await store.BookAsync(item, CancellationToken.None);
        Assert.Empty(await store.HoldReasonsAsync(item, CancellationToken.None));

        // An estimate read and the VIN it fills are Pegasus's own background
        // work: the booking still sends, and can still be rescheduled.
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.SystemWorker, booked, booked + 1, "estimate_read");
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.Automation, booked + 1, booked + 2, "glass_vin_filled");
        Assert.Empty(await store.HoldReasonsAsync(item, CancellationToken.None));
        Assert.True(Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None)).CanReschedule);
        Assert.True(await store.ChangeAsync(fixture.CaseId, item.Id, 1, item.DueUtc.AddMinutes(1), CancellationToken.None));
        var rescheduled = Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Pending, rescheduled.State);

        // A version step nothing records is not known to be background work.
        await using (var db = await factory.CreateDbContextAsync())
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, booked + 3));
        Assert.Equal(ScheduledMailReasons.Changed, Assert.Single(await store.HoldReasonsAsync(rescheduled, CancellationToken.None)));
        Assert.False(await store.ChangeAsync(fixture.CaseId, item.Id, rescheduled.Version, item.DueUtc.AddMinutes(2), CancellationToken.None));

        await StepCaseAsync(factory, fixture.CaseId, ActorKind.SystemWorker, booked + 2, booked + 3, "case_image_duplicate");
        Assert.Empty(await store.HoldReasonsAsync(rescheduled, CancellationToken.None));

        // Custody work records its step in the Case history alone.
        await StepCaseHistoryAsync(factory, fixture.CaseId, "system", booked + 3, booked + 4, "custody_confirmed");
        Assert.Empty(await store.HoldReasonsAsync(rescheduled, CancellationToken.None));

        // The Sent poll's own work in the sender's name: an after-send task of
        // a link it made, and a query an observed reply resolved.
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.Staff, booked + 4, booked + 5, "case_task_created",
            $"{PollSentEvidence.AutoLinkOperationKeyPrefix}{fixture.CaseId:N}:task:0");
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.Staff, booked + 5, booked + 6, "case_query_resolved",
            $"{Pegasus.Core.Lifecycle.CaseQueryRules.ObservedReplyOperationKeyPrefix}{fixture.CaseId:N}");
        Assert.Empty(await store.HoldReasonsAsync(rescheduled, CancellationToken.None));
        booked += 2; // The steps below follow these two.

        // A change made by a person holds it, even where another record of
        // the same step names the Worker: a step the Case history records in
        // a member of staff's name, and one made through their connector.
        await StepCaseHistoryAsync(factory, fixture.CaseId, actor.SubjectId, booked + 4, booked + 5, "case_note_added");
        Assert.Equal(ScheduledMailReasons.Changed, Assert.Single(await store.HoldReasonsAsync(rescheduled, CancellationToken.None)));
        await StepCaseHistoryAsync(factory, fixture.CaseId, "system", booked + 4, booked + 5, "custody_confirmed:again");
        Assert.Equal(ScheduledMailReasons.Changed, Assert.Single(await store.HoldReasonsAsync(rescheduled, CancellationToken.None)));
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.Staff, booked + 5, booked + 6, "case_workspace_saved");
        Assert.Equal(ScheduledMailReasons.Changed, Assert.Single(await store.HoldReasonsAsync(rescheduled, CancellationToken.None)));
    }

    [Fact]
    public async Task AStaffLinkThatRaisesAQueryHoldsABookingAsChanged()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.hold.link");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        long booked;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "hold-link", true, "sent"));
            await db.SaveChangesAsync();
            booked = await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId).Select(row => row.Version).SingleAsync();
        }
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, booked, StaffMailComposeMode.New, null, [new("typed@example.invalid", null)],
            [], "Subject", "Body", [], "hold-link");
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, booked, DateTimeOffset.UtcNow.AddMinutes(5), 1,
            ScheduledMailState.Pending, command);
        var store = new EfScheduledMailStore(factory);
        await store.BookAsync(item, CancellationToken.None);

        // The query's own event names the Worker; the intake history names
        // the member of staff who linked the message.
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.SystemWorker, booked, booked + 1, CaseQueryLedger.QueryReceivedEvent);
        Assert.Empty(await store.HoldReasonsAsync(item, CancellationToken.None));
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
            {
                Id = Guid.NewGuid(), IntakeReceiptId = fixture.ReceiptId, CaseId = fixture.CaseId,
                EventType = "intake_case_linked", ActorKind = nameof(ActorKind.Staff), ActorSubjectId = actor.SubjectId,
                ActorRolesJson = "[]", Reason = "Linked.", OperationKey = $"hold-link:{fixture.CaseId:N}",
                RequestFingerprint = new string('0', 64), OccurredAtUtc = DateTimeOffset.UtcNow,
                ExpectedIntakeVersion = 1, BeforeIntakeVersion = 1, AfterIntakeVersion = 2,
                ExpectedCaseVersion = booked, BeforeCaseVersion = booked, AfterCaseVersion = booked + 1,
                BeforeJson = "{}", AfterJson = "{}"
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(ScheduledMailReasons.Changed, Assert.Single(await store.HoldReasonsAsync(item, CancellationToken.None)));
    }

    [Fact]
    public async Task ACaseHistoryStepNobodyCanBeNamedForHoldsABookingAsChanged()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.hold.unknown");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        long booked;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "hold-unknown", true, "sent"));
            await db.SaveChangesAsync();
            booked = await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId).Select(row => row.Version).SingleAsync();
        }
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, booked, StaffMailComposeMode.New, null, [new("typed@example.invalid", null)],
            [], "Subject", "Body", [], "hold-unknown");
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, booked, DateTimeOffset.UtcNow.AddMinutes(5), 1,
            ScheduledMailState.Pending, command);
        var store = new EfScheduledMailStore(factory);
        await store.BookAsync(item, CancellationToken.None);

        // A history row of the same step by the same subject as a typed
        // record takes that record's kind: here an automatic fill's.
        await StepCaseAsync(factory, fixture.CaseId, ActorKind.Automation, booked, booked + 1, "vehicle_capture_filled");
        await StepCaseHistoryAsync(factory, fixture.CaseId, "hold-person", booked, booked + 1, "case_mileage_estimate_disposed");
        Assert.Empty(await store.HoldReasonsAsync(item, CancellationToken.None));

        // A history-only step by a subject Pegasus cannot name holds.
        await StepCaseHistoryAsync(factory, fixture.CaseId, "unnamed-writer", booked + 1, booked + 2, "case_history_only");
        Assert.Equal(ScheduledMailReasons.Changed, Assert.Single(await store.HoldReasonsAsync(item, CancellationToken.None)));
    }

    private static async Task StepCaseHistoryAsync(IDbContextFactory<PegasusDbContext> factory, Guid caseId, string actor,
        long beforeVersion, long afterVersion, string eventType)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.CaseHistory.Add(new CaseHistoryEntity
        {
            Id = Guid.NewGuid(), CaseId = caseId, EventType = eventType, Actor = actor, Reason = eventType,
            OccurredAtUtc = DateTimeOffset.UtcNow, OperationKey = $"{caseId:N}:{eventType}:{afterVersion}",
            BeforeVersion = beforeVersion, AfterVersion = afterVersion
        });
        await db.SaveChangesAsync();
        await db.CaseWorkflows.Where(row => row.CaseId == caseId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, afterVersion));
    }

    private static async Task StepCaseAsync(IDbContextFactory<PegasusDbContext> factory, Guid caseId, ActorKind actor,
        long beforeVersion, long afterVersion, string eventType, string? operationKey = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.CaseWorkflowEvents.Add(new CaseWorkflowEventEntity
        {
            Id = Guid.NewGuid(), CaseId = caseId, EventType = eventType,
            OperationKey = operationKey ?? $"{eventType}:{afterVersion}", RequestHash = new string('0', 64),
            ActorKind = actor.ToString(), ViaConnector = actor == ActorKind.Staff, ActorSubjectId = "hold-person",
            ActorRolesJson = "[]", OccurredAtUtc = DateTimeOffset.UtcNow,
            BeforeVersion = beforeVersion, AfterVersion = afterVersion
        });
        await db.SaveChangesAsync();
        await db.CaseWorkflows.Where(row => row.CaseId == caseId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, afterVersion));
    }

    [Fact]
    public async Task CorruptScheduledPayloadDoesNotHideOrBlockOtherBookings()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.corrupt.schedule");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new EfScheduledMailStore(factory);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Reviewed subject", "Reviewed body", [], "corrupt-one");
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var bad = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        var good = bad with { Id = Guid.NewGuid(), Mail = command with { OperationKey = "healthy-one" } };
        var badRole = bad with { Id = Guid.NewGuid(), Mail = command with { OperationKey = "bad-role" } };
        await store.BookAsync(bad, CancellationToken.None);
        await store.BookAsync(good, CancellationToken.None);
        await store.BookAsync(badRole, CancellationToken.None);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ScheduledMail SET Payload = {'{'} WHERE Id = {bad.Id}");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ScheduledMail SET Payload = JSON_MODIFY(Payload, '$.Mail.Actor.Role', 99) WHERE Id = {badRole.Id}");
        }

        var listed = await store.ListAsync(fixture.CaseId, CancellationToken.None);
        Assert.Equal(3, listed.Count);
        Assert.True(Assert.Single(listed, row => row.Id == bad.Id).Unreadable);
        Assert.True(Assert.Single(listed, row => row.Id == badRole.Id).Unreadable);
        var dueRows = await store.DueAsync(due, null, CancellationToken.None);
        Assert.Equal(3, dueRows.Count);
        var afterFirst = await store.DueAsync(due, new(dueRows[0].DueUtc, dueRows[0].Id), CancellationToken.None);
        Assert.Equal(dueRows.Skip(1).Select(row => row.Id), afterFirst.Select(row => row.Id));
        var unreadable = Assert.Single(dueRows, row => row.Id == bad.Id);
        var worker = new DispatchScheduledMail(store, null!, null!, new ScheduleClock { Now = due });
        await worker.ExecuteItemAsync(unreadable, CancellationToken.None);
        var held = Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None), row => row.Id == bad.Id);
        Assert.Equal(ScheduledMailState.Review, held.State);
        Assert.Equal(ScheduledMailReasons.Unreadable, held.ReasonCode);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var persisted = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleAsync(row => row.Id == bad.Id);
            Assert.Equal(ScheduledMailState.Review, persisted.State);
            Assert.Equal(ScheduledMailReasons.Unreadable, persisted.ReasonCode);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ScheduledMail SET State = {nameof(ScheduledMailState.Unknown)} WHERE Id = {badRole.Id}");
        }
        Assert.DoesNotContain(await store.DueAsync(due, null, CancellationToken.None), row => row.Id == bad.Id);
        Assert.Equal(ScheduledMailState.Unknown,
            Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None), row => row.Id == badRole.Id).State);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ScheduledMail SET State = {nameof(ScheduledMailState.Dispatching)} WHERE Id = {badRole.Id}");
        Assert.Equal(ScheduledMailState.Dispatching,
            Assert.Single(await store.ListAsync(fixture.CaseId, CancellationToken.None), row => row.Id == badRole.Id).State);
        Assert.False(Assert.Single(dueRows, row => row.Id == good.Id).Unreadable);
    }

    [Fact]
    public async Task RecoverySkipsAnActiveSendAndFencesTheExpiredClaim()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.recovery.fence");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var schedules = new EfScheduledMailStore(factory);
        var journal = new EfStaffMailSendStore(factory);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "recovery-fence");
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        await schedules.BookAsync(item, CancellationToken.None);
        Assert.True(await schedules.ClaimAsync(item, CancellationToken.None));
        var claimed = command with { ScheduleId = item.Id, ScheduleVersion = 2 };
        var operation = await journal.PrepareAsync(claimed, new string('A', 64), due, CancellationToken.None);
        await using (await new SqlStaffMailExecutionLock(factory).AcquireAsync(operation.Id, CancellationToken.None))
        {
            await schedules.RecoverExpiredAsync(due.AddMinutes(1), CancellationToken.None);
            Assert.Equal(ScheduledMailState.Dispatching,
                Assert.Single(await schedules.ListAsync(fixture.CaseId, CancellationToken.None)).State);
        }

        await schedules.RecoverExpiredAsync(due.AddMinutes(1), CancellationToken.None);
        var held = Assert.Single(await schedules.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Review, held.State);
        Assert.Equal(ScheduledMailReasons.NotSent, held.ReasonCode);
        Assert.Equal(StaffMailState.Failed, (await journal.GetAsync(actor.SubjectId, operation.Id, CancellationToken.None))!.State);
        await schedules.FinishAsync(item.Id, 2, ScheduledMailState.Accepted, null, [], CancellationToken.None);
        var afterStaleFinish = Assert.Single(await schedules.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Review, afterStaleFinish.State);
        Assert.Equal(held.Version, afterStaleFinish.Version);
        await Assert.ThrowsAsync<InvalidOperationException>(() => journal.PrepareAsync(claimed, new string('A', 64), due, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => journal.TransitionAsync(actor.SubjectId, operation.Id,
            operation.Version, StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null,
            CancellationToken.None, new(item.Id, 2)));
    }

    [Fact]
    public async Task InterruptedSendingRemainsUnknownUntilTheExactJournalIsSubmitted()
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.recovery.unknown");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var schedules = new EfScheduledMailStore(factory);
        var journal = new EfStaffMailSendStore(factory);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "recovery-unknown");
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        await schedules.BookAsync(item, CancellationToken.None);
        Assert.True(await schedules.ClaimAsync(item, CancellationToken.None));
        var claimed = command with { ScheduleId = item.Id, ScheduleVersion = 2 };
        var operation = await journal.PrepareAsync(claimed, new string('A', 64), due, CancellationToken.None);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, CancellationToken.None);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, CancellationToken.None);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, CancellationToken.None, new(item.Id, 2));

        await schedules.RecoverExpiredAsync(due.AddMinutes(1), CancellationToken.None);
        var unknown = Assert.Single(await schedules.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Unknown, unknown.State);
        Assert.True(await schedules.RequestCheckAsync(fixture.CaseId, item.Id, unknown.Version, due.AddMinutes(1), CancellationToken.None));
        await using (await new SqlStaffMailExecutionLock(factory).AcquireAsync(operation.Id, CancellationToken.None))
        {
            var check = new CheckScheduledMail(factory, schedules, null!, null!, null!, new ScheduleClock { Now = due.AddMinutes(1) });
            await check.ExecuteAsync(CancellationToken.None);
            await using var checkDb = await factory.CreateDbContextAsync();
            var deferred = await checkDb.Set<ScheduledMailEntity>().AsNoTracking().SingleAsync(row => row.Id == item.Id);
            Assert.NotNull(deferred.CheckRequestedUtc);
            Assert.Equal(due.AddMinutes(2), deferred.CheckNotBeforeUtc);
        }
        await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, "draft", due, null, null, CancellationToken.None);
        await schedules.RecoverExpiredAsync(due.AddMinutes(2), CancellationToken.None);
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(ScheduledMailState.Accepted,
            (await db.Set<ScheduledMailEntity>().SingleAsync(row => row.Id == item.Id)).State);
        Assert.Null((await db.Set<ScheduledMailEntity>().SingleAsync(row => row.Id == item.Id)).CheckRequestedUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreSendUnknownIsHeldWithoutRewritingTheJournal(bool draftStarted)
    {
        var mailbox = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.recovery.presend");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var schedules = new EfScheduledMailStore(factory);
        var journal = new EfStaffMailSendStore(factory);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "recovery-presend");
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var item = new ScheduledMail(Guid.NewGuid(), fixture.CaseId, 1, due, 1, ScheduledMailState.Pending, command);
        await schedules.BookAsync(item, CancellationToken.None);
        Assert.True(await schedules.ClaimAsync(item, CancellationToken.None));
        var operation = await journal.PrepareAsync(command with { ScheduleId = item.Id, ScheduleVersion = 2 },
            new string('A', 64), due, CancellationToken.None);
        if (draftStarted)
            operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, CancellationToken.None);
        await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Unknown, draftStarted ? StaffMailAttemptStage.CreateDraft : null,
            null, null, null, "provider_outcome_unknown", CancellationToken.None);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ScheduledMail SET State = {nameof(ScheduledMailState.Unknown)} WHERE Id = {item.Id}");

        await schedules.RecoverExpiredAsync(due.AddMinutes(1), CancellationToken.None);
        var held = Assert.Single(await schedules.ListAsync(fixture.CaseId, CancellationToken.None));
        Assert.Equal(ScheduledMailState.Review, held.State);
        Assert.Equal(ScheduledMailReasons.NotSent, held.ReasonCode);
        Assert.Equal(StaffMailState.Unknown, (await journal.GetAsync(actor.SubjectId, operation.Id, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task ScheduledMessageSurvivesReloadAndOnlyOneClaimOrCancellationWins()
    {
        await using var database = await CreateDatabaseAsync();
        var mailbox = Guid.NewGuid();
        var fixture = await SeedReportSentCaseAsync(database, mailbox, Guid.NewGuid(), false, false);
        var actor = await SeedStaffAsync(database, "mail.reschedule.race");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.Add(StaffSendMailbox(mailbox, "reschedule-race", true, "sent"));
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 1L));
            await db.SaveChangesAsync();
        }
        var store = new EfScheduledMailStore(factory);
        var command = new StaffMailSendCommand(actor, mailbox, 1, StaffMailPurpose.GeneralCorrespondence,
            fixture.CaseId, 1, StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)],
            [], "Subject", "Body", [], "scheduled-message");
        var due = new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero);
        var item = new ScheduledMail(Guid.NewGuid(), command.ContextId, command.ExpectedContextVersion,
            due, 1, ScheduledMailState.Pending, command);
        var token = CancellationToken.None;
        await store.BookAsync(item, token);
        await store.BookAsync(item with { Id = Guid.NewGuid() }, token);
        Assert.Empty(await store.DueAsync(due.AddSeconds(-1), null, token));
        var loaded = Assert.Single(await store.DueAsync(due, null, token));
        Assert.Equal(command.Actor.SubjectId, loaded.Mail.Actor.SubjectId);
        Assert.Equal(command.OriginalMessage, loaded.Mail.OriginalMessage);
        Assert.Equal(command.Body, loaded.Mail.Body);
        Assert.Equal(command.To, loaded.Mail.To);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Set<ScheduledMailEntity>().Where(row => row.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, ScheduledMailState.Review)
                    .SetProperty(row => row.ReasonCode, ScheduledMailReasons.TimePassed));
        Assert.True(Assert.Single(await store.ListAsync(item.CaseId, token)).CanReschedule);
        await using (var db = await factory.CreateDbContextAsync())
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 2L));
        Assert.False(Assert.Single(await store.ListAsync(item.CaseId, token)).CanReschedule);
        Assert.False(await store.ChangeAsync(item.CaseId, item.Id, 1, due.AddMinutes(1), token));
        await using (var db = await factory.CreateDbContextAsync())
            await db.CaseWorkflows.Where(row => row.CaseId == fixture.CaseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, 1L));
        Assert.True(await store.ChangeAsync(item.CaseId, item.Id, 1, due.AddMinutes(1), token));
        Assert.False(await store.ClaimAsync(loaded, token));
        var changed = Assert.Single(await store.ListAsync(item.CaseId, token));
        Assert.Equal(due.AddMinutes(1), changed.DueUtc);
        var results = await Task.WhenAll(store.ClaimAsync(changed, token), store.ClaimAsync(changed, token),
            store.ChangeAsync(item.CaseId, item.Id, changed.Version, null, token));
        Assert.Single(results, won => won);
        Assert.Empty(await store.DueAsync(changed.DueUtc, null, token));

        var second = item with { Id = Guid.NewGuid(), Mail = command with { OperationKey = "already-prepared" } };
        await store.BookAsync(second, token);
        Assert.True(await store.ClaimAsync(second, token));
        var journal = new EfStaffMailSendStore(factory);
        var operation = await journal.PrepareAsync(second.Mail with { ScheduleId = second.Id, ScheduleVersion = 2 }, new string('A', 64), due, token);
        operation = await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, token);
        await journal.TransitionAsync(actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, token);
        await store.FinishAsync(second.Id, 2, ScheduledMailState.Review, ScheduledMailReasons.NotSent, [], token);
        var failed = Assert.Single(await store.ListAsync(item.CaseId, token), row => row.Id == second.Id);
        Assert.False(failed.CanReschedule);
        Assert.False(await store.ChangeAsync(item.CaseId, second.Id, failed.Version, due.AddMinutes(2), token));
        Assert.True(await store.ChangeAsync(item.CaseId, second.Id, failed.Version, null, token));
    }

    [Fact]
    public async Task FinalStaffSendMailboxRequiresOutgoingAndResolvedSentFolder()
    {
        await using var database = await CreateDatabaseAsync();
        var missingScopeId = Guid.NewGuid();
        var missingFolderId = Guid.NewGuid();
        var configuredId = Guid.NewGuid();
        await using (var scope = database.CreateAsyncScope())
        {
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            db.ApprovedMailboxes.AddRange(
                StaffSendMailbox(missingScopeId, "missing-scope", allowOutgoing: false, sentFolderIdentity: "sent"),
                StaffSendMailbox(missingFolderId, "missing-folder", allowOutgoing: true, sentFolderIdentity: null),
                StaffSendMailbox(configuredId, "configured", allowOutgoing: true, sentFolderIdentity: "sent"));
            await db.SaveChangesAsync();
        }

        await using var queryScope = database.CreateAsyncScope();
        var mailboxes = queryScope.ServiceProvider.GetRequiredService<EfStaffMailSendStore>();
        Assert.Null(await mailboxes.GetAsync(missingScopeId, CancellationToken.None));
        Assert.Null(await mailboxes.GetAsync(missingFolderId, CancellationToken.None));
        var configured = await mailboxes.GetAsync(configuredId, CancellationToken.None);
        Assert.NotNull(configured);
        // Every Outgoing mailbox sends under the one fixed ceiling (operator, 12 October 2026).
        Assert.Equal(ApprovedStaffSendMailbox.OutgoingEncodedMessageSizeLimit, configured.EncodedMessageSizeLimit);
    }

    [Fact]
    public async Task ReportExecutionKeepsTheCaseForASelectedSubsetOfGenerationArtifacts()
    {
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(
            database, Guid.NewGuid(), Guid.NewGuid(), isQueryReceipt: false, isAssociated: false);
        var nowUtc = new DateTimeOffset(2026, 9, 10, 8, 0, 0, TimeSpan.Zero);
        var seeded = await SeedReportGenerationAsync(database, fixture.CaseId, nowUtc);
        var generationId = seeded.GenerationId;
        var frozenGeneration = seeded.Snapshot;
        var estimate = frozenGeneration.CurrentEstimate!;

        await using var sendScope = database.CreateAsyncScope();
        var store = sendScope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var command = new StaffMailSendCommand(
            actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport, generationId, 1,
            StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)], [],
            "Subject", "Body", [seeded.Report], "report-subset");

        var operation = await store.PrepareAsync(
            command, new string('A', 64), nowUtc, CancellationToken.None);
        var execution = await store.GetExecutionAsync(
            actor.SubjectId, operation.Id, CancellationToken.None);

        Assert.NotNull(execution);
        Assert.Equal(fixture.CaseId, execution!.CaseId);
        Assert.Single(execution.Attachments);

        // A submitted send leaves no Sent mark. The later live Draft is not
        // the estimate the immutable report generation delivered.
        var submitted = await MoveToSubmittedAsync(store, command, nowUtc);
        await using (var changed = await sendScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            Assert.Empty(await changed.CaseRepairSpecificationSnapshots.ToListAsync());
            var live = await changed.CaseRepairSpecifications.SingleAsync(item => item.Id == estimate.SpecificationId);
            live.Name = "Later draft";
            var generation = await changed.Set<CaseReportGenerationEntity>()
                .SingleAsync(item => item.Id == generationId);
            generation.SnapshotJson = "null";
            await changed.SaveChangesAsync();
        }

        var observedAtUtc = nowUtc.AddMinutes(5);
        var observer = ActionActor.SystemWorker("sent-evidence-poll");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TransitionObservedSentAsync(
            observer, submitted.Id, submitted.Version, "confirmed-report-message",
            observedAtUtc.AddMinutes(-1), observedAtUtc, CancellationToken.None));
        await using (var rolledBack = await sendScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            Assert.Empty(await rolledBack.CaseRepairSpecificationSnapshots.ToListAsync());
            Assert.Equal(StaffMailState.Submitted,
                (await rolledBack.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == submitted.Id)).State);
            var generation = await rolledBack.Set<CaseReportGenerationEntity>()
                .SingleAsync(item => item.Id == generationId);
            generation.SnapshotJson = JsonSerializer.Serialize(frozenGeneration, ReportSnapshotJson);
            await rolledBack.SaveChangesAsync();
        }

        await Task.WhenAll(
            store.TransitionObservedSentAsync(observer, submitted.Id, submitted.Version,
                "confirmed-report-message", observedAtUtc.AddMinutes(-1), observedAtUtc,
                CancellationToken.None),
            store.TransitionObservedSentAsync(observer, submitted.Id, submitted.Version,
                "confirmed-report-message", observedAtUtc.AddMinutes(-1), observedAtUtc,
                CancellationToken.None));
        await store.TransitionObservedSentAsync(observer, submitted.Id, submitted.Version,
            "confirmed-report-message", observedAtUtc.AddMinutes(-1), observedAtUtc,
            CancellationToken.None);

        await using var verified = await sendScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var sentSnapshot = Assert.Single(await verified.CaseRepairSpecificationSnapshots.ToListAsync());
        Assert.Equal(nameof(RepairSpecificationSnapshotKind.Sent), sentSnapshot.Kind);
        Assert.Contains(submitted.Id.ToString("N"), sentSnapshot.Origin, StringComparison.Ordinal);
        Assert.Equal(estimate.Details.Name,
            EfRepairSpecificationSnapshotStore.Map(sentSnapshot).Details.Name);
        // One management event on the Case, credited to the sender at
        // the observation, carrying only the document the send attached. One
        // row after the rolled-back, concurrent and replayed observations means
        // only the observation that committed wrote it, once.
        var managementEvent = Assert.Single(await ManagementEventsAsync(verified));
        Assert.Equal("case", managementEvent.AggregateType);
        Assert.Equal(fixture.CaseId.ToString("D"), managementEvent.AggregateId);
        Assert.Equal(nameof(ActorKind.Staff), managementEvent.ActorKind);
        Assert.Equal(actor.SubjectId, managementEvent.ActorSubjectId);
        Assert.Equal("""["User"]""", managementEvent.ActorRolesJson);
        Assert.Equal(observedAtUtc, managementEvent.OccurredAtUtc);
        Assert.Equal("Succeeded", managementEvent.Outcome);
        Assert.Equal($"management-event:{submitted.Id:N}", managementEvent.CorrelationId);
        Assert.Equal("management_event/v1", managementEvent.PolicyVersion);
        Assert.Equal(
            """{"documents":["AssessmentReport"],"reports":1,"recipients":1}""",
            managementEvent.AfterJson);

        var failedCommand = command with { OperationKey = "report-subset-failed" };
        var failed = await store.PrepareAsync(failedCommand, new string('D', 64), nowUtc, CancellationToken.None);
        failed = await store.TransitionAsync(actor.SubjectId, failed.Id, failed.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft,
            null, null, null, null, CancellationToken.None);
        failed = await store.TransitionAsync(actor.SubjectId, failed.Id, failed.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach,
            "failed-draft", null, null, null, CancellationToken.None);
        failed = await store.TransitionAsync(actor.SubjectId, failed.Id, failed.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send,
            "failed-draft", null, null, null, CancellationToken.None);
        _ = await store.TransitionAsync(actor.SubjectId, failed.Id, failed.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send,
            "failed-draft", null, null, "known failure", CancellationToken.None);
        await using var afterFailed = await sendScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Single(await afterFailed.CaseRepairSpecificationSnapshots.ToListAsync());
        // The Failed send is never observed Sent, so the one event stays the only one.
        Assert.Single(await ManagementEventsAsync(afterFailed));
    }

    /// <summary>
    /// The Automation Actor's report send records its management event
    /// in the Automation Actor's name, with no staff roles, and counts each
    /// recipient once however often To and Cc name it.
    /// </summary>
    [Fact]
    public async Task AnAutomationReportSendRecordsTheAutomationActorOnItsManagementEvent()
    {
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(
            database, Guid.NewGuid(), Guid.NewGuid(), isQueryReceipt: false, isAssociated: false);
        var nowUtc = new DateTimeOffset(2026, 10, 7, 9, 0, 0, TimeSpan.Zero);
        var seeded = await SeedReportGenerationAsync(database, fixture.CaseId, nowUtc);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = new StaffMailSendCommand(
            ActionActor.Automation("pegasus-automation"), Guid.NewGuid(), 1,
            StaffMailPurpose.CaseReport, seeded.GenerationId, 1,
            StaffMailComposeMode.New, null,
            [new("handler@insurer.example", null), new("claims@insurer.example", null)],
            [new("Handler@Insurer.example", null)],
            "Subject", "Body", [seeded.Report], "mcp:automation-report");
        var operation = await MoveToSubmittedAsync(store, command, nowUtc);
        var observedAtUtc = nowUtc.AddMinutes(2);

        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"), operation.Id, operation.Version,
            "automation-report-item", observedAtUtc.AddMinutes(-1), observedAtUtc, CancellationToken.None);

        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var managementEvent = Assert.Single(await ManagementEventsAsync(db));
        Assert.Equal(fixture.CaseId.ToString("D"), managementEvent.AggregateId);
        Assert.Equal(nameof(ActorKind.Automation), managementEvent.ActorKind);
        Assert.Equal("pegasus-automation", managementEvent.ActorSubjectId);
        Assert.Equal("[]", managementEvent.ActorRolesJson);
        Assert.Equal(
            """{"documents":["AssessmentReport"],"reports":1,"recipients":2}""",
            managementEvent.AfterJson);
    }

    [Fact]
    public async Task SameOperationAndPayloadReplaysButChangedPayloadConflicts()
    {
        await using var database = await CreateDatabaseAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = Command();
        var now = new DateTimeOffset(2026, 9, 6, 10, 0, 0, TimeSpan.Zero);

        var first = await store.PrepareAsync(command, new string('A', 64), now, CancellationToken.None);
        var replay = await store.PrepareAsync(command, new string('A', 64), now, CancellationToken.None);

        Assert.Equal(first.Id, replay.Id);
        AssertOperationContext(first, command);
        AssertOperationContext(replay, command);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PrepareAsync(command, new string('B', 64), now, CancellationToken.None));
    }

    /// <summary>
    /// A connector's report send is one send for its key: read back from the
    /// record of the call that made it, refused with anything changed, and
    /// never prepared again from another mailbox. One with no fingerprint
    /// keeps its key to its own mailbox and is read back by none.
    /// </summary>
    [Fact]
    public async Task AConnectorsReportSendIsReadBackByItsFingerprintAndKeepsItsKeyAcrossMailboxes()
    {
        await using var database = await CreateDatabaseAsync();
        var fixture = await SeedReportSentCaseAsync(
            database, Guid.NewGuid(), Guid.NewGuid(), isQueryReceipt: false, isAssociated: false);
        var nowUtc = new DateTimeOffset(2026, 10, 7, 9, 0, 0, TimeSpan.Zero);
        var seeded = await SeedReportGenerationAsync(database, fixture.CaseId, nowUtc);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var sends = scope.ServiceProvider.GetRequiredService<ICaseReportSendHistoryQueries>();
        var fingerprint = new string('a', 64);
        var command = new StaffMailSendCommand(
            ActionActor.Automation("pegasus-automation"), Guid.NewGuid(), 1,
            StaffMailPurpose.CaseReport, seeded.GenerationId, 1,
            StaffMailComposeMode.New, null, [new("handler@insurer.example", null)], [],
            "Subject", "Body", [seeded.Report], "mcp:report-fingerprint")
        {
            CallerRequestHash = fingerprint
        };
        // The fingerprint is no part of the send's content.
        Assert.Equal(EnginePayloadHash(command with { CallerRequestHash = null }), EnginePayloadHash(command));
        var submitted = await MoveToSubmittedAsync(store, command, nowUtc);

        var replay = await sends.FindCallerReplayAsync(
            command.Actor, fixture.CaseId, command.OperationKey, fingerprint, CancellationToken.None);

        Assert.Equal(submitted.Id, replay!.Operation.Id);
        Assert.Equal(StaffMailState.Submitted, replay.Operation.State);
        Assert.Equal(Pegasus.Core.Cases.CaseWorkKind.Primary, replay.WorkKind);
        Assert.Null(replay.OtherGenerationId);
        Assert.Equal([seeded.Report.FileName], replay.Operation.AttachmentFileNames);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => sends.FindCallerReplayAsync(
            command.Actor, fixture.CaseId, command.OperationKey, new string('b', 64), CancellationToken.None));
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => sends.FindCallerReplayAsync(
            command.Actor, Guid.NewGuid(), command.OperationKey, fingerprint, CancellationToken.None));

        // Both calls were past the read above before the first was recorded:
        // the preparation refuses the changed one, whose e-mail is the same.
        var recordedPayload = new string('A', 64);
        foreach (var changed in new[]
        {
            command with { CallerRequestHash = new string('b', 64) },
            command with { OperationKey = "MCP:report-fingerprint" }
        })
        {
            var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.PrepareAsync(changed, recordedPayload, nowUtc, CancellationToken.None));
            Assert.Contains("already used for different content", conflict.Message, StringComparison.Ordinal);
        }
        Assert.Equal(submitted.Id, (await store.PrepareAsync(
            command, recordedPayload, nowUtc, CancellationToken.None)).Id);

        var elsewhere = command with { ApprovedMailboxId = Guid.NewGuid() };
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PrepareAsync(elsewhere, EnginePayloadHash(elsewhere), nowUtc, CancellationToken.None));
        Assert.Contains("already used for different content", refused.Message, StringComparison.Ordinal);

        var plain = command with { CallerRequestHash = null, OperationKey = "report-without-fingerprint" };
        var first = await store.PrepareAsync(plain, EnginePayloadHash(plain), nowUtc, CancellationToken.None);
        var other = plain with { ApprovedMailboxId = Guid.NewGuid() };
        var second = await store.PrepareAsync(other, EnginePayloadHash(other), nowUtc, CancellationToken.None);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Null(await sends.FindCallerReplayAsync(
            plain.Actor, fixture.CaseId, plain.OperationKey, fingerprint, CancellationToken.None));
    }

    /// <summary>
    /// The Delete case correspondence tick is stored on the send it
    /// was ticked on, its tidy not yet run; an unticked send stores none.
    /// </summary>
    [Fact]
    public async Task ATickedReplyStoresItsCorrespondenceTidyAndAnUntickedOneDoesNot()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var now = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
        var tickedCommand = ReplyCommand(mailboxId, retainedMessageId, "ticked-correspondence-reply") with
        {
            TidiesCaseCorrespondence = true
        };
        var untickedCommand = ReplyCommand(mailboxId, retainedMessageId, "unticked-correspondence-reply");

        var ticked = await store.PrepareAsync(
            tickedCommand, EnginePayloadHash(tickedCommand), now, CancellationToken.None);
        var unticked = await store.PrepareAsync(
            untickedCommand, EnginePayloadHash(untickedCommand), now, CancellationToken.None);

        await using var db = await database.CreateContextAsync();
        var tickedRow = await db.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == ticked.Id);
        Assert.True(tickedRow.TidiesCaseCorrespondence);
        Assert.Null(tickedRow.CorrespondenceMoveState);
        Assert.Equal(0, tickedRow.CorrespondenceMoveAttempts);
        Assert.Null(tickedRow.CorrespondenceMovedAtUtc);
        Assert.Null(tickedRow.CorrespondenceMoveFailureCode);
        var untickedRow = await db.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == unticked.Id);
        Assert.False(untickedRow.TidiesCaseCorrespondence);
        Assert.Equal(0, untickedRow.CorrespondenceMoveAttempts);
    }

    /// <summary>
    /// The tick is part of the send's content: replaying its operation key
    /// with the tick flipped is a different send, and is refused. An unticked
    /// command hashes as it did before the tick existed.
    /// </summary>
    [Fact]
    public async Task ReplayingAnOperationKeyWithTheCorrespondenceTickFlippedConflicts()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var now = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
        var command = ReplyCommand(mailboxId, retainedMessageId, "tick-flipped-reply");
        var ticked = command with { TidiesCaseCorrespondence = true };

        var first = await store.PrepareAsync(command, EnginePayloadHash(command), now, CancellationToken.None);
        var replay = await store.PrepareAsync(command, EnginePayloadHash(command), now, CancellationToken.None);

        Assert.Equal(first.Id, replay.Id);
        Assert.DoesNotContain(
            "tidiesCaseCorrespondence",
            JsonSerializer.Serialize(command, JsonSerializerOptions.Web),
            StringComparison.OrdinalIgnoreCase);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PrepareAsync(ticked, EnginePayloadHash(ticked), now, CancellationToken.None));
        Assert.Contains("already used for different content", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>The payload hash <c>StaffMailSend</c> prepares a command under: its web JSON, SHA-256, hex.</summary>
    private static string EnginePayloadHash(StaffMailSendCommand command) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(command, JsonSerializerOptions.Web))));

    /// <summary>
    /// Operator, 12 October 2026: one retained message may be answered more than
    /// once, so two replies to it prepare two operations.
    /// </summary>
    [Fact]
    public async Task ConcurrentDistinctRepliesToOneRetainedMessageBothPrepare()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var firstCommand = ReplyCommand(mailboxId, retainedMessageId, "reply-one");
        var secondCommand = ReplyCommand(mailboxId, retainedMessageId, "reply-two");
        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempts = new[]
        {
            PrepareAsync(firstScope, firstCommand),
            PrepareAsync(secondScope, secondCommand)
        };
        start.SetResult();
        var operations = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, operations.Select(operation => operation.Id).Distinct().Count());
        Assert.All(operations, operation => Assert.Equal(StaffMailState.Prepared, operation.State));
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM StaffMailSendOperations WHERE MailboxId = '{mailboxId:D}' AND OriginalRetainedMessageId = '{retainedMessageId:D}'"));

        async Task<StaffMailOperation> PrepareAsync(
            AsyncServiceScope scope, StaffMailSendCommand command)
        {
            await start.Task;
            return await scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>()
                .PrepareAsync(command, new string('A', 64), DateTimeOffset.UtcNow,
                    CancellationToken.None);
        }
    }

    [Fact]
    public async Task ConcurrentRepliesToDifferentOriginalsInOneMailboxBothPrepare()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var firstRetainedMessageId = Guid.NewGuid();
        var secondRetainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, firstRetainedMessageId);
        await using (var seedScope = database.CreateAsyncScope())
        {
            var factory = seedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            db.Set<RetainedMailboxMessageEntity>().Add(new()
            {
                Id = secondRetainedMessageId,
                MailboxId = mailboxId,
                MailboxAddress = "mailbox@example.invalid",
                FolderScope = "inbox",
                FolderIdentity = "inbox",
                ImmutableMessageId = "immutable-message-two",
                InternetMessageIdentity = "<message-two@example.invalid>",
                ConversationIdentity = "conversation-two",
                ExternalReceiptToken = $"retained:{secondRetainedMessageId:N}",
                ToAddressesJson = "[]",
                CcAddressesJson = "[]",
                SourceLength = 1,
                SourceSha256 = new string('B', 64),
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                RetainedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var firstCommand = ReplyCommand(mailboxId, firstRetainedMessageId, "first-original");
        var secondCommand = ReplyCommand(
            mailboxId, secondRetainedMessageId, "second-original") with
        {
            OriginalMessage = new(
                secondRetainedMessageId,
                mailboxId,
                "immutable-message-two",
                "<message-two@example.invalid>",
                "conversation-two")
        };
        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempts = new[]
        {
            PrepareAsync(firstScope, firstCommand),
            PrepareAsync(secondScope, secondCommand)
        };
        start.SetResult();
        var operations = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, operations.Select(operation => operation.Id).Distinct().Count());
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM StaffMailSendOperations WHERE MailboxId = '{mailboxId:D}'"));

        async Task<StaffMailOperation> PrepareAsync(
            AsyncServiceScope scope, StaffMailSendCommand command)
        {
            await start.Task;
            return await scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>()
                .PrepareAsync(command, new string('A', 64), DateTimeOffset.UtcNow,
                    CancellationToken.None);
        }
    }

    [Fact]
    public async Task ConcurrentDifferentActorRepliesEachDraftAndSend()
    {
        var transport = new RecordingStaffMailTransport();
        var mailboxId = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync(services =>
        {
            services.AddSingleton<IApprovedStaffSendMailboxQueries>(
                new ApprovedMailboxQueries(mailboxId));
            services.AddSingleton<IReadLogicalDocumentVersion, UnusedLogicalDocumentReader>();
            services.AddSingleton<IStaffMailTransport>(transport);
            services.AddScoped<StaffMailSend>();
        });
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var firstActor = await SeedStaffAsync(database, "mail.concurrent.one");
        var secondActor = await SeedStaffAsync(database, "mail.concurrent.two");
        var firstCommand = ReplyCommand(firstActor, mailboxId, retainedMessageId, "reply-one");
        var secondCommand = ReplyCommand(secondActor, mailboxId, retainedMessageId, "reply-two");
        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempts = new[]
        {
            SendAsync(firstScope, firstCommand),
            SendAsync(secondScope, secondCommand)
        };
        start.SetResult();
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(results, result => Assert.Null(result.Error));
        Assert.Equal(2, results.Select(result => result.Operation!.Id).Distinct().Count());
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM StaffMailSendOperations WHERE OriginalRetainedMessageId = '{retainedMessageId:D}'"));
        Assert.Equal(2, transport.CreateDraftCount);
        Assert.Equal(2, transport.SendDraftCount);

        async Task<(StaffMailOperation? Operation, Exception? Error)> SendAsync(
            AsyncServiceScope scope, StaffMailSendCommand command)
        {
            await start.Task;
            try
            {
                return (await scope.ServiceProvider.GetRequiredService<StaffMailSend>()
                    .SendAsync(command, CancellationToken.None), null);
            }
            catch (InvalidOperationException exception)
            {
                return (null, exception);
            }
        }
    }

    /// <summary>
    /// A reply composed on an AI draft completes its Query response job once
    /// the provider accepts the send, under a key derived from the
    /// send's so a replayed send confirms nothing twice and reports no
    /// refusal. A refused send leaves the job Draft ready, and a job that is
    /// not this message's draft is left as it is.
    /// </summary>
    [Theory]
    [InlineData(false, false, AiJobState.Completed)]
    [InlineData(true, false, AiJobState.DraftReady)]
    [InlineData(false, true, AiJobState.DraftReady)]
    public async Task AReplyComposedOnAnAiDraftCompletesItsJobOnlyWhenTheProviderAcceptsTheSend(
        bool rejected, bool otherMessage, AiJobState expected)
    {
        var transport = new RecordingStaffMailTransport { RejectSendWith = rejected ? "graph_rejected_403" : null };
        var mailboxId = Guid.NewGuid();
        await using var database = await CreateDatabaseAsync(services =>
        {
            services.AddSingleton<IApprovedStaffSendMailboxQueries>(
                new ApprovedMailboxQueries(mailboxId));
            services.AddSingleton<IReadLogicalDocumentVersion, UnusedLogicalDocumentReader>();
            services.AddSingleton<IStaffMailTransport>(transport);
            services.AddScoped<StaffMailSend>();
        });
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var actor = await SeedStaffAsync(database, "mail.ai.draft");
        var caseId = Guid.NewGuid();
        var job = await SeedDraftReplyJobAsync(
            database, caseId, otherMessage ? Guid.NewGuid() : retainedMessageId, actor);
        var command = ReplyCommand(actor, mailboxId, retainedMessageId, "ai-draft-reply") with
        {
            ContextId = caseId,
            AiJobId = job.JobId
        };
        await using var scope = database.CreateAsyncScope();
        var send = scope.ServiceProvider.GetRequiredService<StaffMailSend>();

        var operation = await send.SendAsync(command, CancellationToken.None);
        var replay = await send.SendAsync(command, CancellationToken.None);

        Assert.Equal(rejected ? StaffMailState.Failed : StaffMailState.Submitted, operation.State);
        Assert.Equal(operation.Id, replay.Id);
        // The replay reads back the send's own confirmation, which is no refusal.
        Assert.Null(operation.AiJobRefusal);
        Assert.Null(replay.AiJobRefusal);
        var persisted = await scope.ServiceProvider.GetRequiredService<IAiJobStore>()
            .GetAsync(job.JobId, CancellationToken.None);
        Assert.Equal(expected, persisted!.State);
        Assert.Equal(expected == AiJobState.Completed ? job.Version + 1 : job.Version, persisted.Version);
    }

    /// <summary>
    /// A Draft ready Query response job for <paramref name="retainedMessageId"/>
    /// on <paramref name="caseId"/>, written as the Automation Actor writes one.
    /// </summary>
    private static async Task<AiJobRecord> SeedDraftReplyJobAsync(
        LocalDbTestDatabase database, Guid caseId, Guid retainedMessageId, ActionActor starter)
    {
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
        // The lease is read against the container's clock, whatever it is set to.
        var now = (scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var client = ActionActor.Automation("draft-client");
        var queued = await store.CreateAsync(
            new NewAiJob(
                AiJobKind.QueryResponse, AiJobSubjectKind.Case, caseId, "QRY260001",
                retainedMessageId.ToString("D"), null, null, starter,
                $"query-response:{Guid.NewGuid():N}", AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var taken = await store.TransitionAsync(
            new AiJobTransition(
                queued.JobId, queued.Version, AiJobState.Taken, client, $"mcp:{Guid.NewGuid():N}",
                LeaseExpiresAtUtc: now + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        return await store.TransitionAsync(
            new AiJobTransition(
                taken.JobId, taken.Version, AiJobState.DraftReady, client, $"mcp:{Guid.NewGuid():N}",
                Result: new AiJobResult(
                    AiJobResultKind.DraftReply, retainedMessageId.ToString("D"),
                    "Dear Ms Patel, thank you for your e-mail.")),
            CancellationToken.None);
    }

    [Theory]
    [InlineData(StaffMailState.Sent)]
    [InlineData(StaffMailState.Failed)]
    [InlineData(StaffMailState.Cancelled)]
    public async Task TerminalReplyAllowsANewOperation(StaffMailState terminalState)
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var firstCommand = ReplyCommand(mailboxId, retainedMessageId, "first-reply");
        var operation = await store.PrepareAsync(
            firstCommand, new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
        operation = await MoveToTerminalAsync(store, firstCommand.Actor.SubjectId, operation, terminalState);

        var next = await store.PrepareAsync(
            ReplyCommand(mailboxId, retainedMessageId, "next-reply"),
            new string('B', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.NotEqual(operation.Id, next.Id);
        Assert.Equal(StaffMailState.Prepared, next.State);
    }

    [Fact]
    public async Task LatestOriginalQueryReturnsNewestOwnedOperationOnly()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var firstCommand = ReplyCommand(actor, mailboxId, retainedMessageId, "first-reply");
        var first = await store.PrepareAsync(
            firstCommand, new string('A', 64),
            new DateTimeOffset(2026, 9, 6, 10, 2, 0, TimeSpan.Zero), CancellationToken.None);
        _ = await MoveToTerminalAsync(store, actor.SubjectId, first, StaffMailState.Failed);
        var secondCommand = ReplyCommand(actor, mailboxId, retainedMessageId, "second-reply");
        var second = await store.PrepareAsync(
            secondCommand,
            new string('B', 64),
            new DateTimeOffset(2026, 9, 6, 10, 1, 0, TimeSpan.Zero), CancellationToken.None);

        var latest = await store.GetLatestForOriginalAsync(
            actor.SubjectId, retainedMessageId, CancellationToken.None);
        var otherActor = await store.GetLatestForOriginalAsync(
            Guid.NewGuid().ToString("D"), retainedMessageId, CancellationToken.None);

        Assert.NotNull(latest);
        Assert.Equal(second.Id, latest.Id);
        Assert.Equal(StaffMailState.Prepared, latest.State);
        AssertOperationContext(latest, secondCommand);
        Assert.Null(otherActor);
    }

    /// <summary>
    /// A message's latest operation is its newest send: an Unknown
    /// send with nothing after it reads Unknown, a later send that reached
    /// Sent reads Sent, and a send still under way comes first as before,
    /// even when it is the older.
    /// </summary>
    [Fact]
    public async Task AnUnknownSendGivesWayToANewerSendButNotToOneStillUnderWay()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var unknown = await store.PrepareAsync(
            ReplyCommand(actor, mailboxId, retainedMessageId, "unknown-reply"), new string('A', 64),
            new DateTimeOffset(2026, 11, 17, 10, 0, 0, TimeSpan.Zero), CancellationToken.None);
        unknown = await store.TransitionAsync(
            actor.SubjectId, unknown.Id, unknown.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft,
            null, null, null, null, CancellationToken.None);
        unknown = await store.TransitionAsync(
            actor.SubjectId, unknown.Id, unknown.Version,
            StaffMailState.Unknown, StaffMailAttemptStage.CreateDraft,
            null, null, null, "provider_outcome_unknown", CancellationToken.None);
        var alone = await store.GetLatestForOriginalAsync(
            actor.SubjectId, retainedMessageId, CancellationToken.None);
        Assert.Equal(unknown.Id, alone!.Id);
        Assert.Equal(StaffMailState.Unknown, alone.State);

        var sent = await store.PrepareAsync(
            ReplyCommand(actor, mailboxId, retainedMessageId, "sent-reply"), new string('B', 64),
            new DateTimeOffset(2026, 11, 17, 10, 5, 0, TimeSpan.Zero), CancellationToken.None);
        sent = await MoveToTerminalAsync(store, actor.SubjectId, sent, StaffMailState.Sent);
        var newer = await store.GetLatestForOriginalAsync(
            actor.SubjectId, retainedMessageId, CancellationToken.None);
        Assert.Equal(sent.Id, newer!.Id);
        Assert.Equal(StaffMailState.Sent, newer.State);

        var underWay = await store.PrepareAsync(
            ReplyCommand(actor, mailboxId, retainedMessageId, "submitted-reply"), new string('C', 64),
            new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero), CancellationToken.None);
        underWay = await store.TransitionAsync(
            actor.SubjectId, underWay.Id, underWay.Version, StaffMailState.DraftCreating,
            StaffMailAttemptStage.CreateDraft, null, null, null, null, CancellationToken.None);
        underWay = await store.TransitionAsync(
            actor.SubjectId, underWay.Id, underWay.Version, StaffMailState.DraftReady,
            StaffMailAttemptStage.Attach, "draft-id", null, null, null, CancellationToken.None);
        underWay = await store.TransitionAsync(
            actor.SubjectId, underWay.Id, underWay.Version, StaffMailState.Sending,
            StaffMailAttemptStage.Send, "draft-id", null, null, null, CancellationToken.None);
        underWay = await store.TransitionAsync(
            actor.SubjectId, underWay.Id, underWay.Version, StaffMailState.Submitted,
            StaffMailAttemptStage.ObserveSent, "draft-id", DateTimeOffset.UtcNow, null, null,
            CancellationToken.None);
        var first = await store.GetLatestForOriginalAsync(
            actor.SubjectId, retainedMessageId, CancellationToken.None);
        Assert.Equal(underWay.Id, first!.Id);
        Assert.Equal(StaffMailState.Submitted, first.State);
    }

    [Fact]
    public async Task ASecondReplyIsAcceptedWhileTheFirstIsUnresolved()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var firstCommand = ReplyCommand(mailboxId, retainedMessageId, "uncertain-reply");
        var operation = await store.PrepareAsync(
            firstCommand, new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
        operation = await store.TransitionAsync(
            firstCommand.Actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft,
            null, null, null, null, CancellationToken.None);
        _ = await store.TransitionAsync(
            firstCommand.Actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Unknown, StaffMailAttemptStage.CreateDraft,
            null, null, null, "provider outcome unknown", CancellationToken.None);

        var next = await store.PrepareAsync(
            ReplyCommand(mailboxId, retainedMessageId, "second-reply"),
            new string('B', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.NotEqual(operation.Id, next.Id);
        Assert.Equal(StaffMailState.Prepared, next.State);
    }

    /// <summary>
    /// A report send is never held up by another unfinished operation on the
    /// instruction it answers (operator, 6 October 2026).
    /// </summary>
    [Fact]
    public async Task AReportSendIsNotHeldUpByAnUnfinishedReplyToTheSameMessage()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(database, mailboxId, retainedMessageId, false, false);
        var generation = await SeedReportGenerationAsync(database, fixture.CaseId, DateTimeOffset.UtcNow);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var reply = await store.PrepareAsync(
            ReplyCommand(mailboxId, retainedMessageId, "unfinished-reply"),
            new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        var report = await store.PrepareAsync(
            ReportReplyCommand(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), mailboxId, retainedMessageId, "report-send") with { ContextId = generation.GenerationId },
            new string('B', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(StaffMailState.Prepared, reply.State);
        Assert.NotEqual(reply.Id, report.Id);
        Assert.Equal(StaffMailPurpose.CaseReport, report.Purpose);
        Assert.Equal(retainedMessageId, report.OriginalRetainedMessageId);
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM StaffMailSendOperations WHERE OriginalRetainedMessageId = '{retainedMessageId:D}'"));
    }

    /// <summary>
    /// An unfinished report send never holds up a reply to the instruction
    /// it answers.
    /// </summary>
    [Fact]
    public async Task AnUnfinishedReportSendDoesNotHoldUpAReply()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(database, mailboxId, retainedMessageId, false, false);
        var generation = await SeedReportGenerationAsync(database, fixture.CaseId, DateTimeOffset.UtcNow);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var report = await store.PrepareAsync(
            ReportReplyCommand(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), mailboxId, retainedMessageId, "report-send") with { ContextId = generation.GenerationId },
            new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        var reply = await store.PrepareAsync(
            ReplyCommand(mailboxId, retainedMessageId, "first-reply"),
            new string('B', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(StaffMailState.Prepared, report.State);
        Assert.Equal(StaffMailState.Prepared, reply.State);
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM StaffMailSendOperations WHERE OriginalRetainedMessageId = '{retainedMessageId:D}'"));
    }

    /// <summary>
    /// The message page's latest operation is its own correspondence: a
    /// report reply to the same message is the Case's send and is never
    /// returned, even when it is the newer and the unfinished one.
    /// </summary>
    [Fact]
    public async Task TheLatestOperationForAMessageIsNeverAReportSend()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(database, mailboxId, retainedMessageId, false, false);
        var generation = await SeedReportGenerationAsync(database, fixture.CaseId, DateTimeOffset.UtcNow);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var reply = await store.PrepareAsync(
            ReplyCommand(actor, mailboxId, retainedMessageId, "earlier-reply"),
            new string('A', 64),
            new DateTimeOffset(2026, 10, 6, 10, 0, 0, TimeSpan.Zero), CancellationToken.None);
        reply = await MoveToTerminalAsync(store, actor.SubjectId, reply, StaffMailState.Failed);
        _ = await store.PrepareAsync(
            ReportReplyCommand(actor, mailboxId, retainedMessageId, "later-report") with { ContextId = generation.GenerationId },
            new string('B', 64),
            new DateTimeOffset(2026, 10, 6, 11, 0, 0, TimeSpan.Zero), CancellationToken.None);
        var reportOnly = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        _ = await store.PrepareAsync(
            ReportReplyCommand(reportOnly, mailboxId, retainedMessageId, "report-only") with { ContextId = generation.GenerationId },
            new string('C', 64),
            new DateTimeOffset(2026, 10, 6, 11, 0, 0, TimeSpan.Zero), CancellationToken.None);

        var latest = await store.GetLatestForOriginalAsync(
            actor.SubjectId, retainedMessageId, CancellationToken.None);

        Assert.NotNull(latest);
        Assert.Equal(reply.Id, latest.Id);
        Assert.Equal(StaffMailPurpose.GeneralCorrespondence, latest.Purpose);
        Assert.Null(await store.GetLatestForOriginalAsync(
            reportOnly.SubjectId, retainedMessageId, CancellationToken.None));
    }

    [Fact]
    public async Task SubmittedOperationIsAvailableAfterAStoreRestartForReadOnlyReconciliation()
    {
        await using var database = await CreateDatabaseAsync();
        var command = Command();
        Guid operationId;
        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
            var operation = await store.PrepareAsync(
                command, new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
            AssertOperationContext(operation, command);
            operation = await store.TransitionAsync(command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null,
                CancellationToken.None);
            operation = await store.TransitionAsync(command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft-id", null, null, null,
                CancellationToken.None);
            operation = await store.TransitionAsync(command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.Sending, StaffMailAttemptStage.Send, "draft-id", null, null, null,
                CancellationToken.None);
            operation = await store.TransitionAsync(command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, "draft-id",
                DateTimeOffset.UtcNow, null, null, CancellationToken.None);
            operationId = operation.Id;
        }

        var historyCount = await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'StaffMailSend' AND AggregateId = '{operationId:D}'");
        Assert.Equal(5, historyCount);

        await using var restarted = database.CreateAsyncScope();
        var candidate = await restarted.ServiceProvider.GetRequiredService<IStaffMailSendStore>()
            .GetExecutionAsync(command.Actor.SubjectId, operationId, CancellationToken.None);

        Assert.NotNull(candidate);
        Assert.Equal(operationId, candidate!.Operation.Id);
        Assert.Equal("draft-id", candidate.DraftImmutableId);
        AssertOperationContext(candidate.Operation, command);
    }

    /// <summary>
    /// docs/product/case-workspace.md Notes, docs/product/reports-and-sending.md: a general correspondence send, once its Sent item
    /// is observed, leaves one Notes line on its Case (the staff sender, the
    /// provider's sent time, the subject, at the Case's current version), and
    /// the Case's Correspondence lists the retained Sent item as Sent. A
    /// replayed observation writes nothing more.
    /// </summary>
    [Fact]
    public async Task AnObservedCorrespondenceSendIsNotedOnTheCaseAndListedAsSentCorrespondence()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        // The fixture's receipt stays unassociated: only the Sent item is
        // this Case's correspondence here.
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: false, isAssociated: false);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = ReplyCommand(mailboxId, retainedMessageId, "noted-correspondence") with
        {
            ContextId = fixture.CaseId,
            ExpectedContextVersion = fixture.WorkflowVersion,
            Subject = "Following up on your claim"
        };
        var operation = await MoveToSubmittedAsync(
            store, command, new DateTimeOffset(2026, 10, 5, 7, 8, 0, TimeSpan.Zero));
        var sentAtUtc = new DateTimeOffset(2026, 10, 5, 7, 8, 59, TimeSpan.Zero);
        var observer = ActionActor.SystemWorker("sent-evidence-poll");

        await store.TransitionObservedSentAsync(
            observer, operation.Id, operation.Version, "observed-sent-item",
            sentAtUtc, sentAtUtc.AddMinutes(1), CancellationToken.None);
        await store.TransitionObservedSentAsync(
            observer, operation.Id, operation.Version, "observed-sent-item",
            sentAtUtc, sentAtUtc.AddMinutes(1), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IRetainedMailboxMessageStore>().RetainAsync(
            new RetainedMailboxMessage(
                mailboxId,
                "mailbox@example.invalid",
                "observed-sent-item",
                "sent:observed-sent-item",
                sentAtUtc,
                1024,
                new string('B', 64),
                new(
                    "sent-items",
                    "conversation",
                    $"<{StaffMailCorrelationHeaders.MessageId(operation.Id)}>",
                    [],
                    "mailbox@example.invalid",
                    null,
                    ["recipient@example.invalid"],
                    [],
                    [],
                    "Following up on your claim",
                    "Body",
                    [],
                    IsRead: true),
                sentAtUtc.AddMinutes(1),
                MailFolderScope.Sent),
            CancellationToken.None);

        await using var verify = database.CreateAsyncScope();
        var factory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var noted = Assert.Single(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "correspondence_sent")
            .ToListAsync());
        Assert.Equal("Following up on your claim", noted.Reason);
        Assert.Equal(command.Actor.SubjectId, noted.ActorSubjectId);
        Assert.Equal(nameof(ActorKind.Staff), noted.ActorKind);
        Assert.Equal(sentAtUtc, noted.OccurredAtUtc);
        Assert.Equal(noted.BeforeVersion, noted.AfterVersion);
        Assert.Contains(operation.Id.ToString("D"), noted.ResultJson, StringComparison.OrdinalIgnoreCase);

        var files = await verify.ServiceProvider.GetRequiredService<Pegasus.Core.Cases.ICaseQueryStore>()
            .GetFilesSectionAsync(fixture.CaseId, includeDocuments: false, frame: null, CancellationToken.None);
        Assert.NotNull(files);
        var sentRow = Assert.Single(files!.CorrespondenceEmails, item => item.IsSent);
        Assert.Equal("Following up on your claim", sentRow.Subject);
        Assert.Equal(sentAtUtc, sentRow.ReceivedAtUtc);
        Assert.Equal("mailbox@example.invalid", sentRow.SenderAddress);
        Assert.Null(sentRow.Classification);
    }

    /// <summary>
    /// The Automation Actor sends as staff do: its send
    /// records the Automation Actor as sender on the operation row, on every
    /// history row of the send (with no staff roles) and on the Case's Notes
    /// line once the Sent item is observed. Nothing reads it back as staff.
    /// </summary>
    [Fact]
    public async Task AnAutomationSendRecordsTheAutomationActorOnItsOperationHistoryAndNote()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: false, isAssociated: false);
        var automation = ActionActor.Automation("pegasus-automation");
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = ReplyCommand(automation, mailboxId, retainedMessageId, "mcp:automation-reply") with
        {
            ContextId = fixture.CaseId,
            ExpectedContextVersion = fixture.WorkflowVersion,
            Subject = "Automation follow-up"
        };
        var operation = await MoveToSubmittedAsync(
            store, command, new DateTimeOffset(2026, 10, 7, 9, 0, 0, TimeSpan.Zero));
        var sentAtUtc = new DateTimeOffset(2026, 10, 7, 9, 1, 0, TimeSpan.Zero);
        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"), operation.Id, operation.Version,
            "automation-sent-item", sentAtUtc, sentAtUtc.AddMinutes(1), CancellationToken.None);

        await using var verify = database.CreateAsyncScope();
        var factory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id);
        Assert.Equal(ActorKind.Automation, row.ActorKind);
        Assert.Equal("pegasus-automation", row.ActorSubjectId);
        Assert.Equal(nameof(ActorKind.Automation), await database.ScalarAsync<string>(
            $"SELECT ActorKind FROM StaffMailSendOperations WHERE Id = '{operation.Id:D}'"));

        var senderHistory = await db.ActionHistory
            .Where(item => item.AggregateType == "StaffMailSend"
                && item.AggregateId == operation.Id.ToString("D")
                && item.EventKind != "staff-mail-sent-observed")
            .ToListAsync();
        Assert.Equal(
            ["staff-mail-draftcreating", "staff-mail-draftready", "staff-mail-prepared", "staff-mail-sending", "staff-mail-submitted"],
            senderHistory.Select(item => item.EventKind).Order(StringComparer.Ordinal).ToArray());
        Assert.All(senderHistory, item =>
        {
            Assert.Equal(nameof(ActorKind.Automation), item.ActorKind);
            Assert.Equal("pegasus-automation", item.ActorSubjectId);
            Assert.Equal("[]", item.ActorRolesJson);
        });

        var noted = Assert.Single(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "correspondence_sent")
            .ToListAsync());
        Assert.Equal(nameof(ActorKind.Automation), noted.ActorKind);
        Assert.Equal("pegasus-automation", noted.ActorSubjectId);
        Assert.Equal("Automation follow-up", noted.Reason);
    }

    /// <summary>Every send recorded before the Automation Actor could send was a staff send.</summary>
    [Fact]
    public async Task AStaffSendRecordsTheStaffActorKind()
    {
        await using var database = await CreateDatabaseAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var operation = await store.PrepareAsync(
            Command(), new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(nameof(ActorKind.Staff), await database.ScalarAsync<string>(
            $"SELECT ActorKind FROM StaffMailSendOperations WHERE Id = '{operation.Id:D}'"));
    }

    /// <summary>
    /// A reply ticked Mark query done marks only the replied message's open
    /// query done when its Sent item is observed (operator, 27 October 2026).
    /// A query opened on the Case after the reply was submitted stays open.
    /// The resolution is the Case's own event, keyed to the send; replaying
    /// the observation writes nothing more.
    /// </summary>
    [Fact]
    public async Task AFlaggedReplyMarksOnlyTheRepliedMessagesQueryDone()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: true, isAssociated: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = ReplyCommand(mailboxId, retainedMessageId, "resolve-query-reply") with
        {
            ContextId = fixture.CaseId,
            ExpectedContextVersion = fixture.WorkflowVersion,
            MarksQueryDone = true
        };
        var operation = await MoveToSubmittedAsync(
            store, command, new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        // Logged after the reply was submitted, before its Sent item is seen.
        await SeedOpenStaffQueryAsync(factory, fixture.CaseId);
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);
        var observer = ActionActor.SystemWorker("sent-evidence-poll");

        await store.TransitionObservedSentAsync(
            observer, operation.Id, operation.Version, "confirmed-sent-item",
            observedAtUtc.AddMinutes(-1), observedAtUtc, CancellationToken.None);
        await store.TransitionObservedSentAsync(
            observer, operation.Id, operation.Version, "confirmed-sent-item",
            observedAtUtc.AddMinutes(-1), observedAtUtc, CancellationToken.None);

        await using var db = await factory.CreateDbContextAsync();
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), workflow.State);
        Assert.True(workflow.HasOpenQuery);
        Assert.Null(workflow.ClosureOutcome);
        Assert.Equal(fixture.WorkflowVersion + 1, workflow.Version);
        var queries = await db.CaseQueries.Where(item => item.CaseId == fixture.CaseId).ToListAsync();
        Assert.Equal(
            [nameof(CaseQuerySource.Mail), nameof(CaseQuerySource.Staff)],
            queries.Select(item => item.Source).Order(StringComparer.Ordinal).ToArray());
        var mail = queries.Single(item => item.Source == nameof(CaseQuerySource.Mail));
        Assert.Equal(nameof(CaseQueryClosure.Resolved), mail.ClosedAs);
        Assert.Equal(observedAtUtc, mail.ClosedAtUtc);
        Assert.Equal(nameof(ActorKind.Staff), mail.ClosedByKind);
        Assert.Equal(command.Actor.SubjectId, mail.ClosedBySubjectId);
        Assert.Equal(operation.Id, mail.ResolvedByMailOperationId);
        Assert.Null(queries.Single(item => item.Source == nameof(CaseQuerySource.Staff)).ClosedAtUtc);
        var resolution = Assert.Single(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "case_query_resolved")
            .ToListAsync());
        Assert.Equal($"query-reply:{operation.Id:N}", resolution.OperationKey);
        Assert.Equal(command.Actor.SubjectId, resolution.ActorSubjectId);
        Assert.Equal(fixture.WorkflowVersion, resolution.BeforeVersion);
        Assert.Equal(workflow.Version, resolution.AfterVersion);
        Assert.Single(await db.ActionHistory
            .Where(item => item.AggregateType == "case"
                && item.AggregateId == fixture.CaseId.ToString("D")
                && item.EventKind == "case_query_resolved")
            .ToListAsync());
        var sent = await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id);
        Assert.True(sent.ResolvesCaseQueries);
        Assert.Equal(StaffMailState.Sent, sent.State);
        Assert.Equal("confirmed-sent-item", sent.ObservedSentImmutableMessageId);
    }

    /// <summary>A reply without the tick resolves nothing, before or after its Sent item is seen.</summary>
    [Fact]
    public async Task AnUnflaggedReplyLeavesTheOpenQueryOpen()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: true, isAssociated: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = ReplyCommand(mailboxId, retainedMessageId, "unflagged-query-reply") with
        {
            ContextId = fixture.CaseId,
            ExpectedContextVersion = fixture.WorkflowVersion
        };
        var operation = await MoveToSubmittedAsync(
            store, command, new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);

        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"), operation.Id, operation.Version,
            "confirmed-unflagged-sent-item", observedAtUtc.AddMinutes(-1), observedAtUtc,
            CancellationToken.None);

        await using var db = await factory.CreateDbContextAsync();
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), workflow.State);
        Assert.True(workflow.HasOpenQuery);
        Assert.Equal(fixture.WorkflowVersion, workflow.Version);
        var query = Assert.Single(await db.CaseQueries.Where(item => item.CaseId == fixture.CaseId).ToListAsync());
        Assert.Null(query.ClosedAtUtc);
        Assert.Empty(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "case_query_resolved")
            .ToListAsync());
        Assert.False((await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id))
            .ResolvesCaseQueries);
    }

    /// <summary>A flagged reply on a Case with nothing open reaches Sent and changes nothing on the Case.</summary>
    [Fact]
    public async Task AFlaggedReplyWithNothingOpenLeavesTheCaseUnchanged()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: false, isAssociated: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = ReplyCommand(mailboxId, retainedMessageId, "flagged-nothing-open") with
        {
            ContextId = fixture.CaseId,
            ExpectedContextVersion = fixture.WorkflowVersion,
            MarksQueryDone = true
        };
        var operation = await MoveToSubmittedAsync(
            store, command, new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);

        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"), operation.Id, operation.Version,
            "confirmed-nothing-open", observedAtUtc.AddMinutes(-1), observedAtUtc,
            CancellationToken.None);

        await using var db = await factory.CreateDbContextAsync();
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), workflow.State);
        Assert.False(workflow.HasOpenQuery);
        Assert.Equal(fixture.WorkflowVersion, workflow.Version);
        Assert.Empty(await db.CaseQueries.Where(item => item.CaseId == fixture.CaseId).ToListAsync());
        Assert.Empty(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "case_query_resolved")
            .ToListAsync());
        Assert.Equal(StaffMailState.Sent,
            (await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id)).State);
    }

    /// <summary>
    /// A received message whose classification opens a query, linked by staff,
    /// opens one only on a Report sent Case (operator, 27 October 2026); on a
    /// Case still with the Engineer it is plain correspondence. The query is
    /// the criteria's, recorded as the query-criteria worker, not the linker.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, false)]
    public async Task AReceivedPostReportMessageLinkedToTheCaseRaisesAQueryOnlyOnceTheReportIsSent(
        CaseLifecycleState state, bool raises)
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: true, isAssociated: false, state);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var workflowStore = new EfCaseWorkflowStore(factory, TimeProvider.System);
        var lease = await workflowStore.ClaimAsync(
            new(fixture.CaseId, fixture.WorkflowVersion, actor, "claim-received-query"),
            CancellationToken.None);
        var mutationStore = new EfIntakeMutationStore(factory);
        var receipt = await mutationStore.GetAsync(fixture.ReceiptId, null, CancellationToken.None);
        Assert.NotNull(receipt);

        await mutationStore.LinkAsync(
            new(
                fixture.ReceiptId,
                fixture.CaseId,
                receipt!.IntakeVersion,
                fixture.WorkflowVersion,
                lease.Token,
                actor,
                "link-received-query",
                null),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        await using var verify = await factory.CreateDbContextAsync();
        var persisted = await verify.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(state.ToString(), persisted.State);
        Assert.Equal(raises, persisted.HasOpenQuery);
        Assert.Equal(fixture.WorkflowVersion + 1, persisted.Version);
        var queries = await verify.CaseQueries.Where(item => item.CaseId == fixture.CaseId).ToListAsync();
        Assert.Equal(raises ? 1 : 0, await verify.CaseWorkflowEvents.CountAsync(item =>
            item.CaseId == fixture.CaseId && item.EventType == "case_query_received"));
        if (!raises)
        {
            Assert.Empty(queries);
            Assert.Equal(1, await verify.CaseWorkflowEvents.CountAsync(item =>
                item.CaseId == fixture.CaseId && item.EventType == "intake_case_linked"));
            return;
        }
        var query = Assert.Single(queries);
        Assert.Equal(nameof(CaseQuerySource.Mail), query.Source);
        Assert.Equal(fixture.ReceiptId, query.IntakeReceiptId);
        Assert.Null(query.ClosedAtUtc);
        Assert.Equal(nameof(ActorKind.SystemWorker), query.RaisedByKind);
        Assert.Equal(CaseQueryLedger.QueryCriteriaActor, query.RaisedBySubjectId);
        Assert.Equal("link-received-query", query.RaisedOperationKey);
        Assert.Single(await verify.ActionHistory
            .Where(item => item.AggregateType == "case"
                && item.AggregateId == fixture.CaseId.ToString("D")
                && item.EventKind == "case_query_received")
            .ToListAsync());
    }

    [Fact]
    public async Task UnlinkingTheOnlyPostReportMessageWithdrawsItsQuery()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        // The fixture's Report sent Case holds this linked message's open query.
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: true, isAssociated: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var workflowStore = new EfCaseWorkflowStore(factory, TimeProvider.System);
        var lease = await workflowStore.ClaimAsync(
            new(fixture.CaseId, fixture.WorkflowVersion, actor, "claim-unlink-query"),
            CancellationToken.None);
        var mutationStore = new EfIntakeMutationStore(factory);
        var receipt = await mutationStore.GetAsync(fixture.ReceiptId, null, CancellationToken.None);
        Assert.NotNull(receipt);

        await mutationStore.ReverseLinkAsync(
            new(
                fixture.ReceiptId,
                fixture.CaseId,
                receipt!.IntakeVersion,
                fixture.WorkflowVersion,
                lease.Token,
                actor,
                "unlink-received-query",
                "This message is not a query on this Case."),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        await using var verify = await factory.CreateDbContextAsync();
        var persisted = await verify.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), persisted.State);
        Assert.False(persisted.HasOpenQuery);
        Assert.Null(persisted.ClosureOutcome);
        Assert.Equal(fixture.WorkflowVersion + 1, persisted.Version);
        var query = Assert.Single(await verify.CaseQueries.Where(item => item.CaseId == fixture.CaseId).ToListAsync());
        Assert.Equal(nameof(CaseQueryClosure.Withdrawn), query.ClosedAs);
        Assert.NotNull(query.ClosedAtUtc);
        Assert.Equal(nameof(ActorKind.Staff), query.ClosedByKind);
        Assert.Equal(actor.SubjectId, query.ClosedBySubjectId);
        Assert.Null(query.ResolvedByMailOperationId);
        var withdrawn = Assert.Single(await verify.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "case_query_withdrawn")
            .ToListAsync());
        Assert.Equal(fixture.WorkflowVersion, withdrawn.BeforeVersion);
        Assert.Equal(persisted.Version, withdrawn.AfterVersion);
        Assert.Single(await verify.ActionHistory
            .Where(item => item.AggregateType == "case"
                && item.AggregateId == fixture.CaseId.ToString("D")
                && item.EventKind == "case_query_withdrawn")
            .ToListAsync());
    }

    [Fact]
    public async Task UnlinkingOnePostReportMessageKeepsTheCaseMarkedWhileAnotherQueryIsOpen()
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: true, isAssociated: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var secondReceiptId = await SeedSecondLinkedPostReportReceiptAsync(factory, fixture.CaseId);

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var workflowStore = new EfCaseWorkflowStore(factory, TimeProvider.System);
        var lease = await workflowStore.ClaimAsync(
            new(fixture.CaseId, fixture.WorkflowVersion, actor, "claim-unlink-one-query"),
            CancellationToken.None);
        var mutationStore = new EfIntakeMutationStore(factory);
        var receipt = await mutationStore.GetAsync(fixture.ReceiptId, null, CancellationToken.None);

        await mutationStore.ReverseLinkAsync(
            new(
                fixture.ReceiptId,
                fixture.CaseId,
                receipt!.IntakeVersion,
                fixture.WorkflowVersion,
                lease.Token,
                actor,
                "unlink-one-received-query",
                "Not this one."),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        await using var verify = await factory.CreateDbContextAsync();
        var persisted = await verify.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), persisted.State);
        Assert.True(persisted.HasOpenQuery);
        var queries = await verify.CaseQueries.Where(item => item.CaseId == fixture.CaseId).ToListAsync();
        Assert.Equal(
            nameof(CaseQueryClosure.Withdrawn),
            Assert.Single(queries, item => item.IntakeReceiptId == fixture.ReceiptId).ClosedAs);
        Assert.Null(Assert.Single(queries, item => item.IntakeReceiptId == secondReceiptId).ClosedAtUtc);
        Assert.Single(await verify.CaseWorkflowEvents
            .Where(item => item.CaseId == fixture.CaseId && item.EventType == "case_query_withdrawn")
            .ToListAsync());
    }

    /// <summary>
    /// A correction names the linked Case and leaves its queries alone
    /// (operator, 27 October 2026): the workflow version does not move, and an
    /// open query stays open whatever the message becomes.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.ReportSent, false)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, false)]
    public async Task ACorrectionNeverOpensOrWithdrawsTheLinkedCasesQuery(
        CaseLifecycleState state,
        bool startsWithOpenQuery)
    {
        await using var database = await CreateDatabaseAsync();
        var mailboxId = Guid.NewGuid();
        var retainedMessageId = Guid.NewGuid();
        await SeedRetainedMessageAsync(database, mailboxId, retainedMessageId);
        var fixture = await SeedReportSentCaseAsync(
            database, mailboxId, retainedMessageId, isQueryReceipt: startsWithOpenQuery, isAssociated: true, state);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = scope.ServiceProvider.GetRequiredService<IRetainedMailClassificationStore>();
        var current = (await store.GetClassificationAsync(retainedMessageId, CancellationToken.None))!;
        var after = MailClassificationResult.Classified(
            MailCategory.Cancellation,
            current.Current.Predicates,
            "Corrected by staff.",
            current.Current.PolicyKey,
            current.Current.PolicyVersion);

        var result = await store.AppendCorrectionAsync(
            retainedMessageId, current.Version, current.Current, after,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "Corrected by staff.",
            DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(fixture.CaseId, result.LinkedCaseId);
        await using var verify = await factory.CreateDbContextAsync();
        var persisted = await verify.CaseWorkflows.SingleAsync(item => item.CaseId == fixture.CaseId);
        Assert.Equal(state.ToString(), persisted.State);
        Assert.Equal(fixture.WorkflowVersion, persisted.Version);
        var openQuery = await verify.CaseQueries.AnyAsync(item =>
            item.CaseId == fixture.CaseId && item.ClosedAtUtc == null);
        Assert.Equal(startsWithOpenQuery, openQuery);
        Assert.Equal(openQuery, persisted.HasOpenQuery);
    }

    [Fact]
    public async Task ReplicaTransitionsCannotBothClaimTheSameSendStage()
    {
        await using var database = await CreateDatabaseAsync();
        var command = Command();
        StaffMailOperation prepared;
        await using (var prepareScope = database.CreateAsyncScope())
        {
            prepared = await prepareScope.ServiceProvider.GetRequiredService<IStaffMailSendStore>()
                .PrepareAsync(command, new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
        }
        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var second = secondScope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();

        var attempts = await Task.WhenAll(
            ClaimAsync(first),
            ClaimAsync(second));

        Assert.Equal(1, attempts.Count(value => value));

        async Task<bool> ClaimAsync(IStaffMailSendStore store)
        {
            try
            {
                await store.TransitionAsync(
                    command.Actor.SubjectId, prepared.Id, prepared.Version,
                    StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft,
                    null, null, null, null, CancellationToken.None);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    [Fact]
    public async Task UploadProgressRestartsFromProtectedPerAttachmentState()
    {
        await using var database = await CreateDatabaseAsync();
        var command = Command();
        Guid operationId;
        var attachmentVersionId = Guid.NewGuid();
        var expiry = DateTimeOffset.UtcNow.AddMinutes(10);
        await using (var firstScope = database.CreateAsyncScope())
        {
            var operation = await firstScope.ServiceProvider.GetRequiredService<IStaffMailSendStore>()
                .PrepareAsync(command, new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
            operationId = operation.Id;
            await firstScope.ServiceProvider.GetRequiredService<IStaffMailUploadProgress>().SaveAsync(
                operationId, attachmentVersionId,
                new(new Uri("https://upload.example.test/session-secret"), expiry, 327680),
                CancellationToken.None);
        }

        var protectedValue = await database.ScalarAsync<string>(
            $"SELECT ProtectedUploadSession FROM StaffMailSendOperations WHERE Id = '{operationId:D}'");
        Assert.DoesNotContain("session-secret", protectedValue, StringComparison.Ordinal);
        await using var restarted = database.CreateAsyncScope();
        var resumed = await restarted.ServiceProvider.GetRequiredService<IStaffMailUploadProgress>()
            .GetAsync(operationId, attachmentVersionId, CancellationToken.None);

        Assert.NotNull(resumed);
        Assert.Equal(327680, resumed.NextOffset);
        Assert.Equal(expiry, resumed.ExpiresAtUtc);
        Assert.Equal("https://upload.example.test/session-secret", resumed.UploadUrl!.AbsoluteUri);
    }

    /// <summary>
    /// A save goes on from the progress the same send last read or saved, so
    /// each save keeps the other attachments' progress; once the row has
    /// changed underneath, the save is refused and writes nothing.
    /// </summary>
    [Fact]
    public async Task UploadProgressSavesFromTheRowItReadAndRefusesOneChangedSince()
    {
        await using var database = await CreateDatabaseAsync();
        var command = Command();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var operation = await store.PrepareAsync(
            command, new string('A', 64), DateTimeOffset.UtcNow, CancellationToken.None);
        var progress = scope.ServiceProvider.GetRequiredService<IStaffMailUploadProgress>();

        Assert.Null(await progress.GetAsync(operation.Id, first, CancellationToken.None));
        await progress.SaveAsync(
            operation.Id, first, new(null, DateTimeOffset.MaxValue, 0), CancellationToken.None);
        await progress.CompleteAsync(operation.Id, first, CancellationToken.None);
        Assert.Null(await progress.GetAsync(operation.Id, second, CancellationToken.None));

        // The operation moves on after the read: its row is no longer the one read.
        await store.TransitionAsync(
            command.Actor.SubjectId, operation.Id, operation.Version, StaffMailState.DraftCreating,
            StaffMailAttemptStage.CreateDraft, null, null, null, null, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => progress.SaveAsync(
            operation.Id, second, new(null, DateTimeOffset.MaxValue, 0), CancellationToken.None));

        Assert.True((await progress.GetAsync(operation.Id, first, CancellationToken.None))!.Completed);
        Assert.Null(await progress.GetAsync(operation.Id, second, CancellationToken.None));
    }

    /// <summary>
    /// The sender and the mailbox read together answer as the two reads do: a
    /// refusal for an account that is disabled or holds no casework role, the
    /// mailbox when it can send, and nothing when it cannot.
    /// </summary>
    [Fact]
    public async Task TheSenderAndTheMailboxReadTogetherAnswerAsTheTwoReadsDo()
    {
        await using var database = await CreateDatabaseAsync();
        var actor = await SeedStaffAsync(database, "mail.joined.read");
        var staffId = Guid.Parse(actor.SubjectId);
        var open = StaffSendMailbox(Guid.NewGuid(), "open", allowOutgoing: true, sentFolderIdentity: "sent");
        var closed = StaffSendMailbox(Guid.NewGuid(), "closed", allowOutgoing: false, sentFolderIdentity: "sent");
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ApprovedMailboxes.AddRange(open, closed);
            await db.SaveChangesAsync();
        }
        var store = scope.ServiceProvider.GetRequiredService<EfStaffMailSendStore>();

        var sendable = await store.GetForCurrentStaffAsync(actor.SubjectId, open.Id, CancellationToken.None);
        Assert.NotNull(sendable);
        Assert.Equal(await store.GetAsync(open.Id, CancellationToken.None), sendable);
        Assert.Null(await store.GetForCurrentStaffAsync(actor.SubjectId, closed.Id, CancellationToken.None));
        Assert.Null(await store.GetForCurrentStaffAsync(actor.SubjectId, Guid.NewGuid(), CancellationToken.None));

        // Disabled, with the casework role still held.
        await SetEnabledAsync(false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => store.GetForCurrentStaffAsync(actor.SubjectId, open.Id, CancellationToken.None));
        await SetEnabledAsync(true);
        Assert.NotNull(await store.GetForCurrentStaffAsync(actor.SubjectId, open.Id, CancellationToken.None));

        // Enabled, with no casework role.
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.UserRoles.Where(role => role.UserId == staffId).ExecuteDeleteAsync();
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => store.GetForCurrentStaffAsync(actor.SubjectId, open.Id, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => store.GetForCurrentStaffAsync(Guid.NewGuid().ToString("D"), open.Id, CancellationToken.None));

        async Task SetEnabledAsync(bool enabled)
        {
            await using var db = await factory.CreateDbContextAsync();
            Assert.Equal(1, await db.Users.Where(user => user.Id == staffId)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.IsEnabled, enabled)));
        }
    }

    [Fact]
    public async Task EnabledAccountWithoutCurrentCaseworkRoleCannotSend()
    {
        await using var database = await CreateDatabaseAsync();
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var staffId = Guid.NewGuid();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new PegasusIdentityUser
            {
                Id = staffId, UserName = "mail.user", NormalizedUserName = "MAIL.USER",
                IsEnabled = true, SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            await db.SaveChangesAsync();
        }
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.RequireCurrentStaffAsync(staffId.ToString("D"), CancellationToken.None));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var role = await db.Roles.SingleOrDefaultAsync(value => value.NormalizedName == "USER");
            if (role is null)
            {
                role = new IdentityRole<Guid>(StaffRoleNames.User)
                {
                    Id = Guid.NewGuid(), NormalizedName = "USER"
                };
                db.Roles.Add(role);
            }
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = role.Id });
            await db.SaveChangesAsync();
        }

        await store.RequireCurrentStaffAsync(staffId.ToString("D"), CancellationToken.None);
    }

    [Fact]
    public async Task CaseChaserReachingSentRecordsTheChaseOnTheCase()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedChaserCaseAsync(database, CaseLifecycleState.NotReady);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var command = ChaserCommand(caseId, "case-chaser-sent",
            [new("instruction@example.invalid", null), new("repairer@example.invalid", "Repairer")]);
        var operation = await MoveToSubmittedAsync(
            store, command, new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);
        var sentAtUtc = observedAtUtc.AddMinutes(-1);

        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"),
            operation.Id, operation.Version, "chaser-sent-item",
            sentAtUtc, observedAtUtc, CancellationToken.None);

        await using var verify = database.CreateAsyncScope();
        var factory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var chase = Assert.Single(await db.CaseManualChases.Where(item => item.CaseId == caseId).ToListAsync());
        Assert.Equal($"chaser-sent:{operation.Id:N}", chase.OperationKey);
        Assert.Equal("E-mail", chase.Channel);
        Assert.Equal("Sent", chase.Outcome);
        Assert.Equal(sentAtUtc, chase.AttemptedAtUtc);
        Assert.Equal("instruction@example.invalid; repairer@example.invalid", chase.TargetPartyOrAddress);
        Assert.Equal(nameof(ActorKind.Staff), chase.ActorKind);
        Assert.Equal(command.Actor.SubjectId, chase.ActorSubjectId);
        var interval = (await EfWorkflowConfigurationStore.ReadAsync(db, CancellationToken.None)).ChaseIntervalDays;
        var due = await db.CaseDueWork.SingleAsync(item => item.CaseId == caseId);
        Assert.Equal("Sent", due.MostRecentOutcome);
        Assert.Equal("E-mail", due.MostRecentChannel);
        Assert.Equal(CaseChaseSchedule.NextChaseAt(sentAtUtc, interval), due.NextChaseAtUtc);
        Assert.Equal(1L, due.Version);
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(1L, workflow.Version);
        Assert.Equal(nameof(CaseLifecycleState.NotReady), workflow.State);
        var recorded = Assert.Single(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == caseId && item.EventType == "chaser_sent")
            .ToListAsync());
        Assert.Equal(0L, recorded.BeforeVersion);
        Assert.Equal(1L, recorded.AfterVersion);
        Assert.Equal("E-mail to instruction@example.invalid; repairer@example.invalid: Sent", recorded.Reason);
        Assert.Equal(StaffMailState.Sent,
            (await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id)).State);
    }

    [Fact]
    public async Task CaseChaserSentOutsideNotReadyRecordsNoChase()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedChaserCaseAsync(database, CaseLifecycleState.Review);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var operation = await MoveToSubmittedAsync(
            store,
            ChaserCommand(caseId, "case-chaser-review", [new("instruction@example.invalid", null)]),
            new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);

        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"),
            operation.Id, operation.Version, "chaser-review-sent-item",
            observedAtUtc.AddMinutes(-1), observedAtUtc, CancellationToken.None);

        await using var verify = database.CreateAsyncScope();
        var factory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(StaffMailState.Sent,
            (await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id)).State);
        Assert.Empty(await db.CaseManualChases.Where(item => item.CaseId == caseId).ToListAsync());
        Assert.Equal(0L, (await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).Version);
        Assert.Null((await db.CaseDueWork.SingleAsync(item => item.CaseId == caseId)).MostRecentOutcome);
    }

    [Fact]
    public async Task CaseChaserSentObservedAgainRecordsOneChase()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedChaserCaseAsync(database, CaseLifecycleState.NotReady);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        var operation = await MoveToSubmittedAsync(
            store,
            ChaserCommand(caseId, "case-chaser-replay", [new("instruction@example.invalid", null)]),
            new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);
        var observer = ActionActor.SystemWorker("sent-evidence-poll");
        await using var secondScope = database.CreateAsyncScope();
        var secondStore = secondScope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();

        await Task.WhenAll(
            store.TransitionObservedSentAsync(observer, operation.Id, operation.Version,
                "chaser-replay-sent-item", observedAtUtc.AddMinutes(-1), observedAtUtc,
                CancellationToken.None),
            secondStore.TransitionObservedSentAsync(observer, operation.Id, operation.Version,
                "chaser-replay-sent-item", observedAtUtc.AddMinutes(-1), observedAtUtc,
                CancellationToken.None));
        await store.TransitionObservedSentAsync(observer, operation.Id, operation.Version,
            "chaser-replay-sent-item", observedAtUtc.AddMinutes(-1), observedAtUtc,
            CancellationToken.None);

        await using var verify = database.CreateAsyncScope();
        var factory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.Single(await db.CaseManualChases.Where(item => item.CaseId == caseId).ToListAsync());
        Assert.Single(await db.CaseWorkflowEvents
            .Where(item => item.CaseId == caseId && item.EventType == "chaser_sent")
            .ToListAsync());
        Assert.Equal(1L, (await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).Version);
    }

    [Fact]
    public async Task CaseChaserToManyAddressesStoresABoundedTarget()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedChaserCaseAsync(database, CaseLifecycleState.NotReady);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffMailSendStore>();
        StaffMailRecipient[] recipients =
        [
            .. Enumerable.Range(1, 30).Select(index => new StaffMailRecipient(
                $"recipient-{index:D2}-with-a-long-mailbox-name@example.invalid", null))
        ];
        Assert.True(string.Join("; ", recipients.Select(value => value.Address)).Length > 500);
        var operation = await MoveToSubmittedAsync(
            store,
            ChaserCommand(caseId, "case-chaser-many", recipients),
            new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));
        var observedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 5, 0, TimeSpan.Zero);

        await store.TransitionObservedSentAsync(
            ActionActor.SystemWorker("sent-evidence-poll"),
            operation.Id, operation.Version, "chaser-many-sent-item",
            observedAtUtc.AddMinutes(-1), observedAtUtc, CancellationToken.None);

        await using var verify = database.CreateAsyncScope();
        var factory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(StaffMailState.Sent,
            (await db.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id)).State);
        var chase = Assert.Single(await db.CaseManualChases.Where(item => item.CaseId == caseId).ToListAsync());
        Assert.True(chase.TargetPartyOrAddress.Length <= 500);
        Assert.Equal($"{recipients[0].Address} +29 more", chase.TargetPartyOrAddress);
    }

    [Fact]
    public async Task ReplicaExecutionLockExcludesConcurrentAttachmentFlowAndReleases()
    {
        await using var database = await CreateDatabaseAsync();
        var operationId = Guid.NewGuid();
        await using var firstScope = database.CreateAsyncScope();
        await using var secondScope = database.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<IStaffMailExecutionLock>();
        var second = secondScope.ServiceProvider.GetRequiredService<IStaffMailExecutionLock>();
        await using (await first.AcquireAsync(operationId, CancellationToken.None))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                second.AcquireAsync(operationId, CancellationToken.None));
        }
        await using var reacquired = await second.AcquireAsync(operationId, CancellationToken.None);
    }

    // A Case in the given state with one retained receipt. A post-report
    // receipt linked to a Report sent Case holds its open Mail query, as the
    // link would have raised it.
    private static async Task<QueryReplyFixture> SeedReportSentCaseAsync(
        LocalDbTestDatabase database,
        Guid mailboxId,
        Guid retainedMessageId,
        bool isQueryReceipt,
        bool isAssociated,
        CaseLifecycleState state = CaseLifecycleState.ReportSent)
    {
        var openQuery = isQueryReceipt && isAssociated && state == CaseLifecycleState.ReportSent;
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var nowUtc = new DateTimeOffset(2026, 9, 10, 8, 0, 0, TimeSpan.Zero);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {"Query reply test organization"}, {0L})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {nowUtc})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, ReportSendingRulesJson, Version) VALUES ({principalId}, {organizationId}, {"QRY"}, {lineageId}, {true}, {EfOrganizationAdministration.DefaultReportSendingJson}, {0L})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2026}, {1}, {"QRY260001"}, {"inspection"}, {"review"}, {"pending"}, {true}, {true}, {nowUtc}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(db);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseWorkflows (CaseId, State, HasOpenQuery, Version, ConcurrencyToken) VALUES ({caseId}, {state.ToString()}, {openQuery}, {0L}, {Guid.NewGuid()})");
        var receipt = new IntakeReceiptEntity
        {
            Id = receiptId,
            SourceFileName = "post-report-query.eml",
            MediaType = "message/rfc822",
            SourceLength = 1,
            SourceHash = new string('A', 64),
            SourceChannel = "mailbox",
            ExternalReceiptToken = $"retained:{retainedMessageId:N}",
            ReceivedAtUtc = nowUtc,
            ProcessedAtUtc = nowUtc,
            SourceReaderKey = "staff-mail-test",
            SourceReaderVersion = "1",
            Version = 0,
            Decision = "case_created",
            DecisionReason = "post-report correspondence",
            EvidenceJson = "{\"version\":1,\"data\":[]}",
            FieldsJson = "{\"version\":1,\"data\":[]}",
            OcrCandidatesJson = "{\"version\":1,\"data\":[]}",
            MailClassificationDecision = new()
            {
                IntakeReceiptId = receiptId,
                Outcome = isQueryReceipt ? "unclassified" : "classified",
                Category = isQueryReceipt ? null : "cancellation",
                OpensQuery = isQueryReceipt,
                QueryCategoryType = isQueryReceipt ? nameof(CaseQueryCategoryType.ClientQuery) : null,
                QueryCategory = isQueryReceipt ? nameof(CaseQueryCategory.Pav) : null,
                IsReplyContext = false,
                PredicatesJson = "{\"version\":1,\"data\":[]}",
                Reason = "staff-mail test classification",
                PolicyKey = "staff-mail-test",
                PolicyVersion = 1,
                DecidedByActor = "test",
                DecidedAtUtc = nowUtc,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            }
        };
        db.IntakeReceipts.Add(receipt);
        if (isAssociated)
        {
            db.IntakeManualAssociations.Add(new()
            {
                IntakeReceiptId = receiptId,
                CaseId = caseId,
                IsActive = true,
                Version = 0,
                LinkedAtUtc = nowUtc,
                ActorKind = "Staff",
                ActorSubjectId = Guid.NewGuid().ToString("D"),
                ActorRolesJson = "[]",
                LastOperationKey = $"staff-mail-query-link:{receiptId:N}"
            });
        }
        if (openQuery)
        {
            db.CaseQueries.Add(OpenMailQuery(caseId, receiptId, nowUtc));
        }
        await db.SaveChangesAsync();
        return new(caseId, receiptId, 0);
    }

    private static CaseQueryEntity OpenMailQuery(Guid caseId, Guid receiptId, DateTimeOffset raisedAtUtc) => new()
    {
        Id = Guid.NewGuid(),
        CaseId = caseId,
        Source = nameof(CaseQuerySource.Mail),
        IntakeReceiptId = receiptId,
        CategoryType = nameof(CaseQueryCategoryType.ClientQuery),
        Category = nameof(CaseQueryCategory.Pav),
        RaisedAtUtc = raisedAtUtc,
        RaisedByKind = nameof(ActorKind.Staff),
        RaisedBySubjectId = Guid.NewGuid().ToString("D"),
        RaisedOperationKey = $"staff-mail-query-link:{receiptId:N}"
    };

    // A staff-logged open query on the Case, marking it as the ledger would.
    private static async Task SeedOpenStaffQueryAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.CaseQueries.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            Source = nameof(CaseQuerySource.Staff),
            Channel = nameof(CaseQueryChannel.Phone),
            Details = "Rang about the report.",
            CategoryType = nameof(CaseQueryCategoryType.Miscellaneous),
            RaisedAtUtc = new DateTimeOffset(2026, 9, 10, 9, 2, 0, TimeSpan.Zero),
            RaisedByKind = nameof(ActorKind.Staff),
            RaisedBySubjectId = Guid.NewGuid().ToString("D"),
            RaisedOperationKey = $"log-query:{Guid.NewGuid():N}"
        });
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.HasOpenQuery = true;
        await db.SaveChangesAsync();
    }

    private static async Task<StaffMailOperation> MoveToSubmittedAsync(
        IStaffMailSendStore store,
        StaffMailSendCommand command,
        DateTimeOffset nowUtc)
    {
        var operation = await store.PrepareAsync(
            command, new string('A', 64), nowUtc, CancellationToken.None);
        operation = await store.TransitionAsync(
            command.Actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft,
            null, null, null, null, CancellationToken.None);
        operation = await store.TransitionAsync(
            command.Actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach,
            "draft-id", null, null, null, CancellationToken.None);
        operation = await store.TransitionAsync(
            command.Actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send,
            "draft-id", null, null, null, CancellationToken.None);
        return await store.TransitionAsync(
            command.Actor.SubjectId, operation.Id, operation.Version,
            StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent,
            "draft-id", nowUtc.AddMinutes(1), null, null, CancellationToken.None);
    }

    private sealed record QueryReplyFixture(Guid CaseId, Guid ReceiptId, long WorkflowVersion);

    private sealed record ReportGenerationFixture(
        Guid GenerationId, CaseReportGenerationSnapshot Snapshot, StaffMailAttachment Report);

    // A confirmed generation of the Case holding its assessment report and an
    // image pack, with the repair specification its snapshot froze. The
    // returned attachment is the report alone, as a send that left the image
    // pack out carries it.
    private static async Task<ReportGenerationFixture> SeedReportGenerationAsync(
        LocalDbTestDatabase database, Guid caseId, DateTimeOffset nowUtc)
    {
        var generationId = Guid.NewGuid();
        var reportDocumentId = Guid.NewGuid();
        var reportVersionId = Guid.NewGuid();
        var reportSha256 = new string('A', 64);
        var companionDocumentId = Guid.NewGuid();
        var companionVersionId = Guid.NewGuid();
        var companionSha256 = new string('B', 64);
        var input = AssessmentReportDraftWebTests.ReadyInput(caseId);
        var estimate = input.CurrentEstimate!;
        var report = AssessmentReportProjection.Project(input).Snapshot!;
        var frozenGeneration = new CaseReportGenerationSnapshot(
            caseId, 0, "report-case", "report-subset", CaseReportActor.None, nowUtc,
            Guid.Empty, new string('0', 64), "image/png",
            estimate.SpecificationId, estimate.Version, report.Costs, report.EngineerValue,
            Guid.Empty, report.Content, report.Guides, report.ReportDate,
            report.AgreedFee, report.FeeDescriptionLines,
            [], [], report.PayloadVersion, "renderer/test", report with { Photos = [] })
        {
            CurrentEstimate = estimate
        };

        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        db.Set<CaseDocumentEntity>().AddRange(
            new()
            {
                Id = reportDocumentId, CaseId = caseId, Ordinal = 1,
                SourceOccurrenceIdentity = "report-document"
            },
            new()
            {
                Id = companionDocumentId, CaseId = caseId, Ordinal = 2,
                SourceOccurrenceIdentity = "companion-document"
            });
        db.Set<DocumentVersionEntity>().AddRange(
            new()
            {
                Id = reportVersionId, DocumentId = reportDocumentId, Version = 1,
                FileName = "AssessmentReport.pdf", MediaType = "application/pdf",
                ContentLength = 10, Sha256 = reportSha256,
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = nowUtc, CreatedBy = "test", IsCurrent = true
            },
            new()
            {
                Id = companionVersionId, DocumentId = companionDocumentId, Version = 1,
                FileName = "images.pdf", MediaType = "application/pdf",
                ContentLength = 11, Sha256 = companionSha256,
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = nowUtc, CreatedBy = "test", IsCurrent = true
            });
        db.Set<CaseReportGenerationEntity>().Add(new()
        {
            Id = generationId, CaseId = caseId, WorkId = caseId, CaseVersion = 0,
            SnapshotHash = new string('C', 64), SnapshotJson = JsonSerializer.Serialize(
                frozenGeneration, ReportSnapshotJson),
            TemplateVersion = "test", RendererVersion = "test",
            State = nameof(CaseReportGenerationState.Confirmed),
            GeneratedAtUtc = nowUtc, Version = 1
        });
        db.CaseRepairSpecifications.Add(new()
        {
            Id = estimate.SpecificationId,
            WorkId = caseId,
            Version = estimate.Version,
            State = nameof(RepairSpecificationState.Draft),
            SourceRoute = nameof(RepairSpecificationSourceRoute.Manual),
            CreatedBy = "Staff:test",
            CreationOperationKey = "mail-snapshot-estimate",
            CreatedAtUtc = nowUtc,
            Name = estimate.Details.Name,
            VatPercent = estimate.Details.VatPercent
        });
        db.Set<GeneratedCaseArtifactEntity>().AddRange(
            new()
            {
                Id = Guid.NewGuid(), GenerationId = generationId,
                VersionId = reportVersionId,
                Kind = nameof(CaseReportArtifactKind.AssessmentReport),
                Sha256 = reportSha256,
                State = nameof(CaseReportArtifactStatus.Confirmed),
                OperationKey = "report-artifact"
            },
            new()
            {
                Id = Guid.NewGuid(), GenerationId = generationId,
                VersionId = companionVersionId,
                Kind = nameof(CaseReportArtifactKind.ImagePack),
                Sha256 = companionSha256,
                State = nameof(CaseReportArtifactStatus.Confirmed),
                OperationKey = "companion-artifact"
            });
        await db.SaveChangesAsync();
        return new(
            generationId,
            frozenGeneration,
            new(reportDocumentId, reportVersionId, reportSha256, 10,
                "AssessmentReport.pdf", "application/pdf"));
    }

    private static Task<List<ActionHistoryEntity>> ManagementEventsAsync(PegasusDbContext db) =>
        db.ActionHistory.AsNoTracking()
            .Where(item => item.EventKind == "management_event")
            .ToListAsync();

    // A Case in the given state with scheduled due work and nothing linked.
    private static async Task<Guid> SeedChaserCaseAsync(
        LocalDbTestDatabase database,
        CaseLifecycleState state)
    {
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var nowUtc = new DateTimeOffset(2026, 9, 10, 8, 0, 0, TimeSpan.Zero);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {"Chaser test organization"}, {0L})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {nowUtc})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, ReportSendingRulesJson, Version) VALUES ({principalId}, {organizationId}, {"CHS"}, {lineageId}, {true}, {EfOrganizationAdministration.DefaultReportSendingJson}, {0L})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2026}, {1}, {"CHS260001"}, {"inspection"}, {"review"}, {"pending"}, {true}, {true}, {nowUtc}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(db);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({caseId}, {state.ToString()}, {0L}, {Guid.NewGuid()})");
        db.CaseDueWork.Add(new()
        {
            CaseId = caseId,
            MissingMaterialReason = "Waiting for images",
            State = nameof(CaseDueWorkState.Scheduled),
            NextChaseAtUtc = nowUtc.AddDays(1),
            Version = 0
        });
        await db.SaveChangesAsync();
        return caseId;
    }

    private static StaffMailSendCommand ChaserCommand(
        Guid caseId, string operationKey, IReadOnlyList<StaffMailRecipient> to) => Command() with
    {
        Purpose = StaffMailPurpose.CaseChaser,
        ContextId = caseId,
        ExpectedContextVersion = 1,
        To = to,
        OperationKey = operationKey
    };

    // A second received post-report receipt, linked by staff to the same Report
    // sent Case and holding its own open query.
    private static async Task<Guid> SeedSecondLinkedPostReportReceiptAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId)
    {
        var receiptId = Guid.NewGuid();
        var nowUtc = new DateTimeOffset(2026, 9, 10, 8, 30, 0, TimeSpan.Zero);
        await using var db = await factory.CreateDbContextAsync();
        db.IntakeReceipts.Add(new IntakeReceiptEntity
        {
            Id = receiptId,
            SourceFileName = "second-post-report-query.eml",
            MediaType = "message/rfc822",
            SourceLength = 1,
            SourceHash = new string('B', 64),
            SourceChannel = "mailbox",
            ExternalReceiptToken = $"retained:{Guid.NewGuid():N}",
            ReceivedAtUtc = nowUtc,
            ProcessedAtUtc = nowUtc,
            SourceReaderKey = "staff-mail-test",
            SourceReaderVersion = "1",
            Version = 0,
            Decision = "case_created",
            DecisionReason = "post-report correspondence",
            EvidenceJson = "{\"version\":1,\"data\":[]}",
            FieldsJson = "{\"version\":1,\"data\":[]}",
            OcrCandidatesJson = "{\"version\":1,\"data\":[]}",
            MailClassificationDecision = new()
            {
                IntakeReceiptId = receiptId,
                Outcome = "unclassified",
                Category = null,
                OpensQuery = true,
                QueryCategoryType = nameof(CaseQueryCategoryType.ClientQuery),
                QueryCategory = nameof(CaseQueryCategory.Pav),
                IsReplyContext = false,
                PredicatesJson = "{\"version\":1,\"data\":[]}",
                Reason = "staff-mail test classification",
                PolicyKey = "staff-mail-test",
                PolicyVersion = 1,
                DecidedByActor = "test",
                DecidedAtUtc = nowUtc,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            }
        });
        db.IntakeManualAssociations.Add(new()
        {
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            IsActive = true,
            Version = 0,
            LinkedAtUtc = nowUtc,
            ActorKind = "Staff",
            ActorSubjectId = Guid.NewGuid().ToString("D"),
            ActorRolesJson = "[]",
            LastOperationKey = $"staff-mail-query-link:{receiptId:N}"
        });
        db.CaseQueries.Add(OpenMailQuery(caseId, receiptId, nowUtc));
        await db.SaveChangesAsync();
        return receiptId;
    }

    private static StaffMailSendCommand Command() => new(
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Guid.NewGuid(), 1,
        StaffMailPurpose.GeneralCorrespondence, Guid.NewGuid(), 1,
        StaffMailComposeMode.New, null, [new("recipient@example.invalid", null)], [],
        "Subject", "Body", [], "operation-key");

    private static StaffMailSendCommand ReplyCommand(
        Guid mailboxId, Guid retainedMessageId, string operationKey) => new(
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), mailboxId, 1,
        StaffMailPurpose.GeneralCorrespondence, Guid.NewGuid(), 1,
        StaffMailComposeMode.Reply,
        new(retainedMessageId, mailboxId, "immutable-message", "<message@example.invalid>",
            "conversation"),
        [new("recipient@example.invalid", null)], [], "Subject", "Body", [], operationKey);

    private static StaffMailSendCommand ReplyCommand(
        ActionActor actor, Guid mailboxId, Guid retainedMessageId, string operationKey) => new(
        actor, mailboxId, 1, StaffMailPurpose.GeneralCorrespondence, Guid.NewGuid(), 1,
        StaffMailComposeMode.Reply,
        new(retainedMessageId, mailboxId, "immutable-message", "<message@example.invalid>",
            "conversation"),
        [new("recipient@example.invalid", null)], [], "Subject", "Body", [], operationKey);

    /// <summary>A report send that replies to the retained instruction, as SendCaseReport composes it.</summary>
    private static StaffMailSendCommand ReportReplyCommand(
        ActionActor actor, Guid mailboxId, Guid retainedMessageId, string operationKey) =>
        ReplyCommand(actor, mailboxId, retainedMessageId, operationKey) with
        {
            Purpose = StaffMailPurpose.CaseReport,
            ReportDispatch = new([], null, null, ["Send the WhatsApp."])
        };

    private static void AssertOperationContext(
        StaffMailOperation operation, StaffMailSendCommand command)
    {
        Assert.Equal(command.Purpose, operation.Purpose);
        Assert.Equal(command.ContextId, operation.ContextId);
        Assert.Equal(command.ExpectedContextVersion, operation.ExpectedContextVersion);
        Assert.Equal(command.OriginalMessage?.RetainedMessageId, operation.OriginalRetainedMessageId);
    }

    private static async Task<ActionActor> SeedStaffAsync(
        LocalDbTestDatabase database, string userName)
    {
        var staffId = Guid.NewGuid();
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var role = await db.Roles.SingleAsync(value => value.NormalizedName == "USER");
        db.Users.Add(new PegasusIdentityUser
        {
            Id = staffId,
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            IsEnabled = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        });
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = role.Id });
        await db.SaveChangesAsync();
        return ActionActor.Staff(staffId, [StaffRole.User]);
    }

    private static async Task SeedRetainedMessageAsync(
        LocalDbTestDatabase database, Guid mailboxId, Guid retainedMessageId)
    {
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var retainedAtUtc = DateTimeOffset.UtcNow;
        db.ApprovedMailboxes.Add(new()
        {
            Id = mailboxId,
            Address = "mailbox@example.invalid",
            AllowIncoming = true,
            AllowOutgoing = true,
            MailboxGeneration = 1,
            MailboxIdentity = "mailbox",
            InboxFolderIdentity = "inbox",
            ActivatedAtUtc = retainedAtUtc.AddDays(-1),
            Version = 1
        });
        db.ApprovedInboxPollStates.Add(new()
        {
            ApprovedMailboxId = mailboxId,
            MailboxAddress = "mailbox@example.invalid",
            ScopeFingerprint = new string('A', 64),
            Generation = 1,
            ActivatedAtUtc = retainedAtUtc.AddDays(-1),
            StartBoundaryUtc = retainedAtUtc.AddDays(-1),
            DueAtUtc = retainedAtUtc,
            LastCompletedAtUtc = retainedAtUtc
        });
        db.Set<RetainedMailboxMessageEntity>().Add(new()
        {
            Id = retainedMessageId,
            MailboxId = mailboxId,
            MailboxAddress = "mailbox@example.invalid",
            FolderScope = "inbox",
            FolderIdentity = "inbox",
            ImmutableMessageId = "immutable-message",
            InternetMessageIdentity = "<message@example.invalid>",
            ConversationIdentity = "conversation",
            ExternalReceiptToken = $"retained:{retainedMessageId:N}",
            ToAddressesJson = "[]",
            CcAddressesJson = "[]",
            SourceLength = 1,
            SourceSha256 = new string('A', 64),
            ReceivedAtUtc = retainedAtUtc,
            RetainedAtUtc = retainedAtUtc
        });
        await db.SaveChangesAsync();
    }

    private static async Task<StaffMailOperation> MoveToTerminalAsync(
        IStaffMailSendStore store, string actorSubjectId, StaffMailOperation operation,
        StaffMailState terminalState)
    {
        if (terminalState is StaffMailState.Failed or StaffMailState.Cancelled)
        {
            return await store.TransitionAsync(
                actorSubjectId, operation.Id, operation.Version, terminalState,
                StaffMailAttemptStage.CreateDraft, null, null, null,
                terminalState == StaffMailState.Failed ? "known failure" : null,
                CancellationToken.None);
        }

        operation = await store.TransitionAsync(
            actorSubjectId, operation.Id, operation.Version, StaffMailState.DraftCreating,
            StaffMailAttemptStage.CreateDraft, null, null, null, null, CancellationToken.None);
        operation = await store.TransitionAsync(
            actorSubjectId, operation.Id, operation.Version, StaffMailState.DraftReady,
            StaffMailAttemptStage.Attach, "draft-id", null, null, null, CancellationToken.None);
        operation = await store.TransitionAsync(
            actorSubjectId, operation.Id, operation.Version, StaffMailState.Sending,
            StaffMailAttemptStage.Send, "draft-id", null, null, null, CancellationToken.None);
        return await store.TransitionAsync(
            actorSubjectId, operation.Id, operation.Version, StaffMailState.Sent,
            StaffMailAttemptStage.ObserveSent, "draft-id", DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, null, CancellationToken.None);
    }

    private static Task<LocalDbTestDatabase> CreateDatabaseAsync(
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureDatabase = null) =>
        LocalDbTestDatabase.CreateAsync(configureDatabase: configureDatabase, configureServices: services =>
        {
            services.AddScoped<EfStaffMailSendStore>();
            services.AddScoped<IStaffMailSendStore>(provider =>
                provider.GetRequiredService<EfStaffMailSendStore>());
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddScoped<IStaffMailUploadProgress, EfStaffMailUploadProgress>();
            services.AddScoped<IStaffMailExecutionLock, SqlStaffMailExecutionLock>();
            configureServices?.Invoke(services);
        });

    private static ApprovedMailboxEntity StaffSendMailbox(
        Guid id,
        string identity,
        bool allowOutgoing,
        string? sentFolderIdentity) => new()
    {
        Id = id,
        Address = $"{identity}@collisionengineers.co.uk",
        AllowOutgoing = allowOutgoing,
        MailboxIdentity = $"{identity}-mailbox",
        SentFolderIdentity = sentFolderIdentity,
        ActivatedAtUtc = DateTimeOffset.UtcNow,
        MailboxGeneration = 1,
        Version = 1
    };

    private sealed class ApprovedMailboxQueries(Guid mailboxId) : IApprovedStaffSendMailboxQueries
    {
        public Task<ApprovedStaffSendMailbox?> GetForCurrentStaffAsync(
            string actorSubjectId, Guid requestedMailboxId, CancellationToken cancellationToken) =>
            GetAsync(requestedMailboxId, cancellationToken);

        public Task<ApprovedStaffSendMailbox?> GetAsync(
            Guid requestedMailboxId, CancellationToken cancellationToken) =>
            Task.FromResult<ApprovedStaffSendMailbox?>(requestedMailboxId == mailboxId
                ? new(mailboxId, "mailbox@example.invalid", 1, 1_000_000)
                : null);
    }

    private sealed class UnusedLogicalDocumentReader : IReadLogicalDocumentVersion
    {
        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The attachment reader must not be used.");
    }

    private sealed class RecordingStaffMailTransport : IStaffMailTransport
    {
        private int createDraftCount;
        private int sendDraftCount;

        public int CreateDraftCount => Volatile.Read(ref this.createDraftCount);
        public int SendDraftCount => Volatile.Read(ref this.sendDraftCount);

        /// <summary>When set, the provider refuses every send with this failure code.</summary>
        public string? RejectSendWith { get; init; }
        public Func<Task>? BeforeSend { get; set; }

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
            StaffMailMayRetry? mayRetry = null)
        {
            Interlocked.Increment(ref this.createDraftCount);
            return Task.FromResult(new StaffMailDraftResult("draft-id"));
        }

        public Task AttachAsync(
            ApprovedStaffSendMailbox mailbox, Guid operationId, string immutableDraftId,
            StaffMailAttachment attachment, Stream content, CancellationToken cancellationToken,
            StaffMailMayRetry? mayRetry = null) =>
            throw new InvalidOperationException("No attachment is expected.");

        public async Task<StaffMailSubmitResult> SendDraftAsync(
            ApprovedStaffSendMailbox mailbox, string immutableDraftId,
            CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSend = null)
        {
            if (BeforeSend is not null) await BeforeSend();
            if (beforeSend is not null) await beforeSend(cancellationToken);
            Interlocked.Increment(ref this.sendDraftCount);
            if (RejectSendWith is { } failureCode)
            {
                throw new StaffMailTransportRejectedException(failureCode);
            }
            return new StaffMailSubmitResult(DateTimeOffset.UtcNow);
        }
    }
}
