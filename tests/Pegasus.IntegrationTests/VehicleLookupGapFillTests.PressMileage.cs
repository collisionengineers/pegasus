using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Case page's lookup button checks the figures already kept for the
/// mileage against the MOT history it brought, as an automatic answer does.
/// </summary>
public sealed partial class VehicleLookupGapFillTests
{
    /// <summary>
    /// A figure the MOT history rules out leaves the box, with everything that
    /// follows from it, and a repeated press does none of it twice.
    /// </summary>
    [Fact]
    public async Task APressEmptiesAStandingMileageThatFailsTheCheckOnce()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 50_000);
        var (generationId, _) = await SeedGenerationsAsync(database, caseId);
        var lease = await ClaimPressLeaseAsync(database, caseId, "fail-claim");

        var press = await RecordPressAsync(database, caseId, lease, "fail-press");

        Assert.Null(await AcceptedMileageAsync(database, caseId));
        Assert.Equal(lease.Version + 1, press.Version);
        Assert.Equal(press.Version, await CaseVersionAsync(database, caseId));
        Assert.NotNull(press.SessionLease);
        Assert.NotEqual(lease.Token, press.SessionLease!.Token);
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}'"));
        // The answer's own MOT figure is the person's to tick, and so is
        // every other value it gave.
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageCandidates WHERE WorkId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName IN ('vehicle_make', 'vehicle_model', 'vehicle_year')"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}'"));
        await using (var context = await database.CreateContextAsync())
        {
            var recorded = Assert.Single(await PressEventsAsync(context, caseId));
            Assert.Equal(Staff.SubjectId, recorded.ActorSubjectId);
            Assert.Equal("Vehicle lookup outcome recorded.", recorded.Reason);
            Assert.Equal(lease.Version, recorded.BeforeVersion);
            Assert.Equal(press.Version, recorded.AfterVersion);
        }
        var decisions = await DecisionCountAsync(database, caseId);

        // The repeated press still names the version and lease it began with.
        var repeated = await RecordPressAsync(database, caseId, lease, "fail-press");

        Assert.Equal(press.Observation.Id, repeated.Observation.Id);
        Assert.Equal(press.Version, repeated.Version);
        Assert.Equal(press.SessionLease!.Token, repeated.SessionLease?.Token);
        Assert.Equal(press.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal(decisions, await DecisionCountAsync(database, caseId));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));
        await using var after = await database.CreateContextAsync();
        Assert.Single(await PressEventsAsync(after, caseId));
    }

    /// <summary>A figure that passes stays, and nothing on the Case moves.</summary>
    [Fact]
    public async Task APressLeavesAMileageThatPassesTheCheckAndTheCasesVersion()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 125_000);
        var (generationId, _) = await SeedGenerationsAsync(database, caseId);
        var lease = await ClaimPressLeaseAsync(database, caseId, "pass-claim");

        var press = await RecordPressAsync(database, caseId, lease, "pass-press");

        Assert.Equal("125000", await AcceptedMileageAsync(database, caseId));
        Assert.Equal(lease.Version, press.Version);
        Assert.Equal(lease.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal(lease.Token, press.SessionLease?.Token);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
        await using var context = await database.CreateContextAsync();
        Assert.Empty(await PressEventsAsync(context, caseId));
        // The verdict itself is kept beside the figure.
        var verdict = await LatestDecisionAsync(context, caseId);
        Assert.Equal(nameof(MileageCheckOutcome.Passed), verdict.CheckOutcome);
        Assert.Equal(press.Observation.Id, verdict.ObservationId);
    }

    /// <summary>
    /// A kept figure an earlier history ruled out comes back when the history
    /// the press brought allows it.
    /// </summary>
    [Fact]
    public async Task APressPutsBackAKeptMileageThatNowPassesTheCheck()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 125_000);
        MotTestObservation[] lower =
        [
            new(new(2024, 9, 25), "PASSED", null, 30_000, VehicleMileageUnit.Miles),
            new(new(2025, 9, 25), "PASSED", null, 40_000, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, motHistory: lower);
        Assert.Null(await AcceptedMileageAsync(database, caseId));
        var lease = await ClaimPressLeaseAsync(database, caseId, "back-claim");

        var press = await RecordPressAsync(database, caseId, lease, "back-press");

        Assert.Equal("125000", await AcceptedMileageAsync(database, caseId));
        Assert.Equal(lease.Version + 1, press.Version);
    }

    /// <summary>
    /// What staff typed or emptied, and the mileage of a Case whose report was
    /// sent, stand whatever the check says.
    /// </summary>
    [Theory]
    [InlineData("typed", "60000")]
    [InlineData("emptied", null)]
    [InlineData("sent", "50000")]
    public async Task APressLeavesAProtectedMileageAlone(string protection, string? kept)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 50_000);
        if (protection == "sent")
        {
            await using var context = await database.CreateContextAsync();
            var evidence = new CaseReportSentEvidenceEntity
            {
                Id = Guid.NewGuid(), MailboxIdentity = "fixture", SentFolderIdentity = "sent",
                ImmutableItemIdentity = "press-sent", InternetMessageIdentity = "press-sent@test.invalid",
                ConversationIdentity = "conversation", ReplyChainIdentity = "reply-chain", SourceOccurrenceIdentity = "press-sent",
                SourceSha256 = new string('A', 64), MimeSha256 = new string('B', 64), SentAtUtc = FixedUtcNow,
                DiscoveredAtUtc = FixedUtcNow, DiscoveredByKind = nameof(ActorKind.SystemWorker), DiscoveredBySubjectId = "test",
                RetentionOperationKey = "press-sent", RetentionRequestHash = new string('C', 64)
            };
            context.Add(evidence);
            (await context.CaseWorks.SingleAsync(item => item.Id == caseId)).ReportSentEvidenceId = evidence.Id;
            await context.SaveChangesAsync();
        }
        else
        {
            var typing = await ClaimPressLeaseAsync(database, caseId, "protect-claim");
            await using var scope = database.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, typing.Version, Staff, "protect-save", null, typing.Token)
                {
                    MileageTyped = true,
                    Vehicle = new(
                        FixtureRegistration, null, null,
                        protection == "typed" ? new CaseWorkspaceOdometer(60_000, CaseOdometerUnit.Miles, null) : null,
                        null)
                }, CancellationToken.None);
        }
        Assert.Equal(kept, await AcceptedMileageAsync(database, caseId));
        var lease = await ClaimPressLeaseAsync(database, caseId, "protected-claim");

        var press = await RecordPressAsync(database, caseId, lease, "protected-press");

        Assert.Equal(kept, await AcceptedMileageAsync(database, caseId));
        Assert.Equal(lease.Version, press.Version);
        Assert.Equal(lease.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal(lease.Token, press.SessionLease?.Token);
    }

    /// <summary>
    /// A provider that does not answer brings no history: the figure keeps the
    /// verdict the last answered lookup gave it.
    /// </summary>
    [Fact]
    public async Task AFailedPressKeepsTheMileageAndItsLastVerdict()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 125_000);
        await RecordLookupAsync(database, caseId);
        Assert.Equal("125000", await AcceptedMileageAsync(database, caseId));
        var answered = await LatestObservationAsync(database, caseId);
        var decisions = await DecisionCountAsync(database, caseId);
        var lease = await ClaimPressLeaseAsync(database, caseId, "unanswered-claim");

        var press = await RecordPressAsync(
            database, caseId, lease, "unanswered-press", adapter: new TimedOutAdapter());

        Assert.Equal(VehicleLookupOutcome.Failed, press.Observation.Outcome);
        Assert.Equal(lease.Version, press.Version);
        Assert.Equal("125000", await AcceptedMileageAsync(database, caseId));
        Assert.Equal(decisions, await DecisionCountAsync(database, caseId));
        await using var context = await database.CreateContextAsync();
        var verdict = await LatestDecisionAsync(context, caseId);
        Assert.Equal(nameof(MileageCheckOutcome.Passed), verdict.CheckOutcome);
        Assert.Equal(answered.Id, verdict.ObservationId);
    }

    /// <summary>
    /// A press whose check changes only the ledger: a figure an earlier
    /// history ruled out is held under a staff figure, and the press's history
    /// lets it pass. The new verdicts are kept, each naming the press's answer;
    /// the kept figure, the version, the lease, the report and the history stay
    /// as they were, and the session's next save is taken at the same version.
    /// </summary>
    [Fact]
    public async Task APressThatChangesOnlyTheLedgerKeepsTheVerdictsAndTheCaseVersion()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 125_000);
        MotTestObservation[] lower =
        [
            new(new(2024, 9, 25), "PASSED", null, 30_000, VehicleMileageUnit.Miles),
            new(new(2025, 9, 25), "PASSED", null, 40_000, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, motHistory: lower);
        Assert.Null(await AcceptedMileageAsync(database, caseId));
        var typing = await ClaimPressLeaseAsync(database, caseId, "held-claim");
        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, typing.Version, Staff, "held-typed", null, typing.Token)
                {
                    MileageTyped = true,
                    Vehicle = new(
                        FixtureRegistration, null, null, new CaseWorkspaceOdometer(60_000, CaseOdometerUnit.Miles, null), null)
                }, CancellationToken.None);
        }

        Assert.Equal("60000", await AcceptedMileageAsync(database, caseId));
        var (generationId, _) = await SeedGenerationsAsync(database, caseId);
        WorkMileageDecisionEntity ruledOut;
        await using (var context = await database.CreateContextAsync())
        {
            ruledOut = await LatestDecisionAsync(context, caseId);
        }

        Assert.Equal(nameof(MileageCheckOutcome.Failed), ruledOut.CheckOutcome);
        var lease = await ClaimPressLeaseAsync(database, caseId, "held-press-claim");

        var press = await RecordPressAsync(database, caseId, lease, "held-press");

        Assert.Equal("60000", await AcceptedMileageAsync(database, caseId));
        Assert.Equal(lease.Version, press.Version);
        Assert.Equal(lease.Version, await CaseVersionAsync(database, caseId));
        Assert.Equal(lease.Token, press.SessionLease?.Token);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
        await using (var context = await database.CreateContextAsync())
        {
            // The automatic answer's event alone: the press wrote none.
            var events = await PressEventsAsync(context, caseId);
            var automatic = Assert.Single(events);
            Assert.Equal(nameof(ActorKind.SystemWorker), automatic.ActorKind);
            Assert.DoesNotContain(events, item => item.OperationKey == "held-press");
            // The held figure's verdict moved from Failed to Passed on the press's
            // answer, and it stays held.
            var verdict = await LatestDecisionAsync(context, caseId);
            Assert.Equal("Held", verdict.Decision);
            Assert.Equal(nameof(MileageCheckOutcome.Passed), verdict.CheckOutcome);
            Assert.Equal(press.Observation.Id, verdict.ObservationId);
            Assert.Equal(ruledOut.Sequence + 1, verdict.Sequence);
            // The staff figure is checked like any other and keeps its place.
            var staff = await context.WorkMileageCandidates.AsNoTracking()
                .SingleAsync(item => item.WorkId == caseId && item.SourceKind == nameof(MileageCandidateSource.Staff));
            var staffVerdict = await context.WorkMileageDecisions.AsNoTracking()
                .Where(item => item.CandidateId == staff.Id)
                .OrderByDescending(item => item.Sequence)
                .FirstAsync();
            Assert.Equal("Standing", staffVerdict.Decision);
            Assert.Equal(press.Observation.Id, staffVerdict.ObservationId);
        }

        // The press is in the action history whatever the ledger did.
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'vehicle_lookup_current' AND CorrelationId = 'held-press'"));

        // A page opened before the press saves at the version it read: the ledger
        // rows moved nothing it shows.
        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, Staff, "held-next-save", null, lease.Token)
                {
                    MileageUnchangedSinceOpen = true,
                    Vehicle = new(FixtureRegistration, "AUSTIN", null, null, null)
                }, CancellationToken.None);
        }

        Assert.Equal(lease.Version + 1, await CaseVersionAsync(database, caseId));
        Assert.Equal("AUSTIN", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMake));
        Assert.Equal("60000", await AcceptedMileageAsync(database, caseId));
    }

    /// <summary>
    /// The edit session goes on after a press that emptied the box: the next
    /// save and Use selected are taken, and neither writes the old mileage
    /// back, even from a page still showing it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSessionSavesAfterAPressThatEmptiedTheMileage(bool pageStillShowsIt)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await KeepDocumentMileageAsync(database, caseId, 50_000);
        var lease = await ClaimPressLeaseAsync(database, caseId, "next-claim");
        var press = await RecordPressAsync(database, caseId, lease, "next-press");

        var used = await UsePicksAsync(
            database, caseId, new(press.Version, press.SessionLease!.Token), press.Observation.Id,
            "next-use", VehicleLookupPick.Colour);
        Assert.Equal(press.Version + 1, used.Version);
        Assert.Null(await AcceptedMileageAsync(database, caseId));

        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(
                    caseId, pageStillShowsIt ? lease.Version : used.Version, Staff, "next-save", null,
                    used.SessionLease!.Token)
                {
                    MileageUnchangedSinceOpen = true,
                    Vehicle = new(
                        FixtureRegistration, "AUSTIN", null,
                        pageStillShowsIt ? new CaseWorkspaceOdometer(50_000, CaseOdometerUnit.Miles, null) : null,
                        null)
                }, CancellationToken.None);
        }

        Assert.Equal(used.Version + 1, await CaseVersionAsync(database, caseId));
        Assert.Equal("AUSTIN", await ConfirmedValueAsync(database, caseId, CaseDataFieldNames.VehicleMake));
        Assert.Null(await AcceptedMileageAsync(database, caseId));
    }

    /// <summary>Puts a document's figure on the Case as intake does, before any lookup has answered.</summary>
    private static async Task KeepDocumentMileageAsync(LocalDbTestDatabase database, Guid caseId, long miles)
    {
        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, miles, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "press-document", "report", "reader", 1,
                FixedUtcNow, FixtureRegistration), CancellationToken.None);
        await context.SaveChangesAsync();
        Assert.Equal(
            miles.ToString(CultureInfo.InvariantCulture),
            CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
    }

    private static async Task<string?> AcceptedMileageAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
        return CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage);
    }

    /// <summary>The document figure's last decision.</summary>
    private static async Task<WorkMileageDecisionEntity> LatestDecisionAsync(PegasusDbContext context, Guid caseId)
    {
        var document = await context.WorkMileageCandidates.AsNoTracking()
            .SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "press-document");
        return await context.WorkMileageDecisions.AsNoTracking()
            .Where(item => item.CandidateId == document.Id)
            .OrderByDescending(item => item.Sequence)
            .FirstAsync();
    }

    private static Task<int> DecisionCountAsync(LocalDbTestDatabase database, Guid caseId) =>
        database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageDecisions decision JOIN WorkMileageCandidates candidate ON candidate.Id = decision.CandidateId WHERE candidate.WorkId = '{caseId:D}'");

    private static Task<List<CaseWorkflowEventEntity>> PressEventsAsync(PegasusDbContext context, Guid caseId) =>
        context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == "vehicle_lookup_current")
            .ToListAsync();
}
