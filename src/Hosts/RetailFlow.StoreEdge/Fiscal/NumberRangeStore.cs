using RetailFlow.Coordination.Partitioning;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>
/// C4 "Number Range Store": the fiscal number ranges the cloud leased to this device,
/// per series. Lets the store number its documents without asking anyone.
///
/// Taking a number is one atomic UPDATE ... RETURNING. A number handed out is never
/// handed out again, even if the process dies right after - a gap is fixable with an
/// inutilização, a duplicate is not fixable at all.
/// </summary>
internal sealed class NumberRangeStore(LocalDatabase database, DeviceId device)
{
    public async Task SaveLeaseAsync(NumberRange range, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(range);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO number_ranges (device_id, model, series, range_start, range_end, next)
            VALUES ($device, $model, $series, $start, $end, $next)
            """;
        command.Parameters.AddWithValue("$device", range.Device.Value.ToString());
        command.Parameters.AddWithValue("$model", range.Model);
        command.Parameters.AddWithValue("$series", range.Series);
        command.Parameters.AddWithValue("$start", range.Start);
        command.Parameters.AddWithValue("$end", range.End);
        command.Parameters.AddWithValue("$next", range.Next);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The next number for the model and series, or null when every leased range is spent.</summary>
    public async Task<long?> TakeAsync(int model, int series, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE number_ranges SET next = next + 1
            WHERE rowid = (
                SELECT rowid FROM number_ranges
                WHERE device_id = $device AND model = $model AND series = $series AND next <= range_end
                ORDER BY range_start LIMIT 1)
            RETURNING next - 1
            """;
        command.Parameters.AddWithValue("$device", device.Value.ToString());
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$series", series);
        return await command.ExecuteScalarAsync(cancellationToken) is long taken ? taken : null;
    }

    /// <summary>What is left; the Cloud Sync Worker leases more before it reaches zero.</summary>
    public async Task<long> RemainingAsync(int model, int series, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(range_end - next + 1), 0) FROM number_ranges
            WHERE device_id = $device AND model = $model AND series = $series AND next <= range_end
            """;
        command.Parameters.AddWithValue("$device", device.Value.ToString());
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$series", series);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
