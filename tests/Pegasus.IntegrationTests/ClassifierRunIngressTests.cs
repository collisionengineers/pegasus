using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Mcp;
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The classifier's record of its own runs over real
/// HTTP: the Automation Actor opens a run and closes it once with its
/// messages, a repeat of either stage changes nothing, the tool sits in the
/// mail scope, and a member of staff signed in from Pegasus Desktop is
/// refused it.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class ClassifierRunIngressTests
{
    private const string Tool = "pegasus_classifier_run_record";

    [Fact]
    public async Task TheAutomationActorOpensARunAndClosesItOnceWithItsMessages()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var client = host.CreateClient();
        var database = await factory.DatabaseAsync;
        var runId = Guid.NewGuid();
        var key = runId.ToString("N");

        var casesOnly = await RequestTokenAsync(client, AutomationMcp.CasesScope);
        using (var denied = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, Tool, Open(runId, key))))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.MailScope);
        }

        var token = await RequestTokenAsync(client, AllScopes);
        using (var opened = await PostMcpAsync(client, token, ToolCallPayload(2, Tool, Open(runId, key))))
        {
            var result = await ReadStructuredContentAsync(opened);
            Assert.Equal(runId, result.GetProperty("runId").GetGuid());
            Assert.Equal("open", result.GetProperty("stage").GetString());
            Assert.False(result.GetProperty("isReplay").GetBoolean());
            // An open run has no finish, which the result leaves out.
            Assert.False(
                result.TryGetProperty("finishedAtUtc", out var finished)
                && finished.ValueKind != System.Text.Json.JsonValueKind.Null);
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(3, Tool, Open(runId, key))))
        {
            Assert.True((await ReadStructuredContentAsync(again)).GetProperty("isReplay").GetBoolean());
        }

        var linked = Guid.NewGuid();
        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(4, Tool, Close(runId, key, linked))))
        {
            var result = await ReadStructuredContentAsync(closed);
            Assert.False(result.GetProperty("isReplay").GetBoolean());
            Assert.Equal($"mcp:run-close:{key}", result.GetProperty("correlationId").GetString());
            Assert.True(result.GetProperty("finishedAtUtc").GetDateTimeOffset() >= result.GetProperty("startedAtUtc").GetDateTimeOffset());
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(5, Tool, Close(runId, key, linked))))
        {
            Assert.True((await ReadStructuredContentAsync(again)).GetProperty("isReplay").GetBoolean());
        }

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{runId}' AND FinishedAtUtc IS NOT NULL "
            + "AND OutcomeKind = 'Completed' AND Acted = 2 AND RecordedBy = 'pegasus-automation'"));
        Assert.Equal(3, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{runId}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{runId}' AND Action = 'Linked' "
            + $"AND CaseId = '{linked}' AND CaseReference = 'QDOS26002' AND Reason = 'The registration matches.'"));
        // Each call is recorded in Action logs under its own key.
        Assert.Equal(4, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = '{AutomationMcpAuditor.AutomationAggregateType}' "
            + $"AND EventKind = '{Tool}' AND AggregateId = '{runId}' AND Outcome = 'Succeeded'"));
    }

    [Fact]
    public async Task ACloseWhoseOpenNeverArrivedRecordsTheRunAndAnUnknownActIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var client = host.CreateClient();
        var database = await factory.DatabaseAsync;
        var token = await RequestTokenAsync(client, AllScopes);
        var runId = Guid.NewGuid();
        var key = runId.ToString("N");

        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(1, Tool, new
        {
            runId,
            stage = "close",
            operationKey = $"mcp:run-close:{key}",
            facts = Facts(),
            result = Result("success", [new { messageId = Guid.NewGuid(), action = "archived" }])
        })))
        {
            // The result is read as raw JSON, whose apostrophes are escaped.
            Assert.Contains("archived\\u0027 is not an act the classifier records.", await ReadErrorTextAsync(unknown), StringComparison.Ordinal);
        }

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ClassifierRuns"));

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(2, Tool, Close(runId, key, Guid.NewGuid()))))
        {
            Assert.False((await ReadStructuredContentAsync(closed)).GetProperty("isReplay").GetBoolean());
        }

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{runId}' AND StartedAtUtc < FinishedAtUtc"));
    }

    [Fact]
    public async Task AWhatsAppRunIsRecordedFromTheWhatsAppScopeAndItsIdentifierKeepsItsSource()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var client = host.CreateClient();
        var database = await factory.DatabaseAsync;
        var runId = Guid.NewGuid();
        var key = runId.ToString("N");
        var message = Guid.NewGuid();

        // The mail scope alone cannot record a WhatsApp run, the WhatsApp scope alone a mail run, and no other source exists.
        var mailOnly = await RequestTokenAsync(client, AutomationMcp.MailScope);
        var whatsappOnly = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        using (var wrongSource = await PostMcpAsync(client, mailOnly, ToolCallPayload(1, Tool, Open(runId, key, "whatsapp"))))
        {
            Assert.Contains(
                "A whatsapp run is recorded by a caller holding the automation.whatsapp scope.",
                await ReadErrorTextAsync(wrongSource),
                StringComparison.Ordinal);
        }

        using (var noSource = await PostMcpAsync(client, whatsappOnly, ToolCallPayload(2, Tool, Open(runId, key, null))))
        {
            Assert.Contains(
                "A mail run is recorded by a caller holding the automation.mail scope.",
                await ReadErrorTextAsync(noSource),
                StringComparison.Ordinal);
        }

        using (var unknown = await PostMcpAsync(client, whatsappOnly, ToolCallPayload(3, Tool, Open(runId, key, "phone"))))
        {
            // The result is read as raw JSON, whose apostrophes are escaped.
            Assert.Contains("\\u0027source\\u0027 must be mail or whatsapp.", await ReadErrorTextAsync(unknown), StringComparison.Ordinal);
        }

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ClassifierRuns"));

        // Opened and closed from the WhatsApp scope, with a mark among its acts.
        using (var opened = await PostMcpAsync(client, whatsappOnly, ToolCallPayload(4, Tool, Open(runId, key, "whatsapp"))))
        {
            Assert.False((await ReadStructuredContentAsync(opened)).GetProperty("isReplay").GetBoolean());
        }

        // The identifier is that run's: a mail close under it is refused, not read as a replay.
        using (var otherSource = await PostMcpAsync(client, mailOnly, ToolCallPayload(5, Tool, Close(runId, key, message, "mail"))))
        {
            Assert.Contains(
                "The run is already recorded as a whatsapp run, so a mail run cannot use its identifier.",
                await ReadErrorTextAsync(otherSource),
                StringComparison.Ordinal);
        }

        using (var closed = await PostMcpAsync(client, whatsappOnly, ToolCallPayload(6, Tool, Close(runId, key, message, "whatsapp"))))
        {
            Assert.False((await ReadStructuredContentAsync(closed)).GetProperty("isReplay").GetBoolean());
        }

        using (var again = await PostMcpAsync(client, whatsappOnly, ToolCallPayload(7, Tool, Open(runId, key, "whatsapp"))))
        {
            Assert.True((await ReadStructuredContentAsync(again)).GetProperty("isReplay").GetBoolean());
        }

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{runId}' AND Source = 'whatsapp' AND FinishedAtUtc IS NOT NULL AND Acted = 1"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{runId}' AND Action = 'Marked' AND Category = 'NoCaseNeeded'"));
    }

    [Fact]
    public async Task TwoClosesOfOneRunRaceToOneClosedRunAndAcrossSourcesTheLoserIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IClassifierRunStore>();
        var database = await factory.DatabaseAsync;
        var at = DateTimeOffset.UtcNow;

        async Task<(ClassifierRunRecorded? Recorded, Exception? Error)> CloseAsync(Guid runId, ClassifierRunSource source, Barrier gate)
        {
            await Task.Yield();
            gate.SignalAndWait(TimeSpan.FromSeconds(30));
            try
            {
                return (await store.CloseAsync(Closing(runId, source, at), CancellationToken.None), null);
            }
            catch (Exception exception) when (exception is InvalidOperationException)
            {
                return (null, exception);
            }
        }

        // Two closes of one mail run, neither open having arrived: one closes, the other reads it closed.
        var sameId = Guid.NewGuid();
        var sameGate = new Barrier(2);
        var same = await Task.WhenAll(CloseAsync(sameId, ClassifierRunSource.Mail, sameGate), CloseAsync(sameId, ClassifierRunSource.Mail, sameGate));
        Assert.All(same, result => Assert.Null(result.Error));
        Assert.Contains(same, result => result.Recorded!.IsReplay);
        Assert.Contains(same, result => !result.Recorded!.IsReplay);
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{sameId}' AND FinishedAtUtc IS NOT NULL"));
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{sameId}'"));

        // The same race across sources: whichever gets there first keeps the identifier, and the other is refused.
        var acrossId = Guid.NewGuid();
        var acrossGate = new Barrier(2);
        var across = await Task.WhenAll(
            CloseAsync(acrossId, ClassifierRunSource.Mail, acrossGate),
            CloseAsync(acrossId, ClassifierRunSource.WhatsApp, acrossGate));
        Assert.Single(across, result => result.Error is null);
        var refused = Assert.Single(across, result => result.Error is not null);
        Assert.Contains("cannot use its identifier", refused.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{acrossId}' AND FinishedAtUtc IS NOT NULL"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenRunClosesRaceWithoutOverwritingTheWinner(bool withItems)
    {
        var gate = new CloseUpdateGate();
        using var factory = new IntakeWebApplicationFactory("Development", true, saveChangesInterceptor: gate);
        using var host = WithAutomationMcp(factory);
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IClassifierRunStore>();
        var database = await factory.DatabaseAsync;
        var at = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        var first = Closing(runId, ClassifierRunSource.Mail, at.AddMinutes(1));
        var second = Closing(runId, ClassifierRunSource.Mail, at.AddMinutes(2));
        if (!withItems)
        {
            first = first with { Result = first.Result with { Items = [] } };
            second = second with { Result = second.Result with { Items = [] } };
        }

        await store.OpenAsync(new(runId, first.Facts, first.RecordedBy, at), CancellationToken.None);
        var closes = await Task.WhenAll(
            store.CloseAsync(first, CancellationToken.None),
            store.CloseAsync(second, CancellationToken.None));

        Assert.Equal(2, gate.Contexts.Count);
        Assert.Equal(1, closes.Count(close => !close.IsReplay));
        Assert.Equal(1, closes.Count(close => close.IsReplay));
        var winner = Assert.Single(closes, close => !close.IsReplay);
        var loser = Assert.Single(closes, close => close.IsReplay);
        Assert.Equal(winner.FinishedAtUtc, loser.FinishedAtUtc);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{runId}' AND FinishedAtUtc = '{winner.FinishedAtUtc:O}'"));
        Assert.Equal(withItems ? 1 : 0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{runId}'"));
        if (withItems)
        {
            var expected = winner.FinishedAtUtc == first.AtUtc ? first.Result.Items[0].MessageId : second.Result.Items[0].MessageId;
            Assert.Equal(1, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{runId}' AND MessageId = '{expected}'"));
        }
    }

    [Fact]
    public async Task CancelledCloseLeavesTheOpenRunAndNoItems()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IClassifierRunStore>();
        var database = await factory.DatabaseAsync;
        var at = DateTimeOffset.UtcNow;
        var closing = Closing(Guid.NewGuid(), ClassifierRunSource.Mail, at.AddMinutes(1));
        await store.OpenAsync(new(closing.RunId, closing.Facts, closing.RecordedBy, at), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CloseAsync(closing, cancellation.Token));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{closing.RunId}' AND FinishedAtUtc IS NULL"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{closing.RunId}'"));
    }

    [Fact]
    public async Task FailedPopulatedCloseRollsBackRunAndItemsThenCanBeRetried()
    {
        var failure = new FailCloseCommand();
        using var factory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: failure);
        using var host = WithAutomationMcp(factory);
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IClassifierRunStore>();
        var database = await factory.DatabaseAsync;
        var at = DateTimeOffset.UtcNow;
        var closing = Closing(Guid.NewGuid(), ClassifierRunSource.Mail, at.AddMinutes(1));
        await store.OpenAsync(new(closing.RunId, closing.Facts, closing.RecordedBy, at), CancellationToken.None);

        await Assert.ThrowsAsync<DbUpdateException>(() => store.CloseAsync(closing, CancellationToken.None));
        Assert.True(failure.Triggered);

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRuns WHERE Id = '{closing.RunId}' AND FinishedAtUtc IS NULL"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{closing.RunId}'"));
        var saved = await store.CloseAsync(closing, CancellationToken.None);
        Assert.False(saved.IsReplay);
        Assert.Equal(closing.AtUtc, saved.FinishedAtUtc);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ClassifierRunItems WHERE RunId = '{closing.RunId}' AND MessageId = '{closing.Result.Items[0].MessageId}'"));
    }

    private sealed class FailCloseCommand : DbCommandInterceptor
    {
        private int remaining = 1;
        public bool Triggered { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [ClassifierRunItems]", StringComparison.Ordinal)
                && Interlocked.Exchange(ref remaining, 0) == 1)
            {
                Triggered = true;
                command.CommandText += "\n;THROW 51000, 'Injected classifier close failure', 1;";
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CloseUpdateGate : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<Guid, byte> Contexts { get; } = new();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var context = eventData.Context;
            if (context is not null && context.ChangeTracker.Entries<ClassifierRunEntity>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.FinishedAtUtc is not null))
            {
                Contexts.TryAdd(context.ContextId.InstanceId, 0);
                if (Contexts.Count == 2)
                {
                    ready.TrySetResult();
                }
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    private static ClassifierRunClosing Closing(Guid runId, ClassifierRunSource source, DateTimeOffset at) =>
        new(
            runId,
            new(false, "claude-sonnet-5-5", 20, 10, 2m, "1.0.0", source),
            "pegasus-automation",
            at,
            new("success", 1, 0, false, 0, 1, 0, 0, 4, 0.1m, 1000, null, null,
            [
                new ClassifierRunItem(Guid.NewGuid(), ClassifierRunAction.Linked, null, Guid.NewGuid(), "QDOS26002", "Matches.", null, at)
            ]),
            ClassifierRunOutcome.Completed,
            1);

    [Fact]
    public async Task AMemberOfStaffSignedInFromPegasusDesktopIsRefusedTheClassifiersRecord()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithDesktopSignIn(factory);
        using var desktop = CreateConnector(host);
        var (_, token) = await SignedInStaffAsync(host, desktop, "desktop-classifier", StaffRole.Administrator);
        var database = await factory.DatabaseAsync;
        var runId = Guid.NewGuid();

        using (var refused = await PostMcpAsync(desktop, token, ToolCallPayload(1, Tool, Open(runId, runId.ToString("N")))))
        {
            Assert.Contains(
                OperatorLabels.DesktopSignIn.ActionNotAllowed,
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ClassifierRuns"));
    }

    private static object Facts(string? source = null) => source is null
        ? new
        {
            dryRun = false,
            model = "claude-sonnet-5-5",
            batch = 20,
            scanPages = 10,
            maxBudgetUsd = 2,
            agentVersion = "1.0.0"
        }
        : new
        {
            dryRun = false,
            model = "claude-sonnet-5-5",
            batch = 20,
            scanPages = 10,
            maxBudgetUsd = 2,
            agentVersion = "1.0.0",
            source
        };

    private static object Open(Guid runId, string key, string? source = null) => new
    {
        runId,
        stage = "open",
        operationKey = $"mcp:run-open:{key}",
        facts = Facts(source)
    };

    private static object Close(Guid runId, string key, Guid linkedCaseId, string? source = null) => new
    {
        runId,
        stage = "close",
        operationKey = $"mcp:run-close:{key}",
        facts = Facts(source),
        result = source is null
            ? Result("success",
            [
                new { messageId = Guid.NewGuid(), action = "classified", category = "cancellation", reason = "The sender cancels." },
                new
                {
                    messageId = Guid.NewGuid(),
                    action = "linked",
                    caseId = (Guid?)linkedCaseId,
                    caseReference = "QDOS26002",
                    reason = "The registration matches."
                },
                new { messageId = Guid.NewGuid(), action = "left", reason = "Already a cancellation." }
            ])
            : Result("success",
            [
                new { messageId = linkedCaseId, action = "marked", category = "NoCaseNeeded", reason = "Chatter." }
            ])
    };

    private static object Result(string outcome, object[] items) => new
    {
        outcome,
        eligible = items.Length,
        awaitingDecision = 0,
        candidatesHidden = false,
        hiddenRuns = 0,
        verdicts = items.Length,
        failed = 0,
        deferred = 0,
        turns = 9,
        costUsd = 0.1234,
        durationMs = 61_000,
        summary = "Three e-mails: one cancellation, one link, one left.",
        items
    };
}
