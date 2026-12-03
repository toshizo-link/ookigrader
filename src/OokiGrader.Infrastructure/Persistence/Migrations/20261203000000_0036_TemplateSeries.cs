using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OokiGrader.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OokiGraderDbContext))]
[Migration("20261203000000_0036_TemplateSeries")]
public sealed class TemplateSeriesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE test_template ADD COLUMN test_series_name TEXT;
        ALTER TABLE test_template ADD COLUMN series_term TEXT;
        ALTER TABLE test_template ADD COLUMN series_round INTEGER;
        ALTER TABLE test_template ADD COLUMN title_edited_by_teacher INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX ix_test_template_series ON test_template(test_series_name);
        ALTER TABLE template_generation_batch ADD COLUMN test_series_name TEXT;
        ALTER TABLE template_generation_batch ADD COLUMN series_term TEXT;
        ALTER TABLE template_generation_batch ADD COLUMN series_round INTEGER;
        ALTER TABLE export_record ADD COLUMN series_history_fingerprint TEXT;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX ix_test_template_series;
        ALTER TABLE test_template DROP COLUMN test_series_name;
        ALTER TABLE test_template DROP COLUMN series_term;
        ALTER TABLE test_template DROP COLUMN series_round;
        ALTER TABLE test_template DROP COLUMN title_edited_by_teacher;
        ALTER TABLE template_generation_batch DROP COLUMN test_series_name;
        ALTER TABLE template_generation_batch DROP COLUMN series_term;
        ALTER TABLE template_generation_batch DROP COLUMN series_round;
        ALTER TABLE export_record DROP COLUMN series_history_fingerprint;
        """);
}
