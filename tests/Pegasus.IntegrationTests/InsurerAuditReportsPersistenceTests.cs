using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class InsurerAuditReportsPersistenceTests
{
    private static readonly ActionActor Administrator =
        ActionActor.Staff(Guid.Parse("6a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b"), [StaffRole.Administrator]);

    /// <summary>Create audit reads the row of any insurer a Case can record, so each has one.</summary>
    [Fact]
    public async Task EveryRecognisedInsurerHasASettingAndHastingsStartsOnNever()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        var insurers = await Store(database).ListAsync(default);

        Assert.Equal(
            ThirdPartyInsurers.Recognised.Order(StringComparer.Ordinal),
            insurers.Select(item => item.Insurer).Order(StringComparer.Ordinal));
        Assert.Equal(
            new InsurerAuditReports(ThirdPartyInsurers.Hastings, ClaimSourceAuditReports.Never, 1),
            insurers.Single(item => item.Insurer == ThirdPartyInsurers.Hastings));
    }

    [Fact]
    public async Task ASettingIsSavedOnceAtItsVersionAndAnUnchangedOneWritesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = Store(database);
        var save = new SaveInsurerAuditReportsRequest(
            ThirdPartyInsurers.Hastings, ClaimSourceAuditReports.NotOnTotalLoss, 1, Administrator, "save");

        var unchanged = await store.SaveAsync(
            save with { Setting = ClaimSourceAuditReports.Never, OperationKey = "unchanged" }, default);
        Assert.Equal(1, unchanged.Version);
        Assert.Equal(0, await HistoryAsync());

        var saved = await store.SaveAsync(save, default);
        Assert.Equal(
            new InsurerAuditReports(ThirdPartyInsurers.Hastings, ClaimSourceAuditReports.NotOnTotalLoss, 2), saved);
        Assert.Equal(saved, await store.SaveAsync(save, default));
        Assert.Equal(saved, Assert.Single(await store.ListAsync(default)));
        Assert.Equal(1, await HistoryAsync());

        await Assert.ThrowsAsync<WorkflowConfigurationOperationConflictException>(
            () => store.SaveAsync(save with { Setting = ClaimSourceAuditReports.Allow }, default));
        await Assert.ThrowsAsync<WorkflowConfigurationVersionConflictException>(
            () => store.SaveAsync(save with { OperationKey = "stale" }, default));
        Assert.Equal(saved, Assert.Single(await store.ListAsync(default)));

        Task<int> HistoryAsync() => database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'third_party_insurer'");
    }

    private static EfInsurerAuditReportsStore Store(LocalDbTestDatabase database) =>
        new(
            new PooledDbContextFactory<PegasusDbContext>(new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(database.ConnectionString).Options),
            TimeProvider.System);
}
