using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalFinance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AllowNewTransferFee : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_operations_source_module_source_type_source_id",
                schema: "ledger",
                table: "operations");

            migrationBuilder.CreateIndex(
                name: "ix_operations_source_module_source_type_source_id",
                schema: "ledger",
                table: "operations",
                columns: new[] { "source_module", "source_type", "source_id" },
                unique: true,
                filter: "source_id IS NOT NULL AND (source_type <> 'transfer_fee' OR status <> 'Voided')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_operations_source_module_source_type_source_id",
                schema: "ledger",
                table: "operations");

            migrationBuilder.CreateIndex(
                name: "ix_operations_source_module_source_type_source_id",
                schema: "ledger",
                table: "operations",
                columns: new[] { "source_module", "source_type", "source_id" },
                unique: true,
                filter: "source_id IS NOT NULL");
        }
    }
}
