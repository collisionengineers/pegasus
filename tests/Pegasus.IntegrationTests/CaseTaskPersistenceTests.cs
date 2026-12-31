using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class CaseTaskPersistenceTests
{
    [Fact]
    public async Task TaskMutationsFailClosedWithoutTheCurrentActorsActiveLease()
    {
        await using var harness = await Harness.CreateAsync();
        var taskId = Guid.NewGuid();
        var lease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-task-denials"),
            default);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, taskId, 0, harness.UserActor, "task-missing-lease", ""),
            default));
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, taskId, 0, harness.UserActor, "task-wrong-token", "not-the-token"),
            default));
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, taskId, 0, harness.AdministratorActor, "task-wrong-holder", lease.Token),
            default));

        // A lapsed lease carries on only while nobody claims the Case; once a
        // colleague has it, the lapsed token is no authority.
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1)));
        await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.AdministratorActor, "claim-task-after-lapse"),
            default);
        await Assert.ThrowsAsync<CaseEditLeaseConflictException>(() => harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, taskId, 0, harness.UserActor, "task-expired-lease", lease.Token),
            default));

        Assert.Equal(0L, await harness.CountAsync("CaseTasks"));
        Assert.Equal(0L, await harness.CountHistoryAsync("case_task"));
    }
    public static IEnumerable<object[]> TerminalTaskMutations
    {
        get
        {
            CaseLifecycleState[] states =
            [
                CaseLifecycleState.SourceEmailUnlinked,
                CaseLifecycleState.PrincipalCancelled,
                CaseLifecycleState.CollisionEngineersRejected,
                CaseLifecycleState.CreatedInError
            ];
            string[] mutations = ["create", "assign", "complete", "cancel"];
            foreach (var state in states)
            {
                foreach (var mutation in mutations)
                {
                    yield return [state, mutation];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(TerminalTaskMutations))]
    public async Task EveryTaskMutationRequiresAReasonedReopenFromActualTerminalStates(
        CaseLifecycleState terminalState,
        string mutation)
    {
        await using var harness = await Harness.CreateAsync();
        var existingTaskId = Guid.NewGuid();
        await harness.SeedOpenTaskAsync(existingTaskId);
        await harness.SetWorkflowStateAsync(harness.TaskCaseId, terminalState);
        var lease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.AdministratorActor, $"claim-{terminalState}-{mutation}"),
            default);

        Task<CaseTaskRecord> execute = mutation switch
        {
            "create" => harness.CreateTask.ExecuteAsync(
                CreateRequest(
                    harness,
                    Guid.NewGuid(),
                    0,
                    harness.AdministratorActor,
                    $"terminal-{terminalState}-{mutation}",
                    lease.Token),
                default),
            "assign" => harness.AssignTask.ExecuteAsync(
                new(
                    harness.TaskCaseId,
                    existingTaskId,
                    0,
                    0,
                    harness.AdministratorActor,
                    $"terminal-{terminalState}-{mutation}",
                    "A closed case cannot change task assignment",
                    lease.Token,
                    harness.EngineerId),
                default),
            "complete" => harness.CompleteTask.ExecuteAsync(
                new(
                    harness.TaskCaseId,
                    existingTaskId,
                    0,
                    0,
                    harness.AdministratorActor,
                    $"terminal-{terminalState}-{mutation}",
                    "A closed case cannot complete a task",
                    lease.Token),
                default),
            "cancel" => harness.CancelTask.ExecuteAsync(
                new(
                    harness.TaskCaseId,
                    existingTaskId,
                    0,
                    0,
                    harness.AdministratorActor,
                    $"terminal-{terminalState}-{mutation}",
                    "A closed case cannot cancel a task",
                    lease.Token),
                default),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        var error = await Assert.ThrowsAsync<CaseTerminalMutationException>(() => execute);
        Assert.Equal(harness.TaskCaseId, error.CaseId);
        Assert.Contains("reopen", error.Message, StringComparison.OrdinalIgnoreCase);
        var retained = Assert.Single(
            await harness.TaskQueries.ListAsync(harness.TaskCaseId, default));
        Assert.Equal(existingTaskId, retained.Id);
        Assert.Equal(CaseTaskState.Open, retained.State);
        Assert.Equal(0, retained.Version);
        Assert.Equal(0L, await harness.CountHistoryAsync("case_task"));
    }


    [Theory]
    [InlineData(CaseClosureOutcome.PrincipalCancelled)]
    [InlineData(CaseClosureOutcome.CollisionEngineersRejected)]
    public async Task CloseWithAnOpenTaskCommitsAndLeavesTheTaskOpen(
        CaseClosureOutcome outcome)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedOpenTaskAsync(Guid.NewGuid());
        var lease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, $"claim-close-{outcome}"),
            default);

        var closed = await harness.WorkflowStore.CloseAsync(
            new(
                harness.TaskCaseId,
                0,
                harness.UserActor,
                $"close-{outcome}",
                "Close a Case that still has an open task",
                lease.Token,
                outcome),
            default);

        Assert.Equal(outcome.ToString(), closed.State.ToString());
        Assert.Equal(outcome, closed.ClosureOutcome);
        // A rejected close also records that no rejection e-mail was sent,
        // which moves the Case's version on once more.
        Assert.Equal(
            outcome == CaseClosureOutcome.CollisionEngineersRejected ? 2L : 1L,
            closed.Version);
        Assert.Equal(1L, await harness.CountStateAsync(CaseTaskState.Open));
    }

    /// <summary>
    /// A closed Case's page reads its open tasks although no report was ever
    /// sent.
    /// </summary>
    [Fact]
    public async Task AClosedUnsentCaseReadsItsOpenTasksOnItsPageFrame()
    {
        await using var harness = await Harness.CreateAsync();
        var taskId = Guid.NewGuid();
        await harness.SeedOpenTaskAsync(taskId);
        var queries = harness.Services.GetRequiredService<ICaseQueryStore>();
        var open = await queries.GetPageFrameAsync(harness.TaskCaseId, default);
        Assert.Empty(open!.OpenTasks!);

        var lease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-close-read"),
            default);
        await harness.WorkflowStore.CloseAsync(
            new(
                harness.TaskCaseId,
                0,
                harness.UserActor,
                "close-read",
                "Close a Case that still has an open task",
                lease.Token,
                CaseClosureOutcome.PrincipalCancelled),
            default);

        var closed = await queries.GetPageFrameAsync(harness.TaskCaseId, default);
        Assert.Equal(taskId, Assert.Single(closed!.OpenTasks!).Id);
    }

    [Fact]
    public async Task CloseAsCreatedInErrorStillRequiresTheCorrectedPrincipalReplacement()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.SeedOpenTaskAsync(Guid.NewGuid());
        var lease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-close-created-in-error"),
            default);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.WorkflowStore.CloseAsync(
                new(
                    harness.TaskCaseId,
                    0,
                    harness.UserActor,
                    "close-created-in-error",
                    "Close a Case as Created in error without the replacement",
                    lease.Token,
                    CaseClosureOutcome.CreatedInError),
                default));

        Assert.Equal(
            "Created in error requires the atomic corrected-principal replacement action.",
            error.Message);
        var retained = await harness.WorkflowStore.GetAsync(harness.TaskCaseId, default);
        Assert.Equal(CaseLifecycleState.Review, retained?.State);
        Assert.Equal(0, retained?.Version);
    }

    /// <summary>
    /// A1-07: the quick detail asks whether any task is open with one
    /// exists read; only an Open task answers yes.
    /// </summary>
    [Fact]
    public async Task HasOpenAnswersYesOnlyWhileATaskIsOpen()
    {
        await using var harness = await Harness.CreateAsync();

        Assert.False(await harness.TaskQueries.HasOpenAsync(harness.TaskCaseId, default));

        var taskId = Guid.NewGuid();
        await harness.SeedOpenTaskAsync(taskId);
        Assert.True(await harness.TaskQueries.HasOpenAsync(harness.TaskCaseId, default));
        Assert.False(await harness.TaskQueries.HasOpenAsync(harness.FindingCaseId, default));

        await harness.ExecuteSqlAsync($"UPDATE CaseTasks SET State = 'Completed' WHERE Id = '{taskId:D}'");
        Assert.False(await harness.TaskQueries.HasOpenAsync(harness.TaskCaseId, default));
    }

    [Fact]
    public async Task ConcurrentTaskCreationAndClosureUnderOneLeaseCommitExactlyOne()
    {
        await using var harness = await Harness.CreateAsync();
        var lease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-create-close-race"),
            default);
        var create = harness.CreateTask.ExecuteAsync(
            CreateRequest(
                harness,
                Guid.NewGuid(),
                0,
                harness.UserActor,
                "race-task-create",
                lease.Token),
            default);
        var close = harness.WorkflowStore.CloseAsync(
            new(
                harness.TaskCaseId,
                0,
                harness.UserActor,
                "race-case-close",
                "Exercise task creation and closure serialization",
                lease.Token,
                CaseClosureOutcome.PrincipalCancelled),
            default);

        await Assert.ThrowsAnyAsync<Exception>(() => Task.WhenAll(create, close));
        Assert.NotEqual(create.IsCompletedSuccessfully, close.IsCompletedSuccessfully);

        var workflow = await harness.WorkflowStore.GetAsync(
            harness.TaskCaseId,
            default);
        var current = Assert.IsType<CaseWorkflowRecord>(workflow);
        var tasks = await harness.TaskQueries.ListAsync(
            harness.TaskCaseId,
            default);
        if (CaseLifecycleRules.IsTerminal(current.State))
        {
            Assert.DoesNotContain(tasks, item => item.State == CaseTaskState.Open);
        }
        else
        {
            Assert.Equal(CaseLifecycleState.Review, current.State);
            Assert.Single(tasks, item => item.State == CaseTaskState.Open);
        }
    }

    [Fact]
    public async Task TaskTransitionsAreVersionedReplaySafeAndPermanent()
    {
        await using var harness = await Harness.CreateAsync();
        var firstTaskId = Guid.NewGuid();
        var secondTaskId = Guid.NewGuid();

        var createLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-task-create"),
            default);
        var createRequest = CreateRequest(
            harness,
            firstTaskId,
            0,
            harness.UserActor,
            "task-create",
            createLease.Token,
            harness.EngineerId);
        var created = await harness.CreateTask.ExecuteAsync(createRequest, default);
        var immediateReplay = await harness.CreateTask.ExecuteAsync(createRequest, default);

        Assert.Equal(created, immediateReplay);
        Assert.Equal(CaseTaskState.Open, created.State);
        Assert.Equal(harness.EngineerId, created.AssigneeId);
        Assert.Equal(0, created.Version);
        Assert.Equal(1, created.CaseVersion);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => harness.CreateTask.ExecuteAsync(
            createRequest with { Description = "A different task payload" },
            default));

        var assignLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, created.CaseVersion, harness.UserActor, "claim-task-reassign"),
            default);
        // Under a proven lease only a version the Case has not reached is
        // refused; an older one is system work having moved it.
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => harness.AssignTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                firstTaskId,
                created.CaseVersion + 1,
                created.Version,
                harness.UserActor,
                "task-stale-case",
                "Exercise the case concurrency gate",
                assignLease.Token,
                harness.AdministratorId),
            default));
        var reassigned = await harness.AssignTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                firstTaskId,
                created.CaseVersion,
                created.Version,
                harness.UserActor,
                "task-reassign",
                "Move the task to another staff member",
                assignLease.Token,
                harness.AdministratorId),
            default);
        Assert.Equal(harness.AdministratorId, reassigned.AssigneeId);
        Assert.Equal(1, reassigned.Version);

        var unassignLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, reassigned.CaseVersion, harness.AdministratorActor, "claim-task-unassign"),
            default);
        var unassigned = await harness.AssignTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                firstTaskId,
                reassigned.CaseVersion,
                reassigned.Version,
                harness.AdministratorActor,
                "task-unassign",
                "Return the task to the shared queue",
                unassignLease.Token,
                null),
            default);
        Assert.Null(unassigned.AssigneeId);
        Assert.Equal(2, unassigned.Version);

        var completeLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, unassigned.CaseVersion, harness.EngineerActor, "claim-task-complete"),
            default);
        var taskConflict = await Assert.ThrowsAsync<CaseTaskVersionConflictException>(
            () => harness.CompleteTask.ExecuteAsync(
                new(
                    harness.TaskCaseId,
                    firstTaskId,
                    unassigned.CaseVersion,
                    unassigned.Version - 1,
                    harness.EngineerActor,
                    "task-stale-task",
                    "Exercise the task concurrency gate",
                    completeLease.Token),
                default));
        Assert.Equal(unassigned.Version, taskConflict.ActualVersion);
        var completed = await harness.CompleteTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                firstTaskId,
                unassigned.CaseVersion,
                unassigned.Version,
                harness.EngineerActor,
                "task-complete",
                "The work has been completed",
                completeLease.Token),
            default);
        Assert.Equal(CaseTaskState.Completed, completed.State);
        Assert.Equal(3, completed.Version);

        var secondCreateLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, completed.CaseVersion, harness.UserActor, "claim-second-task-create"),
            default);
        var second = await harness.CreateTask.ExecuteAsync(
            CreateRequest(
                harness,
                secondTaskId,
                completed.CaseVersion,
                harness.UserActor,
                "second-task-create",
                secondCreateLease.Token),
            default);
        var cancelLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, second.CaseVersion, harness.UserActor, "claim-second-task-cancel"),
            default);
        var cancelled = await harness.CancelTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                secondTaskId,
                second.CaseVersion,
                second.Version,
                harness.UserActor,
                "second-task-cancel",
                "The work is no longer required",
                cancelLease.Token),
            default);
        Assert.Equal(CaseTaskState.Cancelled, cancelled.State);

        var closeLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, cancelled.CaseVersion, harness.UserActor, "claim-case-close"),
            default);
        var closeRequest = new CloseCaseRequest(
            harness.TaskCaseId,
            cancelled.CaseVersion,
            harness.UserActor,
            "case-close",
            "The provider cancelled this case",
            closeLease.Token,
            CaseClosureOutcome.PrincipalCancelled);
        var closed = await harness.CloseCase.ExecuteAsync(closeRequest, default);
        var closeReplay = await harness.CloseCase.ExecuteAsync(closeRequest, default);
        Assert.Equal(closed, closeReplay);

        var lateCreateReplay = await harness.CreateTask.ExecuteAsync(createRequest, default);
        Assert.Equal(created, lateCreateReplay);
        var lateAssignReplay = await harness.AssignTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                firstTaskId,
                created.CaseVersion,
                created.Version,
                harness.UserActor,
                "task-reassign",
                "Move the task to another staff member",
                assignLease.Token,
                harness.AdministratorId),
            default);
        var lateCompleteReplay = await harness.CompleteTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                firstTaskId,
                unassigned.CaseVersion,
                unassigned.Version,
                harness.EngineerActor,
                "task-complete",
                "The work has been completed",
                completeLease.Token),
            default);
        var lateCancelReplay = await harness.CancelTask.ExecuteAsync(
            new(
                harness.TaskCaseId,
                secondTaskId,
                second.CaseVersion,
                second.Version,
                harness.UserActor,
                "second-task-cancel",
                "The work is no longer required",
                cancelLease.Token),
            default);
        Assert.Equal(reassigned, lateAssignReplay);
        Assert.Equal(completed, lateCompleteReplay);
        Assert.Equal(cancelled, lateCancelReplay);
        Assert.Equal(2L, await harness.CountAsync("CaseTasks"));
        Assert.Equal(6L, await harness.CountHistoryAsync("case_task"));
        Assert.Equal(1L, await harness.CountStateAsync(CaseTaskState.Completed));
        Assert.Equal(1L, await harness.CountStateAsync(CaseTaskState.Cancelled));
        Assert.Equal(1L, await harness.CountCaseAsync(harness.TaskCaseId));
    }

    [Fact]
    public async Task ATaskScheduledForALaterStageWaitsAndOpensWhenTheCaseReachesIt()
    {
        await using var harness = await Harness.CreateAsync();
        var taskId = Guid.NewGuid();
        var createLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-scheduled-create"),
            default);

        var created = await harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, taskId, 0, harness.UserActor, "scheduled-create", createLease.Token)
                with
                {
                    ScheduledStage = CaseLifecycleState.ReportPreparation,
                    TakesOverNextAction = true
                },
            default);

        Assert.Equal(CaseTaskState.Scheduled, created.State);
        Assert.Equal(CaseLifecycleState.ReportPreparation, created.ScheduledStage);
        Assert.True(created.TakesOverNextAction);
        Assert.Equal(0L, await harness.CountStateAsync(CaseTaskState.Open));
        Assert.False(await harness.TaskQueries.HasOpenAsync(harness.TaskCaseId, default));
        Assert.Null(await harness.TaskQueries.FindTakeoverAsync(harness.TaskCaseId, default));

        var transitionLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, created.CaseVersion, harness.UserActor, "claim-scheduled-transition"),
            default);
        await harness.TransitionCase.ExecuteAsync(
            new(
                harness.TaskCaseId,
                created.CaseVersion,
                harness.UserActor,
                "scheduled-transition",
                "Hand the Case to the Engineer",
                transitionLease.Token,
                CaseTransitionDestination.ReportPreparation),
            default);

        var opened = Assert.Single(await harness.TaskQueries.ListAsync(harness.TaskCaseId, default));
        Assert.Equal(CaseTaskState.Open, opened.State);
        Assert.Equal(1L, opened.Version);
        Assert.Equal(1L, await harness.CountHistoryAsync("case_task", "case_task_opened"));
        var takeover = await harness.TaskQueries.FindTakeoverAsync(harness.TaskCaseId, default);
        Assert.Equal(taskId, takeover?.Id);
    }

    [Theory]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.NotReady)]
    public async Task ATaskScheduledForTheCurrentOrAPassedStageOpensAtOnce(CaseLifecycleState stage)
    {
        await using var harness = await Harness.CreateAsync();
        var createLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-reached-create"),
            default);

        var created = await harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, Guid.NewGuid(), 0, harness.UserActor, "reached-create", createLease.Token)
                with { ScheduledStage = stage },
            default);

        Assert.Equal(CaseTaskState.Open, created.State);
        Assert.Equal(stage, created.ScheduledStage);
    }

    [Fact]
    public async Task ClosingACaseCancelsTheTasksStillWaitingForAStage()
    {
        await using var harness = await Harness.CreateAsync();
        var taskId = Guid.NewGuid();
        var createLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-waiting-create"),
            default);
        var created = await harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, taskId, 0, harness.UserActor, "waiting-create", createLease.Token)
                with { ScheduledStage = CaseLifecycleState.ReportSent },
            default);
        Assert.Equal(CaseTaskState.Scheduled, created.State);

        var closeLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, created.CaseVersion, harness.UserActor, "claim-waiting-close"),
            default);
        await harness.CloseCase.ExecuteAsync(
            new CloseCaseRequest(
                harness.TaskCaseId,
                created.CaseVersion,
                harness.UserActor,
                "waiting-close",
                "The provider cancelled this case",
                closeLease.Token,
                CaseClosureOutcome.PrincipalCancelled),
            default);

        var cancelled = Assert.Single(await harness.TaskQueries.ListAsync(harness.TaskCaseId, default));
        Assert.Equal(CaseTaskState.Cancelled, cancelled.State);
        Assert.Equal(1L, await harness.CountHistoryAsync("case_task", "case_task_cancelled"));
    }

    [Fact]
    public async Task TheTakeoverIsTheOldestOpenTaskThatTakesOver()
    {
        await using var harness = await Harness.CreateAsync();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var firstLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, 0, harness.UserActor, "claim-takeover-first"),
            default);
        var first = await harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, firstId, 0, harness.UserActor, "takeover-first", firstLease.Token)
                with { TakesOverNextAction = true },
            default);
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var secondLease = await harness.Leases.ClaimAsync(
            new(harness.TaskCaseId, first.CaseVersion, harness.UserActor, "claim-takeover-second"),
            default);
        await harness.CreateTask.ExecuteAsync(
            CreateRequest(harness, secondId, first.CaseVersion, harness.UserActor, "takeover-second", secondLease.Token)
                with { TakesOverNextAction = true },
            default);

        var takeover = await harness.TaskQueries.FindTakeoverAsync(harness.TaskCaseId, default);

        Assert.Equal(firstId, takeover?.Id);
        Assert.True(takeover?.TakesOverNextAction);
    }

    private static CreateCaseTaskRequest CreateRequest(
        Harness harness,
        Guid taskId,
        long caseVersion,
        ActionActor actor,
        string operationKey,
        string leaseToken,
        Guid? assigneeId = null) =>
        new(
            harness.TaskCaseId,
            taskId,
            caseVersion,
            actor,
            operationKey,
            "The task is required for case progression",
            leaseToken,
            "Review the retained case material",
            assigneeId);

    private sealed class Harness : IAsyncDisposable
    {
        private static readonly DateTimeOffset StartUtc =
            new(2026, 7, 30, 9, 0, 0, TimeSpan.Zero);
        private readonly LocalDbTestDatabase database;
        private readonly AsyncServiceScope scope;

        private Harness(
            LocalDbTestDatabase database,
            AsyncServiceScope scope,
            MutableCaseTimeProvider timeProvider,
            Guid taskCaseId,
            Guid findingCaseId,
            Guid administratorId,
            Guid engineerId,
            Guid userId)
        {
            this.database = database;
            this.scope = scope;
            TimeProvider = timeProvider;
            TaskCaseId = taskCaseId;
            FindingCaseId = findingCaseId;
            AdministratorId = administratorId;
            EngineerId = engineerId;
            UserId = userId;
            AdministratorActor = ActionActor.Staff(administratorId, [StaffRole.Administrator]);
            EngineerActor = ActionActor.Staff(engineerId, [StaffRole.Engineer]);
            UserActor = ActionActor.Staff(userId, [StaffRole.User]);

            var services = scope.ServiceProvider;
            Leases = services.GetRequiredService<CaseEditLeases>();
            WorkflowStore = services.GetRequiredService<ICaseWorkflowStore>();
            TaskQueries = services.GetRequiredService<ICaseTaskQueries>();
            CreateTask = services.GetRequiredService<ICreateCaseTask>();
            AssignTask = services.GetRequiredService<IAssignCaseTask>();
            CompleteTask = services.GetRequiredService<ICompleteCaseTask>();
            CancelTask = services.GetRequiredService<ICancelCaseTask>();
            TransitionCase = services.GetRequiredService<ITransitionCase>();
            CloseCase = services.GetRequiredService<ICloseCase>();
        }

        public MutableCaseTimeProvider TimeProvider { get; }
        public IServiceProvider Services => scope.ServiceProvider;
        public Guid TaskCaseId { get; }
        public Guid FindingCaseId { get; }
        public Guid AdministratorId { get; }
        public Guid EngineerId { get; }
        public Guid UserId { get; }
        public ActionActor AdministratorActor { get; }
        public ActionActor EngineerActor { get; }
        public ActionActor UserActor { get; }
        public CaseEditLeases Leases { get; }
        public ICaseWorkflowStore WorkflowStore { get; }
        public ICaseTaskQueries TaskQueries { get; }
        public ICreateCaseTask CreateTask { get; }
        public IAssignCaseTask AssignTask { get; }
        public ICompleteCaseTask CompleteTask { get; }
        public ICancelCaseTask CancelTask { get; }
        public ITransitionCase TransitionCase { get; }
        public ICloseCase CloseCase { get; }

        public Task ExecuteSqlAsync(string sql) => database.ExecuteAsync(sql);
        public Task<T> ScalarAsync<T>(string sql) => database.ScalarAsync<T>(sql);

        public static async Task<Harness> CreateAsync()
        {
            var timeProvider = new MutableCaseTimeProvider(StartUtc);
            var database = await LocalDbTestDatabase.CreateAsync(
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(timeProvider);
                    services.RemoveAll<ICaseCustody>();
                    services.AddSingleton<ICaseCustody, HarnessCustody>();
                });
            try
            {
                var administratorId = Guid.NewGuid();
                var engineerId = Guid.NewGuid();
                var userId = Guid.NewGuid();
                await using var seedScope = database.CreateAsyncScope();
                var principal = await SeededPrincipals.QdosAsync(seedScope.ServiceProvider);
                var organizationId = principal.OrganizationId;
                var lineageId = principal.SequenceLineageId;
                var principalId = principal.Id;
                var taskCaseId = Guid.NewGuid();
                var findingCaseId = Guid.NewGuid();

                await using (var context = await database.CreateContextAsync())
                {
                    var engineerRoleId = await context.Roles
                        .Where(role => role.NormalizedName == "ENGINEER")
                        .Select(role => role.Id)
                        .SingleAsync();
                    context.Users.AddRange(
                        Staff(administratorId, "administrator"),
                        Staff(engineerId, "engineer"),
                        Staff(userId, "user"));
                    context.UserRoles.Add(new IdentityUserRole<Guid>
                    {
                        UserId = engineerId,
                        RoleId = engineerRoleId
                    });
                    await context.SaveChangesAsync();
                    await InsertReceiptAsync(context, Guid.Parse("10000000-0000-0000-0000-000000000001"), 1);
                    await InsertReceiptAsync(context, Guid.Parse("10000000-0000-0000-0000-000000000002"), 2);
                    await InsertCaseAsync(
                        context,
                        taskCaseId,
                        principalId,
                        lineageId,
                        Guid.Parse("10000000-0000-0000-0000-000000000001"),
                        "QDOS26001",
                        "inspection",
                        1);
                    await InsertCaseAsync(
                        context,
                        findingCaseId,
                        principalId,
                        lineageId,
                        Guid.Parse("10000000-0000-0000-0000-000000000002"),
                        "QDOS26002",
                        "inspection_and_audit",
                        2);
                    await context.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO CaseWorkflows (CaseId, State, AssignedEngineerId, Version, ConcurrencyToken) VALUES ({taskCaseId}, {nameof(CaseLifecycleState.Review)}, {engineerId}, {0L}, {Guid.NewGuid()})");
                    await context.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO CaseWorkflows (CaseId, State, AssignedEngineerId, Version, ConcurrencyToken) VALUES ({findingCaseId}, {nameof(CaseLifecycleState.Review)}, {engineerId}, {0L}, {Guid.NewGuid()})");
                }

                var scope = database.CreateAsyncScope();
                return new(
                    database,
                    scope,
                    timeProvider,
                    taskCaseId,
                    findingCaseId,
                    administratorId,
                    engineerId,
                    userId);
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public Task SeedOpenTaskAsync(Guid taskId) => database.ExecuteAsync(
            $"INSERT INTO CaseTasks (Id, CaseId, Description, State, Version, ConcurrencyToken, CreatedAtUtc) VALUES ('{taskId:D}', '{TaskCaseId:D}', 'Retained open task', 'Open', 0, '{Guid.NewGuid():D}', '2031-05-06T10:30:00+00:00')");

        public Task<long> CountAsync(string table) => database.ScalarAsync<long>(
            table == "CaseTasks"
                ? "SELECT COUNT_BIG(*) FROM CaseTasks"
                : throw new ArgumentOutOfRangeException(nameof(table)));

        public Task<long> CountHistoryAsync(string aggregateType, string? eventKind = null) =>
            database.ScalarAsync<long>(
                eventKind is null
                    ? $"SELECT COUNT_BIG(*) FROM ActionHistory WHERE AggregateType = '{aggregateType}'"
                    : $"SELECT COUNT_BIG(*) FROM ActionHistory WHERE AggregateType = '{aggregateType}' AND EventKind = '{eventKind}'");

        public Task<long> CountStateAsync(CaseTaskState state) => database.ScalarAsync<long>(
            $"SELECT COUNT_BIG(*) FROM CaseTasks WHERE State = '{state}'");

        public Task<long> CountCaseAsync(Guid caseId) => database.ScalarAsync<long>(
            $"SELECT COUNT_BIG(*) FROM Cases WHERE Id = '{caseId:D}'");

        public Task SetCaseVersionAsync(Guid caseId, long version) => database.ExecuteAsync(
            $"UPDATE Cases SET Version = {version} WHERE Id = '{caseId:D}'");

        public Task<long> ReadCaseVersionAsync(Guid caseId) => database.ScalarAsync<long>(
            $"SELECT Version FROM Cases WHERE Id = '{caseId:D}'");

        public Task<long> ReadWorkflowVersionAsync(Guid caseId) => database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

        public Task SetWorkflowStateAsync(Guid caseId, CaseLifecycleState state) => database.ExecuteAsync(
            $"UPDATE CaseWorkflows SET State = '{state}' WHERE CaseId = '{caseId:D}'");

        public async ValueTask DisposeAsync()
        {
            await scope.DisposeAsync();
            await database.DisposeAsync();
        }

        private static PegasusIdentityUser Staff(Guid id, string suffix) => new()
        {
            Id = id,
            UserName = $"{suffix}@example.test",
            NormalizedUserName = $"{suffix.ToUpperInvariant()}@EXAMPLE.TEST",
            Email = $"{suffix}@example.test",
            NormalizedEmail = $"{suffix.ToUpperInvariant()}@EXAMPLE.TEST",
            EmailConfirmed = true,
            IsEnabled = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };

        private sealed class HarnessCustody : ICaseCustody
        {
            public Task<CaseCustodyRoot> CreateCaseRootAsync(
                Guid caseId, string caseReference, string creationOwnerToken, string operationKey,
                CancellationToken cancellationToken) => Task.FromResult(
                    new CaseCustodyRoot(caseId, $"case-{caseReference}", caseReference));

            public Task<CaseCustodyRoot> GetExistingCaseRootAsync(
                Guid caseId,
                string caseReference,
                CancellationToken cancellationToken) => Task.FromResult(
                    new CaseCustodyRoot(caseId, $"case-{caseReference}", caseReference));

            public Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
                CaseCustodyRoot root, IntakeSourceCustodyReference source, string operationKey,
                CancellationToken cancellationToken) => Task.FromResult(
                    new CustodyDocumentVersion(root.CaseId, "source", source.SourceHash, "fixture"));

            public Task<string> CreateAuditReferenceFolderAsync(
                CaseCustodyRoot root, string auditReference, string creationOwnerToken, string operationKey,
                CancellationToken cancellationToken) => Task.FromResult($"{root.RemoteId}/{auditReference}");
        }

        private static async Task InsertCaseAsync(
            PegasusDbContext context,
            Guid caseId,
            Guid principalId,
            Guid lineageId,
            Guid receiptId,
            string reference,
            string caseType,
            int sequence)
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, OriginIntakeReceiptId, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2026}, {sequence}, {reference}, {caseType}, {"review"}, {"pending"}, {receiptId}, {true}, {true}, {StartUtc}, {0L}, {Guid.NewGuid()})");
            await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        }

        private static async Task InsertReceiptAsync(
            PegasusDbContext context,
            Guid receiptId,
            int sequence)
        {
            var sourceHash = sequence.ToString("X64", System.Globalization.CultureInfo.InvariantCulture);
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeReceipts (Id, SourceFileName, MediaType, SourceLength, SourceHash, SourceChannel, ExternalReceiptToken, ReceivedAtUtc, ProcessedAtUtc, SourceReaderKey, SourceReaderVersion, Version, Decision, DecisionReason, EvidenceJson, FieldsJson, OcrCandidatesJson) VALUES ({receiptId}, {$"case-task-{sequence}.eml"}, {"message/rfc822"}, {1L}, {sequence.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)}, {"manual_upload"}, {$"case-task-{sequence}"}, {StartUtc}, {StartUtc}, {"case-task-test-reader"}, {"1"}, {0L}, {"case_created"}, {"Case task persistence fixture"}, {"{\"version\":1,\"data\":[]}"}, {"{\"version\":1,\"data\":[]}"}, {"{\"version\":1,\"data\":[]}"})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAssets (Id, IntakeReceiptId, SourceLabel, FileName, MediaType, Kind, Disposition, ContentLength, ContentHash, StorageKey) VALUES ({Guid.NewGuid()}, {receiptId}, {"Original instruction"}, {$"case-task-{sequence}.eml"}, {"message/rfc822"}, {"source"}, {"source"}, {1L}, {sourceHash}, {$"fixture-source-{sequence}"})");
        }
    }

    private sealed class MutableCaseTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan interval) => utcNow = utcNow.Add(interval);
    }
}
