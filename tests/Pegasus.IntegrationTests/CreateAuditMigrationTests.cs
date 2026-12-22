using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class CreateAuditMigrationTests
{
    private static readonly DateTimeOffset Opened = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset CreatedAudit = Opened.AddHours(1);

    [Fact]
    public async Task ExistingSessionsKeepTheWorkAtLaunchAndEveryProfileStartsWithAllNineRequirements()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        var work = Guid.NewGuid();
        var source = Guid.NewGuid();
        var inspections = Guid.NewGuid();
        Guid caseId;
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync(LifecycleMigration.Previous(context));
            caseId = await BeforeAuditUndo.AddCaseAsync(context, Opened, work);
            // The office settings the profiles replace are not carried over.
            await context.Database.ExecuteSqlRawAsync("UPDATE WorkflowConfigurations SET RequireImages = 0");
            context.CaseRepairSpecifications.Add(new()
            {
                Id = inspections, WorkId = caseId, Version = 1, Name = "From the garage",
                State = "Draft", SourceRoute = "Manual", CreatedBy = "tester",
                CreationOperationKey = "test-seed-inspection", CreatedAtUtc = Opened
            });
            context.CaseRepairSpecifications.Add(new()
            {
                Id = source, WorkId = work, Version = 1, Name = "From the garage",
                State = "Draft", SourceRoute = "Manual", CreatedBy = "tester",
                CreationOperationKey = "test-seed", CreatedAtUtc = CreatedAudit
            });
            await context.SaveChangesAsync();
            await SessionAsync(context, caseId, "before", CreatedAudit.AddMinutes(-1));
            await SessionAsync(context, caseId, "after", CreatedAudit.AddMinutes(1));
            await SessionAsync(context, caseId, "same-time", CreatedAudit, source);
            // Opened on the Inspection, brought in after Create audit.
            await SessionAsync(context, caseId, "landed-on-the-audit", CreatedAudit.AddMinutes(-1), inspections, source);
        }

        await database.MigrateAsync();
        await using var result = await database.CreateContextAsync();
        var sessions = await result.Set<GlassRepairEstimateSessionEntity>()
            .ToDictionaryAsync(item => item.OperationKey, item => item.WorkId);
        Assert.Equal(caseId, sessions["before"]);
        Assert.Equal(work, sessions["after"]);
        Assert.Equal(work, sessions["same-time"]);
        Assert.Equal(work, sessions["landed-on-the-audit"]);
        var assigned = await result.Principals.Where(p => p.Code == "PCH" || p.Code == "QDOS")
            .ToDictionaryAsync(p => p.Code, p => p.WorkflowProfileId);
        var profiles = await result.WorkflowProfiles.ToDictionaryAsync(p => p.Name);
        Assert.Equal(profiles["PCH"].Id, assigned["PCH"]);
        Assert.Equal(profiles["QDOS"].Id, assigned["QDOS"]);
        Assert.Equal(("always", "never"), Prompts("QDOS"));
        Assert.Equal(("on_total_loss", "on_total_loss"), Prompts("PCH"));
        Assert.Equal(("never", "never"), Prompts("Default"));
        Assert.Equal(3, profiles.Count);
        Assert.All(profiles.Values, profile => Assert.True(Array.TrueForAll(Switches(profile), on => on)));

        var converted = await result.Cases.SingleAsync(item => item.Id == caseId);
        Assert.Equal("inspection", converted.Type);
        Assert.Equal("a.QDOS31001", converted.AuditReference);
        Assert.Equal(2, await result.ActiveCaseWorks.CountAsync(item => item.CaseId == caseId));

        (string Inspection, string StandaloneAudit) Prompts(string name) =>
            (profiles[name].CreateAuditPrompt, profiles[name].StandaloneAuditPrompt);
    }

    [Theory]
    [InlineData(false, 51001)]
    [InlineData(true, 51003)]
    public async Task UnresolvedOwnershipOrAMissingPrincipalStopsTheWholeMigration(bool missingPrincipal, int error)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync(LifecycleMigration.Previous(context));
            var caseId = await BeforeAuditUndo.AddCaseAsync(context, Opened, Guid.NewGuid());
            await SessionAsync(context, caseId, "retained", missingPrincipal ? Opened : CreatedAudit);
            if (missingPrincipal)
            {
                await context.Database.ExecuteSqlRawAsync("UPDATE Principals SET Code = N'ZZPCH' WHERE Code = N'PCH'");
            }
        }

        var failure = await Assert.ThrowsAsync<SqlException>(() => database.MigrateAsync());
        Assert.Equal(error, failure.Number);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM GlassRepairEstimateSessions"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'GlassRepairEstimateSessions') AND name = N'WorkId'"));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = N'WorkflowProfiles'"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Cases WHERE Type = N'inspection_and_audit'"));
    }

    private static bool[] Switches(WorkflowProfileEntity profile) =>
    [
        profile.RequireClaimantName, profile.RequireClaimNumber, profile.RequireVehicleRegistration,
        profile.RequireVehicleMake, profile.RequireVehicleModel, profile.RequireVehicleMileage,
        profile.RequireIncidentDate, profile.RequireInspectionAddress, profile.RequireImages
    ];

    private static Task<int> SessionAsync(
        PegasusDbContext context, Guid caseId, string operation, DateTimeOffset started, Guid? source = null,
        Guid? landed = null)
    {
        var results = landed.HasValue ? JsonSerializer.Serialize(new { importedEstimateId = landed }) : null;
        var build = source.HasValue ? JsonSerializer.Serialize(new { sourceSpecificationId = source, acts = Array.Empty<object>() }) : null;
        return context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO GlassRepairEstimateSessions
                (Id, CaseId, UserId, CredentialGeneration, NormalizedAccountKey, OperationKey, State, CreatedAtUtc,
                 UpdatedAtUtc, CallbackDigest, ProtectedSession, BuildJson, ResultArtifactsJson, Version, ConcurrencyToken)
            VALUES (NEWID(), {caseId}, NEWID(), 1, N'test', {operation}, N'Cancelled', {started}, {started},
                {Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")}, N'held', {build}, {results}, 1, NEWID())
            """);
    }
}

/// <summary>The one migration that brings the Case lifecycle in.</summary>
internal static class LifecycleMigration
{
    private const string Suffix = "_CaseLifecycle";

    /// <summary>The schema it starts from: the migration before it.</summary>
    public static string Previous(PegasusDbContext context)
    {
        var migrations = context.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, id => id.EndsWith(Suffix, StringComparison.Ordinal));
        Assert.True(index > 0, "The Case lifecycle migration is missing.");
        return migrations[index - 1];
    }

    /// <summary>
    /// Its two guards and its conversion of the stored types, in the order it
    /// runs them. The guards are its first two operations.
    /// </summary>
    public static string[] ConversionSql(PegasusDbContext context)
    {
        var assembly = context.Database.GetService<IMigrationsAssembly>();
        var type = assembly.Migrations.Single(item => item.Key.EndsWith(Suffix, StringComparison.Ordinal)).Value;
        var operations = assembly.CreateMigration(type, context.Database.ProviderName!).UpOperations;
        var guard = Assert.IsType<SqlOperation>(operations[0]).Sql;
        var pendingGuard = Assert.IsType<SqlOperation>(operations[1]).Sql;
        Assert.Contains("THROW 51601", guard, StringComparison.Ordinal);
        Assert.Contains("THROW 51604", pendingGuard, StringComparison.Ordinal);
        var conversion = operations.OfType<SqlOperation>().Single(operation =>
            operation.Sql.Contains("UPDATE [dbo].[Cases] SET [Type]", StringComparison.Ordinal)).Sql;
        return [guard, pendingGuard, conversion];
    }
}

// The current SaveChanges always adds a primary work with UndoneAtUtc.
// These fixtures exercise the schema before that column existed.
internal static class BeforeAuditUndo
{
    public static async Task<Guid> AddCaseAsync(PegasusDbContext context, DateTimeOffset opened, Guid? auditId = null)
    {
        var principal = await SeededPrincipals.QdosAsync(context);
        var caseId = Guid.NewGuid();
        var type = auditId.HasValue ? "inspection_and_audit" : "inspection";
        var reference = auditId.HasValue ? "a.QDOS31001" : null;
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Cases
                (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, AuditReference, Type, InitialState,
                 CustodyState, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken)
            VALUES ({caseId}, {principal.Id}, {principal.SequenceLineageId}, 2031, 1, N'QDOS31001', {reference}, {type},
                N'Review', N'Confirmed', 1, 1, {opened}, 1, NEWID());
            INSERT INTO CaseWorks (Id, CaseId, Kind, CreatedAtUtc) VALUES ({caseId}, {caseId}, N'primary', {opened});
            """);
        if (auditId is { } id)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO CaseWorks (Id, CaseId, Kind, CreatedAtUtc) VALUES ({id}, {caseId}, N'audit', {opened.AddHours(1)});
                """);
        }
        return caseId;
    }
}
