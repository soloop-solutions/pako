namespace Sef.Fiscal.Xk.Issuing;

public static class CouponIds
{
    public const long LastSequence = 9_999_999_999L;

    public static long CouponIdFor(int branch, int pos, long sequence) => (long)branch * 10_000_000_000_000L + (long)pos * 10_000_000_000L + sequence;
}

public sealed class FiscalCouponIdRangeExhaustedException() : FiscalCouponException("The coupon number range of this register is exhausted.");
