using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Vessel.Domain.Accounts;
using Vessel.Domain.Workspace;

namespace Vessel.Persistence.Configurations;

internal sealed class ImportedFillConfiguration : IEntityTypeConfiguration<ImportedFill>
{
    /// <summary>The generated column <c>COALESCE("VenueContractId", "ContractId")</c>; see <see cref="FillIdentity"/>.</summary>
    internal const string NativeContractId = "NativeContractId";
    internal const string IdentityIndex = "IX_imported_fills_OwnerId_AccountId_Native_SourceFillId";

    public void Configure(EntityTypeBuilder<ImportedFill> builder)
    {
        builder.ToTable("imported_fills", table =>
        {
            table.HasCheckConstraint("CK_imported_fills_side", "\"Side\" IN ('buy', 'sell')");
            table.HasCheckConstraint("CK_imported_fills_position_effect", "\"PositionEffect\" IN ('open', 'close', 'flip', 'unknown')");
            table.HasCheckConstraint("CK_imported_fills_fee_basis", "\"FeeBasis\" IN ('reported', 'standard-account-free')");
            table.HasCheckConstraint("CK_imported_fills_pnl_basis", "\"PnlBasis\" IN ('gross', 'net-of-fee')");
            table.HasCheckConstraint("CK_imported_fills_leverage", "\"Leverage\" IS NULL OR \"Leverage\" BETWEEN 1 AND 1000");
        });
        builder.HasKey(x => x.Id);
        builder.HasOne<Account>().WithMany().HasForeignKey(x => new { x.OwnerId, x.AccountId })
            .HasPrincipalKey(x => new { x.OwnerId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        // Issue #186: a fill's identity is the venue trade ID on the venue-native market within the account (FillIdentity).
        // The derived ContractId stays out, so a remapped canonical key cannot import the same trade twice; the native
        // market stays in, because a RISEx trade ID is not documented as unique across markets (execution-facts.md,
        // "Fill identity"). The column is generated, so no stored fact is rewritten.
        builder.Property<string>(NativeContractId).HasMaxLength(128).IsRequired()
            .HasComputedColumnSql("COALESCE(\"VenueContractId\", \"ContractId\")", stored: true);
        builder.HasIndex(nameof(ImportedFill.OwnerId), nameof(ImportedFill.AccountId), NativeContractId, nameof(ImportedFill.SourceFillId))
            .IsUnique().HasDatabaseName(IdentityIndex);
        builder.HasIndex(x => new { x.OwnerId, x.OccurredAtUtc });
        // Issue #106: per-account time reads (the monitor's newest fill, exports, backfill windows) seek here.
        builder.HasIndex(x => new { x.OwnerId, x.AccountId, x.OccurredAtUtc });
        // A fill belongs to the order with the same account, contract and external order ID (LinkedFills, OrderKey).
        builder.HasIndex(x => new { x.OwnerId, x.AccountId, x.ContractId, x.ExternalOrderId });
        builder.Property(x => x.ContractId).HasMaxLength(128);
        builder.Property(x => x.SourceFillId).HasMaxLength(128);
        builder.Property(x => x.VenueContractId).HasMaxLength(128);
        builder.Property(x => x.Side).HasMaxLength(32);
        builder.Property(x => x.Direction).HasMaxLength(128);
        builder.Property(x => x.PositionEffect).HasMaxLength(16);
        builder.Property(x => x.FeeBasis).HasMaxLength(32);
        builder.Property(x => x.PnlBasis).HasMaxLength(16);
        builder.Property(x => x.FeeToken).HasMaxLength(64);
        builder.Property(x => x.ExternalOrderId).HasMaxLength(128);
        builder.Property(x => x.TransactionHash).HasMaxLength(256);
    }
}
