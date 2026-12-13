using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Sef.Core.Store;

namespace Sef.Cloud.Data;

public class SefDbContext(DbContextOptions<SefDbContext> options) : SefStoreContext(options)
{
    public const string Schema = "sef";

    public override ISefStoreDialect Dialect => NpgsqlStoreDialect.Instance;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        base.OnModelCreating(modelBuilder);
    }
}

public class SefDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SefDbContext>
{
    public SefDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SefDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("SEF_DESIGN_CONNECTION") ?? "Host=localhost;Database=sef_design")
            .Options);
}
