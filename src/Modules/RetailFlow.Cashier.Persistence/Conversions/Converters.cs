using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.Cashier.Persistence.Conversions;

/// <summary>
/// Explicit enum-to-text maps. Explicit on purpose: the stored values are a contract with
/// the database check constraints and with reports, so renaming an enum member must not
/// silently rewrite what is on disk.
/// </summary>
internal static class Codes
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

    public static readonly IReadOnlyDictionary<CashSessionStatus, string> Statuses = new Dictionary<CashSessionStatus, string>
    {
        [CashSessionStatus.Open] = "open",
        [CashSessionStatus.Closing] = "closing",
        [CashSessionStatus.Closed] = "closed",
        [CashSessionStatus.Reconciled] = "reconciled",
    };

    public static readonly IReadOnlyDictionary<CashMovementKind, string> MovementKinds = new Dictionary<CashMovementKind, string>
    {
        [CashMovementKind.Withdrawal] = "withdrawal",
        [CashMovementKind.Supply] = "supply",
    };

    public static ValueConverter<TEnum, string> Converter<TEnum>(IReadOnlyDictionary<TEnum, string> map)
        where TEnum : struct, Enum
    {
        var reverse = map.ToDictionary(kv => kv.Value, kv => kv.Key);
        return new ValueConverter<TEnum, string>(v => map[v], v => reverse[v]);
    }
}

/// <summary>
/// The expected-by-method figures, stored as jsonb.
///
/// The comparer is not optional. The aggregate mutates this dictionary in place, and EF
/// Core compares a mutable reference type by reference by default - without a
/// snapshotting comparer it would see "same object, no change" and silently keep the old
/// figures in the database. The blind count would then reveal stale numbers.
/// </summary>
internal static class ExpectedByMethod
{
    public static readonly ValueConverter<Dictionary<PaymentMethod, decimal>, string> Converter = new(
        v => ToJson(v),
        v => FromJson(v));

    public static readonly ValueComparer<Dictionary<PaymentMethod, decimal>> Comparer = new(
        (a, b) => Same(a, b),
        v => Hash(v),
        v => new Dictionary<PaymentMethod, decimal>(v));

    private static string ToJson(Dictionary<PaymentMethod, decimal> v) =>
        JsonSerializer.Serialize(v.ToDictionary(kv => Codes.PaymentMethods[kv.Key], kv => kv.Value));

    private static Dictionary<PaymentMethod, decimal> FromJson(string json)
    {
        var reverse = Codes.PaymentMethods.ToDictionary(kv => kv.Value, kv => kv.Key);
        var raw = JsonSerializer.Deserialize<Dictionary<string, decimal>>(json) ?? [];
        return raw.ToDictionary(kv => reverse[kv.Key], kv => kv.Value);
    }

    private static int Hash(Dictionary<PaymentMethod, decimal> v) =>
        v.OrderBy(kv => kv.Key).Aggregate(0, (h, kv) => HashCode.Combine(h, kv.Key, kv.Value));

    private static bool Same(Dictionary<PaymentMethod, decimal>? a, Dictionary<PaymentMethod, decimal>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        return a.All(kv => b.TryGetValue(kv.Key, out var other) && other == kv.Value);
    }
}

/// <summary>Writes every DateTimeOffset as UTC; reads it back as UTC.</summary>
internal sealed class UtcDateTimeOffsetConverter()
    : ValueConverter<DateTimeOffset, DateTimeOffset>(v => v.ToUniversalTime(), v => v.ToUniversalTime());
