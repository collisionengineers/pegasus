using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Worker's two sweeps over the Cases waiting at Not ready. Each runs one
/// Case a page, with the one that may move last in Case id order, so a Case
/// that may not move would keep it from its turn were it selected.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WorkerReadinessSweepTests
{
    /// <summary>
    /// A Case held only by an item its profile no longer asks for moves into
    /// Review, with one line by the system, whether or not its first filing is
    /// done. One still missing an item, one whose model was cleared, one being edited, one staff returned to
    /// Not ready and one whose storage failed do not.
    /// </summary>
    [Fact]
    public async Task ARelaxedRequirementMovesOnTheCasesItAloneHeld()
    {
        using var factory = CreateFactory();
        var cases = await SeedWaitingCasesAsync(factory, 6);
        var (incomplete, edited, returned, unstored, noModel, held) =
            (cases[0], cases[1], cases[2], cases[3], cases[4], cases[5]);
        await ChangeAsync(factory, incomplete, (_, snapshot) =>
        {
            snapshot.Work.Case.InstructionComplete = false;
            CaseReadinessTestData.Set(
                snapshot, CaseDataFieldNames.ClaimantName, CaseDataCodes.Confirmed, string.Empty);
        });
        await ChangeAsync(factory, edited, (workflow, _) =>
            workflow.EditLeaseExpiresAtUtc = IntakeWebApplicationFactory.FixedUtcNow.AddMinutes(5));
        await ChangeAsync(factory, returned, (_, snapshot) => snapshot.CompletenessPolicySatisfied = true);
        await ChangeAsync(factory, unstored, (_, snapshot) => snapshot.Work.Case.CustodyState = "failed");
        await ChangeAsync(factory, noModel, (_, snapshot) => CaseReadinessTestData.Set(
            snapshot, CaseDataFieldNames.VehicleModel, CaseDataCodes.Confirmed, string.Empty));
        Assert.Equal(0, await MoveOnRelaxedAsync(factory));

        await ChangeStartingProfilesAsync(factory, profile => profile.RequireImages = false);

        // Only the one that may move takes a place in a page.
        Assert.Equal([held], await RelaxedCandidatesAsync(factory));
        Assert.Equal(1, await MoveOnRelaxedAsync(factory));
        Assert.Equal(0, await MoveOnRelaxedAsync(factory));
        Assert.Equal([held], await InReviewAsync(factory, cases));
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var line = Assert.Single(await context.CaseWorkflowEvents
            .Where(item => item.EventType == IRelaxedRequirementStore.MovedEventType).ToArrayAsync());
        Assert.Equal(held, line.CaseId);
        Assert.Equal("SystemWorker", line.ActorKind);
        Assert.Equal(line.BeforeVersion + 1, line.AfterVersion);
        Assert.Equal(line.Reason, OperatorLabels.HistoryEvent(line.EventType));
        var snapshot = await context.CaseDataSnapshots.SingleAsync(item => item.WorkId == held);
        Assert.True(snapshot.CompletenessPolicySatisfied);
        Assert.Equal(2, snapshot.CompletenessPolicyVersion);
    }

    /// <summary>A profile edit reaches the Cases of the Principals that use it, and no other's.</summary>
    [Fact]
    public async Task AProfileChangeReachesOnlyItsOwnCases()
    {
        using var factory = CreateFactory();
        var cases = await SeedWaitingCasesAsync(factory, 2);
        var principalId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            context.WorkflowProfiles.Add(new()
            {
                Id = profileId, Name = "Images wanted", Version = 1, RequireImages = true
            });
            await context.SaveChangesAsync();
            var (organizationId, lineageId) = (Guid.NewGuid(), Guid.NewGuid());
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {"Sweep test provider"}, {0L})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {IntakeWebApplicationFactory.FixedUtcNow})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version, WorkflowProfileId) VALUES ({principalId}, {organizationId}, {"ZZSWEEP"}, {lineageId}, {true}, {0L}, {profileId})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Cases SET PrincipalId = {principalId} WHERE Id = {cases[0]}");
        }

        await ChangeStartingProfilesAsync(factory, profile => profile.RequireImages = false);
        Assert.Equal(1, await MoveOnRelaxedAsync(factory));
        Assert.Equal([cases[1]], await InReviewAsync(factory, cases));

        // The other Principal moving to the Default profile reaches its Case too.
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await context.Principals.Where(item => item.Id == principalId).ExecuteUpdateAsync(
                set => set.SetProperty(item => item.WorkflowProfileId, WorkflowProfile.DefaultId));
        }
        Assert.Equal(1, await MoveOnRelaxedAsync(factory));
        Assert.Equal(cases, await InReviewAsync(factory, cases));
    }

    /// <summary>
    /// A Case opened for editing, or asked for its images again, after the
    /// sweep selected it stays where it is: the facts are read under its lock.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeAfterTheSelectionIsReadUnderTheLock(bool opened)
    {
        var selection = new AfterSelection();
        using var factory = CreateFactory(selection);
        var cases = await SeedWaitingCasesAsync(factory, 1);
        await ChangeStartingProfilesAsync(factory, profile => profile.RequireImages = false);
        selection.Act = () => opened
            ? ChangeAsync(factory, cases[0], (workflow, _) =>
                workflow.EditLeaseExpiresAtUtc = IntakeWebApplicationFactory.FixedUtcNow.AddMinutes(5))
            : ChangeStartingProfilesAsync(factory, profile => profile.RequireImages = true);

        Assert.Equal(0, await MoveOnRelaxedAsync(factory));

        Assert.Null(selection.Act);
        Assert.Empty(await InReviewAsync(factory, cases));
    }

    /// <summary>
    /// The garage sweep takes a Garage authorisation and invoice Audit whose
    /// External estimate is stored into Review by the same decision, in its
    /// own words, and leaves the one staff returned where they put it. One
    /// that still lacks an item moves when its profile lets the item go, and
    /// its history says that, not that an estimate was filed.
    /// </summary>
    [Fact]
    public async Task TheGarageSweepMovesOnlyTheAuditsThatWaitedForTheirEstimate()
    {
        using var factory = CreateFactory();
        var cases = await SeedWaitingCasesAsync(factory, 5);
        var (unestimated, shortOfMileage, returned, unstored, complete) =
            (cases[0], cases[1], cases[2], cases[3], cases[4]);
        foreach (var caseId in cases)
        {
            await ChangeAsync(factory, caseId, (_, snapshot) =>
            {
                snapshot.Work.Case.Type = CaseTypeCodes.Audit;
                snapshot.Work.Case.AuditWorkflow = PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode;
                snapshot.Work.Case.ImagesComplete = true;
            });
            if (caseId != unestimated)
            {
                await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
                await CaseReadinessTestData.FileAsync(
                    context,
                    caseId,
                    DocumentSemanticRole.ExternalEstimate,
                    DocumentCustodyStatus.Confirmed,
                    IntakeWebApplicationFactory.FixedUtcNow);
            }
        }
        await ChangeAsync(factory, shortOfMileage, (_, snapshot) => CaseReadinessTestData.Set(
            snapshot, CaseDataFieldNames.VehicleMileage, CaseDataCodes.Confirmed, string.Empty));
        await ChangeAsync(factory, returned, (_, snapshot) => snapshot.CompletenessPolicySatisfied = true);
        await ChangeAsync(factory, unstored, (_, snapshot) => snapshot.Work.Case.CustodyState = "failed");

        // These are the garage sweep's alone.
        Assert.Empty(await RelaxedCandidatesAsync(factory));
        Assert.Equal([complete], await GarageCandidatesAsync(factory));
        Assert.Equal(0, await MoveOnRelaxedAsync(factory));
        Assert.Equal(1, await ReconcileGaragesAsync(factory));
        Assert.Equal(0, await ReconcileGaragesAsync(factory));
        Assert.Equal([complete], await InReviewAsync(factory, cases));

        await ChangeStartingProfilesAsync(factory, profile => profile.RequireVehicleMileage = false);
        Assert.Empty(await GarageCandidatesAsync(factory));
        Assert.Equal([shortOfMileage], await RelaxedCandidatesAsync(factory));
        Assert.Equal(0, await ReconcileGaragesAsync(factory));
        Assert.Equal(1, await MoveOnRelaxedAsync(factory));

        await using var read = await (await factory.DatabaseAsync).CreateContextAsync();
        var lines = await read.CaseWorkflowEvents
            .Where(item => item.EventType == GarageAuthorisationPolicy.RequirementsCompletedEventType
                || item.EventType == IRelaxedRequirementStore.MovedEventType)
            .ToDictionaryAsync(item => item.CaseId, item => item.EventType);
        Assert.Equal(2, lines.Count);
        Assert.Equal(GarageAuthorisationPolicy.RequirementsCompletedEventType, lines[complete]);
        Assert.Equal(IRelaxedRequirementStore.MovedEventType, lines[shortOfMileage]);
    }

    private static async Task<IReadOnlyList<Guid>> RelaxedCandidatesAsync(IntakeWebApplicationFactory factory)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        return await EfCaseWorkflowStore.RelaxedRequirementCandidatesAsync(
            context, IntakeWebApplicationFactory.FixedUtcNow, after: null, limit: 10, CancellationToken.None);
    }

    private static async Task<IReadOnlyList<Guid>> GarageCandidatesAsync(IntakeWebApplicationFactory factory)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        return await CaseGarage.CandidatesAsync(
            context, IntakeWebApplicationFactory.FixedUtcNow, after: null, limit: 10, CancellationToken.None);
    }

    private static IntakeWebApplicationFactory CreateFactory(DbCommandInterceptor? interceptor = null) =>
        new("Development", true, recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: interceptor);

    /// <summary>
    /// Cases at Not ready with no Engineer that lack only their images, their
    /// first filing still to run, in the order a sweep reads them.
    /// </summary>
    private static async Task<Guid[]> SeedWaitingCasesAsync(IntakeWebApplicationFactory factory, int count)
    {
        using var client = IntakeWebDriver.CreateClient(factory);
        var seeded = new List<Guid>();
        for (var index = 0; index < count; index++)
        {
            var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
                factory, client, $"QD21 SW{(char)('A' + index)}", $"SWEEP-{index + 1:D2}");
            seeded.Add(caseId);
            await ChangeAsync(factory, caseId, (workflow, snapshot) =>
            {
                workflow.State = nameof(CaseLifecycleState.NotReady);
                workflow.AssignedEngineerId = null;
                workflow.EditLeaseExpiresAtUtc = null;
                snapshot.CompletenessPolicySatisfied = false;
                snapshot.Work.Case.CustodyState = "pending";
                snapshot.Work.Case.InstructionComplete = true;
                snapshot.Work.Case.ImagesComplete = false;
                CaseReadinessTestData.Set(
                    snapshot, CaseDataFieldNames.VehicleMileage, CaseDataCodes.Confirmed, "41200");
                CaseReadinessTestData.Set(snapshot, CaseDataFieldNames.VehicleMake, CaseDataCodes.Fact, "Ford");
                CaseReadinessTestData.Set(snapshot, CaseDataFieldNames.VehicleModel, CaseDataCodes.Fact, "Focus");
            });
        }

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        return await context.CaseWorkflows.Where(item => seeded.Contains(item.CaseId))
            .OrderBy(item => item.CaseId)
            .Select(item => item.CaseId)
            .ToArrayAsync();
    }

    private static async Task ChangeAsync(
        IntakeWebApplicationFactory factory, Guid caseId, Action<CaseWorkflowEntity, CaseDataSnapshotEntity> change)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        change(
            await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId),
            await EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == caseId));
        await context.SaveChangesAsync();
    }

    private static async Task ChangeStartingProfilesAsync(
        IntakeWebApplicationFactory factory, Action<WorkflowProfileEntity> change)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        await WorkflowProfileTestData.ChangeStartingProfilesAsync(context, change);
    }

    private static async Task<Guid[]> InReviewAsync(IntakeWebApplicationFactory factory, Guid[] cases)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        return await context.CaseWorkflows
            .Where(item => cases.Contains(item.CaseId) && item.State == nameof(CaseLifecycleState.Review))
            .OrderBy(item => item.CaseId)
            .Select(item => item.CaseId)
            .ToArrayAsync();
    }

    private static async Task<int> MoveOnRelaxedAsync(IntakeWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReconcileRelaxedRequirements>()
            .ExecuteAsync(1, CancellationToken.None);
    }

    private static async Task<int> ReconcileGaragesAsync(IntakeWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReconcileGarageWaits>()
            .ExecuteAsync(1, CancellationToken.None);
    }

    /// <summary>Runs <see cref="Act"/> once, between a sweep's selection of its Cases and its first lock.</summary>
    private sealed class AfterSelection : DbCommandInterceptor
    {
        public Func<Task>? Act { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Act is { } act
                && command.CommandText.Contains("TOP(", StringComparison.Ordinal)
                && command.CommandText.Contains("[CompletenessPolicySatisfied]", StringComparison.Ordinal)
                && command.CommandText.Contains("[RequireImages]", StringComparison.Ordinal))
            {
                Act = null;
                await act();
            }

            return result;
        }
    }
}
