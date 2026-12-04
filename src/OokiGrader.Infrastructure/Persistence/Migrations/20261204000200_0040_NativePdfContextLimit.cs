using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OokiGrader.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OokiGraderDbContext))]
[Migration("20261204000200_0040_NativePdfContextLimit")]
public sealed class NativePdfContextLimitMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE pricing_snapshot ADD COLUMN native_pdf_context_tokens INTEGER;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE pricing_snapshot DROP COLUMN native_pdf_context_tokens;");
}
