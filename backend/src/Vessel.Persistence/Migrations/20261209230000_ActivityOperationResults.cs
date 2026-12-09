using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>
    /// Issue #183: what Overview, the sizing fallback and Review read from the Activity read model instead of aggregating an
    /// owner's whole retained history. <c>activity_operations</c> gains each operation's exit time and net result (an exact
    /// decimal string, summed as <c>numeric</c>); <c>activity_operation_rows</c> gains its exact entry notional, the order keys
    /// of its executions with each order's retained quantity across the account, and its fill IDs, which the
    /// known-missing-execution and allocated-fill rules read. Stored parts
    /// built before this migration lack them, so every part is marked out of date (revision -1): the worker, a read, or
    /// <c>activity-rebuild --apply</c> builds it again from the retained facts. No fact is changed.
    /// </summary>
    public partial class ActivityOperationResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE activity_operations ADD COLUMN closed_at timestamptz, ADD COLUMN net_result text;
                ALTER TABLE activity_operation_rows ADD COLUMN entry_notional text,
                    ADD COLUMN order_contracts text[] NOT NULL DEFAULT '{}',
                    ADD COLUMN order_ids text[] NOT NULL DEFAULT '{}',
                    ADD COLUMN order_retained text[] NOT NULL DEFAULT '{}',
                    ADD COLUMN fill_ids uuid[] NOT NULL DEFAULT '{}';
                -- Overview's realized result per account and period, and the closed operations sizing and Review score: only
                -- closed and incomplete operations, by the time Overview places them in a period (exit, else last execution).
                CREATE INDEX ix_activity_operations_results ON activity_operations (account_id, (coalesce(closed_at, last_occurred_at)))
                    WHERE status IN ('closed', 'incomplete');
                UPDATE activity_projection_accounts SET revision = -1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX ix_activity_operations_results;
                ALTER TABLE activity_operation_rows DROP COLUMN entry_notional, DROP COLUMN order_contracts, DROP COLUMN order_ids,
                    DROP COLUMN order_retained, DROP COLUMN fill_ids;
                ALTER TABLE activity_operations DROP COLUMN closed_at, DROP COLUMN net_result;
                UPDATE activity_projection_accounts SET revision = -1;
                """);
        }
    }
}
