using Microsoft.EntityFrameworkCore;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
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
    /// The instruction's vehicle description stands in for an empty make and
    /// model on the estimate, so a change removes it with them (#2991).
    /// </summary>
    [Fact]
    public async Task ARegistrationChangeDropsTheInstructionsVehicleDescription()
    {
        await using var harness = await Harness.CreateAsync(database);
        var engineer = Engineer(harness);
        var initial = await harness.GetRequiredDataAsync();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseDataFields.Add(new CaseDataFieldEntity
            {
                WorkId = harness.CaseId,
                FieldName = CaseDataFieldNames.VehicleDescription,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = "Ford Focus",
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = Guid.NewGuid().ToString("D"),
                SourceLabel = "instruction.pdf",
                PolicyKey = "fixture",
                PolicyVersion = 1
            });
            await context.SaveChangesAsync();
        }
        Assert.Equal("Ford Focus", (await harness.GetRequiredDataAsync()).Vehicle.Description.Current?.Value);
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "description-lease");

        await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "description-change", engineer) with
            {
                ClearVehicleData = true,
                Vehicle = new("BB22 BBB", null, null, null, null)
            }, CancellationToken.None);

        Assert.Null((await harness.GetRequiredDataAsync()).Vehicle.Description.Current);
    }

    /// <summary>
    /// A change save drops the make, model and year its caller posted unless the
    /// caller says it sent them for the new vehicle: the Case page posts every
    /// box, old values included, and a connector sends only what it means.
    /// </summary>
    [Fact]
    public async Task OnlyTheVehicleValuesACallerSaidItSentSurviveARegistrationChange()
    {
        await using var harness = await Harness.CreateAsync(database);
        var engineer = Engineer(harness);
        var initial = await harness.GetRequiredDataAsync();
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "sent-lease");
        var first = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "sent-first", engineer) with
            {
                Vehicle = new("AB12 CDE", "Ford", "Focus", null, null, "2015")
            }, CancellationToken.None);

        // The page: the old boxes come back with the change and are dropped.
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var pageLease = await harness.AcquireLeaseAsync(first.Version, engineer, "sent-page-lease");
        var page = await harness.WorkspaceStore.SaveAsync(
            Request(harness, first.Version, pageLease.Token, "sent-page", engineer) with
            {
                ClearVehicleData = true,
                Vehicle = new("BB22 BBB", "Ford", "Focus", null, null, "2015")
            }, CancellationToken.None);
        var cleared = (await harness.GetRequiredDataAsync()).Vehicle;
        Assert.Null(cleared.Make.Current);
        Assert.Null(cleared.Model.Current);
        Assert.Null(cleared.Year.Current);

        // A connector: what it sent for the new vehicle is recorded, the rest is not.
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var connectorLease = await harness.AcquireLeaseAsync(page.Version, engineer, "sent-connector-lease");
        await harness.WorkspaceStore.SaveAsync(
            Request(harness, page.Version, connectorLease.Token, "sent-connector", engineer) with
            {
                ClearVehicleData = true,
                VehicleValuesSent = CaseVehicleValues.Make,
                VehicleValuesFromCase = CaseVehicleValues.Model | CaseVehicleValues.Year,
                Vehicle = new("CC33 CCC", "Vauxhall", "Corsa", null, null, "2018")
            }, CancellationToken.None);
        var kept = (await harness.GetRequiredDataAsync()).Vehicle;
        Assert.Equal("Vauxhall", kept.Make.Current?.Value);
        Assert.Null(kept.Model.Current);
        Assert.Null(kept.Year.Current);
    }

    /// <summary>
    /// AI research belongs to the vehicle it was done for: research begun or
    /// named for the previous vehicle can arrive after the change.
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
        Guid takenAfter;
        Guid takenBefore;
        Guid namingTheCurrentVehicle;
        Guid namingThePreviousVehicle;
        var current = (await harness.GetRequiredDataAsync()).Vehicle.Registration.Current!.Value;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context, harness.CaseId, harness.CaseId, harness.StaffActor,
                "research-change", "AB12CDE", "BB22BBB", changedAt);
            Guid Research(Guid? requestedJob, DateTimeOffset submittedAt, string recordJson = "{}")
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
                    RecordJson = recordJson,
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
            // Research from the AI job list: the card is the job's own.
            Guid Worked(DateTimeOffset createdAt, DateTimeOffset takenAt)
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
                var job = Job(createdAt);
                var entity = context.AiJobs.Local.Single(item => item.JobId == job);
                entity.TakenAtUtc = takenAt;
                entity.ResultKind = nameof(AiJobResultKind.MarketResearch);
                entity.MarketResearchDocumentOccurrenceId = Guid.NewGuid();
                entity.MarketResearchDocumentVersionId = Guid.NewGuid();
                entity.MarketResearchValuationId = id;
                entity.MarketResearchCompletionHash = new string('C', 64);
                return id;
            }
            askedBefore = Research(Job(before), after);
            askedAfter = Research(Job(after), after);
            sentBefore = Research(null, before);
            takenAfter = Worked(before, after);
            takenBefore = Worked(before, before);
            // A submission closes whatever request was waiting; its record
            // names the vehicle it researched.
            namingTheCurrentVehicle = Research(Job(before), after, """{"researchedVehicle":"works"}""");
            namingThePreviousVehicle = Research(null, after, """{"researchedVehicle":"another"}""");
            await context.SaveChangesAsync();
            Assert.False(await VehicleRegistrationChanges.IsForAnotherVehicleAsync(
                context, harness.CaseId, current, null, CancellationToken.None));
            Assert.True(await VehicleRegistrationChanges.IsForAnotherVehicleAsync(
                context, harness.CaseId, "ZZ99 ZZZ", null, CancellationToken.None));
        }

        var listed = (await new EfValuationStore(harness.Factory).ListForCaseAsync(
                harness.CaseId, CaseWorkSelector.Current, CancellationToken.None))
            .Select(item => item.ValuationId)
            .ToArray();

        Assert.Contains(askedAfter, listed);
        Assert.Contains(takenAfter, listed);
        Assert.Contains(namingTheCurrentVehicle, listed);
        Assert.DoesNotContain(askedBefore, listed);
        Assert.DoesNotContain(sentBefore, listed);
        Assert.DoesNotContain(takenBefore, listed);
        Assert.DoesNotContain(namingThePreviousVehicle, listed);
    }

    /// <summary>
    /// What a change cleared stays in the save's permanent record, though
    /// the History line names the change alone.
    /// </summary>
    [Fact]
    public async Task TheValuesAChangeClearedStayInTheSavesRecord()
    {
        await using var harness = await Harness.CreateAsync(database);
        var initial = await harness.GetRequiredDataAsync();
        var engineer = Engineer(harness);
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "kept-values-lease");
        var first = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "kept-values", engineer) with
            {
                Vehicle = new(
                    "AB12 CDE", null, null, null,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.VehicleVin] = "WVWZZZ1JZXW000001"
                    }),
                Valuation = new([], AssessmentFields: EngineerValue("5000"))
            }, CancellationToken.None);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var changeLease = await harness.AcquireLeaseAsync(first.Version, engineer, "kept-values-change-lease");
        await harness.WorkspaceStore.SaveAsync(
            Request(harness, first.Version, changeLease.Token, "kept-values-change", engineer) with
            {
                ClearVehicleData = true,
                Vehicle = new("BB22 BBB", null, null, null, null)
            }, CancellationToken.None);

        await using var context = await harness.Factory.CreateDbContextAsync();
        var record = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == "case" && item.AggregateId == harness.CaseId.ToString("D")
                && item.CorrelationId == "kept-values-change" && item.EventKind == "case_workspace_saved")
            .SingleAsync();
        using var before = System.Text.Json.JsonDocument.Parse(record.BeforeJson!);
        using var after = System.Text.Json.JsonDocument.Parse(record.AfterJson!);
        Assert.Equal("5000.00", before.RootElement.GetProperty("fields")
            .GetProperty(AssessmentVocabulary.ValueEngineer).GetString());
        Assert.Equal("WVWZZZ1JZXW000001", before.RootElement.GetProperty("fields")
            .GetProperty(AssessmentVocabulary.VehicleVin).GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, after.RootElement.GetProperty("fields")
            .GetProperty(AssessmentVocabulary.ValueEngineer).ValueKind);
        // The line the History shows names the change and not what it cleared.
        Assert.DoesNotContain("Engineer", record.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// A connector's correction that also picked the old registration's
    /// mileage line is the same request when it is sent again, and a changed
    /// pick or unit is not.
    /// </summary>
    [Fact]
    public async Task ARepeatedCorrectionThatPickedTheOldMileageLineIsTheSameRequest()
    {
        await using var harness = await Harness.CreateAsync(database);
        var lookupId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.WorkMileageCandidates.Add(new()
            {
                Id = lookupId, WorkId = harness.CaseId, SourceKind = nameof(MileageCandidateSource.MotEstimate),
                Rank = WorkMileagePolicy.GetRank(MileageCandidateSource.MotEstimate), SourceIdentity = Guid.NewGuid().ToString("D"),
                DataSourceKind = CaseDataCodes.VehicleLookup, DataSourceLabel = "dvsa", Occurrence = "mot-estimate",
                Value = Harness.FixtureMileage, Unit = nameof(VehicleMileageUnit.Miles), ObservedAtUtc = DateTimeOffset.UtcNow,
                Qualifier = nameof(MileageCandidateQualifier.Reading), Registration = "AB12CDE", PolicyKey = "mot-estimate", PolicyVersion = 1
            });
            context.WorkMileageDecisions.Add(new() { Id = Guid.NewGuid(), CandidateId = lookupId, Sequence = 1,
                CheckOutcome = nameof(MileageCheckOutcome.NotCheckedYet), Decision = "Held" });
            await context.SaveChangesAsync();
        }
        var initial = await harness.GetRequiredDataAsync();
        var lease = await harness.AcquireLeaseAsync(initial.Version, harness.StaffActor, "connector-pick-lease");
        const CaseVehicleValues derived = CaseVehicleValues.Make | CaseVehicleValues.Model | CaseVehicleValues.Year
            | CaseVehicleValues.Odometer | CaseVehicleValues.OdometerUnit;
        SaveCaseWorkspaceRequest Correction(Guid pick, CaseWorkspaceOdometer? odometer, CaseOdometerUnit? sent = null) =>
            Request(harness, initial.Version, lease.Token, "connector-pick") with
            {
                MileageSourceId = pick,
                MileageUnchangedSinceOpen = true,
                MileageUnitSent = sent,
                ClearVehicleData = true,
                VehicleValuesFromCase = derived,
                Vehicle = new("BB22 BBB", null, null, odometer, null)
            };

        var first = await harness.WorkspaceStore.SaveAsync(
            Correction(lookupId, new(Harness.FixtureMileage, CaseOdometerUnit.Miles, null)), CancellationToken.None);
        // The pick withdrew the old line: sent again, the figure the Case now
        // gives is empty, and the caller's inputs are what they were.
        var again = await harness.WorkspaceStore.SaveAsync(
            Correction(lookupId, new(null, null, null)), CancellationToken.None);

        Assert.True(again.WasReplay);
        Assert.Equal(first.Version, again.Version);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => harness.WorkspaceStore.SaveAsync(
            Correction(Guid.NewGuid(), new(null, null, null)), CancellationToken.None));
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => harness.WorkspaceStore.SaveAsync(
            Correction(lookupId, new(null, null, null), CaseOdometerUnit.Kilometres), CancellationToken.None));
    }

    /// <summary>
    /// A Glass's card the change blanked is not the Glass's use that the
    /// report discloses, and the report's guide sources do not name the
    /// previous vehicle's cards; a card recorded for the new vehicle is.
    /// </summary>
    [Fact]
    public async Task ABlankedGlassCardIsNotGlassesUseAndANewOneIs()
    {
        await using var harness = await Harness.CreateAsync(database);
        var april = new DateOnly(2030, 4, 1);
        var initial = await harness.GetRequiredDataAsync();
        var engineer = Engineer(harness);
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "glass-first-lease");
        var first = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "glass-first", engineer) with
            {
                Valuation = new([GuideCard(ValuationSource.Glasses, april, 12_500m)])
            }, CancellationToken.None);
        var valuations = new EfValuationStore(harness.Factory);
        var card = Assert.Single(await valuations.ListForCaseAsync(
            harness.CaseId, CaseWorkSelector.Current, CancellationToken.None));
        Assert.True(await UsesGlassesAsync(harness));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var changeLease = await harness.AcquireLeaseAsync(first.Version, engineer, "glass-change-lease");
        var changed = await harness.WorkspaceStore.SaveAsync(
            Request(harness, first.Version, changeLease.Token, "glass-change", engineer) with
            {
                ClearVehicleData = true,
                Vehicle = new("BB22 BBB", null, null, null, null)
            }, CancellationToken.None);

        Assert.False(await UsesGlassesAsync(harness));
        Assert.Empty((await GuideCardsAsync(harness)).Keys);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var againLease = await harness.AcquireLeaseAsync(changed.Version, engineer, "glass-again-lease");
        await harness.WorkspaceStore.SaveAsync(
            Request(harness, changed.Version, againLease.Token, "glass-again", engineer) with
            {
                Valuation = new([GuideCard(ValuationSource.Glasses, april, 14_000m)])
            }, CancellationToken.None);

        Assert.True(await UsesGlassesAsync(harness));
        var named = await GuideCardsAsync(harness);
        Assert.DoesNotContain(card.ValuationId, named.Keys);
        Assert.Equal(ValuationSource.Glasses, Assert.Single(named).Value);
    }

    /// <summary>
    /// A Glass's card holding no figure is not use of Glass's: an empty card
    /// is not stored, a card holding its month alone is stored but not named,
    /// and clearing a recorded card's figures ends the use.
    /// </summary>
    [Fact]
    public async Task AGlassCardWithoutAFigureIsNotGlassesUse()
    {
        await using var harness = await Harness.CreateAsync(database);
        var april = new DateOnly(2030, 4, 1);
        var initial = await harness.GetRequiredDataAsync();
        var engineer = Engineer(harness);
        var monthOnly = GuideCard(ValuationSource.Glasses, april, 12_500m) with
        {
            Mileage = null,
            RetailValue = null,
            TradeValue = null
        };
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "glass-empty-lease");
        var saved = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "glass-empty", engineer) with
            {
                Valuation = new([monthOnly with { GuideMonth = null }, monthOnly])
            }, CancellationToken.None);

        Assert.Equal(april, Assert.Single(await new EfValuationStore(harness.Factory).ListForCaseAsync(
            harness.CaseId, CaseWorkSelector.Current, CancellationToken.None)).Details.GuideMonth);
        Assert.False(await UsesGlassesAsync(harness));
        Assert.False(await ReportUsesGlassesAsync(harness));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var figureLease = await harness.AcquireLeaseAsync(saved.Version, engineer, "glass-figure-lease");
        await harness.WorkspaceStore.SaveAsync(
            Request(harness, saved.Version, figureLease.Token, "glass-figure", engineer) with
            {
                Valuation = new([GuideCard(ValuationSource.Glasses, april, 12_500m)])
            }, CancellationToken.None);

        Assert.True(await UsesGlassesAsync(harness));
        Assert.True(await ReportUsesGlassesAsync(harness));

        // Clearing the figures is a change the report must be marked stale by.
        await using var context = await harness.Factory.CreateDbContextAsync();
        var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
        var cleared = await EfValuationStore.RecordGuideEntriesAsync(
            context, workflow, harness.CaseId, engineer, "glass-cleared", [monthOnly],
            harness.TimeProvider.GetUtcNow(), CancellationToken.None);

        Assert.True(cleared.Before.UsesGlassesValuationGuide);
        Assert.False(cleared.After.UsesGlassesValuationGuide);
    }

    /// <summary>
    /// The values a calculation took from a Glass's card stay on the Case when
    /// the card is cleared, so Glass's is still named until another guide's
    /// card is applied.
    /// </summary>
    [Fact]
    public async Task AClearedBasisCardIsStillGlassesUseUntilAnotherCardIsApplied()
    {
        await using var harness = await Harness.CreateAsync(database);
        var april = new DateOnly(2030, 4, 1);
        var initial = await harness.GetRequiredDataAsync();
        var engineer = Engineer(harness);
        var lease = await harness.AcquireLeaseAsync(initial.Version, engineer, "basis-glass-lease");
        var applied = await harness.WorkspaceStore.SaveAsync(
            Request(harness, initial.Version, lease.Token, "basis-glass", engineer) with
            {
                Valuation = new(
                    [GuideCard(ValuationSource.Glasses, april, 12_500m)],
                    new ValuationCalculationSelection(Guid.Empty, false, null, [], 0m)
                    {
                        GuideSource = ValuationSource.Glasses,
                    },
                    EngineerValue("12500"))
            }, CancellationToken.None);
        Assert.Single(await new EfValuationStore(harness.Factory).ListAppliedAsync(
            harness.CaseId, CaseWorkSelector.Current, CancellationToken.None));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var clearLease = await harness.AcquireLeaseAsync(applied.Version, engineer, "basis-clear-lease");
        var cleared = await harness.WorkspaceStore.SaveAsync(
            Request(harness, applied.Version, clearLease.Token, "basis-clear", engineer) with
            {
                Valuation = new([GuideCard(ValuationSource.Glasses, april, 12_500m) with
                {
                    RetailValue = null,
                    TradeValue = null
                }])
            }, CancellationToken.None);

        Assert.True(await UsesGlassesAsync(harness));
        Assert.True(await ReportUsesGlassesAsync(harness));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var bregoLease = await harness.AcquireLeaseAsync(cleared.Version, engineer, "basis-brego-lease");
        await harness.WorkspaceStore.SaveAsync(
            Request(harness, cleared.Version, bregoLease.Token, "basis-brego", engineer) with
            {
                Valuation = new(
                    [GuideCard(ValuationSource.Brego, april, 11_000m)],
                    new ValuationCalculationSelection(Guid.Empty, false, null, [], 0m)
                    {
                        GuideSource = ValuationSource.Brego,
                    },
                    EngineerValue("11000"))
            }, CancellationToken.None);

        Assert.False(await UsesGlassesAsync(harness));
        Assert.False(await ReportUsesGlassesAsync(harness));
    }

    private static async Task<bool> ReportUsesGlassesAsync(Harness harness)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        return (await EfAssessmentReportProjectionSource.GuidesOfAsync(context, harness.CaseId, CancellationToken.None))
            .Guides.UsesGlassesValuationGuide;
    }

    private static async Task<bool> UsesGlassesAsync(Harness harness)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        return (await EfValuationStore.ReadReportDependenciesAsync(context, harness.CaseId, CancellationToken.None))
            .UsesGlassesValuationGuide;
    }

    private static async Task<IReadOnlyDictionary<Guid, ValuationSource>> GuideCardsAsync(Harness harness)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        return (await EfAssessmentReportProjectionSource.GuidesOfAsync(context, harness.CaseId, CancellationToken.None))
            .ByCard;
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
