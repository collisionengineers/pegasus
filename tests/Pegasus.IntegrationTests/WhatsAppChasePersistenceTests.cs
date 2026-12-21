using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A chase made from a WhatsApp message is kept on the message's standing
/// link in the same transaction as the chase itself, so the two commit or roll
/// back together: one chase per link whatever the operation key, nothing
/// saved when the link is gone or the message revoked or inbound since the
/// page read it, and a chase that stays when its link later ends. A chase is
/// about a message Collision Engineers sent. A query uses an inbound message
/// and shares the chase's lock order.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppChasePersistenceTests
{
    private const string ChatJid = "447700900700@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    [Fact]
    public async Task AChaseFromAnOutboundMessageIsKeptOnItsLinkInTheSameWriteOnceWhateverTheKey()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await SeedScheduledDueWorkAsync(database, caseId);
        await ApplyAsync(database, Outbound("talk", At, "Chasing the garage"), Outbound("gone", At.AddMinutes(1), "ended"));
        var talk = await MessageIdAsync(database, "talk");
        var gone = await MessageIdAsync(database, "gone");
        await LinkAsync(database, caseId, talk);
        await LinkAsync(database, caseId, gone, ended: true);
        var store = new EfCaseWorkflowStore(Factory(database), new FixedTime(At));
        var chase = new RecordManualCaseChase(store, store, new FixedTime(At));

        // The chase and its link commit together: one chase row, the link keeps it, one history entry.
        var lease = await store.ClaimAsync(new(caseId, 0, Staff, "claim-wa-chase-1"), CancellationToken.None);
        var recorded = await chase.ExecuteAsync(Record(lease, "wa-chase-1", talk), CancellationToken.None);
        var link = await LinkOfAsync(database, caseId, talk);
        Assert.Equal(1L, recorded.Version);
        var chaseId = Assert.Single(await ChaseIdsAsync(database, caseId));
        Assert.Equal(chaseId, link!.CaseManualChaseId);
        Assert.Equal(1, await HistoryCountAsync(database));

        // The same key replays: the same chase, nothing added.
        var replay = await chase.ExecuteAsync(Record(lease, "wa-chase-1", talk), CancellationToken.None);
        Assert.Equal(recorded, replay);
        Assert.Single(await ChaseIdsAsync(database, caseId));

        // Another key on the same message is refused before anything is saved, link and due work unchanged.
        var again = await store.ClaimAsync(new(caseId, 1, Staff, "claim-wa-chase-2"), CancellationToken.None);
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => chase.ExecuteAsync(Record(again, "wa-chase-2", talk), CancellationToken.None))).Error);
        Assert.Single(await ChaseIdsAsync(database, caseId));
        Assert.Equal(1, await HistoryCountAsync(database));
        Assert.Equal(1L, await database.ScalarAsync<long>($"SELECT Version FROM CaseDueWork WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(chaseId, (await LinkOfAsync(database, caseId, talk))!.CaseManualChaseId);

        // A message whose link ended has no link to keep a chase: refused, nothing saved.
        // The refused chase left the current edit lease active.
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => chase.ExecuteAsync(Record(again, "wa-chase-3", gone), CancellationToken.None))).Error);
        Assert.Single(await ChaseIdsAsync(database, caseId));
        Assert.Equal(1, await HistoryCountAsync(database));
        Assert.Equal(1L, await database.ScalarAsync<long>($"SELECT Version FROM CaseDueWork WHERE CaseId = '{caseId:D}'"));

        // Ending the link afterwards keeps what was made from it.
        await new UnlinkWhatsAppMessageFromCase(new EfWhatsAppCaseAssociationStore(Factory(database)), new FixedTime(At))
            .ExecuteAsync(new(Staff, caseId, talk, "wrong Case", "unlink-wa-chase"), CancellationToken.None);
        var ended = await LinkOfAsync(database, caseId, talk);
        Assert.NotNull(ended!.UnlinkedAtUtc);
        Assert.Equal(chaseId, ended.CaseManualChaseId);
        Assert.Single(await ChaseIdsAsync(database, caseId));
    }

    [Fact]
    public async Task TheSameKeyThroughTheWhatsAppCommandReplaysTheChaseAndAnotherKeyIsRefused()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await SeedScheduledDueWorkAsync(database, caseId);
        await ApplyAsync(database, Outbound("talk", At, "Chasing the garage"));
        var talk = await MessageIdAsync(database, "talk");
        await LinkAsync(database, caseId, talk);
        var store = new EfCaseWorkflowStore(Factory(database), new FixedTime(At));
        var command = new RecordWhatsAppCaseChase(
            new EfWhatsAppCaseActionLinks(Factory(database)),
            new RecordManualCaseChase(store, store, new FixedTime(At)));
        var lease = await store.ClaimAsync(new(caseId, 0, Staff, "claim-wa-command"), CancellationToken.None);
        var chase = new ManualChaseRecord(caseId, lease.Version, lease.Token, Staff, "wa-command-1", "Phone", "Oakwood", At, "Spoke to the garage");

        // The command refuses nothing itself for a chase already kept: the same key is the store's replay.
        var first = await command.ExecuteAsync(new(talk, chase), CancellationToken.None);
        var again = await command.ExecuteAsync(new(talk, chase), CancellationToken.None);

        Assert.Equal(first, again);
        Assert.Single(await ChaseIdsAsync(database, caseId));
        Assert.Equal(1, await HistoryCountAsync(database));
        Assert.NotNull((await LinkOfAsync(database, caseId, talk))!.CaseManualChaseId);

        // Another key reaches the lock and is refused: the link keeps the first.
        var next = await store.ClaimAsync(new(caseId, 1, Staff, "claim-wa-command-2"), CancellationToken.None);
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => command.ExecuteAsync(
                new(talk, chase with { OperationKey = "wa-command-2", ExpectedCaseVersion = next.Version, EditLeaseToken = next.Token }),
                CancellationToken.None))).Error);
        Assert.Single(await ChaseIdsAsync(database, caseId));
        Assert.Equal(1, await HistoryCountAsync(database));
    }

    [Fact]
    public async Task AMessageRevokedAfterThePageReadItRefusesTheChaseAndAdvancesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await SeedScheduledDueWorkAsync(database, caseId);
        await ApplyAsync(database, Outbound("talk", At, "Chasing the garage"));
        var talk = await MessageIdAsync(database, "talk");
        await LinkAsync(database, caseId, talk);
        await ApplyAsync(database, Outbound("talk", At, "Chasing the garage") with { RevokedAtUtc = At.AddMinutes(1) });
        var store = new EfCaseWorkflowStore(Factory(database), new FixedTime(At));
        var chase = new RecordManualCaseChase(store, store, new FixedTime(At));
        var lease = await store.ClaimAsync(new(caseId, 0, Staff, "claim-wa-revoked"), CancellationToken.None);

        Assert.Equal(
            WhatsAppCaseLinkError.ActionNotApplicable,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => chase.ExecuteAsync(Record(lease, "wa-revoked", talk), CancellationToken.None))).Error);

        await AssertNothingRecordedAsync(database, caseId, talk);
    }

    [Fact]
    public async Task AnInboundMessageRefusesTheChaseAndAdvancesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await SeedScheduledDueWorkAsync(database, caseId);
        await ApplyAsync(database, Message("talk", At, "Any update on the repair?"));
        var talk = await MessageIdAsync(database, "talk");
        await LinkAsync(database, caseId, talk);
        var store = new EfCaseWorkflowStore(Factory(database), new FixedTime(At));
        var chase = new RecordManualCaseChase(store, store, new FixedTime(At));
        var lease = await store.ClaimAsync(new(caseId, 0, Staff, "claim-wa-inbound"), CancellationToken.None);

        Assert.Equal(
            WhatsAppCaseLinkError.ActionNotApplicable,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => chase.ExecuteAsync(Record(lease, "wa-inbound", talk), CancellationToken.None))).Error);

        await AssertNothingRecordedAsync(database, caseId, talk);
    }

    [Fact]
    public async Task TwoChasesRacingOnOneOutboundMessageLeaveOneChase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await SeedScheduledDueWorkAsync(database, caseId);
        await ApplyAsync(database, Outbound("talk", At, "Chasing the garage"));
        var talk = await MessageIdAsync(database, "talk");
        await LinkAsync(database, caseId, talk);
        var store = new EfCaseWorkflowStore(Factory(database), new FixedTime(At));
        var chase = new RecordManualCaseChase(store, store, new FixedTime(At));
        var lease = await store.ClaimAsync(new(caseId, 0, Staff, "claim-wa-race"), CancellationToken.None);
        using var gate = new Barrier(2);

        async Task<(bool Recorded, Exception? Error)> AttemptAsync(string key)
        {
            await Task.Yield();
            gate.SignalAndWait(TimeSpan.FromSeconds(30));
            try
            {
                await chase.ExecuteAsync(Record(lease, key, talk), CancellationToken.None);
                return (true, null);
            }
            catch (Exception exception) when (exception is WhatsAppCaseLinkException
                or CaseEditLeaseConflictException
                or CaseEditLeaseExpiredException)
            {
                return (false, exception);
            }
        }

        // Both pass the command's own checks before the message lock. The
        // second finds the lease ended or the link already keeping a chase.
        var results = await Task.WhenAll(AttemptAsync("wa-race-1"), AttemptAsync("wa-race-2"));

        Assert.Single(results, result => result.Recorded);
        var refused = Assert.Single(results, result => !result.Recorded);
        Assert.NotNull(refused.Error);
        Assert.Single(await ChaseIdsAsync(database, caseId));
        Assert.Equal(1, await HistoryCountAsync(database));
        Assert.NotNull((await LinkOfAsync(database, caseId, talk))!.CaseManualChaseId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChaseOrQueryAndAGuardedLinkQueueOnTheMessageBeforeEitherTakesTheCase(bool query)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var none = CancellationToken.None;
        var clock = new FixedTime(At);
        var plain = new EfCaseWorkflowStore(Factory(database), clock);
        CaseEditLease? lease = null;
        if (query)
        {
            await using var db = await database.CreateContextAsync();
            await db.CaseWorkflows.Where(row => row.CaseId == caseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, nameof(CaseLifecycleState.ReportSent)));
        }
        else
        {
            await SeedScheduledDueWorkAsync(database, caseId);
            lease = await plain.ClaimAsync(new(caseId, 0, Staff, "claim-for-chase"), none);
        }

        await ApplyAsync(database, query ? Message("same", At, "Any update?") : Outbound("same", At, "Chasing the garage"));
        var messageId = await MessageIdAsync(database, "same");
        await LinkAsync(database, caseId, messageId);
        var open = new OpenCaseQueryRequest(
            caseId, Staff, "record-query", null, CaseQueryChannel.WhatsApp, "Any update?",
            CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Pav)
            { WhatsAppMessageId = messageId };

        // Hold the message on a third connection. With the old order the
        // Case action could take the workflow while the link held the message.
        // Check where both writers queued, even if SQL chose a retry victim.
        await using var blocker = await database.CreateContextAsync();
        await using var blocked = await blocker.Database.BeginTransactionAsync();
        await WhatsAppMessageEligibility.LockAsync(blocker, [messageId], track: false, none);
        var gate = new LockStatementGate(expected: 2);
        var statements = new SqlStatementCounter();
        var writers = new PooledDbContextFactory<PegasusDbContext>(new DbContextOptionsBuilder<PegasusDbContext>()
            .UseSqlServer(database.ConnectionString).AddInterceptors(statements, gate).Options);
        var links = new EfWhatsAppCaseAssociationStore(writers);
        var workflow = new EfCaseWorkflowStore(writers, clock);
        var linking = links.LinkAsync(new(Staff, caseId, [messageId], null, "guarded-link",
            EligibleOnly: true, ExpectedVersions: new Dictionary<Guid, long> { [messageId] = 1 }), At, none);
        Task action = query
            ? workflow.OpenQueryAsync(open, none)
            : workflow.RecordManualChaseAsync(Record(lease!, "record-chase", messageId), none);
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var waiting = statements.Statements;
        await blocked.CommitAsync();
        await Task.WhenAll(linking, action);

        const string messageLock = "[RetainedWhatsAppMessages] WITH (UPDLOCK, HOLDLOCK, FORCESEEK)";
        Assert.Collection(waiting.Where(sql => sql.Contains("UPDLOCK", StringComparison.Ordinal)),
            sql => Assert.Contains(messageLock, sql, StringComparison.Ordinal),
            sql => Assert.Contains(messageLock, sql, StringComparison.Ordinal));
        Assert.Equal(2, statements.CountContaining(messageLock)); // No deadlock retry.
        Assert.Equal(1, (await linking).AlreadyLinked);
        var standing = await LinkOfAsync(database, caseId, messageId);
        Assert.NotNull(standing);
        Assert.Null(standing.UnlinkedAtUtc);
        await links.UnlinkAsync(new(Staff, caseId, messageId, "No longer relevant", "unlink"), At.AddMinutes(1), none);
        if (query)
        {
            Assert.Equal(standing.CaseQueryId, await plain.OpenQueryAsync(open, none));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM CaseQueries"));
        }
        else
        {
            var replay = await plain.RecordManualChaseAsync(Record(lease!, "record-chase", messageId), none);
            Assert.Equal(1L, replay.Version);
            Assert.Equal(standing.CaseManualChaseId, Assert.Single(await ChaseIdsAsync(database, caseId)));
            Assert.Equal(1, await HistoryCountAsync(database));
        }
    }

    private static ManualChaseRecord Record(CaseEditLease lease, string key, Guid messageId) =>
        new(
            lease.CaseId,
            lease.Version,
            lease.Token,
            Staff,
            key,
            RecordWhatsAppCaseChase.Channel,
            "Oakwood Repairs",
            At,
            "Spoke to the garage",
            WhatsAppMessageId: messageId);

    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var id = Guid.NewGuid();
        context.Add(new CaseEntity
        {
            Id = id,
            PrincipalId = principal.Id,
            SequenceLineageId = principal.SequenceLineageId,
            Year = 2031,
            Sequence = 91,
            Reference = "QDOS31091",
            Type = "inspection",
            InitialState = "NotReady",
            CustodyState = "confirmed",
            CreatedAtUtc = At,
            ConcurrencyToken = Guid.NewGuid()
        });
        context.AddRange(
            new CaseWorkflowEntity { CaseId = id, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid() },
            new CaseDataSnapshotEntity
            {
                WorkId = id, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false, AcceptedAtUtc = At
            },
            new CaseMatchIndexEntity
            {
                CaseId = id, PrincipalCode = "QDOS", DurableClaimToken = null,
                MatchPolicyKey = "principal_case_match", MatchPolicyVersion = 1, UpdatedAtUtc = At
            });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task SeedScheduledDueWorkAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var workflow = await context.CaseWorkflows.Include(item => item.Case).SingleAsync(item => item.CaseId == caseId);
        context.CaseDueWork.Add(new CaseDueWorkEntity
        {
            CaseId = caseId,
            Workflow = workflow,
            MissingMaterialReason = "Waiting for images",
            State = nameof(CaseDueWorkState.Scheduled),
            Version = 0
        });
        await context.SaveChangesAsync();
    }

    private static async Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            "default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ChatJid, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);

    private static WhatsAppMessageInput Message(string id, DateTimeOffset at, string? body) =>
        new(
            id, null, ChatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    /// <summary>A message Collision Engineers sent: what a chase is recorded from.</summary>
    private static WhatsAppMessageInput Outbound(string id, DateTimeOffset at, string? body) =>
        Message(id, at, body) with { FromMe = true };

    /// <summary>Nothing was kept: no chase row, no history entry, the due work unmoved, the link still free.</summary>
    private static async Task AssertNothingRecordedAsync(LocalDbTestDatabase database, Guid caseId, Guid messageId)
    {
        Assert.Empty(await ChaseIdsAsync(database, caseId));
        Assert.Equal(0, await HistoryCountAsync(database));
        Assert.Equal(0L, await database.ScalarAsync<long>($"SELECT Version FROM CaseDueWork WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDueWork WHERE CaseId = '{caseId:D}' AND NextChaseAtUtcTicks IS NOT NULL"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = 'manual_chase_recorded'"));
        Assert.Null((await LinkOfAsync(database, caseId, messageId))!.CaseManualChaseId);
    }

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task LinkAsync(LocalDbTestDatabase database, Guid caseId, Guid messageId, bool ended = false)
    {
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = Staff.SubjectId,
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = "link-" + messageId.ToString("N"),
            UnlinkedAtUtc = ended ? At.AddMinutes(5) : null,
            UnlinkedByActor = ended ? Staff.SubjectId : null
        });
        await context.SaveChangesAsync();
    }

    private static async Task<WhatsAppMessageCaseLinkEntity?> LinkOfAsync(LocalDbTestDatabase database, Guid caseId, Guid messageId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
            .SingleOrDefaultAsync(link => link.CaseId == caseId && link.MessageId == messageId, CancellationToken.None);
    }

    private static async Task<List<Guid>> ChaseIdsAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.CaseManualChases.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Id)
            .ToListAsync(CancellationToken.None);
    }

    private static Task<int> HistoryCountAsync(LocalDbTestDatabase database) =>
        database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chase_recorded'");

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
