using System.Diagnostics;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;
using CouponState = Sef.Cloud.Data.CouponState;

namespace Sef.Cloud.Services;

public sealed class CouponDispatcher(SefDbContext db, AtkFiscalClient atk, TimeProvider clock, ICredentialScope caller, ILogger<CouponDispatcher> logger)
{
    public async Task<bool> TryBeginSendAsync(Guid tenantId, Guid couponId, CancellationToken ct = default)
    {
        await db.Database.OpenConnectionAsync(ct);
        var claimed = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({SendLockKey(tenantId, couponId)}, 0)) AS \"Value\"")
            .SingleAsync(CancellationToken.None);
        if (!claimed) await db.Database.CloseConnectionAsync();
        return claimed;
    }

    public async Task EndSendAsync(Guid tenantId, Guid couponId)
    {
        try
        {
            await db.Database
                .SqlQuery<bool>($"SELECT pg_advisory_unlock(hashtextextended({SendLockKey(tenantId, couponId)}, 0)) AS \"Value\"")
                .SingleAsync(CancellationToken.None);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static string SendLockKey(Guid tenantId, Guid couponId) => $"sef-send:{tenantId:D}:{couponId:D}";

    public async Task<bool> SendAsync(SefCoupon coupon, CancellationToken ct)
    {
        var claimedAttempts = coupon.Attempts;
        if (!await TryBeginSendAsync(coupon.TenantId, coupon.Id, ct)) return false;
        try
        {
            await db.Entry(coupon).ReloadAsync(ct);
            if (coupon.State != CouponState.Pending || coupon.Attempts != claimedAttempts) return false;
            try
            {
                await AttemptAsync(coupon);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "ATK send failed for coupon {CouponId}", coupon.CouponId);
            }
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        finally
        {
            await EndSendAsync(coupon.TenantId, coupon.Id);
        }
    }

    public async Task<CouponResponse> RetryAsync(Guid tenantId, Guid couponId, Guid? registerId, CancellationToken ct)
    {
        if (!await db.Coupons.AnyAsync(c => c.TenantId == tenantId && c.Id == couponId && (registerId == null || c.RegisterId == registerId), ct))
        {
            throw new SefProblemException(ProblemCodes.NotFound, 404, "The coupon does not exist.");
        }
        if (!await TryBeginSendAsync(tenantId, couponId, ct))
        {
            throw new SefProblemException(ProblemCodes.CouponBeingSent, 409, "The coupon is being sent to ATK right now.");
        }
        try
        {
            var coupon = await db.Coupons.SingleAsync(c => c.TenantId == tenantId && c.Id == couponId, ct);
            await db.Entry(coupon).ReloadAsync(ct);
            if (coupon.State is not (CouponState.Pending or CouponState.Rejected))
            {
                throw new SefProblemException(ProblemCodes.Validation, 409, "The coupon is accepted or is never sent to ATK.");
            }
            await AttemptAsync(coupon);
            db.AuditEvents.Add(new SefAuditEvent
            {
                Id = Guid.NewGuid(), TenantId = tenantId, CredentialId = caller.CredentialId, Kind = AuditKinds.CouponRetried,
                RegisterId = coupon.RegisterId, At = clock.GetUtcNow().UtcDateTime,
                Detail = $"Coupon {coupon.CouponId} retried, state {coupon.State}.",
            });
            await db.SaveChangesAsync(CancellationToken.None);
            return CouponService.ToResponse(coupon);
        }
        finally
        {
            await EndSendAsync(tenantId, couponId);
        }
    }

    public const int RejectedListCap = 200;

    public async Task<RejectedCouponListResponse> ListRejectedAsync(Guid tenantId, Guid? registerId, CancellationToken ct)
    {
        var query = db.Coupons.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.State == CouponState.Rejected && (registerId == null || c.RegisterId == registerId));
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(c => c.IssuedAt).ThenBy(c => c.CouponId).Take(RejectedListCap).ToListAsync(ct);
        db.AuditEvents.Add(new SefAuditEvent
        {
            Id = Guid.NewGuid(), TenantId = tenantId, CredentialId = caller.CredentialId, Kind = AuditKinds.RejectedQueueViewed,
            RegisterId = registerId, At = clock.GetUtcNow().UtcDateTime, Detail = $"Rejected queue viewed: {total} coupons.",
        });
        await db.SaveChangesAsync(ct);
        return new RejectedCouponListResponse(rows.Select(CouponService.ToResponse).ToList(), total);
    }

    private async Task AttemptAsync(SefCoupon coupon)
    {
        var attempt = coupon.Attempts + 1;
        coupon.Attempts = attempt;

        var sw = Stopwatch.StartNew();
        AtkResult result;
        SefTransmissionResult logged;
        int? httpStatus = null;
        string? message;
        try
        {
            var response = await atk.SendPosCouponAsync(new SignedPosCoupon(coupon.PosCouponDetails, coupon.Signature));
            result = new AtkResult.Accepted(response.TransactionId);
            logged = SefTransmissionResult.Accepted;
            httpStatus = 200;
            message = response.TransactionId.ToString();
        }
        catch (AtkUnavailableException ex)
        {
            result = new AtkResult.Unavailable(ex.Message);
            logged = SefTransmissionResult.Unavailable;
            message = ex.Message;
        }
        catch (AtkRejectedException ex)
        {
            httpStatus = ex.StatusCode;
            message = ex.Error;
            var refusal = AtkRefusalPolicy.Classify(ex.StatusCode);
            if (refusal == RefusalClass.Terminal)
            {
                result = new AtkResult.Rejected(ex.StatusCode, ex.Error);
                logged = SefTransmissionResult.Rejected;
            }
            else
            {
                result = new AtkResult.Unavailable($"ATK answered {ex.StatusCode}: {ex.Error}");
                logged = SefTransmissionResult.Unavailable;
                if (refusal == RefusalClass.SystemWide)
                {
                    logger.LogCritical("ATK refused coupon {CouponId} of tenant {TenantId} with {Status}: the SEF's ATK access or endpoint is broken, not the coupon",
                        coupon.CouponId, coupon.TenantId, ex.StatusCode);
                }
            }
        }
        catch (JsonException ex)
        {
            result = new AtkResult.Unavailable("ATK answered 200 with an unreadable body.");
            logged = SefTransmissionResult.Unavailable;
            httpStatus = 200;
            message = ex.Message;
        }
        sw.Stop();

        var outcome = CouponSender.ApplyResult(attempt, result, clock.GetUtcNow().UtcDateTime);
        coupon.State = outcome.State switch
        {
            SendState.Accepted => CouponState.Accepted,
            SendState.Rejected => CouponState.Rejected,
            _ => CouponState.Pending,
        };
        coupon.AtkTransactionNo = outcome.AtkTransactionNo;
        coupon.AtkError = outcome.AtkError;
        coupon.SentAt = outcome.SentAt;
        coupon.Attempts = outcome.Attempts;
        coupon.NextRetryAt = outcome.NextRetryAt;

        if (outcome.State == SendState.Pending && CouponSender.ReachesAlertThreshold(attempt))
        {
            logger.LogCritical("ATK: coupon {CouponId} of tenant {TenantId} is still unsent after {Attempts} attempts; retrying hourly",
                coupon.CouponId, coupon.TenantId, attempt);
        }

        if (outcome.State == SendState.Rejected)
        {
            logger.LogWarning("ATK rejected coupon {CouponId} of tenant {TenantId}: it needs a person to look at it", coupon.CouponId, coupon.TenantId);
        }

        db.TransmissionLog.Add(new SefTransmissionLog
        {
            Id = Guid.NewGuid(), TenantId = coupon.TenantId, RegisterId = coupon.RegisterId, CouponId = coupon.CouponId,
            CouponTotal = CouponTotal(coupon.PosCouponDetails), Result = logged, HttpStatus = httpStatus,
            AtkMessage = SendPolicy.Truncate(message), DurationMs = (int)sw.ElapsedMilliseconds, AttemptNumber = attempt,
            Timestamp = clock.GetUtcNow().UtcDateTime,
        });
    }

    private static decimal CouponTotal(string details)
    {
        try
        {
            return PosCoupon.Parser.ParseFrom(Convert.FromBase64String(details)).Total / 100m;
        }
        catch (Exception ex) when (ex is FormatException or InvalidProtocolBufferException)
        {
            return 0m;
        }
    }
}
