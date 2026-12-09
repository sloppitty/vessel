using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>
    /// Issue #186: an imported fill is unique on its venue trade ID on the venue-native market within the account, not on
    /// the derived canonical <c>ContractId</c>. Under the old key a changed native-to-canonical mapping imported the same
    /// trade again as a second fill. The native market is the generated column
    /// <c>NativeContractId = COALESCE("VenueContractId", "ContractId")</c> (see <c>FillIdentity</c>), so no stored fact is
    /// rewritten. The market stays in the key because a RISEx trade ID is not documented as unique across markets
    /// (execution-facts.md, "Fill identity").
    /// </summary>
    public partial class FillSourceIdentity : Migration
    {
        /// <summary>
        /// The guard's message. A trade stored twice under different contracts is a duplicate fact, but which copy holds the
        /// owner's links, allocations and review is the owner's decision; the upgrade never deletes or merges one.
        /// </summary>
        internal const string DuplicateMessage = "Fill identity upgrade stopped: % imported trade IDs are stored more than once " +
            "on the same venue market of an account under different contracts. Nothing was changed. See deploy/README.md, " +
            "\"Duplicate imported fills\".";

        /// <summary>The rollback guard's message: a trade ID repeated on two native markets of one contract since the upgrade.</summary>
        internal const string RollbackMessage = "Fill identity rollback stopped: % imported trade IDs are stored on more than one " +
            "venue market of the same contract in an account, which the earlier index cannot hold. Nothing was changed.";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Plain statements: migrate runs with every host stopped and in one transaction, so a refusal leaves the old
            // index and every fact as they were. Adding the stored column rewrites imported_fills once.
            migrationBuilder.Sql($$"""
                DO $fill_identity$
                DECLARE duplicates bigint;
                BEGIN
                    SELECT count(*) INTO duplicates FROM (
                        SELECT 1 FROM imported_fills
                        GROUP BY "OwnerId", "AccountId", COALESCE("VenueContractId", "ContractId"), "SourceFillId"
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

            migrationBuilder.AddColumn<string>(
                name: "NativeContractId",
                table: "imported_fills",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                computedColumnSql: "COALESCE(\"VenueContractId\", \"ContractId\")",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_imported_fills_OwnerId_AccountId_Native_SourceFillId",
                table: "imported_fills",
                columns: new[] { "OwnerId", "AccountId", "NativeContractId", "SourceFillId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The earlier key cannot hold one trade ID on two native markets that share a canonical contract (a RISEx
            // retired and live market), which this key keeps as two fills. Refuse rather than delete either.
            migrationBuilder.Sql($$"""
                DO $fill_identity$
                DECLARE duplicates bigint;
                BEGIN
                    SELECT count(*) INTO duplicates FROM (
                        SELECT 1 FROM imported_fills
                        GROUP BY "OwnerId", "AccountId", "ContractId", "SourceFillId"
                        HAVING count(*) > 1
                    ) d;
                    IF duplicates > 0 THEN
                        RAISE EXCEPTION '{{RollbackMessage}}', duplicates;
                    END IF;
                END $fill_identity$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_imported_fills_OwnerId_AccountId_Native_SourceFillId",
                table: "imported_fills");

            migrationBuilder.DropColumn(
                name: "NativeContractId",
                table: "imported_fills");

            migrationBuilder.CreateIndex(
                name: "IX_imported_fills_OwnerId_AccountId_ContractId_SourceFillId",
                table: "imported_fills",
                columns: new[] { "OwnerId", "AccountId", "ContractId", "SourceFillId" },
                unique: true);
        }
    }
}
