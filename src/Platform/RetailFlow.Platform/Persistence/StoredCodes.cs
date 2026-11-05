using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.Platform.Persistence;

/// <summary>
/// Explicit enum-to-text maps for what several schemas store. Explicit on purpose: the
/// stored values are a contract with the database check constraints and with reports,
/// so renaming an enum member must not silently rewrite what is on disk.
/// </summary>
public static class StoredCodes
{
    public static readonly IReadOnlyDictionary<PaymentMethod, string> PaymentMethods = new Dictionary<PaymentMethod, string>
    {
        [PaymentMethod.Cash] = "cash",
        [PaymentMethod.Credit] = "credit",
        [PaymentMethod.Debit] = "debit",
        [PaymentMethod.Pix] = "pix",
        [PaymentMethod.Voucher] = "voucher",
        [PaymentMethod.StoreCredit] = "store_credit",
    };

    public static ValueConverter<TEnum, string> Converter<TEnum>(IReadOnlyDictionary<TEnum, string> map)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(map);
        var reverse = map.ToDictionary(kv => kv.Value, kv => kv.Key);
        return new ValueConverter<TEnum, string>(v => map[v], v => reverse[v]);
    }

    public static TEnum Parse<TEnum>(IReadOnlyDictionary<TEnum, string> map, string code)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(map);
        return map.Single(kv => kv.Value == code).Key;
    }

    /// <summary>The check-constraint list for a map: <c>'a', 'b', 'c'</c>.</summary>
    public static string SqlList<TEnum>(IReadOnlyDictionary<TEnum, string> map)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(map);
        return string.Join(", ", map.Values.Select(v => $"'{v}'"));
    }
}
