using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Sef.Cloud.Data;

public class SefDbContext(DbContextOptions<SefDbContext> options) : DbContext(options)
{
    public const string Schema = "sef";

    public DbSet<SefRegister> Registers => Set<SefRegister>();
    public DbSet<SefRegisterCertificate> RegisterCertificates => Set<SefRegisterCertificate>();
    public DbSet<SefCoupon> Coupons => Set<SefCoupon>();
    public DbSet<SefTransmissionLog> TransmissionLog => Set<SefTransmissionLog>();
    public DbSet<SefApiCredential> ApiCredentials => Set<SefApiCredential>();
    public DbSet<SefAuditEvent> AuditEvents => Set<SefAuditEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<SefRegister>(b =>
        {
            b.ToTable("registers");
            b.HasKey(r => r.Id);
            b.Property(r => r.NuiOrFiscalNo).IsRequired().HasMaxLength(32);
            b.Property(r => r.StoreLocation).IsRequired().HasMaxLength(256);
            b.HasIndex(r => new { r.TenantId, r.Branch, r.Pos }).IsUnique().HasFilter("\"IsActive\"");
        });

        modelBuilder.Entity<SefRegisterCertificate>(b =>
        {
            b.ToTable("register_certificates");
            b.HasKey(c => c.Id);
            b.Property(c => c.CertificatePem).IsRequired();
            b.Property(c => c.Thumbprint).HasMaxLength(128);
            b.HasIndex(c => new { c.TenantId, c.RegisterId, c.ReplacedAt });
            b.HasOne<SefRegister>().WithMany().HasForeignKey(c => c.RegisterId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SefCoupon>(b =>
        {
            b.ToTable("coupons");
            b.HasKey(c => c.Id);
            b.Property(c => c.IdempotencyKey).IsRequired().HasMaxLength(128);
            b.Property(c => c.RequestHash).IsRequired().HasMaxLength(128);
            b.Property(c => c.Kind).IsRequired().HasMaxLength(16);
            b.Property(c => c.State).HasConversion<string>().HasMaxLength(16);
            b.Property(c => c.VerificationNo).IsRequired().HasMaxLength(16);
            b.Property(c => c.PosCouponDetails).IsRequired();
            b.Property(c => c.Signature).IsRequired().HasMaxLength(256);
            b.Property(c => c.QrCode).IsRequired();
            b.Property(c => c.CertificateThumbprint).HasMaxLength(128);
            b.Property(c => c.AtkError).HasMaxLength(1000);
            b.HasIndex(c => new { c.TenantId, c.IdempotencyKey }).IsUnique();
            b.HasIndex(c => new { c.TenantId, c.CouponId }).IsUnique();
            b.HasIndex(c => new { c.State, c.NextRetryAt });
            b.HasIndex(c => new { c.TenantId, c.IssuedAt, c.CouponId });
            b.HasOne<SefRegister>().WithMany().HasForeignKey(c => c.RegisterId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SefTransmissionLog>(b =>
        {
            b.ToTable("transmission_log");
            b.HasKey(l => l.Id);
            b.Property(l => l.Result).HasConversion<string>().HasMaxLength(16);
            b.Property(l => l.AtkMessage).HasMaxLength(1000);
            b.Property(l => l.CouponTotal).HasPrecision(18, 2);
            b.HasIndex(l => new { l.TenantId, l.Timestamp });
            b.HasIndex(l => new { l.TenantId, l.RegisterId, l.Timestamp });
        });

        modelBuilder.Entity<SefApiCredential>(b =>
        {
            b.ToTable("api_credentials");
            b.HasKey(c => c.Id);
            b.Property(c => c.KeyHash).IsRequired().HasMaxLength(128);
            b.HasIndex(c => c.KeyHash).IsUnique();
            b.HasIndex(c => c.TenantId);
        });

        modelBuilder.Entity<SefAuditEvent>(b =>
        {
            b.ToTable("audit_events");
            b.HasKey(e => e.Id);
            b.Property(e => e.Kind).IsRequired().HasMaxLength(32);
            b.Property(e => e.Detail).HasMaxLength(1000);
            b.Property(e => e.PrevHash).IsRequired().HasMaxLength(64);
            b.Property(e => e.Hash).IsRequired().HasMaxLength(64);
            b.HasIndex(e => new { e.TenantId, e.At });
            b.HasIndex(e => new { e.TenantId, e.Sequence }).IsUnique();
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        PendingAuditEvents().Count == 0
            ? base.SaveChanges(acceptAllChangesOnSuccess)
            : throw new InvalidOperationException("Audit events are chained and must be saved with SaveChangesAsync.");

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var pending = PendingAuditEvents();
        if (pending.Count == 0) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        await using var transaction = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        await AuditChain.ChainAsync(this, pending, cancellationToken);
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    private List<SefAuditEvent> PendingAuditEvents() =>
        ChangeTracker.Entries<SefAuditEvent>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
}

public class SefDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SefDbContext>
{
    public SefDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SefDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("SEF_DESIGN_CONNECTION") ?? "Host=localhost;Database=sef_design")
            .Options);
}
