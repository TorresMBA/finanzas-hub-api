using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalFinance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ImportUndo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_import_sessions_status",
                schema: "integrations",
                table: "import_sessions");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "undone_at",
                schema: "integrations",
                table: "import_sessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_import_sessions_status",
                schema: "integrations",
                table: "import_sessions",
                sql: "status IN ('Review', 'Committed', 'Undone')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_import_sessions_status",
                schema: "integrations",
                table: "import_sessions");

            migrationBuilder.DropColumn(
                name: "undone_at",
                schema: "integrations",
                table: "import_sessions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_import_sessions_status",
                schema: "integrations",
                table: "import_sessions",
                sql: "status IN ('Review', 'Committed')");
        }
    }
}
