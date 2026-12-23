using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MobyGuard.Migrations
{
    /// <inheritdoc />
    public partial class AddRetentionPolicyNextRunAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NextRunAt",
                table: "RetentionPolicies",
                type: "TEXT",
                nullable: true);

            // Existing scheduled policies keep their cadence: one interval after the last run (or creation).
            migrationBuilder.Sql("""
                UPDATE "RetentionPolicies"
                SET "NextRunAt" = datetime(COALESCE("LastRunAt", "CreatedAt"), '+' || "RunIntervalHours" || ' hours')
                WHERE "IsEnabled" = 1 AND "RunIntervalHours" IS NOT NULL AND "RunIntervalHours" >= 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NextRunAt",
                table: "RetentionPolicies");
        }
    }
}
