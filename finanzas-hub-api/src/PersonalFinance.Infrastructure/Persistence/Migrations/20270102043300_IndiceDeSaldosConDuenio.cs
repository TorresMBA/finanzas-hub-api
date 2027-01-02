using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalFinance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndiceDeSaldosConDuenio : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_entries_account_id_occurred_on",
                schema: "ledger",
                table: "entries");

            migrationBuilder.CreateIndex(
                name: "ix_entries_account_id_occurred_on",
                schema: "ledger",
                table: "entries",
                columns: new[] { "account_id", "occurred_on" },
                filter: "is_effective")
                .Annotation("Npgsql:IndexInclude", new[] { "signed_amount", "owner_user_id", "workspace_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_entries_account_id_occurred_on",
                schema: "ledger",
                table: "entries");

            migrationBuilder.CreateIndex(
                name: "ix_entries_account_id_occurred_on",
                schema: "ledger",
                table: "entries",
                columns: new[] { "account_id", "occurred_on" },
                filter: "is_effective")
                .Annotation("Npgsql:IndexInclude", new[] { "signed_amount" });
        }
    }
}
