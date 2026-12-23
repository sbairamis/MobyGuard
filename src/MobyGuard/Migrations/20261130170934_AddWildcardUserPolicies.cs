using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MobyGuard.Migrations
{
    /// <inheritdoc />
    public partial class AddWildcardUserPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RepositoryPermissions_UserId_RepositoryPattern",
                table: "RepositoryPermissions");

            migrationBuilder.AlterColumn<int>(
                name: "UserId",
                table: "RepositoryPermissions",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AddColumn<string>(
                name: "UsernamePattern",
                table: "RepositoryPermissions",
                type: "TEXT",
                nullable: true,
                collation: "NOCASE");

            migrationBuilder.CreateIndex(
                name: "IX_RepositoryPermissions_UserId_RepositoryPattern",
                table: "RepositoryPermissions",
                columns: new[] { "UserId", "RepositoryPattern" },
                unique: true,
                filter: "\"UserId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RepositoryPermissions_UsernamePattern_RepositoryPattern",
                table: "RepositoryPermissions",
                columns: new[] { "UsernamePattern", "RepositoryPattern" },
                unique: true,
                filter: "\"UsernamePattern\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RepositoryPermissions_UserId_RepositoryPattern",
                table: "RepositoryPermissions");

            migrationBuilder.DropIndex(
                name: "IX_RepositoryPermissions_UsernamePattern_RepositoryPattern",
                table: "RepositoryPermissions");

            migrationBuilder.DropColumn(
                name: "UsernamePattern",
                table: "RepositoryPermissions");

            migrationBuilder.AlterColumn<int>(
                name: "UserId",
                table: "RepositoryPermissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepositoryPermissions_UserId_RepositoryPattern",
                table: "RepositoryPermissions",
                columns: new[] { "UserId", "RepositoryPattern" },
                unique: true);
        }
    }
}
