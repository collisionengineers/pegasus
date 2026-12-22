using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class PrincipalCourtPartsMigrationTests
{
    [Fact]
    public async Task ExistingPrincipalsStartWithTheTotalLossRowTicked()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
            await context.Database.GetService<IMigrator>().MigrateAsync("20261221103324_CaseActivityActorIdentity");
        await database.MigrateAsync();
        await using var result = await database.CreateContextAsync();
        var values = await result.Principals.AsNoTracking().Select(item => item.CourtPartsOmissions).ToArrayAsync();
        Assert.NotEmpty(values);
        Assert.All(values, value => Assert.Equal(7, value));
    }
}
