using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vessel.Persistence.Migrations
{
    /// <summary>An order size a venue did not report is unknown (null), never zero (review F8, RISEx percentage TP/SL).</summary>
    public partial class NullableOrderSizes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "RemainingSize",
                table: "imported_orders",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "OriginalSize",
                table: "imported_orders",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The earlier schema cannot hold an unknown size; it stored zero, as the adapter did before.
            migrationBuilder.Sql("""
                UPDATE imported_orders SET "OriginalSize" = 0 WHERE "OriginalSize" IS NULL;
                UPDATE imported_orders SET "RemainingSize" = 0 WHERE "RemainingSize" IS NULL;
                """);

            migrationBuilder.AlterColumn<decimal>(
                name: "RemainingSize",
                table: "imported_orders",
                type: "numeric",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "OriginalSize",
                table: "imported_orders",
                type: "numeric",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);
        }
    }
}
