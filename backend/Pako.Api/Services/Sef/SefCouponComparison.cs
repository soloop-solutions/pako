using Sef.Fiscal.Xk.Atk;

namespace Pako.Api.Services.Sef;

internal static class SefCouponComparison
{
    public static List<string> Differences(PosCoupon a, PosCoupon b)
    {
        var fields = new List<string>();
        if (a.Type != b.Type) fields.Add(nameof(PosCoupon.Type));
        if (a.BranchId != b.BranchId) fields.Add(nameof(PosCoupon.BranchId));
        if (a.PosId != b.PosId) fields.Add(nameof(PosCoupon.PosId));
        if (!a.Items.Equals(b.Items)) fields.Add(nameof(PosCoupon.Items));
        if (!a.Payments.Equals(b.Payments)) fields.Add(nameof(PosCoupon.Payments));
        if (a.Total != b.Total) fields.Add(nameof(PosCoupon.Total));
        if (!a.TaxGroups.Equals(b.TaxGroups)) fields.Add(nameof(PosCoupon.TaxGroups));
        if (a.TotalTax != b.TotalTax) fields.Add(nameof(PosCoupon.TotalTax));
        if (a.TotalNoTax != b.TotalNoTax) fields.Add(nameof(PosCoupon.TotalNoTax));
        if (a.TotalDiscount != b.TotalDiscount) fields.Add(nameof(PosCoupon.TotalDiscount));
        if (a.ReferenceNo != b.ReferenceNo) fields.Add(nameof(PosCoupon.ReferenceNo));
        return fields;
    }

    public static PosCoupon Decode(string details) => PosCoupon.Parser.ParseFrom(Convert.FromBase64String(details));
}
