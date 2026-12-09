namespace RetailFlow.Sales;

/// <summary>
/// Splits a sale-level discount across lines, to the cent.
///
/// NFC-e carries the discount per item (<c>vDesc</c>) and the items must add up to the
/// document total. A plain proportional split rounds each share independently and leaves
/// the sum a cent above or below the discount - which SEFAZ rejects. The largest-remainder
/// method fixes that: floor every share to cents, then hand the leftover cents to the
/// lines with the largest discarded fractions. The shares always sum exactly to the
/// discount, and no line gets more than its own value.
/// </summary>
public static class DiscountAllocation
{
    public static decimal[] Allocate(decimal discount, IReadOnlyList<decimal> lineValues)
    {
        ArgumentNullException.ThrowIfNull(lineValues);
        var total = lineValues.Sum();
        if (discount < 0m) throw new ArgumentOutOfRangeException(nameof(discount), discount, "Discount cannot be negative.");
        if (discount > total) throw new ArgumentOutOfRangeException(nameof(discount), discount, "Discount exceeds the lines it is split across.");

        var shares = new decimal[lineValues.Count];
        if (discount == 0m || total == 0m) return shares;

        var remainders = new (int Index, decimal Fraction)[lineValues.Count];
        for (var i = 0; i < lineValues.Count; i++)
        {
            var exact = discount * lineValues[i] / total;
            shares[i] = Math.Floor(exact * 100m) / 100m;
            remainders[i] = (i, exact - shares[i]);
        }

        var leftoverCents = (int)Math.Round((discount - shares.Sum()) * 100m);
        foreach (var (index, _) in remainders
                     .Where(r => shares[r.Index] < lineValues[r.Index])
                     .OrderByDescending(r => r.Fraction)
                     .ThenBy(r => r.Index)
                     .Take(leftoverCents))
        {
            shares[index] += 0.01m;
        }

        return shares;
    }
}
