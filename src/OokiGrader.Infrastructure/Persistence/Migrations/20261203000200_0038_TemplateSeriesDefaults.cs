using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OokiGrader.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OokiGraderDbContext))]
[Migration("20261203000200_0038_TemplateSeriesDefaults")]
public sealed class TemplateSeriesDefaultsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE template_series ADD COLUMN default_test_type TEXT;
        ALTER TABLE template_series ADD COLUMN default_subject TEXT;
        ALTER TABLE template_series ADD COLUMN default_grade_label TEXT;
        ALTER TABLE template_series ADD COLUMN default_answer_style TEXT;
        ALTER TABLE template_series ADD COLUMN default_correctness_only INTEGER;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE template_series DROP COLUMN default_test_type;
        ALTER TABLE template_series DROP COLUMN default_subject;
        ALTER TABLE template_series DROP COLUMN default_grade_label;
        ALTER TABLE template_series DROP COLUMN default_answer_style;
        ALTER TABLE template_series DROP COLUMN default_correctness_only;
        """);
}
