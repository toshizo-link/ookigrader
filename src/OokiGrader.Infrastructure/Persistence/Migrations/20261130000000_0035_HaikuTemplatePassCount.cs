using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OokiGrader.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OokiGraderDbContext))]
[Migration("20261130000000_0035_HaikuTemplatePassCount")]
public sealed class HaikuTemplatePassCount : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            ALTER TABLE site_settings ADD COLUMN haiku_template_pass_count INTEGER NOT NULL DEFAULT 2
                CONSTRAINT ck_site_settings_haiku_template_pass_count CHECK (haiku_template_pass_count BETWEEN 1 AND 3);
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE site_settings DROP COLUMN haiku_template_pass_count;");
}
