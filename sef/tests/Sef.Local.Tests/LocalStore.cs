using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Store;
using Sef.Local.Data;

namespace Sef.Local.Tests;

internal sealed class LocalStore : IAsyncDisposable
{
    private LocalStore(string directory)
    {
        Directory = directory;
    }

    public string Directory { get; }

    public static async Task<LocalStore> CreateAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sef-local-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var store = new LocalStore(directory);
        await using var db = store.NewContext();
        await db.Database.MigrateAsync();
        return store;
    }

    public static LocalStore Open(string directory) => new(directory);

    public LocalDbContext NewContext() =>
        new(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(LocalDbContext.ConnectionString(Directory)).Options);

    public SqliteConnection RawConnection(int timeoutSeconds)
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(Directory, "sef.db")};Default Timeout={timeoutSeconds};Pooling=False");
        connection.Open();
        return connection;
    }

    public async Task<SefRegister> AddRegisterAsync(Guid tenantId, int branch, int pos, bool active = true)
    {
        var register = new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Branch = branch, Pos = pos, BusinessId = 810000001UL,
            NuiOrFiscalNo = "810000001", StoreLocation = "Prishtine", ApplicationId = 7UL, IsActive = active,
            CreatedAt = DateTime.UtcNow,
        };
        await using var db = NewContext();
        db.Registers.Add(register);
        await db.SaveChangesAsync();
        return register;
    }

    public static SefCoupon Coupon(SefRegister register, long couponId, DateTime issuedAt, string? key = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = register.TenantId, RegisterId = register.Id, IdempotencyKey = key ?? Guid.NewGuid().ToString("N"),
        RequestHash = "hash", Kind = "Sale", CouponId = couponId, DailyNumber = 1, VerificationNo = "V1", IssuedAt = issuedAt,
        PosCouponDetails = "details", Signature = "signature", QrCode = "qr", CertificateThumbprint = null, State = CouponState.Pending,
        SendBy = issuedAt.AddHours(48), CreatedAt = issuedAt,
    };

    public async Task<SefCoupon> AddCouponAsync(SefCoupon coupon)
    {
        await using var db = NewContext();
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();
        return coupon;
    }

    public static void ClearPool(string directory)
    {
        using var connection = new SqliteConnection(LocalDbContext.ConnectionString(directory));
        SqliteConnection.ClearPool(connection);
    }

    public async ValueTask DisposeAsync()
    {
        ClearPool(Directory);
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
        }
    }
}
