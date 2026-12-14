using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class CreateAuditMigrationTests
{
    private static readonly DateTimeOffset Opened = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset CreatedAudit = Opened.AddHours(1);

    [Fact]
    public async Task ExistingSessionsKeepTheWorkAtLaunchAndEachPrincipalKeepsItsRequirements()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        var work = Guid.NewGuid();
        var source = Guid.NewGuid();
        Guid caseId;
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync("20261213112920_AddOriginalReportValues");
            caseId = await BeforeAuditUndo.AddCaseAsync(context, Opened, work);
            var profile = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE WorkflowProfiles SET RequireImages = 0 WHERE Name = N'Default';
                INSERT INTO WorkflowProfiles
                    (Id, Name, Version, RequireClaimantName, RequireClaimNumber, RequireVehicleRegistration,
                     RequireVehicleMake, RequireVehicleModel, RequireVehicleMileage, RequireIncidentDate,
                     RequireInspectionAddress, RequireImages)
                VALUES ({profile}, N'Partial', 3, 0, 1, 0, 1, 0, 1, 0, 1, 1);
                UPDATE Principals SET WorkflowProfileId = {profile} WHERE Code = N'PCH';
                """);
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
        }

        await database.MigrateAsync();
        await using var result = await database.CreateContextAsync();
        var sessions = await result.Set<GlassRepairEstimateSessionEntity>()
            .ToDictionaryAsync(item => item.OperationKey, item => item.WorkId);
        Assert.Equal(caseId, sessions["before"]);
        Assert.Equal(work, sessions["after"]);
        Assert.Equal(work, sessions["same-time"]);
        var assigned = await result.Principals.Where(p => p.Code == "PCH" || p.Code == "QDOS")
            .ToDictionaryAsync(p => p.Code, p => p.WorkflowProfileId);
        var profiles = await result.WorkflowProfiles.ToDictionaryAsync(p => p.Name);
        Assert.Equal(profiles["PCH"].Id, assigned["PCH"]);
        Assert.Equal(profiles["QDOS"].Id, assigned["QDOS"]);
        Assert.Equal("always", profiles["QDOS"].CreateAuditPrompt);
        Assert.Equal("on_total_loss", profiles["PCH"].CreateAuditPrompt);
        Assert.Equal("never", profiles["Partial"].CreateAuditPrompt);
        Assert.Equal(Switches(profiles["Partial"]), Switches(profiles["PCH"]));
        Assert.Equal(Switches(profiles["Default"]), Switches(profiles["QDOS"]));
        Assert.False(profiles["QDOS"].RequireImages);
    }

    [Theory]
    [InlineData(false, 51001)]
    [InlineData(true, 51002)]
    public async Task UnresolvedOwnershipOrNameCollisionStopsTheWholeMigration(bool collision, int error)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync("20261213112920_AddOriginalReportValues");
            var caseId = await BeforeAuditUndo.AddCaseAsync(context, Opened, Guid.NewGuid());
            await SessionAsync(context, caseId, "retained", collision ? Opened : CreatedAudit);
            if (collision)
            {
                await context.Database.ExecuteSqlRawAsync("UPDATE WorkflowProfiles SET Name = N'QDOS' WHERE Name = N'Default'");
            }
        }

        var failure = await Assert.ThrowsAsync<SqlException>(() => database.MigrateAsync());
        Assert.Equal(error, failure.Number);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM GlassRepairEstimateSessions"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'GlassRepairEstimateSessions') AND name = N'WorkId'"));
    }

    private static bool[] Switches(WorkflowProfileEntity profile) =>
    [
        profile.RequireClaimantName, profile.RequireClaimNumber, profile.RequireVehicleRegistration,
        profile.RequireVehicleMake, profile.RequireVehicleModel, profile.RequireVehicleMileage,
        profile.RequireIncidentDate, profile.RequireInspectionAddress, profile.RequireImages
    ];

    private static Task<int> SessionAsync(
        PegasusDbContext context, Guid caseId, string operation, DateTimeOffset started, Guid? source = null)
    {
        var build = source.HasValue ? JsonSerializer.Serialize(new { sourceSpecificationId = source, acts = Array.Empty<object>() }) : null;
        return context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO GlassRepairEstimateSessions
                (Id, CaseId, UserId, CredentialGeneration, NormalizedAccountKey, OperationKey, State, CreatedAtUtc,
                 UpdatedAtUtc, CallbackDigest, ProtectedSession, BuildJson, Version, ConcurrencyToken)
            VALUES (NEWID(), {caseId}, NEWID(), 1, N'test', {operation}, N'Cancelled', {started}, {started},
                {Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")}, N'held', {build}, 1, NEWID())
            """);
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
