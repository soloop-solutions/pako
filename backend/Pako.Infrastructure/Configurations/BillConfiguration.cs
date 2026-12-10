using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Pako.Domain.Bills;
using Pako.Domain.Invoicing;

namespace Pako.Infrastructure.Configurations;

public class BillConfiguration : IEntityTypeConfiguration<Bill>
{
    public void Configure(EntityTypeBuilder<Bill> builder)
    {
        builder.ToTable("bills");
        builder.HasKey(b => b.Id);
        builder.Property(b => b.State).HasConversion<string>().HasMaxLength(16);
        builder.Property(b => b.VendorReference).HasMaxLength(128);
        builder.Property(b => b.InternalNotes).HasMaxLength(1000);
        builder.Property(b => b.PriceMode).HasDefaultValue(PriceMode.GrossInclusive);
        builder.Property(b => b.RowVersion).IsRowVersion();
        builder.HasMany(b => b.Lines)
            .WithOne(l => l.Bill)
            .HasForeignKey(l => l.BillId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(b => new { b.CompanyId, b.State });
        builder.HasIndex(b => new { b.CompanyId, b.PartnerId, b.VendorReference })
            .HasFilter("\"VendorReference\" IS NOT NULL AND \"State\" != 'Cancelled'")
            .IsUnique();
        builder.HasOne<Bill>().WithMany().HasForeignKey(b => b.OriginalBillId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Pako.Domain.Inventory.Warehouse>().WithMany().HasForeignKey(b => b.WarehouseId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Pako.Domain.Ledger.Project>().WithMany().HasForeignKey(b => b.ProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}
