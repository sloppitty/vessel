using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>
    /// Issue #207: an event fill claim (<c>event_fills</c>) names the stored fill's own identity, the trade ID on the
    /// venue-native market within the account (migration <c>FillSourceIdentity</c>), instead of the canonical contract.
    /// Under the contract key, two RISEx fills with one trade ID on two markets sharing a contract name were two facts but
    /// one claim, so the second never got <c>execution.filled</c>.
    /// <para>
    /// No fill is announced again and none newly. The backfill claims, under its native market, every stored copy of an
    /// already claimed trade that the contract key could have kept from being announced: a copy in an order with a Linked
    /// link, whose claim capture already tried, and a copy in an order with a Dismissed link, which may have been linked
    /// before (a declined suggestion looks the same, so such an order, if linked later, announces nothing, as before the
    /// upgrade). A copy in an order that was never linked (no link, or only Suggested or Rejected links) stays unclaimed,
    /// so linking it later announces it like any fill after the baseline: the old key would have hidden it. Copies the
    /// monitoring baseline claimed occurred before it and are never announced, claimed or not.
    /// The existing rows stay as they were (the column is renamed, not rewritten): a row's contract name still matches any
    /// fill stored without a venue contract, whose native market is that name, as before.
    /// </para>
    /// </summary>
    public partial class EventFillNativeIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
            ALTER TABLE event_fills RENAME COLUMN contract_id TO native_contract_id;
            INSERT INTO event_fills(owner_id, account_id, native_contract_id, source_fill_id)
                SELECT f."OwnerId", f."AccountId", f."NativeContractId", f."SourceFillId"
                FROM event_fills e JOIN imported_fills f ON f."OwnerId" = e.owner_id AND f."AccountId" = e.account_id
                    AND f."ContractId" = e.native_contract_id AND f."SourceFillId" = e.source_fill_id
                WHERE EXISTS (
                    SELECT 1 FROM imported_orders o JOIN play_order_links l ON l."OwnerId" = o."OwnerId" AND l."ImportedOrderId" = o."Id"
                    WHERE o."OwnerId" = f."OwnerId" AND o."AccountId" = f."AccountId" AND o."ContractId" = f."ContractId"
                        AND o."ExternalOrderId" = f."ExternalOrderId" AND l."State" IN ('Linked', 'Dismissed'))
            ON CONFLICT DO NOTHING;
            """);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
            INSERT INTO event_fills(owner_id, account_id, native_contract_id, source_fill_id)
                SELECT f."OwnerId", f."AccountId", f."ContractId", f."SourceFillId"
                FROM event_fills e JOIN imported_fills f ON f."OwnerId" = e.owner_id AND f."AccountId" = e.account_id
                    AND f."NativeContractId" = e.native_contract_id AND f."SourceFillId" = e.source_fill_id
            ON CONFLICT DO NOTHING;
            ALTER TABLE event_fills RENAME COLUMN native_contract_id TO contract_id;
            """);
    }
}
