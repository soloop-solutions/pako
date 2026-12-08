using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;
using ContractState = Sef.Contracts.CouponState;
using DataState = Sef.Core.Store.CouponState;

namespace Sef.Core.Issuing;

public sealed class CouponService(SefStoreContext db, RegisterStore registers, CouponIssuer issuer, TimeProvider clock, ISigningGuard guard)
{
    public static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxAge = SendPolicy.OfflineDeadline + FutureSkew;
    public const string DefaultUnit = "copë";
    public const string DefaultCategory = "TT";
    public const int MaxIdempotencyKeyLength = 128;
    public static readonly TimeSpan MaxListWindow = TimeSpan.FromDays(31);
    public const int MaxListPageSize = 500;
    public const int DefaultListPageSize = 100;
    private const string IdempotencyIndex = "IX_coupons_TenantId_IdempotencyKey";

    public async Task<CouponResponse?> FindAsync(Guid tenantId, Guid id, Guid? registerId, CancellationToken ct)
    {
        var row = await db.Coupons.AsNoTracking()
            .SingleOrDefaultAsync(c => c.TenantId == tenantId && c.Id == id && (registerId == null || c.RegisterId == registerId), ct);
        return row is null ? null : ToResponse(row);
    }

    public async Task<CouponResponse?> FindByKeyAsync(Guid tenantId, string key, Guid? registerId, CancellationToken ct)
    {
        var row = await db.Coupons.AsNoTracking()
            .SingleOrDefaultAsync(c => c.TenantId == tenantId && c.IdempotencyKey == key && (registerId == null || c.RegisterId == registerId), ct);
        return row is null ? null : ToResponse(row);
    }

    public async Task<CouponListResponse> ListAsync(Guid tenantId, Guid? registerId, DateTimeOffset? fromQuery, DateTimeOffset? toQuery, int page, int pageSize,
        CancellationToken ct)
    {
        if (fromQuery is not { } from || toQuery is not { } to) throw Invalid("The window needs from and to.");
        if (to < from || to - from > MaxListWindow) throw Invalid($"The window must run forwards and span at most {MaxListWindow.TotalDays} days.");
        if (page < 1 || pageSize < 1 || pageSize > MaxListPageSize) throw Invalid($"The page must be at least 1 and the page size between 1 and {MaxListPageSize}.");
        var start = from.UtcDateTime;
        var end = to.UtcDateTime;
        var query = db.Coupons.AsNoTracking()
            .Where(c => c.TenantId == tenantId && (registerId == null || c.RegisterId == registerId) && c.IssuedAt >= start && c.IssuedAt < end);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(c => c.IssuedAt).ThenBy(c => c.CouponId).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new { c.Id, c.IdempotencyKey, c.CouponId, c.Kind, c.IssuedAt, c.State }).ToListAsync(ct);
        return new CouponListResponse(rows.Select(c => new CouponListItem(c.Id, c.IdempotencyKey, c.CouponId, c.Kind,
            new DateTimeOffset(DateTime.SpecifyKind(c.IssuedAt, DateTimeKind.Utc)), State(c.State))).ToList(), total, page, pageSize);
    }

    public async Task<(CouponResponse Response, bool Replayed)> IssueAsync(Guid tenantId, IssueCouponRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            throw Invalid($"The idempotency key is required and at most {MaxIdempotencyKeyLength} characters.");
        }
        if (request.Lines is null || request.Payments is null) throw Invalid("Lines and payments are required.");
        var hash = RequestHash(request);

        await using var tx = await db.Dialect.BeginWriteAsync(db, ct);
        var existing = await FindByKeyAsync(tenantId, request.IdempotencyKey, ct);
        if (existing is not null) return (Replay(existing, hash), true);

        var row = await SignAsync(tenantId, request, hash, ct);
        db.Coupons.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (db.Dialect.IsUniqueViolation(ex, IdempotencyIndex))
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var winner = await FindByKeyAsync(tenantId, request.IdempotencyKey, ct)
                ?? throw new InvalidOperationException("The idempotency key conflicted but no coupon holds it.");
            return (Replay(winner, hash), true);
        }

        if (row.State == DataState.Pending) guard.Signed(tenantId, new DateTimeOffset(DateTime.SpecifyKind(row.IssuedAt, DateTimeKind.Utc)));
        var committed = await db.Coupons.AsNoTracking().SingleAsync(c => c.TenantId == tenantId && c.Id == row.Id, ct);
        return (ToResponse(committed), false);
    }

    private Task<SefCoupon?> FindByKeyAsync(Guid tenantId, string key, CancellationToken ct) =>
        db.Coupons.AsNoTracking().SingleOrDefaultAsync(c => c.TenantId == tenantId && c.IdempotencyKey == key, ct);

    private static CouponResponse Replay(SefCoupon stored, string hash) =>
        stored.RequestHash == hash
            ? ToResponse(stored)
            : throw new SefProblemException(ProblemCodes.DuplicateKeyDifferentPayload, 409, "The idempotency key was already used with a different request.");

    private async Task<SefCoupon> SignAsync(Guid tenantId, IssueCouponRequest request, string hash, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (request.Time > now + FutureSkew) throw Invalid("The coupon time is in the future.");
        if (request.Time < now - MaxAge) throw new SefProblemException(ProblemCodes.TooOld, 400, "The coupon time is older than the 48-hour offline deadline.");

        var (type, training) = request.Kind switch
        {
            CouponKind.Sale => (FiscalCouponType.Sale, false),
            CouponKind.Cancel => (FiscalCouponType.Cancel, false),
            CouponKind.Return => (FiscalCouponType.Return, false),
            CouponKind.Training => (FiscalCouponType.Sale, true),
            _ => throw Invalid("Unknown coupon kind."),
        };
        if (request.ReferenceCouponId is <= 0) throw Invalid("The reference coupon id must be positive.");
        if (type is FiscalCouponType.Cancel or FiscalCouponType.Return && request.ReferenceCouponId is null)
        {
            throw Invalid("A cancellation or return must reference the original coupon.");
        }
        if (type == FiscalCouponType.Sale && request.ReferenceCouponId is not null) throw Invalid("A sale doesn't reference another coupon.");

        using var key = training ? FiscalPki.GenerateKey() : ECDsa.Create();
        SefRegister register;
        DateTimeOffset time;
        string? thumbprint = null;
        if (training)
        {
            register = await registers.GetActiveAsync(tenantId, request.RegisterId, ct);
            time = request.Time;
        }
        else
        {
            var usable = await registers.GetUsableAsync(tenantId, request.RegisterId, now, ct);
            register = usable.Register;
            thumbprint = usable.CertificateThumbprint;
            if (register.BusinessId == 0) throw new SefProblemException(ProblemCodes.RegisterNotReady, 409, "The register has no NUI.");
            if (register.ApplicationId <= 1) throw new SefProblemException(ProblemCodes.RegisterNotReady, 409, "The register has no certified application id.");
            try
            {
                key.ImportFromPem(usable.PrivateKeyPem);
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                throw new SefProblemException(ProblemCodes.KeyUnavailable, 503, "The register's signing key is unavailable.");
            }
            time = now;
            await guard.EnsureCanSignAsync(db, register, now, ct);
        }

        var issuerFields = new FiscalIssuer(register.BusinessId == 0 ? 1 : register.BusinessId, (ulong)register.Branch, (ulong)register.Pos,
            training ? 0 : register.ApplicationId, register.StoreLocation);
        var lines = request.Lines.Select(l => new FiscalCouponLine(l.Name, l.Unit ?? DefaultUnit,
            l.Quantity, l.UnitPrice, l.LineTotal, l.TaxLetter, l.CategoryCode ?? DefaultCategory)).ToList();
        var payments = request.Payments.Select(p => new FiscalCouponPayment(PaymentType(p.Kind), p.Amount)).ToList();

        IssuedCoupon issued;
        try
        {
            issued = await issuer.IssueAsync(new IssueRequest(tenantId, register.Id, register.Branch, register.Pos, issuerFields, type, time,
                request.OperatorId, lines, payments, (ulong)(request.ReferenceCouponId ?? 0), request.TotalDiscount), key, ct);
        }
        catch (FiscalCouponIdRangeExhaustedException ex)
        {
            throw new SefProblemException(ProblemCodes.RangeExhausted, 409, ex.Message);
        }
        catch (FiscalCouponException ex)
        {
            throw Invalid(ex.Message);
        }

        var issuedAt = issued.IssuedAt.UtcDateTime;
        return new SefCoupon
        {
            Id = Guid.NewGuid(), TenantId = tenantId, RegisterId = register.Id, IdempotencyKey = request.IdempotencyKey, RequestHash = hash,
            Kind = request.Kind.ToString(), CouponId = (long)issued.CouponId, DailyNumber = issued.DailyNumber,
            ReferenceCouponId = request.ReferenceCouponId, VerificationNo = issued.VerificationNo, IssuedAt = issuedAt,
            PosCouponDetails = issued.Details, Signature = issued.Signature, QrCode = issued.QrCode,
            CertificateThumbprint = thumbprint,
            State = training ? DataState.NotSent : DataState.Pending,
            SendBy = training ? null : issuedAt + SendPolicy.OfflineDeadline,
            NextRetryAt = training ? null : now.UtcDateTime + SendPolicy.Grace,
            CreatedAt = now.UtcDateTime,
        };
    }

    private static FiscalPaymentType PaymentType(PaymentKind kind) => kind switch
    {
        PaymentKind.Cash => FiscalPaymentType.Cash,
        PaymentKind.CreditCard => FiscalPaymentType.CreditCard,
        PaymentKind.Voucher => FiscalPaymentType.Voucher,
        PaymentKind.Cheque => FiscalPaymentType.Cheque,
        PaymentKind.CryptoCurrency => FiscalPaymentType.CryptoCurrency,
        PaymentKind.Other => FiscalPaymentType.Other,
        _ => throw Invalid("Unknown payment kind."),
    };

    private static SefProblemException Invalid(string message) => new(ProblemCodes.Validation, 400, message);

    public static CouponResponse ToResponse(SefCoupon c) => new(
        c.Id, c.CouponId, c.DailyNumber, c.VerificationNo, new DateTimeOffset(DateTime.SpecifyKind(c.IssuedAt, DateTimeKind.Utc)),
        c.QrCode, c.PosCouponDetails, c.Signature, State(c.State),
        c.SendBy is { } sendBy ? new DateTimeOffset(DateTime.SpecifyKind(sendBy, DateTimeKind.Utc)) : null,
        c.AtkTransactionNo, c.AtkError);

    private static ContractState State(DataState state) => state switch
    {
        DataState.Issued => ContractState.Issued,
        DataState.Pending => ContractState.Pending,
        DataState.Sent => ContractState.Sent,
        DataState.Accepted => ContractState.Accepted,
        DataState.Rejected => ContractState.Rejected,
        DataState.NotSent => ContractState.NotSent,
        _ => throw new InvalidOperationException("Unknown coupon state."),
    };

    public static string RequestHash(IssueCouponRequest r)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("idempotencyKey", r.IdempotencyKey);
            w.WriteString("registerId", r.RegisterId.ToString("D"));
            w.WriteString("kind", r.Kind.ToString());
            w.WriteString("time", r.Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
            w.WriteString("operatorId", r.OperatorId);
            w.WriteStartArray("lines");
            foreach (var l in r.Lines ?? [])
            {
                w.WriteStartObject();
                w.WriteString("name", l.Name);
                w.WriteString("quantity", Number(l.Quantity));
                w.WriteString("unitPrice", Number(l.UnitPrice));
                w.WriteString("lineTotal", Number(l.LineTotal));
                w.WriteString("taxLetter", l.TaxLetter);
                w.WriteString("categoryCode", l.CategoryCode);
                w.WriteString("itemCode", l.ItemCode);
                w.WriteString("unit", l.Unit);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("payments");
            foreach (var p in r.Payments ?? [])
            {
                w.WriteStartObject();
                w.WriteString("kind", p.Kind.ToString());
                w.WriteString("amount", Number(p.Amount));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (r.ReferenceCouponId is { } reference) w.WriteNumber("referenceCouponId", reference);
            else w.WriteNull("referenceCouponId");
            w.WriteString("totalDiscount", Number(r.TotalDiscount));
            w.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static string Number(decimal value) => value == 0m ? "0" : value.ToString("0.############################", CultureInfo.InvariantCulture);
}
