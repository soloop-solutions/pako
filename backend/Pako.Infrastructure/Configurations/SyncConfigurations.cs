using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;

namespace Pako.Infrastructure.Configurations;

public class SyncHomeConfiguration : IEntityTypeConfiguration<SyncHome>
{
    public void Configure(EntityTypeBuilder<SyncHome> builder)
    {
        builder.ToTable("sync_homes");
        builder.HasKey(h => h.Id);
        builder.Property(h => h.Name).IsRequired().HasMaxLength(120);
        builder.Property(h => h.MachineName).HasMaxLength(120);
        builder.Property(h => h.AppVersion).HasMaxLength(64);
        builder.Property(h => h.UnsentEvents).HasDefaultValue(0);
        builder.Property(h => h.HeldMasterRows).HasDefaultValue(0);
        builder.Property(h => h.OfflineAfterHours).HasDefaultValue(6);
        builder.Property(h => h.NotifiedOffline).HasDefaultValue(false);
        builder.Property(h => h.NotifiedClockSkew).HasDefaultValue(false);
        builder.Property(h => h.NotifiedUnsentOld).HasDefaultValue(false);
        builder.Property(h => h.NotifiedFiscalAttention).HasDefaultValue(false);
        builder.HasIndex(h => h.CompanyId);
        builder.HasOne<Company>().WithMany().HasForeignKey(h => h.CompanyId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class SyncHomeCredentialConfiguration : IEntityTypeConfiguration<SyncHomeCredential>
{
    public void Configure(EntityTypeBuilder<SyncHomeCredential> builder)
    {
        builder.ToTable("sync_home_credentials");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.TokenHash).IsRequired().HasMaxLength(128);
        builder.Property(c => c.MachineName).HasMaxLength(120);
        builder.HasIndex(c => c.TokenHash).IsUnique();
        builder.HasIndex(c => c.HomeId);
        builder.HasIndex(c => c.CompanyId);
        builder.HasOne<Company>().WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(c => c.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class SyncPairingCodeConfiguration : IEntityTypeConfiguration<SyncPairingCode>
{
    public void Configure(EntityTypeBuilder<SyncPairingCode> builder)
    {
        builder.ToTable("sync_pairing_codes");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.CodeHash).IsRequired().HasMaxLength(128);
        builder.HasIndex(c => c.CodeHash);
        builder.HasIndex(c => c.HomeId);
        builder.HasIndex(c => c.CompanyId);
        builder.HasOne<Company>().WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(c => c.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class WarehouseHomeConfiguration : IEntityTypeConfiguration<WarehouseHome>
{
    public void Configure(EntityTypeBuilder<WarehouseHome> builder)
    {
        builder.ToTable("warehouse_homes");
        builder.HasKey(w => w.WarehouseId);
        builder.Property(w => w.WarehouseId).ValueGeneratedNever();
        builder.HasIndex(w => new { w.CompanyId, w.HomeId });
        builder.HasOne<Company>().WithMany().HasForeignKey(w => w.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(w => w.WarehouseId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class SyncHomeEpochConfiguration : IEntityTypeConfiguration<SyncHomeEpoch>
{
    public void Configure(EntityTypeBuilder<SyncHomeEpoch> builder)
    {
        builder.ToTable("sync_home_epochs");
        builder.HasKey(e => e.EpochId);
        builder.Property(e => e.EpochId).ValueGeneratedNever();
        builder.Property(e => e.Reason).IsRequired().HasMaxLength(64);
        builder.Property(e => e.CloseReason).HasMaxLength(64);
        builder.Property(e => e.AppliedThroughSeq).HasDefaultValue(0L);
        builder.HasIndex(e => new { e.HomeId, e.OpenedAt });
        builder.HasIndex(e => e.CompanyId);
        builder.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(e => e.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class SyncReceivedEventConfiguration : IEntityTypeConfiguration<SyncReceivedEvent>
{
    public void Configure(EntityTypeBuilder<SyncReceivedEvent> builder)
    {
        builder.ToTable("sync_received_events");
        builder.HasKey(e => new { e.HomeId, e.EpochId, e.Seq });
        builder.Property(e => e.Kind).HasConversion<string>().HasMaxLength(32);
        builder.Property(e => e.PayloadHash).IsRequired().HasMaxLength(128);
        builder.HasIndex(e => e.EventId).IsUnique();
        builder.HasIndex(e => e.CompanyId);
        builder.HasOne<Company>().WithMany().HasForeignKey(e => e.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(e => e.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class MirrorStockMoveConfiguration : IEntityTypeConfiguration<MirrorStockMove>
{
    public void Configure(EntityTypeBuilder<MirrorStockMove> builder)
    {
        builder.ToTable("mirror_stock_moves");
        builder.HasKey(m => new { m.MoveId, m.WarehouseId, m.LotKey });
        builder.Property(m => m.LotKey).HasMaxLength(64);
        builder.Property(m => m.QuantityDelta).HasColumnType("numeric(18,4)");
        builder.Property(m => m.Kind).IsRequired().HasMaxLength(16);
        builder.Property(m => m.SourceType).IsRequired().HasMaxLength(16);
        builder.Property(m => m.Reference).HasMaxLength(64);
        builder.HasIndex(m => new { m.HomeId, m.EpochId, m.Seq });
        builder.HasIndex(m => new { m.CompanyId, m.WarehouseId, m.ItemId, m.Date });
        builder.HasOne<Company>().WithMany().HasForeignKey(m => m.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(m => m.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class MirrorStockBalanceConfiguration : IEntityTypeConfiguration<MirrorStockBalance>
{
    public void Configure(EntityTypeBuilder<MirrorStockBalance> builder)
    {
        builder.ToTable("mirror_stock_balances");
        builder.HasKey(b => new { b.HomeId, b.WarehouseId, b.ItemId, b.LotKey });
        builder.Property(b => b.LotKey).HasMaxLength(64);
        builder.Property(b => b.Quantity).HasColumnType("numeric(18,4)");
        builder.HasIndex(b => new { b.CompanyId, b.WarehouseId, b.ItemId });
        builder.HasOne<Company>().WithMany().HasForeignKey(b => b.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(b => b.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class MirrorFiscalCouponConfiguration : IEntityTypeConfiguration<MirrorFiscalCoupon>
{
    public void Configure(EntityTypeBuilder<MirrorFiscalCoupon> builder)
    {
        builder.ToTable("mirror_fiscal_coupons");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Type).IsRequired().HasMaxLength(16);
        builder.Property(c => c.VerificationNo).IsRequired().HasMaxLength(16);
        builder.Property(c => c.PosCouponDetails).IsRequired();
        builder.Property(c => c.Signature).IsRequired().HasMaxLength(256);
        builder.Property(c => c.QrCode).IsRequired();
        builder.Property(c => c.AtkStatus).IsRequired().HasMaxLength(16);
        builder.Property(c => c.AtkError).HasMaxLength(1000);
        builder.HasIndex(c => new { c.CompanyId, c.RegisterId, c.CouponId }).IsUnique();
        builder.HasIndex(c => new { c.HomeId, c.IssuedAt });
        builder.HasOne<Company>().WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(c => c.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class SyncDiscrepancyConfiguration : IEntityTypeConfiguration<SyncDiscrepancy>
{
    public void Configure(EntityTypeBuilder<SyncDiscrepancy> builder)
    {
        builder.ToTable("sync_discrepancies");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Kind).HasConversion<string>().HasMaxLength(32);
        builder.Property(d => d.LotNumber).HasMaxLength(64);
        builder.Property(d => d.HomeQuantity).HasColumnType("numeric(18,4)");
        builder.Property(d => d.MirrorQuantity).HasColumnType("numeric(18,4)");
        builder.Property(d => d.Detail).HasMaxLength(2000);
        builder.Property(d => d.Note).HasMaxLength(1000);
        builder.HasIndex(d => new { d.CompanyId, d.DetectedAt });
        builder.HasIndex(d => new { d.HomeId, d.Kind, d.ItemId });
        builder.HasOne<Company>().WithMany().HasForeignKey(d => d.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(d => d.HomeId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class HomeTransferConfiguration : IEntityTypeConfiguration<HomeTransfer>
{
    public void Configure(EntityTypeBuilder<HomeTransfer> builder)
    {
        builder.ToTable("home_transfers");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.State).HasConversion<string>().HasMaxLength(16);
        builder.Property(t => t.Note).HasMaxLength(500);
        builder.HasIndex(t => new { t.CompanyId, t.State });
        builder.HasIndex(t => new { t.SourceHomeId, t.State });
        builder.HasIndex(t => new { t.DestinationHomeId, t.State });
        builder.HasOne<Company>().WithMany().HasForeignKey(t => t.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(t => t.SourceWarehouseId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(t => t.DestinationWarehouseId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(t => t.SourceHomeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<SyncHome>().WithMany().HasForeignKey(t => t.DestinationHomeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(t => t.Lines).WithOne().HasForeignKey(l => l.TransferId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class HomeTransferLineConfiguration : IEntityTypeConfiguration<HomeTransferLine>
{
    public void Configure(EntityTypeBuilder<HomeTransferLine> builder)
    {
        builder.ToTable("home_transfer_lines");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.LotNumber).HasMaxLength(64);
        builder.Property(l => l.Quantity).HasColumnType("numeric(18,4)");
        builder.Property(l => l.ShippedQuantity).HasColumnType("numeric(18,4)").HasDefaultValue(0m);
        builder.Property(l => l.ReceivedQuantity).HasColumnType("numeric(18,4)").HasDefaultValue(0m);
        builder.HasOne<Item>().WithMany().HasForeignKey(l => l.ItemId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class SyncMasterChangeConfiguration : IEntityTypeConfiguration<SyncMasterChange>
{
    public void Configure(EntityTypeBuilder<SyncMasterChange> builder)
    {
        builder.ToTable("sync_master_changes");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).UseIdentityByDefaultColumn();
        builder.Property(c => c.EntityType).IsRequired().HasMaxLength(32);
        builder.Property(c => c.Xid).HasColumnType("xid8").HasDefaultValueSql("pg_current_xact_id()").ValueGeneratedOnAdd();
        builder.HasIndex(c => new { c.CompanyId, c.Id });
        builder.HasOne<Company>().WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class SyncLinkConfiguration : IEntityTypeConfiguration<SyncLink>
{
    public void Configure(EntityTypeBuilder<SyncLink> builder)
    {
        builder.ToTable("sync_link", t => t.HasCheckConstraint("CK_sync_link_single_row", "\"Id\" = 1"));
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.Property(l => l.CloudUrl).IsRequired().HasMaxLength(512);
        builder.Property(l => l.NewEpochReason).HasMaxLength(64);
        builder.Property(l => l.LastError).HasMaxLength(1000);
        builder.Property(l => l.EpochAnnounced).HasDefaultValue(false);
        builder.Property(l => l.NextSeq).HasDefaultValue(1L);
        builder.Property(l => l.MasterCursor).HasDefaultValue(0L);
        builder.Property(l => l.FailureCount).HasDefaultValue(0);
        builder.Property(l => l.HeldMasterItems).IsRequired().HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
    }
}

public class SyncOutboxRowConfiguration : IEntityTypeConfiguration<SyncOutboxRow>
{
    public void Configure(EntityTypeBuilder<SyncOutboxRow> builder)
    {
        builder.ToTable("sync_outbox");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).UseIdentityByDefaultColumn();
        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(32);
        builder.Property(r => r.Payload).IsRequired().HasColumnType("jsonb");
        builder.Property(r => r.LastError).HasMaxLength(1000);
        builder.Property(r => r.Attempts).HasDefaultValue(0);
        builder.HasIndex(r => r.EventId).IsUnique();
        builder.HasIndex(r => new { r.EpochId, r.Seq }).IsUnique();
        builder.HasIndex(r => r.Id)
            .HasDatabaseName("IX_sync_outbox_unsequenced")
            .HasFilter("\"Seq\" IS NULL AND \"SupersededAt\" IS NULL");
        builder.HasOne<Company>().WithMany().HasForeignKey(r => r.CompanyId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class SyncIdMapConfiguration : IEntityTypeConfiguration<SyncIdMap>
{
    public void Configure(EntityTypeBuilder<SyncIdMap> builder)
    {
        builder.ToTable("sync_id_map");
        builder.HasKey(m => new { m.EntityType, m.LocalId });
        builder.Property(m => m.EntityType).HasMaxLength(32);
        builder.HasIndex(m => new { m.EntityType, m.CloudId }).IsUnique();
    }
}
