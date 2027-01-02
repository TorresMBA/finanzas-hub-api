using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalFinance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBluecoinsWriting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "base_currency",
                schema: "integrations",
                table: "bluecoins_syncs",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_awaiting",
                schema: "integrations",
                table: "bluecoins_links",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sent_at",
                schema: "integrations",
                table: "bluecoins_links",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_write",
                schema: "integrations",
                table: "bluecoins_connections",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "writes_since",
                schema: "integrations",
                table: "bluecoins_connections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "written_at",
                schema: "integrations",
                table: "bluecoins_connections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "written_change",
                schema: "integrations",
                table: "bluecoins_connections",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "bluecoins_originals",
                schema: "integrations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    copied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bluecoins_originals", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_bluecoins_originals_owner_saved_at",
                schema: "integrations",
                table: "bluecoins_originals",
                columns: new[] { "workspace_id", "owner_user_id", "saved_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bluecoins_originals",
                schema: "integrations");

            migrationBuilder.DropColumn(
                name: "base_currency",
                schema: "integrations",
                table: "bluecoins_syncs");

            migrationBuilder.DropColumn(
                name: "is_awaiting",
                schema: "integrations",
                table: "bluecoins_links");

            migrationBuilder.DropColumn(
                name: "sent_at",
                schema: "integrations",
                table: "bluecoins_links");

            migrationBuilder.DropColumn(
                name: "last_write",
                schema: "integrations",
                table: "bluecoins_connections");

            migrationBuilder.DropColumn(
                name: "writes_since",
                schema: "integrations",
                table: "bluecoins_connections");

            migrationBuilder.DropColumn(
                name: "written_at",
                schema: "integrations",
                table: "bluecoins_connections");

            migrationBuilder.DropColumn(
                name: "written_change",
                schema: "integrations",
                table: "bluecoins_connections");
        }
    }
}
