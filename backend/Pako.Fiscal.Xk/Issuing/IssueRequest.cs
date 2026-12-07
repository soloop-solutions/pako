namespace Pako.Fiscal.Xk.Issuing;

public record IssueRequest(Guid CompanyId, Guid RegisterId, int Branch, int Pos, FiscalIssuer Issuer, FiscalCouponType Type, DateTimeOffset Time, string OperatorId, IReadOnlyList<FiscalCouponLine> Lines, IReadOnlyList<FiscalCouponPayment> Payments, ulong ReferenceNo = 0, decimal TotalDiscount = 0m);

public record IssuedCoupon(ulong CouponId, int DailyNumber, string VerificationNo, DateTimeOffset IssuedAt, string Details, string Signature, string QrCode);
