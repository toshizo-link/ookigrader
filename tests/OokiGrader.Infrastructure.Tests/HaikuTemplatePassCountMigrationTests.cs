using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OokiGrader.Infrastructure.Tests;

public sealed class HaikuTemplatePassCountMigrationTests
{
    [Fact]
    public async Task UpgradeDefaultsExistingSiteToTwoPassesAndEnforcesBounds()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Factory.CreateDbContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261125000200_0034_RetireAutomaticAdjudication");
        await migrator.MigrateAsync();
        var site = await db.SiteSettings.SingleAsync();
        Assert.Equal(2, site.HaikuTemplatePassCount);
        site.HaikuTemplatePassCount = 3;
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.SiteSettings.Select(s => s.HaikuTemplatePassCount).SingleAsync());
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "UPDATE site_settings SET haiku_template_pass_count = 0"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "UPDATE site_settings SET haiku_template_pass_count = 4"));
    }
}
