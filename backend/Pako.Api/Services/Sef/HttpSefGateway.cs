using Microsoft.Extensions.Localization;
using Pako.Api.Services.Fiscal;
using Sef.Client;
using Sef.Contracts;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed class HttpSefGateway(SefClientFactory clients, InProcessSefGateway training, IStringLocalizer<ErrorMessages> localizer, ILogger<HttpSefGateway> logger)
    : ISefGateway
{
    public bool HoldsKeysLocally => false;

    public async Task<IssuedCoupon> IssueAsync(SefIssue issue, CancellationToken ct)
    {
        if (issue.Training) return await training.IssueAsync(issue, ct);
        if (issue.SefRegisterId is not { } sefRegisterId)
        {
            logger.LogError("Order {OrderId} cannot be issued: register {RegisterId} is not linked to the SEF", issue.OrderId, issue.Request.RegisterId);
            throw new PosSefRefusedException(localizer["PosSefRegisterNotLinked"].Value);
        }
        var client = await ClientForAsync(issue, ct);
        var request = ToContract(issue.Request, sefRegisterId, issue.IdempotencyKey, Kind(issue.Request.Type), issue.Request.ReferenceNo);
        try
        {
            return ToIssued(await IssueOrAdoptAsync(client, issue, request, ct));
        }
        catch (SefProblemException ex) when (ex.Code == ProblemCodes.KeyUnavailable)
        {
            throw new PosFiscalKeyUnavailableException(localizer["PosFiscalKeyUnavailable"].Value);
        }
        catch (SefProblemException ex) when (ex.Code == ProblemCodes.CertificateExpired)
        {
            throw new PosException(localizer["PosCertificateExpired"].Value);
        }
        catch (SefProblemException ex) when (ex.Code == ProblemCodes.RangeExhausted)
        {
            throw new FiscalCouponIdRangeExhaustedException();
        }
        catch (SefProblemException ex) when (ex.Code is ProblemCodes.ClockRejected or ProblemCodes.RegisterRestored)
        {
            logger.LogError("The SEF refused coupon {IdempotencyKey}: {Code} ({Status})", issue.IdempotencyKey, ex.Code, ex.Status);
            throw new PosSefConflictException(localizer[ex.Code == ProblemCodes.ClockRejected ? "PosSefClockRejected" : "PosSefRegisterRestored"].Value);
        }
        catch (SefProblemException ex) when (ex.Status >= 500)
        {
            logger.LogWarning("The SEF failed coupon {IdempotencyKey}: {Code} ({Status})", issue.IdempotencyKey, ex.Code, ex.Status);
            throw new PosSefUnavailableException(localizer["PosSefUnavailable"].Value);
        }
        catch (SefProblemException ex)
        {
            logger.LogError("The SEF refused coupon {IdempotencyKey}: {Code} ({Status})", issue.IdempotencyKey, ex.Code, ex.Status);
            throw new PosSefRefusedException(localizer["PosSefRefused"].Value);
        }
        catch (SefUnavailableException ex)
        {
            logger.LogWarning("The SEF is unreachable for coupon {IdempotencyKey}: {Reason}", issue.IdempotencyKey, ex.Message);
            throw new PosSefUnavailableException(localizer["PosSefUnavailable"].Value);
        }
    }

    private async Task<SefClient> ClientForAsync(SefIssue issue, CancellationToken ct)
    {
        try
        {
            return await clients.ForCompanyAsync(issue.Request.CompanyId, ct);
        }
        catch (SefCredentialMissingException)
        {
            logger.LogError("Order {OrderId} cannot be issued: company {CompanyId} has no SEF credential", issue.OrderId, issue.Request.CompanyId);
            throw new PosSefRefusedException(localizer["PosSefCredentialMissing"].Value);
        }
        catch (Exception ex) when (ex is FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
        {
            logger.LogError("Order {OrderId} cannot be issued: the SEF credential of company {CompanyId} cannot be decrypted", issue.OrderId, issue.Request.CompanyId);
            throw new PosFiscalKeyUnavailableException(localizer["PosFiscalKeyUnavailable"].Value);
        }
    }

    private async Task<CouponResponse> IssueOrAdoptAsync(SefClient client, SefIssue issue, IssueCouponRequest request, CancellationToken ct)
    {
        try
        {
            return (await client.IssueCouponAsync(request, ct)).Coupon;
        }
        catch (SefProblemException ex) when (ex.Code == ProblemCodes.DuplicateKeyDifferentPayload)
        {
            var stored = await client.GetCouponByKeyAsync(request.IdempotencyKey, ct);
            var differing = Mismatch(issue.Request, stored);
            if (differing.Count > 0)
            {
                logger.LogError("SefAdoptMismatch for order {OrderId}: {Fields}", issue.OrderId, string.Join(", ", differing));
                throw new PosSefCouponMismatchException(localizer["PosSefCouponMismatch"].Value);
            }
            return stored;
        }
    }

    private static List<string> Mismatch(IssueRequest r, CouponResponse stored)
    {
        PosCoupon expected;
        try
        {
            expected = CouponBuilder.Build(new FiscalCouponRequest(r.Issuer, (ulong)Math.Max(stored.CouponId, 1), r.Type, r.Time, r.OperatorId,
                string.IsNullOrWhiteSpace(stored.VerificationNo) ? "0" : stored.VerificationNo, r.Lines, r.Payments, r.ReferenceNo, r.TotalDiscount)).Pos;
        }
        catch (FiscalCouponException)
        {
            return ["Request"];
        }
        try
        {
            return SefCouponComparison.Differences(expected, SefCouponComparison.Decode(stored.Details));
        }
        catch (Exception ex) when (ex is FormatException or Google.Protobuf.InvalidProtocolBufferException)
        {
            return [nameof(CouponResponse.Details)];
        }
    }

    internal static CouponKind Kind(FiscalCouponType type) => type switch
    {
        FiscalCouponType.Sale => CouponKind.Sale,
        FiscalCouponType.Cancel => CouponKind.Cancel,
        FiscalCouponType.Return => CouponKind.Return,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    internal static IssueCouponRequest ToContract(IssueRequest r, Guid sefRegisterId, string idempotencyKey, CouponKind kind, ulong referenceNo) => new(
        idempotencyKey, sefRegisterId, kind, r.Time, r.OperatorId,
        r.Lines.Select(l => new IssueLine(l.Name, l.Quantity, l.UnitPrice, l.LineTotal, l.TaxLetter, l.Category, null, l.Unit)).ToList(),
        r.Payments.Select(p => new IssuePayment(Payment(p.Type), p.Amount)).ToList(),
        referenceNo == 0 ? null : (long)referenceNo, r.TotalDiscount);

    internal static IssuedCoupon ToIssued(CouponResponse c) =>
        new((ulong)c.CouponId, c.DailyNumber, c.VerificationNo, c.IssuedAt, c.Details, c.Signature, c.QrCode);

    private static PaymentKind Payment(FiscalPaymentType type) => type switch
    {
        FiscalPaymentType.Cash => PaymentKind.Cash,
        FiscalPaymentType.CreditCard => PaymentKind.CreditCard,
        FiscalPaymentType.Voucher => PaymentKind.Voucher,
        FiscalPaymentType.Cheque => PaymentKind.Cheque,
        FiscalPaymentType.CryptoCurrency => PaymentKind.CryptoCurrency,
        FiscalPaymentType.Other => PaymentKind.Other,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
