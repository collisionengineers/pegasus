using Microsoft.EntityFrameworkCore;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Infrastructure.Persistence;
using Harness = Pegasus.IntegrationTests.CaseDataCompletenessPersistenceTests.CaseDataHarness;

namespace Pegasus.IntegrationTests;

/// <summary>What a registration change leaves behind, and what counts after it.</summary>
public sealed partial class CaseWorkspacePersistenceTests
{
    [Fact]
    public async Task ACardRecordedAfterARegistrationChangeIsANewOne()
    {
        await using var harness = await Harness.CreateAsync(database);
        var april = new DateOnly(2030, 4, 1);
        var initial = await harness.GetRequiredDataAsync();
        var engineer = Engineer(harness);
        ValuationDetails[] entries =
        [
            GuideCard(ValuationSource.Glasses, april, 12_500m),
            GuideCard(ValuationSource.ManualMarketResearch, april, 13_000m)
        ];
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "old-cards-lease");
        var first = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "old-cards", engineer) with
            {
                Valuation = new(entries)
            }, CancellationToken.None);
        var valuations = new EfValuationStore(harness.Factory);
        var old = await valuations.ListForCaseAsync(harness.CaseId, CaseWorkSelector.Current, CancellationToken.None);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var changeLease = await harness.AcquireLeaseAsync(first.Version, engineer, "swap-lease");
        var changed = await harness.WorkspaceStore.SaveAsync(
            Request(harness, first.Version, changeLease.Token, "swap", engineer) with
            {
                ClearVehicleData = true,
                Vehicle = new("BB22 BBB", null, null, null, null)
            }, CancellationToken.None);
        Assert.Empty(await valuations.ListForCaseAsync(
            harness.CaseId, CaseWorkSelector.Current, CancellationToken.None));

        // The same figures typed for the new vehicle are recorded for it.
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var againLease = await harness.AcquireLeaseAsync(changed.Version, engineer, "new-cards-lease");
        await harness.WorkspaceStore.SaveAsync(
            Request(harness, changed.Version, againLease.Token, "new-cards", engineer) with
            {
                Valuation = new(entries)
            }, CancellationToken.None);

        var current = await valuations.ListForCaseAsync(
            harness.CaseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(2, current.Count);
        Assert.Empty(current.Select(item => item.ValuationId).Intersect(old.Select(item => item.ValuationId)));
    }

    /// <summary>
    /// AI research counts from when it was asked for: research asked for the
    /// previous vehicle can arrive after the change.
    /// </summary>
    [Fact]
    public async Task ResearchAskedForThePreviousVehicleIsNotCurrentWheneverItArrives()
    {
        await using var harness = await Harness.CreateAsync(database);
        var changedAt = harness.TimeProvider.GetUtcNow();
        var before = changedAt.AddHours(-1);
        var after = changedAt.AddHours(1);
        Guid askedBefore;
        Guid askedAfter;
        Guid sentBefore;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context, harness.CaseId, harness.CaseId, harness.StaffActor,
                "research-change", "AB12CDE", "BB22BBB", changedAt);
            Guid Research(Guid? requestedJob, DateTimeOffset submittedAt)
            {
                var id = Guid.NewGuid();
                context.CaseValuations.Add(new()
                {
                    Id = id,
                    WorkId = harness.CaseId,
                    Source = nameof(ValuationSource.AiMarketResearch),
                    Date = new DateOnly(2030, 5, 6),
                    Time = new TimeOnly(10, 30),
                    GuideMonth = new DateOnly(2030, 4, 1),
                    RetailValue = 9_000m,
                    RecordedBy = "research",
                    RecordedAtUtc = after
                });
                context.MarketResearchSubmissions.Add(new()
                {
                    Id = Guid.NewGuid(),
                    CaseId = harness.CaseId,
                    OperationKey = $"research-{id:N}",
                    InputHash = new string('A', 64),
                    SubmittedBy = "research",
                    SubmittedAtUtc = submittedAt,
                    Review = nameof(MarketResearchReview.Accepted),
                    GuideMonth = new DateOnly(2030, 4, 1),
                    ProposedValue = 9_000m,
                    RecordJson = "{}",
                    ValuationId = id,
                    ClosedAiJobId = requestedJob
                });
                return id;
            }
            Guid Job(DateTimeOffset createdAt)
            {
                var id = Guid.NewGuid();
                context.AiJobs.Add(new()
                {
                    JobId = id,
                    Kind = nameof(AiJobKind.MarketResearch),
                    SubjectKind = nameof(AiJobSubjectKind.Case),
                    SubjectId = harness.CaseId,
                    SubjectReference = "research",
                    Instruction = "research",
                    State = nameof(AiJobState.Completed),
                    OperationKey = $"job-{id:N}",
                    RequestHash = new string('B', 64),
                    CreatedByKind = nameof(ActorKind.Staff),
                    CreatedBy = harness.StaffActor.SubjectId,
                    CreatedAtUtc = createdAt,
                    ExpiresAtUtc = createdAt.AddDays(1)
                });
                return id;
            }
            askedBefore = Research(Job(before), after);
            askedAfter = Research(Job(after), after);
            sentBefore = Research(null, before);
            await context.SaveChangesAsync();
        }

        var listed = (await new EfValuationStore(harness.Factory).ListForCaseAsync(
                harness.CaseId, CaseWorkSelector.Current, CancellationToken.None))
            .Select(item => item.ValuationId)
            .ToArray();

        Assert.Contains(askedAfter, listed);
        Assert.DoesNotContain(askedBefore, listed);
        Assert.DoesNotContain(sentBefore, listed);
    }

    [Fact]
    public async Task EmptyingTheRegistrationIsAChangeAndTheNextRegistrationIsNot()
    {
        await using var harness = await Harness.CreateAsync(database);
        var initial = await harness.GetRequiredDataAsync();
        var engineer = Engineer(harness);
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "empty-plate-lease");
        var emptied = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "empty-plate", engineer) with
            {
                ClearVehicleData = true,
                Vehicle = new(null, null, null, null, null)
            }, CancellationToken.None);
        Assert.Null(emptied.Data.Vehicle.Registration.Current);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var nextLease = await harness.AcquireLeaseAsync(emptied.Version, engineer, "next-plate-lease");
        var next = await harness.WorkspaceStore.SaveAsync(
            Request(harness, emptied.Version, nextLease.Token, "next-plate", engineer) with
            {
                Vehicle = new("CC33 CCC", "Ford", null, null, null)
            }, CancellationToken.None);
        Assert.Equal("Ford", next.Data.Vehicle.Make.Current?.Value);

        await using var context = await harness.Factory.CreateDbContextAsync();
        var lines = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == harness.CaseId && item.EventType == "case_workspace_saved")
            .OrderBy(item => item.AfterVersion)
            .Select(item => item.Reason)
            .ToListAsync();
        Assert.StartsWith(
            "Registration changed from AB12CDE to —; vehicle details, valuations and Experian check cleared.",
            lines[^2],
            StringComparison.Ordinal);
        Assert.DoesNotContain("Registration changed from", lines[^1], StringComparison.Ordinal);
    }

    /// <summary>
    /// The change clears the Engineer's Value, so the salvage matrix takes its
    /// own figure away and puts one back when the new value holds a band; a
    /// person's own salvage figure stays.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARegistrationChangeLeavesSalvageToItsOwnRule(bool typedByAPerson)
    {
        await using var harness = await Harness.CreateAsync(database);
        Guid principalId;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            principalId = await context.Cases
                .Where(item => item.Id == harness.CaseId)
                .Select(item => item.PrincipalId)
                .SingleAsync();
        }
        async Task SetMatrixAsync(string? json)
        {
            await using var context = await harness.Factory.CreateDbContextAsync();
            await context.Principals
                .Where(item => item.Id == principalId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SalvageMatrixJson, json));
        }

        // The class shares one database: the Principal's matrix is put back.
        await SetMatrixAsync(EfOrganizationAdministration.ToSalvageMatrixJson(SalvageMatrix.Normalize(
        [
            new("S", 0.01m, 9999999.99m, 2m)
        ])));
        try
        {
            var initial = await harness.GetRequiredDataAsync();
            var engineer = Engineer(harness);
            var fields = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Outcome] = "total_loss",
                [AssessmentVocabulary.SalvageCategory] = "S",
                [AssessmentVocabulary.ValueEngineer] = "4000.00"
            };
            if (typedByAPerson)
            {
                fields[AssessmentVocabulary.SalvageValue] = "300.00";
            }
            var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "salvage-first-lease");
            var first = await new EfCaseAssessmentStore(harness.Factory, harness.TimeProvider).SaveAsync(
                new(harness.CaseId, initial.Version, engineer, "salvage-first", "Salvage.", lease.Token, fields),
                CancellationToken.None);

            harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
            var changeLease = await harness.AcquireLeaseAsync(first.CaseVersion, engineer, "salvage-change-lease");
            var changed = await harness.WorkspaceStore.SaveAsync(
                Request(harness, first.CaseVersion, changeLease.Token, "salvage-change", engineer) with
                {
                    ClearVehicleData = true,
                    Vehicle = new("BB22 BBB", null, null, null, null)
                }, CancellationToken.None);
            Assert.Equal(
                typedByAPerson ? "300.00" : null,
                changed.Assessment.Field(AssessmentVocabulary.SalvageValue)?.Value);

            harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
            var revalueLease = await harness.AcquireLeaseAsync(changed.Version, engineer, "salvage-revalue-lease");
            var revalued = await harness.WorkspaceStore.SaveAsync(
                Request(harness, changed.Version, revalueLease.Token, "salvage-revalue", engineer) with
                {
                    Valuation = new([], AssessmentFields: EngineerValue("6000.00"))
                }, CancellationToken.None);
            Assert.Equal(
                typedByAPerson ? "300.00" : "120.00",
                revalued.Assessment.Field(AssessmentVocabulary.SalvageValue)?.Value);
        }
        finally
        {
            await SetMatrixAsync(null);
        }
    }
}
