using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Sef.Core.Store;

namespace Sef.Local.Data;

public class LocalDbContext(DbContextOptions<LocalDbContext> options) : SefStoreContext(options)
{
    private static readonly ValueConverter<DateTime, DateTime> Utc =
        new(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    public override ISefStoreDialect Dialect => SqliteStoreDialect.Instance;

    public DbSet<LocalSettings> Settings => Set<LocalSettings>();

    public static string ConnectionString(string dataDirectory) =>
        $"Data Source={Path.Combine(dataDirectory, "sef.db")};Default Timeout=30;Pooling=True";

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(SqlitePragmas.Instance);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<LocalSettings>(b =>
        {
            b.ToTable("local_settings", t => t.HasCheckConstraint("CK_local_settings_single_row", "\"Id\" = 1"));
            b.HasKey(s => s.Id);
            b.Property(s => s.Id).ValueGeneratedNever();
            b.HasData(new LocalSettings { Id = 1 });
        });

        modelBuilder.Entity<SefRegister>().Property(r => r.BusinessId).HasConversion<string>();
        modelBuilder.Entity<SefRegister>().Property(r => r.ApplicationId).HasConversion<string>();
        modelBuilder.Entity<SefCoupon>().Property(c => c.AtkTransactionNo).HasConversion<string>();

        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            if ((Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTime)) property.SetValueConverter(Utc);
        }
    }
}

public class LocalDbContextDesignTimeFactory : IDesignTimeDbContextFactory<LocalDbContext>
{
    public LocalDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<LocalDbContext>()
            .UseSqlite($"Data Source={Environment.GetEnvironmentVariable("SEF_LOCAL_DESIGN_DB") ?? throw new InvalidOperationException("Set SEF_LOCAL_DESIGN_DB to a scratch database file.")}")
            .Options);
}
