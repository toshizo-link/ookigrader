using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OokiGrader.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OokiGraderDbContext))]
[Migration("20261203000100_0037_TemplateSeriesCatalog")]
public sealed class TemplateSeriesCatalogMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE template_series (
            id TEXT NOT NULL PRIMARY KEY,
            name TEXT NOT NULL,
            revision INTEGER NOT NULL
        );
        CREATE UNIQUE INDEX ux_template_series_name ON template_series(name);
        INSERT INTO template_series(id, name, revision)
        SELECT min(id), test_series_name, 1 FROM (
            SELECT id, test_series_name FROM test_template WHERE test_series_name IS NOT NULL
            UNION ALL
            SELECT id, test_series_name FROM template_generation_batch
            WHERE test_series_name IS NOT NULL AND status NOT IN ('Cancelled', 'Completed')
        ) GROUP BY test_series_name;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE template_series;");
}
