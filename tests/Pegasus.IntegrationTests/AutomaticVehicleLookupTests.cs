using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The automatic-lookup sweep enqueues one vehicle lookup for every
/// active case whose current registration (confirmed, else fact) has never
/// been looked up — leaseless, attributed to the Automation actor, and
/// idempotent per case and registration.
///
/// WP8: Case creation now enqueues and publishes the same work item inside its
/// own transaction, so the sweep is the recovery path rather than the first
/// route. Both write the same request row, so neither doubles the other.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomaticVehicleLookupTests
{
    private static int principalCodeSequence;

    private static readonly DateTimeOffset FixedUtcNow =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task SweepEnqueuesOneLookupForFactRegistrationAndIsIdempotent()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.NotReady);
        await SeedRegistrationFieldAsync(database, caseId, "AB12CDE", "fact");

        Assert.Equal(1, await SweepAsync(database));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'vehicle_lookup' AND State = 'pending'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}' AND Registration = 'AB12CDE' AND OperationKey = 'vehicle-lookup:auto:{caseId:N}:AB12CDE' AND RequestedByKind = 'Automation'"));

        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ExternalWorkItems WHERE CaseId = '{caseId:D}'"));
    }

    [Fact]
    public async Task SweepPrefersConfirmedOverFactAndSkipsAmbiguousFacts()
    {
        await using var database = await CreateDatabaseAsync();
        var confirmedCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, confirmedCase, "AB12CDE", "confirmed");
        await SeedRegistrationFieldAsync(database, confirmedCase, "XY34ZAB", "fact");
        var ambiguousCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, ambiguousCase, "CD56EFG", "fact");
        await SeedRegistrationFieldAsync(
            database, ambiguousCase, "EF78GHI", "fact", sourceIdentity: "second-source");

        Assert.Equal(1, await SweepAsync(database));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{confirmedCase:D}' AND Registration = 'AB12CDE'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{ambiguousCase:D}'"));
    }

    [Fact]
    public async Task SweepSkipsClosedCasesAndUnusableValues()
    {
        await using var database = await CreateDatabaseAsync();
        var terminalCase = await SeedCaseAsync(database, CaseLifecycleState.PrincipalCancelled);
        await SeedRegistrationFieldAsync(database, terminalCase, "AB12CDE", "fact");
        var unusableCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, unusableCase, "???", "fact");

        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM VehicleLookupRequests"));
    }

    [Fact]
    public async Task SweepEnqueuesLookupsForReportSentCases()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.ReportSent);
        await SeedRegistrationFieldAsync(database, caseId, "AB12CDE", "fact");

        Assert.Equal(1, await SweepAsync(database));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}'"));
    }

    [Fact]
    public async Task CorrectedRegistrationGetsExactlyOneNewLookup()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, caseId, "AB12CDE", "fact");
        Assert.Equal(1, await SweepAsync(database));

        // Staff correct the registration: the confirmed value replaces the fact.
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseDataFields SET Value = {"XY34ZAB"}, ValueKind = {"confirmed"}, ConfirmedByActor = {"staff"}, ConfirmedAtUtc = {FixedUtcNow} WHERE WorkId = {caseId} AND FieldName = {"vehicle_registration"}");
        }

        Assert.Equal(1, await SweepAsync(database));
        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}' AND Registration = 'XY34ZAB'"));
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>
    /// The sweep runs every minute. Once a Case has its lookup it costs the
    /// sweep nothing: one read that returns no rows, whether the registration was
    /// typed with spaces or hyphens or not.
    /// </summary>
    [Theory]
    [InlineData("AB12CDE")]
    [InlineData("ab12 cde")]
    [InlineData("AB12-CDE")]
    public async Task ACaseAlreadyLookedUpCostsTheSweepOneRead(string registration)
    {
        var statements = new SqlStatementCounter();
        await using var database = await CreateDatabaseAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, caseId, registration, "fact");
        Assert.Equal(1, await SweepAsync(database));

        statements.Reset();
        Assert.Equal(0, await SweepAsync(database));

        Assert.Equal(1, statements.Count);
    }

    /// <summary>
    /// The read compares a coarse form of the registration, so a value with other
    /// punctuation is still read back each time. The exact decision that follows
    /// finds its lookup and enqueues nothing more.
    /// </summary>
    [Fact]
    public async Task ARegistrationTheReadCannotMatchIsStillDecidedExactly()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, caseId, "AB12.CDE", "fact");

        Assert.Equal(1, await SweepAsync(database));
        Assert.Equal(0, await SweepAsync(database));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}' AND Registration = 'AB12CDE'"));
    }

    /// <summary>
    /// A Case whose confirmed registration has its lookup is not looked up again
    /// for a different registration left in a lower tier, and a Case beside it that
    /// is due is still found.
    /// </summary>
    [Fact]
    public async Task ALookedUpCaseWithAStaleFactStaysDoneAndADueCaseBesideItIsFound()
    {
        await using var database = await CreateDatabaseAsync();
        var doneCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, doneCase, "AB12CDE", "confirmed");
        await SeedRegistrationFieldAsync(database, doneCase, "XY34ZAB", "fact");
        Assert.Equal(1, await SweepAsync(database));
        var dueCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, dueCase, "CD56EFG", "fact");

        Assert.Equal(1, await SweepAsync(database));
        Assert.Equal(0, await SweepAsync(database));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{doneCase:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{dueCase:D}' AND Registration = 'CD56EFG'"));
    }

    /// <summary>
    /// A Case whose registration never becomes due stays a candidate for good.
    /// The sweep reads the candidates a page at a time in Case-id order, so such
    /// Cases ahead of a due Case cannot hide it, and no page holds more Cases
    /// than the sweep may enqueue.
    /// </summary>
    [Fact]
    public async Task CasesThatNeverBecomeDueDoNotHideADueCaseBehindThem()
    {
        var statements = new SqlStatementCounter();
        await using var database = await CreateDatabaseAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        for (var position = 1; position <= 3; position++)
        {
            var neverDue = await SeedCaseAsync(database, CaseLifecycleState.Review, OrderedCaseId(position));
            await SeedRegistrationFieldAsync(database, neverDue, "???", "fact");
        }
        var dueCase = await SeedCaseAsync(database, CaseLifecycleState.Review, OrderedCaseId(4));
        await SeedRegistrationFieldAsync(database, dueCase, "CD56EFG", "fact");

        statements.Reset();
        Assert.Equal(1, await SweepAsync(database, maximumItems: 2));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{dueCase:D}' AND Registration = 'CD56EFG'"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM VehicleLookupRequests"));
        var pages = statements.Reads.Where(IsCandidatePage).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.All(pages, page => Assert.True(page.Rows <= 2));
    }

    /// <summary>
    /// Cases that are never due cost the sweep one page read and one request
    /// read for each page of them, and the sweep stops at the first page that is
    /// not full.
    /// </summary>
    [Fact]
    public async Task CasesThatNeverBecomeDueCostTheSweepTwoReadsAPage()
    {
        var statements = new SqlStatementCounter();
        await using var database = await CreateDatabaseAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        for (var position = 1; position <= 3; position++)
        {
            var neverDue = await SeedCaseAsync(database, CaseLifecycleState.Review, OrderedCaseId(position));
            await SeedRegistrationFieldAsync(database, neverDue, "???", "fact");
        }

        statements.Reset();
        Assert.Equal(0, await SweepAsync(database, maximumItems: 2));

        Assert.True(statements.Count <= 4, statements.Describe());
        Assert.Equal([2, 1], statements.Reads.Where(IsCandidatePage).Select(page => page.Rows));
    }

    /// <summary>
    /// The database keeps the coarse form of a registration beside the value, for
    /// registration rows only: no spaces or hyphens, case kept, and nothing for a
    /// value longer than a lookup request can hold.
    /// </summary>
    [Fact]
    public async Task ThePersistedRegistrationIsTheCoarseFormForRegistrationRowsOnly()
    {
        await using var database = await CreateDatabaseAsync();
        var typedCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, typedCase, "ab12 cde", "fact");
        await SeedRegistrationFieldAsync(database, typedCase, "AB12-CDE", "confirmed");
        await SeedRegistrationFieldAsync(database, typedCase, "AB12.CDE", "suggestion");
        var otherCase = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, otherCase, "A1B2C3D4E5F6G7H8I9J0K1L2M", "fact");
        await SeedRegistrationFieldAsync(
            database, otherCase, "AB12 CDE", "fact", fieldName: "vehicle_make");

        Assert.Equal("ab12cde", await StoredRegistrationAsync(database, typedCase, "vehicle_registration", "fact"));
        Assert.Equal("AB12CDE", await StoredRegistrationAsync(database, typedCase, "vehicle_registration", "confirmed"));
        Assert.Equal("AB12.CDE", await StoredRegistrationAsync(database, typedCase, "vehicle_registration", "suggestion"));
        Assert.Equal("<null>", await StoredRegistrationAsync(database, otherCase, "vehicle_registration", "fact"));
        Assert.Equal("<null>", await StoredRegistrationAsync(database, otherCase, "vehicle_make", "fact"));
    }

    /// <summary>
    /// One page's due Cases are saved together, so the sweep sends fewer write
    /// statements than it enqueues Cases, and every Case still gets its lookup.
    /// </summary>
    [Fact]
    public async Task ADueBatchIsSavedTogetherAndEveryCaseGetsItsLookup()
    {
        var statements = new SqlStatementCounter();
        await using var database = await CreateDatabaseAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        var caseIds = await SeedDueCasesAsync(database, 5, "AB12CDE");

        statements.Reset();
        Assert.Equal(5, await SweepAsync(database));

        Assert.True(statements.CountContaining("[ExternalWorkItems]") < caseIds.Length);
        foreach (var caseId in caseIds)
        {
            Assert.Equal(1, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}' AND Registration = 'AB12CDE'"));
            Assert.Equal(1, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'vehicle_lookup' AND State = 'pending'"));
        }
    }

    /// <summary>
    /// The router's read of the work row is handed to the queued claim, so the
    /// first pass reads the row once, not twice; the claim still compares the
    /// state and lease it observed, and a later pass in the same scope reads
    /// the row fresh.
    /// </summary>
    [Fact]
    public async Task TheQueuedClaimTakesTheRoutersRowOnceAndRetriesReadFresh()
    {
        var statements = new SqlStatementCounter();
        await using var database = await CreateDatabaseAsync(
            configureDatabase: options => options.AddInterceptors(statements));
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, caseId, "AB12CDE", "fact");
        Assert.Equal(1, await SweepAsync(database));
        var workItemId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'vehicle_lookup'");
        await using var scope = database.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IQueuedExternalWorkReader>();
        var workStore = scope.ServiceProvider.GetRequiredService<IVehicleLookupWorkStore>();

        statements.Reset();
        Assert.NotNull(await reader.GetAsync(workItemId, CancellationToken.None));
        var claimed = await workStore.ClaimProcessingAsync(
            workItemId, FixedUtcNow, TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.NotNull(claimed);
        Assert.Equal(VehicleLookupWorkState.Processing, claimed.State);
        Assert.Equal(1, claimed.AttemptCount);
        Assert.Single(statements.Reads, read =>
            read.CommandText.Contains("FROM [ExternalWorkItems]", StringComparison.Ordinal));
        // The router's read, the request payload read and the claiming update.
        Assert.True(statements.Count <= 3, statements.Describe());

        statements.Reset();
        await Assert.ThrowsAsync<InvalidOperationException>(() => workStore.ClaimProcessingAsync(
            workItemId, FixedUtcNow, TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Single(statements.Reads, read =>
            read.CommandText.Contains("FROM [ExternalWorkItems]", StringComparison.Ordinal));
    }

    /// <summary>
    /// A duplicate key in the batch rolls the whole save back. Each Case is then
    /// saved on its own, the one whose work item already exists stays unenqueued
    /// without failing the sweep, and the next sweep finds the same.
    /// </summary>
    [Fact]
    public async Task ADuplicateInTheBatchFallsBackToOneSavePerCase()
    {
        await using var database = await CreateDatabaseAsync();
        var caseIds = await SeedDueCasesAsync(database, 3, "AB12CDE");
        var duplicated = caseIds[1];
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO ExternalWorkItems (Id, CaseId, Kind, OperationKey, State, AttemptCount, DueAtUtc) VALUES ({Guid.NewGuid()}, {duplicated}, {"vehicle_lookup"}, {$"vehicle-lookup:auto:{duplicated:N}:AB12CDE"}, {"completed"}, {1}, {FixedUtcNow})");
        }

        Assert.Equal(2, await SweepAsync(database));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseIds[0]:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{duplicated:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseIds[2]:D}'"));
        Assert.Equal(0, await SweepAsync(database));
    }

    /// <summary>
    /// A page never saves more lookups than the sweep may still enqueue; the Case
    /// left over is the next sweep's.
    /// </summary>
    [Fact]
    public async Task TheBatchStopsAtTheLimit()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedDueCasesAsync(database, 3, "AB12CDE");

        Assert.Equal(2, await SweepAsync(database, maximumItems: 2));
        Assert.Equal(1, await SweepAsync(database, maximumItems: 2));
        Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM VehicleLookupRequests"));
    }

    private static async Task<Guid[]> SeedDueCasesAsync(
        LocalDbTestDatabase database,
        int count,
        string registration)
    {
        var caseIds = new Guid[count];
        for (var position = 1; position <= count; position++)
        {
            caseIds[position - 1] = await SeedCaseAsync(database, CaseLifecycleState.Review, OrderedCaseId(position));
            await SeedRegistrationFieldAsync(database, caseIds[position - 1], registration, "fact");
        }

        return caseIds;
    }

    private static Task<string> StoredRegistrationAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        string fieldName,
        string valueKind) =>
        database.ScalarAsync<string>(
            $"SELECT ISNULL(NormalizedRegistration, N'<null>') FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'{fieldName}' AND ValueKind = N'{valueKind}'");

    private static bool IsCandidatePage(SqlRead read) =>
        read.CommandText.Contains("[CaseDataFields]", StringComparison.Ordinal);

    [Fact]
    public async Task SweepDoesNothingWhereLookupsAreNotComposed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, CaseLifecycleState.Review);
        await SeedRegistrationFieldAsync(database, caseId, "AB12CDE", "fact");

        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ExternalWorkItems WHERE CaseId = '{caseId:D}'"));
    }

    private static readonly ActionActor ManualCreator =
        ActionActor.Staff(Guid.Parse("7787b09c-675d-4acd-944a-7c82a4360d33"), [StaffRole.Administrator]);

    /// <summary>
    /// WP8: a new Case enqueues its custody and lookup inside the creation
    /// transaction and publishes custody before lookup on commit, so both start
    /// arriving with the Case instead of on the next sweep; a replay publishes
    /// neither again. The sweep must then find nothing left to do — both paths
    /// write the same (CaseId, Registration) request under the same operation key.
    /// </summary>
    [Fact]
    public async Task ManualCreationEnqueuesAndPublishesOneLookupAndTheSweepAddsNone()
    {
        var publisher = new RecordingExternalWorkPublisher();
        await using var database = await CreateDatabaseAsync(publisher);
        var principalCode = await SeedPrincipalAsync(database);
        var operationKey = $"manual-create:{Guid.NewGuid():N}";

        var caseId = await CreateManualCaseAsync(database, principalCode, "ab 12 cde", operationKey);
        var replayedCaseId = await CreateManualCaseAsync(database, principalCode, "ab 12 cde", operationKey);

        Assert.Equal(caseId, replayedCaseId);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}' AND Registration = 'AB12CDE' AND OperationKey = 'vehicle-lookup:auto:{caseId:N}:AB12CDE' AND RequestedByKind = 'Automation'"));
        var custodyWorkId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'create_case_custody' AND State = 'pending'");
        var workItemId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'vehicle_lookup' AND State = 'pending'");
        Assert.Equal([custodyWorkId, workItemId], publisher.WorkItemIds);

        Assert.Equal(0, await SweepAsync(database));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'vehicle_lookup'"));
    }

    /// <summary>
    /// The operation key is scoped by Case, not just registration:
    /// <c>ExternalWorkItems.OperationKey</c> is globally unique, and the same
    /// plate is routinely looked up for more than one Case. Two Cases created
    /// with the same registration must each get their own lookup request
    /// instead of the second creation throwing on a duplicate key.
    /// </summary>
    [Fact]
    public async Task TwoCasesWithTheSameRegistrationEachGetTheirOwnLookup()
    {
        var publisher = new RecordingExternalWorkPublisher();
        await using var database = await CreateDatabaseAsync(publisher);
        var principalCode = await SeedPrincipalAsync(database);

        var firstCaseId = await CreateManualCaseAsync(database, principalCode, "AB12CDE");
        var secondCaseId = await CreateManualCaseAsync(database, principalCode, "AB12CDE");

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{firstCaseId:D}' AND Registration = 'AB12CDE' AND OperationKey = 'vehicle-lookup:auto:{firstCaseId:N}:AB12CDE' AND RequestedByKind = 'Automation'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{secondCaseId:D}' AND Registration = 'AB12CDE' AND OperationKey = 'vehicle-lookup:auto:{secondCaseId:N}:AB12CDE' AND RequestedByKind = 'Automation'"));

        var firstWorkItemId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{firstCaseId:D}' AND Kind = 'vehicle_lookup' AND State = 'pending'");
        var secondWorkItemId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{secondCaseId:D}' AND Kind = 'vehicle_lookup' AND State = 'pending'");
        Assert.Contains(firstWorkItemId, publisher.WorkItemIds);
        Assert.Contains(secondWorkItemId, publisher.WorkItemIds);

        Assert.Equal(0, await SweepAsync(database));
    }

    /// <summary>
    /// Where lookups are not composed the creation transaction enqueues
    /// no lookup and publishes only its custody work, once.
    /// </summary>
    [Fact]
    public async Task ManualCreationEnqueuesNothingWhereLookupsAreNotComposed()
    {
        var publisher = new RecordingExternalWorkPublisher();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services =>
                services.AddSingleton<ICommittedExternalWorkPublisher>(publisher));
        var principalCode = await SeedPrincipalAsync(database);
        var operationKey = $"manual-create:{Guid.NewGuid():N}";

        var caseId = await CreateManualCaseAsync(database, principalCode, "AB12CDE", operationKey);
        var replayedCaseId = await CreateManualCaseAsync(database, principalCode, "AB12CDE", operationKey);

        Assert.Equal(caseId, replayedCaseId);
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'vehicle_lookup'"));
        var custodyWorkId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'create_case_custody' AND State = 'pending'");
        Assert.Equal([custodyWorkId], publisher.WorkItemIds);
    }

    /// <summary>
    /// A manual Triage Case enqueues and publishes only its custody work on
    /// first commit, and a replay publishes nothing.
    /// </summary>
    [Fact]
    public async Task ManualTriageEnqueuesAndPublishesCustodyOnce()
    {
        var publisher = new RecordingExternalWorkPublisher();
        await using var database = await CreateDatabaseAsync(publisher);
        var principalCode = await SeedPrincipalAsync(database);
        var operationKey = $"manual-triage:{Guid.NewGuid():N}";

        var caseId = await CreateManualCaseAsync(database, principalCode, "AB12CDE", operationKey, CaseType.Triage);
        var replayedCaseId = await CreateManualCaseAsync(database, principalCode, "AB12CDE", operationKey, CaseType.Triage);

        Assert.Equal(caseId, replayedCaseId);
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}'"));
        var custodyWorkId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM ExternalWorkItems WHERE CaseId = '{caseId:D}' AND Kind = 'create_case_custody' AND State = 'pending'");
        Assert.Equal([custodyWorkId], publisher.WorkItemIds);
    }

    private static async Task<Guid> CreateManualCaseAsync(
        LocalDbTestDatabase database,
        string principalCode,
        string registration,
        string? operationKey = null,
        CaseType caseType = CaseType.Inspection)
    {
        var data = caseType == CaseType.Triage
            ? new CaseEditableData(VehicleRegistration: registration)
            : new CaseEditableData(
                ClaimantName: "Jane Doe",
                ClaimNumber: "C-1",
                VehicleRegistration: registration);
        await using var scope = database.CreateAsyncScope();
        var identity = await scope.ServiceProvider
            .GetRequiredService<ICreateManualCase>()
            .ExecuteAsync(
                new(
                    ManualCreator,
                    operationKey ?? $"manual-create:{Guid.NewGuid():N}",
                    principalCode,
                    caseType,
                    data),
                CancellationToken.None);
        return identity.CaseId;
    }

    private static async Task<string> SeedPrincipalAsync(LocalDbTestDatabase database)
    {
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var code = $"C{Math.Abs(principalId.GetHashCode() % 997):D3}";
        await using var context = await database.CreateContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Automatic lookup test {organizationId:N}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {FixedUtcNow})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({principalId}, {organizationId}, {code}, {lineageId}, {true}, {0L})");
        return code;
    }

    private sealed class RecordingExternalWorkPublisher : ICommittedExternalWorkPublisher
    {
        private readonly List<Guid> published = [];

        public IReadOnlyList<Guid> WorkItemIds
        {
            get
            {
                lock (published)
                {
                    return published.ToArray();
                }
            }
        }

        public Task PublishAsync(Guid workItemId, CancellationToken cancellationToken)
        {
            lock (published)
            {
                published.Add(workItemId);
            }

            return Task.CompletedTask;
        }
    }

    private static Task<LocalDbTestDatabase> CreateDatabaseAsync(
        ICommittedExternalWorkPublisher? publisher = null,
        Action<DbContextOptionsBuilder>? configureDatabase = null) =>
        LocalDbTestDatabase.CreateAsync(
            configureDatabase: configureDatabase,
            configureServices: services =>
            {
                services.AddSingleton(VehicleLookupAvailability.DevelopmentOfflineReplay);
                if (publisher is not null)
                {
                    services.AddSingleton(publisher);
                }
            });

    private static async Task<int> SweepAsync(LocalDbTestDatabase database, int maximumItems = 50)
    {
        await using var scope = database.CreateAsyncScope();
        return await scope.ServiceProvider
            .GetRequiredService<ReconcileAutomaticVehicleLookups>()
            .ExecuteAsync(maximumItems, CancellationToken.None);
    }

    private static async Task SeedRegistrationFieldAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        string registration,
        string valueKind,
        string sourceIdentity = "auto-lookup-source",
        string fieldName = "vehicle_registration")
    {
        await using var context = await database.CreateContextAsync();
        if (sourceIdentity != "auto-lookup-source")
        {
            // A second same-kind row for the same field needs the composite key
            // relaxed, the same way ambiguous-registration coverage does elsewhere.
            await context.Database.ExecuteSqlRawAsync(
                "IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'PK_CaseDataFields') ALTER TABLE CaseDataFields DROP CONSTRAINT PK_CaseDataFields");
        }

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc) VALUES ({caseId}, {fieldName}, {valueKind}, {"text"}, {registration}, {"intake_evidence"}, {sourceIdentity}, {"Automatic lookup fixture"}, {"auto-lookup-test"}, {1}, {(valueKind == "confirmed" ? "staff" : null)}, {(valueKind == "confirmed" ? FixedUtcNow : (DateTimeOffset?)null)})");
    }

    /// <summary>
    /// A Case id the database sorts by <paramref name="position"/>: SQL Server
    /// orders a uniqueidentifier by its last group first. The first group keeps
    /// the seeded reference, which is taken from the id's leading characters,
    /// unique.
    /// </summary>
    private static Guid OrderedCaseId(int position) =>
        Guid.Parse($"{position:D1}0000000-0000-0000-0000-{position:D12}");

    private static async Task<Guid> SeedCaseAsync(
        LocalDbTestDatabase database,
        CaseLifecycleState state,
        Guid? seededCaseId = null)
    {
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = seededCaseId ?? Guid.NewGuid();
        var sequence = Math.Abs(caseId.GetHashCode() % 999) + 1;
        // Each seeded Case gets its own Principal, and IX_Principals_Code is unique across the
        // database, so the code comes from a counter rather than the Case id's hash: a test that
        // seeds two Cases would otherwise collide about once in a thousand runs.
        await using var context = await database.CreateContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Automatic lookup test {organizationId:N}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {FixedUtcNow})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({principalId}, {organizationId}, {$"A{System.Threading.Interlocked.Increment(ref principalCodeSequence):D3}"}, {lineageId}, {true}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO IntakeReceipts (Id, SourceFileName, MediaType, SourceLength, SourceHash, SourceChannel, ExternalReceiptToken, ReceivedAtUtc, ProcessedAtUtc, SourceReaderKey, SourceReaderVersion, Version, Decision, DecisionReason, EvidenceJson, FieldsJson, OcrCandidatesJson) VALUES ({receiptId}, {"auto-lookup.eml"}, {"message/rfc822"}, {1L}, {1.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)}, {"manual_upload"}, {receiptId.ToString("D")}, {FixedUtcNow}, {FixedUtcNow}, {"auto-lookup-reader"}, {"1"}, {0L}, {"case_created"}, {"Automatic lookup fixture"}, {"{\"version\":1,\"data\":[]}"}, {"{\"version\":1,\"data\":[]}"}, {"{\"version\":1,\"data\":[]}"})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, OriginIntakeReceiptId, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2031}, {sequence}, {$"ALK{caseId:N}"[..10].ToUpperInvariant()}, {"inspection"}, {"review"}, {"pending"}, {receiptId}, {true}, {true}, {FixedUtcNow}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({caseId}, {state.ToString()}, {0L}, {Guid.NewGuid()})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseDataSnapshots (WorkId, OriginIntakeReceiptId, OriginSourceChannel, OriginExternalReceiptToken, OriginSourceHash, OriginReceivedAtUtc, SourceReaderKey, SourceReaderVersion, CompletenessPolicyKey, CompletenessPolicyVersion, CompletenessPolicySatisfied, AcceptedAtUtc) VALUES ({caseId}, {receiptId}, {"manual_upload"}, {"auto-lookup-source"}, {new string('1', 64)}, {FixedUtcNow}, {"auto-lookup-reader"}, {"1"}, {"auto-lookup-completeness"}, {1}, {true}, {FixedUtcNow})");
        return caseId;
    }
}
