using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace RetailFlow.Platform.Persistence;

/// <summary>
/// Npgsql refuses a DateTimeOffset with a non-UTC offset for timestamptz, and the till
/// produces store-local times (-03:00). Normalising to UTC loses nothing: timestamptz
/// stores the instant, and the store's time zone lives in shared.stores.time_zone.
/// </summary>
public sealed class UtcDateTimeOffsetConverter()
    : ValueConverter<DateTimeOffset, DateTimeOffset>(v => v.ToUniversalTime(), v => v.ToUniversalTime());
