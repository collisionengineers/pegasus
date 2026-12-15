using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The fee note bank details column arrives with the tick on, so every
/// Principal that predates it keeps the fee note it had (operator,
/// 15 December 2026; #2759).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalFeeNoteBankDetailsMigrationTests
{
    [Fact]
    public async Task AdditiveMigrationGivesExistingPrincipalsTheTickOn()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.GetService<IMigrator>().MigrateAsync("20261214031505_AddCaseImageFilings");
        }
        await database.MigrateAsync();
        await using var result = await database.CreateContextAsync();
        var principal = await result.Principals.AsNoTracking().SingleAsync(item => item.Code == QdosPrincipal.Code);
        Assert.True(principal.FeeNoteBankDetails);
    }
}
