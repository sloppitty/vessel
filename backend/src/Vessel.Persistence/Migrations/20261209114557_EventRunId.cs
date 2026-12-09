using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>
    /// Issue #178: the run identity of an event as a typed column, written with the event, and one index that serves a
    /// run's candidates in sequence order. It replaces the text expression index on <c>payload->>'runId'</c>, which
    /// found a run's events but sorted all of them for every page.
    /// </summary>
    public partial class EventRunId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Plain statements: migrate runs with every host stopped. The backfill is one set-based UPDATE; only a
            // canonical UUID is cast, so a malformed or missing runId stays null and never fails the upgrade. It covers
            // only events grouping can still use: the hub rejects events older than MaxEventAge (at most 30 days), and a
            // new run never shares a run id with an earlier event. Bounding it keeps long retention within the migrate
            // command timeout.
            migrationBuilder.Sql("""
                ALTER TABLE events ADD COLUMN run_id uuid NULL;
                UPDATE events SET run_id = (payload->>'runId')::uuid
                WHERE detected_at > now() - interval '31 days'
                  AND payload->>'runId' ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$';
                CREATE INDEX ix_events_run_sequence ON events(owner_id, run_id, sequence) WHERE run_id IS NOT NULL;
                DROP INDEX ix_events_run;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The payload still holds every runId, so the earlier index is rebuilt from it.
            migrationBuilder.Sql("""
                CREATE INDEX ix_events_run ON events(owner_id, (payload->>'runId'));
                DROP INDEX ix_events_run_sequence;
                ALTER TABLE events DROP COLUMN run_id;
                """);
        }
    }
}
