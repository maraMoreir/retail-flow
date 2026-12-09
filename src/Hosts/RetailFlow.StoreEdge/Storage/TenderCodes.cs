using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.StoreEdge.Storage;

/// <summary>Tender codes on the wire - the same ones the cloud stores (cash, credit, debit, pix, voucher, store_credit).</summary>
internal static class TenderCodes
{
    private static readonly Dictionary<PaymentMethod, string> Codes = new()
    {
        [PaymentMethod.Cash] = "cash",
        [PaymentMethod.Credit] = "credit",
        [PaymentMethod.Debit] = "debit",
        [PaymentMethod.Pix] = "pix",
        [PaymentMethod.Voucher] = "voucher",
        [PaymentMethod.StoreCredit] = "store_credit",
    };

    public static string Of(PaymentMethod method) => Codes[method];

    public static bool TryParse(string? code, out PaymentMethod method)
    {
        foreach (var (m, c) in Codes)
        {
            if (string.Equals(c, code, StringComparison.OrdinalIgnoreCase))
            {
                method = m;
                return true;
            }
        }

        method = default;
        return false;
    }
}
