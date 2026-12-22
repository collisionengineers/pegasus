using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The conversion of the retired type, run as the migration holds it over
/// today's schema: the allocator and its fixtures need the current columns.
/// <see cref="CreateAuditMigrationTests"/> runs the whole migration.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class InstructedCaseTypeMigrationTests
{
    private const string Retired = "inspection_and_audit";
    private static readonly DateTimeOffset Opened = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheConversionKeepsTheReportsEvidenceAndOriginalPchAllocationKeys()
    {
        // The allocator resolves the standalone Audit evidence store even for Inspections.
        var artifactRoot = Path.Combine(Path.GetTempPath(), $"pegasus-case-type-migration-{Guid.NewGuid():N}");
        await using var database = await LocalDbTestDatabase.CreateAsync(
            localArtifactRootFactory: _ => artifactRoot);
        var constraints = await DropTypeConstraintsAsync(database);
        var work = Guid.NewGuid();
        var standalone = Guid.NewGuid();
        var second = Guid.NewGuid();
        Guid paired;
        await using (var before = await database.CreateContextAsync())
        {
            paired = await BeforeAuditUndo.AddCaseAsync(before, Opened, work);

            var qdos = await SeededPrincipals.QdosAsync(before);
            before.Cases.Add(new()
            {
                Id = standalone, PrincipalId = qdos.Id, SequenceLineageId = qdos.SequenceLineageId,
                Year = 2031, Sequence = 2, Reference = "a.QDOS31002", AuditReference = "ap.QDOS31002",
                Type = CaseTypeCodes.Audit, InitialState = "review", CustodyState = "confirmed",
                CreatedAtUtc = Opened, Version = 1
            });
            before.CaseWorks.Add(new()
            {
                Id = second, CaseId = standalone, Kind = CaseWorkKinds.Audit, CreatedAtUtc = Opened.AddHours(1)
            });
            await before.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var triage = await MailboxIntakeTestData.SeedTriageCaseAsync(services, null, "t.QDOS31003");
        var allocation = services.GetRequiredService<IAllocateIntake>();
        var settled = await AllocationTestData.StoreDefinitiveReceiptAsync(services, CaseType.Inspection, "PCH");
        var settledKey = Guid.NewGuid();
        var accepted = await allocation.AttemptAutomaticAsync(services, settled.Id, settledKey);
        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, accepted?.State.Status);
        var pending = await AllocationTestData.StoreDefinitiveReceiptAsync(
            services, CaseType.Inspection, "PCH", defaultedInspectionDate: new DateOnly(2031, 5, 6));
        var pendingKey = Guid.NewGuid();
        var pendingId = await AllocationTestData.BeginPchAttemptAsync(services, pending, pendingKey, CaseType.Inspection);
        var failed = await AllocationTestData.StoreDefinitiveReceiptAsync(services, CaseType.Audit, "PCH");
        var failedId = await AllocationTestData.BeginPchAttemptAsync(services, failed, Guid.NewGuid(), CaseType.Inspection);
        await AllocationTestData.FailAttemptAsync(services, failedId);
        var untyped = await AllocationTestData.StoreDefinitiveReceiptAsync(services, null, "PCH");

        string material;
        string fingerprint;
        Dictionary<Guid, string> hashes;
        await using (var before = await database.CreateContextAsync())
        {
            // The old PCH route promoted Inspection after hashing it. The
            // classification and the effective type can differ on each receipt.
            var link = await before.CaseIntakeLinks.Include(row => row.Case)
                .SingleAsync(row => row.IntakeReceiptId == settled.Id);
            link.Case.Type = Retired;
            material = link.AcceptanceCommandMaterialJson!.Replace(
                "\"CaseType\":\"inspection\"", "\"CaseType\":\"inspection_and_audit\"", StringComparison.Ordinal);
            Assert.Contains(Retired, material, StringComparison.Ordinal);
            fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
            link.AcceptanceCommandMaterialJson = material;
            link.AcceptanceCommandFingerprint = fingerprint;
            await before.SaveChangesAsync();
            await before.IntakeMailClassificationDecisions.Where(row => row.IntakeReceiptId == settled.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.CaseType, Retired));
            await before.IntakeAllocationAttempts.ExecuteUpdateAsync(set => set.SetProperty(row => row.CaseType, Retired));
            hashes = await before.IntakeAllocationAttempts.ToDictionaryAsync(row => row.Id, row => row.CommandHash);
        }

        await ConvertAsync(database);
        // Every converted row satisfies the constraints the migration ends with.
        await RunAsync(database, constraints);

        await using (var after = await database.CreateContextAsync())
        {
            var converted = await after.Cases.SingleAsync(row => row.Id == paired);
            Assert.Equal("inspection", converted.Type);
            Assert.Equal("QDOS31001", converted.Reference);
            Assert.Equal("a.QDOS31001", converted.AuditReference);
            Assert.Equal(new[] { paired, work }, await after.CaseWorks.Where(row => row.CaseId == paired)
                .OrderBy(row => row.CreatedAtUtc).Select(row => row.Id).ToListAsync());
            var audit = await after.Cases.SingleAsync(row => row.Id == standalone);
            Assert.Equal("audit", audit.Type);
            Assert.Equal("a.QDOS31002", audit.Reference);
            Assert.Equal("ap.QDOS31002", audit.AuditReference);
            Assert.Equal(new[] { standalone, second }, await after.CaseWorks.Where(row => row.CaseId == standalone)
                .OrderBy(row => row.CreatedAtUtc).Select(row => row.Id).ToListAsync());
            var untouched = await after.Cases.SingleAsync(row => row.Id == triage);
            Assert.Equal("triage", untouched.Type);
            Assert.Equal("t.QDOS31003", untouched.Reference);
            Assert.Null(untouched.InitialState);
            Assert.Null(untouched.AuditReference);

            var link = await after.CaseIntakeLinks.Include(row => row.Case)
                .SingleAsync(row => row.IntakeReceiptId == settled.Id);
            Assert.Equal("inspection", link.Case.Type);
            Assert.Null(link.Case.AuditReference);
            Assert.Equal(material, link.AcceptanceCommandMaterialJson);
            Assert.Equal(fingerprint, link.AcceptanceCommandFingerprint);
            var decisions = await after.IntakeMailClassificationDecisions
                .ToDictionaryAsync(row => row.IntakeReceiptId, row => row.CaseType);
            Assert.Equal("inspection", decisions[settled.Id]);
            Assert.Equal("inspection", decisions[pending.Id]);
            Assert.Equal("audit", decisions[failed.Id]);
            Assert.Null(decisions[untyped.Id]);
            var attempts = await after.IntakeAllocationAttempts.ToListAsync();
            Assert.Equal(3, attempts.Count);
            Assert.All(attempts, attempt =>
            {
                Assert.Equal("inspection", attempt.CaseType);
                Assert.Equal(hashes[attempt.Id], attempt.CommandHash);
            });
            Assert.Equal("failed", attempts.Single(row => row.Id == failedId).Status);
            Assert.Equal("pending", attempts.Single(row => row.Id == pendingId).Status);
        }

        // The Worker can redeliver the same evaluation with its original
        // receipt. A fresh read already sees the Case and skips allocation.
        var replay = await allocation.AttemptAutomaticAsync(settled, settledKey);
        Assert.True(replay?.IsReplay);
        Assert.Equal(accepted!.State.CaseId, replay!.State.CaseId);
        var resumed = await allocation.AttemptAutomaticAsync(services, pending.Id, pendingKey);
        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, resumed?.State.Status);
        Assert.Equal(pendingId, resumed!.State.AttemptId);
        var repeated = await allocation.AttemptAutomaticAsync(pending, pendingKey);
        Assert.Equal(resumed.State.CaseId, repeated?.State.CaseId);
        Assert.Null(await allocation.AttemptAutomaticAsync(services, pending.Id, pendingKey));
        await using var check = await database.CreateContextAsync();
        Assert.Equal(5, await check.Cases.CountAsync());
        Assert.Equal(3, await check.IntakeAllocationAttempts.CountAsync());
        Assert.Equal(2, await check.CaseIntakeLinks.CountAsync());
    }

    [Fact]
    public async Task AnUnresolvedChoiceStopsBeforeAnyConversion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await DropTypeConstraintsAsync(database);
        await using var context = await database.CreateContextAsync();
        var paired = await BeforeAuditUndo.AddCaseAsync(context, Opened, Guid.NewGuid());
        var principal = await context.Principals.SingleAsync(row => row.Code == "PCH");
        await using var scope = database.CreateAsyncScope();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            scope.ServiceProvider, CaseType.Inspection, "PCH");

        async Task StopsBeforeWritingAsync(int error)
        {
            var failure = await Assert.ThrowsAsync<SqlException>(() => ConvertAsync(database));
            Assert.Equal(error, failure.Number);
            var original = await context.Cases.AsNoTracking().SingleAsync(row => row.Id == paired);
            Assert.Equal(Retired, original.Type);
            Assert.Equal("a.QDOS31001", original.AuditReference);
        }

        var decision = await context.IntakeMailClassificationDecisions.SingleAsync();
        decision.CaseType = "unrecognized";
        await context.SaveChangesAsync();
        await StopsBeforeWritingAsync(51601);
        decision.CaseType = "inspection";

        // Neither negation nor an inactive Principal makes it safe to drop a value.
        var rules = principal.ReportSendingRulesJson;
        principal.IsActive = false;
        principal.ReportSendingRulesJson = """
            {"everyCase":[],"rules":[{"if":[[{"fact":"CaseType","not":true,"values":["Inspection","InspectionAndAudit"]}]],"then":[]}]}
            """;
        await context.SaveChangesAsync();
        await StopsBeforeWritingAsync(51602);
        principal.ReportSendingRulesJson = rules;
        principal.IsActive = true;
        await context.SaveChangesAsync();

        var pendingId = await AllocationTestData.BeginPchAttemptAsync(
            scope.ServiceProvider, receipt, Guid.NewGuid(), CaseType.Inspection);
        var pending = await context.IntakeAllocationAttempts.SingleAsync(row => row.Id == pendingId);
        pending.CaseType = Retired;
        var hash = pending.CommandHash;
        pending.CommandHash = new string('0', 64);
        await context.SaveChangesAsync();
        await StopsBeforeWritingAsync(51604);
        pending.CommandHash = hash;
        var source = await context.IntakeReceipts.SingleAsync(row => row.Id == receipt.Id);
        source.Version++;
        await context.SaveChangesAsync();
        await StopsBeforeWritingAsync(51604);
        source.Version = pending.ExpectedReceiptVersion;

        // A key was reserved, but source retention failed.
        context.PrincipalSubmissions.Add(new()
        {
            Id = Guid.NewGuid(),
            PrincipalId = principal.Id,
            ReceivedAtUtc = Opened,
            DeclaredInstructionJson = """{"caseType":"InspectionAndAudit","draft":{"claimNumber":"123"}}"""
        });
        await context.SaveChangesAsync();
        await StopsBeforeWritingAsync(51603);
    }

    /// <summary>
    /// A declaration of the retired type is settled by the Case its own
    /// submission finished as, and by nothing short of that.
    /// </summary>
    [Fact]
    public async Task ARetiredDeclarationPassesOnlyOnceItsOwnCaseStands()
    {
        var artifactRoot = Path.Combine(Path.GetTempPath(), $"pegasus-case-type-migration-{Guid.NewGuid():N}");
        await using var database = await LocalDbTestDatabase.CreateAsync(
            localArtifactRootFactory: _ => artifactRoot);
        await DropTypeConstraintsAsync(database);
        await using var scope = database.CreateAsyncScope();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            scope.ServiceProvider, CaseType.Inspection, "PCH");
        await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
            .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());

        await using var context = await database.CreateContextAsync();
        var accepted = await context.CaseIntakeLinks.Include(row => row.Case)
            .SingleAsync(row => row.IntakeReceiptId == receipt.Id);
        accepted.Case.Type = Retired;
        var principalId = accepted.Case.PrincipalId;
        var otherPrincipalId = (await SeededPrincipals.QdosAsync(context)).Id;
        var submission = new PrincipalSubmissionEntity
        {
            Id = Guid.NewGuid(), PrincipalId = principalId, ReceivedAtUtc = Opened,
            DeclaredInstructionJson = """{"caseType":"InspectionAndAudit","draft":{"claimNumber":"123"}}"""
        };
        var token = submission.Id.ToString("N");
        var staged = new IntakeStagedReceiptEntity
        {
            Id = Guid.NewGuid(), SourceFileName = "instruction.json", MediaType = "application/json", SourceLength = 50,
            SourceHash = new string('c', 64), SourceChannel = "principal_api", ExternalReceiptToken = token,
            ReceivedAtUtc = Opened, Actor = "system-worker:test", StorageKey = $"staged/{token}", StagedAtUtc = Opened
        };
        var item = new IntakeWorkItemEntity
        {
            Id = Guid.NewGuid(), StagedReceiptId = staged.Id, OperationKey = $"intake-work:{token}",
            State = "completed", AttemptCount = 1, DueAtUtc = Opened,
            ProcessedReceiptId = receipt.Id, CompletedAtUtc = Opened
        };
        context.AddRange(submission, staged, item);
        await context.SaveChangesAsync();

        await GuardAsync();
        await StopsWhileAsync(() => staged.SourceChannel = "mailbox", () => staged.SourceChannel = "principal_api");
        await StopsWhileAsync(() => staged.ExternalReceiptToken = "another", () => staged.ExternalReceiptToken = token);
        await StopsWhileAsync(() => item.State = "failed", () => item.State = "completed");
        await StopsWhileAsync(() => item.ProcessedReceiptId = null, () => item.ProcessedReceiptId = receipt.Id);
        await StopsWhileAsync(() => submission.PrincipalId = otherPrincipalId, () => submission.PrincipalId = principalId);
        await StopsWhileAsync(
            () => accepted.Case.Type = CaseTypeCodes.Inspection, () => accepted.Case.Type = Retired);
        await GuardAsync();

        Task GuardAsync() => RunAsync(database, LifecycleMigration.ConversionSql(context).Take(1));

        async Task StopsWhileAsync(Action breaks, Action restores)
        {
            breaks();
            await context.SaveChangesAsync();
            Assert.Equal(51603, (await Assert.ThrowsAsync<SqlException>(GuardAsync)).Number);
            restores();
            await context.SaveChangesAsync();
        }
    }

    private static async Task ConvertAsync(LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        await RunAsync(database, LifecycleMigration.ConversionSql(context));
    }

    /// <summary>Drops the four constraints that refuse the retired type, and answers the statements that add them back.</summary>
    private static async Task<string[]> DropTypeConstraintsAsync(LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        var statements = await context.Database.SqlQueryRaw<string>("""
            SELECT CONCAT(N'ALTER TABLE ', QUOTENAME(OBJECT_NAME([parent_object_id])), change.[Body]) AS [Value]
            FROM sys.check_constraints
            CROSS APPLY (VALUES
                (CONCAT(N' DROP CONSTRAINT ', QUOTENAME([name]))),
                (CONCAT(N' WITH CHECK ADD CONSTRAINT ', QUOTENAME([name]), N' CHECK ', [definition]))) AS change([Body])
            WHERE [name] IN (N'CK_Cases_Type', N'CK_Cases_AuditReference',
                             N'CK_IntakeMailClassificationDecisions_CaseType', N'CK_IntakeAllocationAttempts_CaseType')
              AND [is_not_trusted] = 0 AND [is_disabled] = 0
            """).ToArrayAsync();
        var drops = statements.ToLookup(statement => statement.Contains("] DROP CONSTRAINT [", StringComparison.Ordinal));
        Assert.Equal(4, drops[true].Count());
        await RunAsync(database, drops[true]);
        return [.. drops[false]];
    }

    private static async Task RunAsync(LocalDbTestDatabase database, IEnumerable<string> statements)
    {
        await using var context = await database.CreateContextAsync();
        foreach (var statement in statements)
        {
            await context.Database.ExecuteSqlRawAsync(statement);
        }
    }
}
