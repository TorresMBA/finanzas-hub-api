using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PersonalFinance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWeeklyAndSemiMonthlyRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_recurring_rules_frequency",
                schema: "scheduling",
                table: "recurring_rules");

            migrationBuilder.AddCheckConstraint(
                name: "ck_recurring_rules_frequency",
                schema: "scheduling",
                table: "recurring_rules",
                sql: "frequency IN ('Once', 'Weekly', 'SemiMonthly', 'Monthly', 'Yearly')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_recurring_rules_frequency",
                schema: "scheduling",
                table: "recurring_rules");

            migrationBuilder.AddCheckConstraint(
                name: "ck_recurring_rules_frequency",
                schema: "scheduling",
                table: "recurring_rules",
                sql: "frequency IN ('Once', 'Monthly', 'Yearly')");
        }
    }
}
