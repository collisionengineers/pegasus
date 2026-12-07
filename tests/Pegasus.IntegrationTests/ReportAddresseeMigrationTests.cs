using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class ReportAddresseeMigrationTests
{
    [Fact]
    public async Task AdditiveMigrationGivesExistingPrincipalsThePreviousDefaults()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync("20261207010000_AllowWorkerReadMileageHistory");
        }
        await database.MigrateAsync();
        await using var result = await database.CreateContextAsync();
        var principal = await result.Principals.AsNoTracking().SingleAsync(item => item.Code == QdosPrincipal.Code);
        Assert.Equal("PrincipalNameAndAddress", principal.ReportAddresseeMode);
        Assert.Null(principal.ReportAddresseeLines);
        Assert.True(principal.ReportAddresseeReportFao);
        Assert.False(principal.ReportAddresseeFeeFao);
    }

    [Fact]
    public async Task RemovalMigrationDeletesOnlyTheObsoleteCaseSwitch()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync("20261207130000_PrincipalReportAddressee");
            var principal = await SeededPrincipals.QdosAsync(context);
            var caseId = Guid.NewGuid();
            context.Add(new CaseEntity
            {
                Id = caseId, PrincipalId = principal.Id, SequenceLineageId = principal.SequenceLineageId,
                Year = 2031, Sequence = 1, Reference = "QDOS31001", Type = "inspection",
                InitialState = "Review", CustodyState = "Confirmed", CreatedAtUtc = DateTimeOffset.UtcNow,
                Version = 1, ConcurrencyToken = Guid.NewGuid(),
                Works = [new CaseWorkEntity { Id = caseId, CaseId = caseId, Kind = CaseWorkKinds.Primary, CreatedAtUtc = DateTimeOffset.UtcNow }]
            });
            context.CaseAssessmentFields.AddRange(
                new CaseAssessmentFieldEntity { WorkId = caseId, FieldPath = "report.fao_the_court", Value = "true", RecordedByKind = "Staff", RecordedBy = "test", RecordedAtUtc = DateTimeOffset.UtcNow },
                new CaseAssessmentFieldEntity { WorkId = caseId, FieldPath = AssessmentVocabulary.AgreedFee, Value = "100", RecordedByKind = "Staff", RecordedBy = "test", RecordedAtUtc = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
        }

        await database.MigrateAsync();

        await using var result = await database.CreateContextAsync();
        var remaining = await result.CaseAssessmentFields.AsNoTracking().ToListAsync();
        Assert.Equal(AssessmentVocabulary.AgreedFee, Assert.Single(remaining).FieldPath);
    }
}
