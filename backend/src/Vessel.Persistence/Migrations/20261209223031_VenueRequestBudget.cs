using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>
    /// trk #185: one token bucket per venue, shared by every API and worker replica (<c>VenueBudgetStore</c>). Server-wide
    /// state like <c>server_venue_deadlines</c>: no owner column and no owner facts. Rows are created on a venue's first
    /// request and start full, so the upgrade needs no backfill, and dropping the table only forgets recent spending.
    /// <c>busy_until</c> is the budget's own hold after it refused a monitor read: the scheduler starts no run on the venue
    /// before it, and it is never a venue deadline.
    /// </summary>
    public partial class VenueRequestBudget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
            CREATE TABLE server_venue_budgets (
                venue_id varchar(64) PRIMARY KEY,
                tokens double precision NOT NULL,
                available double precision NOT NULL,
                refilled_at timestamp with time zone NOT NULL,
                busy_until timestamp with time zone NULL
            );
            """);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("DROP TABLE server_venue_budgets;");
    }
}
