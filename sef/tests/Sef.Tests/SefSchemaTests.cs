using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sef.Cloud.Data;
using Sef.Core.Store;

namespace Sef.Tests;

public class SefSchemaTests
{
    private static SefRegister Register(Guid tenantId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        Branch = 1,
        Pos = 1,
        BusinessId = 810000001,
        NuiOrFiscalNo = "810000001",
        StoreLocation = "Prishtine",
        ApplicationId = 1,
    };

    private static SefCoupon Coupon(Guid tenantId, Guid registerId, string idempotencyKey, long couponId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        RegisterId = registerId,
        IdempotencyKey = idempotencyKey,
        RequestHash = "hash",
        Kind = "Sale",
        CouponId = couponId,
        DailyNumber = 1,
        VerificationNo = "ABC123",
        IssuedAt = DateTime.UtcNow,
        PosCouponDetails = "details",
        Signature = "signature",
        QrCode = "qr",
        State = CouponState.Pending,
        SendBy = DateTime.UtcNow.AddHours(48),
    };

    private static async Task<SefRegister> AddRegister(SefDbContext db, Guid tenantId, bool active = true)
    {
        var register = Register(tenantId);
        register.IsActive = active;
        db.Registers.Add(register);
        await db.SaveChangesAsync();
        return register;
    }

    [Fact]
    public async Task Migration_WriteOnceTrigger_RefusesUpdateOfSignedFieldsAndDelete()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var tenantId = Guid.NewGuid();
        var register = await AddRegister(db, tenantId);
        var coupon = Coupon(tenantId, register.Id, "key-1", 1);
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();

        var tamper = () => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE sef.coupons SET \"PosCouponDetails\" = 'forged' WHERE \"Id\" = {coupon.Id}");
        var tampered = await Assert.ThrowsAsync<PostgresException>(tamper);
        Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, tampered.SqlState);

        var retryAt = DateTime.UtcNow.AddMinutes(5);
        var updated = await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE sef.coupons SET \"State\" = 'Accepted', \"NextRetryAt\" = {retryAt}, \"Attempts\" = 2 WHERE \"Id\" = {coupon.Id}");
        Assert.Equal(1, updated);

        var delete = () => db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM sef.coupons WHERE \"Id\" = {coupon.Id}");
        var deleted = await Assert.ThrowsAsync<PostgresException>(delete);
        Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, deleted.SqlState);

        await using var reader = database.CreateContext();
        var stored = await reader.Coupons.SingleAsync(c => c.Id == coupon.Id);
        Assert.Equal("details", stored.PosCouponDetails);
        Assert.Equal(CouponState.Accepted, stored.State);
        Assert.Equal(2, stored.Attempts);
        Assert.NotNull(stored.NextRetryAt);
    }

    [Theory]
    [InlineData("ReferenceCouponId", "42")]
    [InlineData("SendBy", "now()")]
    public async Task Migration_WriteOnceTrigger_RefusesNullToValueUpdate(string column, string value)
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var tenantId = Guid.NewGuid();
        var register = await AddRegister(db, tenantId);
        var coupon = Coupon(tenantId, register.Id, "key-1", 1);
        coupon.SendBy = null;
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();

        var sql = "UPDATE sef.coupons SET \"" + column + "\" = " + value + " WHERE \"Id\" = {0}";
        var tamper = () => db.Database.ExecuteSqlRawAsync(sql, coupon.Id);
        var refused = await Assert.ThrowsAsync<PostgresException>(tamper);

        Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, refused.SqlState);
        Assert.Contains("write-once", refused.MessageText);
    }

    [Fact]
    public async Task Migration_TruncateCoupons_IsRefused()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var tenantId = Guid.NewGuid();
        var register = await AddRegister(db, tenantId);
        db.Coupons.Add(Coupon(tenantId, register.Id, "key-1", 1));
        await db.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("TRUNCATE sef.coupons"));

        Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, refused.SqlState);
        Assert.Contains("TRUNCATE is not allowed", refused.MessageText);
        Assert.Equal(1, await db.Coupons.CountAsync());
    }

    [Fact]
    public async Task Schema_UniqueIdempotencyKeyPerTenant()
    {
        await using var database = await SefDatabase.CreateAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using (var db = database.CreateContext())
        {
            var registerA = await AddRegister(db, tenantA);
            var registerB = await AddRegister(db, tenantB);
            db.Coupons.Add(Coupon(tenantA, registerA.Id, "same-key", 1));
            db.Coupons.Add(Coupon(tenantB, registerB.Id, "same-key", 1));
            await db.SaveChangesAsync();

            db.Coupons.Add(Coupon(tenantA, registerA.Id, "same-key", 2));
            var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var inner = Assert.IsType<PostgresException>(duplicate.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, inner.SqlState);
        }

        await using var reader = database.CreateContext();
        Assert.Equal(2, await reader.Coupons.CountAsync(c => c.IdempotencyKey == "same-key"));
    }

    [Fact]
    public async Task Schema_UniqueCouponIdPerTenant()
    {
        await using var database = await SefDatabase.CreateAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using var db = database.CreateContext();
        var first = await AddRegister(db, tenantA);
        var second = await AddRegister(db, tenantA, active: false);
        var other = await AddRegister(db, tenantB);
        db.Coupons.Add(Coupon(tenantA, first.Id, "key-1", 7));
        db.Coupons.Add(Coupon(tenantB, other.Id, "key-2", 7));
        await db.SaveChangesAsync();

        db.Coupons.Add(Coupon(tenantA, second.Id, "key-3", 7));
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var inner = Assert.IsType<PostgresException>(duplicate.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, inner.SqlState);
    }
}
