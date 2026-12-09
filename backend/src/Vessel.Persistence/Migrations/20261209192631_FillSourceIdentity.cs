using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>
    /// Issue #186: an imported fill is unique on its venue trade ID within the account, without the derived canonical
    /// <c>ContractId</c>. Under the old key a renamed contract or a changed native-to-canonical mapping imported the same
    /// trade again as a second fill. Every supported venue's trade ID is unique across its markets (execution-facts.md,
    /// "Fill identity").
    /// </summary>
    public partial class FillSourceIdentity : Migration
    {
        /// <summary>
        /// The guard's message. A trade stored twice under different contracts is a duplicate fact, but which copy holds the
        /// owner's links, allocations and review is the owner's decision; the upgrade never deletes or merges one.
        /// </summary>
        internal const string DuplicateMessage = "Fill identity upgrade stopped: % imported trade IDs are stored more than once " +
            "in the same account under different contracts. Nothing was changed. See deploy/README.md, \"Duplicate imported fills\".";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Plain statements: migrate runs with every host stopped and in one transaction, so a refusal leaves the old
            // index and every fact as they were. The check and the new index are each one set-based statement.
            migrationBuilder.Sql($$"""
                DO $fill_identity$
                DECLARE duplicates bigint;
                BEGIN
                    SELECT count(*) INTO duplicates FROM (
                        SELECT 1 FROM imported_fills
                        GROUP BY "OwnerId", "AccountId", "SourceFillId"
                        HAVING count(*) > 1
                    ) d;
                    IF duplicates > 0 THEN
                        RAISE EXCEPTION '{{DuplicateMessage}}', duplicates;
                    END IF;
                END $fill_identity$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_imported_fills_OwnerId_AccountId_ContractId_SourceFillId",
                table: "imported_fills");

            migrationBuilder.CreateIndex(
                name: "IX_imported_fills_OwnerId_AccountId_SourceFillId",
                table: "imported_fills",
                columns: new[] { "OwnerId", "AccountId", "SourceFillId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The new key is the stricter one, so the earlier index always builds.
            migrationBuilder.DropIndex(
                name: "IX_imported_fills_OwnerId_AccountId_SourceFillId",
                table: "imported_fills");

            migrationBuilder.CreateIndex(
                name: "IX_imported_fills_OwnerId_AccountId_ContractId_SourceFillId",
                table: "imported_fills",
                columns: new[] { "OwnerId", "AccountId", "ContractId", "SourceFillId" },
                unique: true);
        }
    }
}
