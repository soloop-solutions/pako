using System.Security.Cryptography;

namespace Pako.Fiscal.Xk.Issuing;

public sealed class CouponIssuer(IFiscalNumbering numbering, SignatureEncoding encoding)
{
    public async Task<IssuedCoupon> IssueAsync(IssueRequest request, ECDsa key, CancellationToken ct)
    {
        var (couponId, dailyNumber) = await numbering.ReserveNextAsync(request.CompanyId, request.RegisterId, request.Branch, request.Pos, request.Time, ct);
        var verificationNo = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var built = CouponBuilder.Build(new FiscalCouponRequest(request.Issuer, couponId, request.Type, request.Time, request.OperatorId,
            verificationNo, request.Lines, request.Payments, request.ReferenceNo, request.TotalDiscount));
        using var signer = new CouponSigner(key, encoding);
        var signed = signer.SignPosCoupon(built.Pos);
        return new IssuedCoupon(couponId, dailyNumber, verificationNo, request.Time, signed.Details, signed.Signature, signer.QrCode(built.Citizen));
    }
}
