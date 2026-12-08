namespace Sef.Core.Store;

public static class SignedColumns
{
    public static readonly IReadOnlyList<string> Coupons =
    [
        nameof(SefCoupon.Id),
        nameof(SefCoupon.TenantId),
        nameof(SefCoupon.RegisterId),
        nameof(SefCoupon.IdempotencyKey),
        nameof(SefCoupon.RequestHash),
        nameof(SefCoupon.Kind),
        nameof(SefCoupon.CouponId),
        nameof(SefCoupon.DailyNumber),
        nameof(SefCoupon.ReferenceCouponId),
        nameof(SefCoupon.VerificationNo),
        nameof(SefCoupon.IssuedAt),
        nameof(SefCoupon.PosCouponDetails),
        nameof(SefCoupon.Signature),
        nameof(SefCoupon.QrCode),
        nameof(SefCoupon.CertificateThumbprint),
        nameof(SefCoupon.SendBy),
        nameof(SefCoupon.CreatedAt),
    ];
}
