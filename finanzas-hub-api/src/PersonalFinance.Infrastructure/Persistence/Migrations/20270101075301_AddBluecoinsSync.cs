using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalFinance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBluecoinsSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bluecoins_links",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_id = table.Column<long>(type: "bigint", nullable: false),
                    counter_external_id = table.Column<long>(type: "bigint", nullable: true),
                    operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    fingerprint = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    is_voided = table.Column<bool>(type: "boolean", nullable: false),
                    missing_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bluecoins_links", x => x.id);
                    table.CheckConstraint("ck_bluecoins_links_kind", "kind IN ('Income', 'Expense', 'Transfer', 'OpeningBalance')");
                });

            migrationBuilder.CreateTable(
                name: "bluecoins_syncs",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    copied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bluecoins_syncs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "bluecoins_accounts",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_id = table.Column<long>(type: "bigint", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sync_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bluecoins_accounts", x => x.id);
                    table.ForeignKey(
                        name: "fk_bluecoins_accounts_bluecoins_syncs_sync_id",
                        column: x => x.sync_id,
                        principalSchema: "integrations",
                        principalTable: "bluecoins_syncs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "bluecoins_categories",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_id = table.Column<long>(type: "bigint", nullable: false),
                    is_income = table.Column<bool>(type: "boolean", nullable: false),
                    category_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sync_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bluecoins_categories", x => x.id);
                    table.ForeignKey(
                        name: "fk_bluecoins_categories_bluecoins_syncs_sync_id",
                        column: x => x.sync_id,
                        principalSchema: "integrations",
                        principalTable: "bluecoins_syncs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_accounts_sync_id_account_id",
                schema: "integrations",
                table: "bluecoins_accounts",
                columns: new[] { "sync_id", "account_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_accounts_sync_id_external_id",
                schema: "integrations",
                table: "bluecoins_accounts",
                columns: new[] { "sync_id", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_categories_sync_id_external_id_is_income",
                schema: "integrations",
                table: "bluecoins_categories",
                columns: new[] { "sync_id", "external_id", "is_income" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_links_operation_id",
                schema: "integrations",
                table: "bluecoins_links",
                column: "operation_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_links_owner_external_id",
                schema: "integrations",
                table: "bluecoins_links",
                columns: new[] { "workspace_id", "owner_user_id", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_syncs_owner",
                schema: "integrations",
                table: "bluecoins_syncs",
                columns: new[] { "workspace_id", "owner_user_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bluecoins_accounts",
                schema: "integrations");

            migrationBuilder.DropTable(
                name: "bluecoins_categories",
                schema: "integrations");

            migrationBuilder.DropTable(
                name: "bluecoins_links",
                schema: "integrations");

            migrationBuilder.DropTable(
                name: "bluecoins_syncs",
                schema: "integrations");
        }
    }
}
