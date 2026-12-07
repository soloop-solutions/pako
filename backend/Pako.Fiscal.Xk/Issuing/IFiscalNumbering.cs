namespace Pako.Fiscal.Xk.Issuing;

public interface IFiscalNumbering
{
    Task<(ulong CouponId, int DailyNumber)> ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos, DateTimeOffset time, CancellationToken ct);
}
