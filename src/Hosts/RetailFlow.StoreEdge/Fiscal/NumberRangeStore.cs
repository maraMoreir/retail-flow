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
internal sealed class FiscalSchema : IEdgeSchema
{
    public string Prefix => "fiscal_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS fiscal_number_ranges (
            device_id   TEXT NOT NULL,
            model       INTEGER NOT NULL,
            series      INTEGER NOT NULL,
            range_start INTEGER NOT NULL,
            range_end   INTEGER NOT NULL,
            next        INTEGER NOT NULL,
            PRIMARY KEY (device_id, model, series, range_start),
            CHECK (range_start <= range_end),
            CHECK (next BETWEEN range_start AND range_end + 1)
        );
        CREATE TABLE IF NOT EXISTS fiscal_documents (
            access_key  TEXT PRIMARY KEY,
            sale_id     TEXT NOT NULL,
            issued_at   TEXT NOT NULL,
            status      TEXT NOT NULL,
            follow_up   TEXT NOT NULL,
            protocol    TEXT,
            superseded_by TEXT,
            last_status INTEGER,
            last_reason TEXT,
            signed_xml  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS fiscal_documents_open_ix ON fiscal_documents (status, issued_at);
        -- An authorised NFC-e is kept here until the cloud archive holds it (ADR-0027: the
        -- fiscal category leaves the store only once transmitted AND archived).
        CREATE TABLE IF NOT EXISTS fiscal_archive (
            access_key  TEXT PRIMARY KEY,
            archived_at TEXT NOT NULL,
            xml_uri     TEXT NOT NULL
        );
        """;
}

internal sealed class NumberRangeStore(LocalDatabase database, DeviceId device)
{
    public async Task SaveLeaseAsync(NumberRange range, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(range);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO fiscal_number_ranges (device_id, model, series, range_start, range_end, next)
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
            UPDATE fiscal_number_ranges SET next = next + 1
            WHERE rowid = (
                SELECT rowid FROM fiscal_number_ranges
                WHERE device_id = $device AND model = $model AND series = $series AND next <= range_end
                ORDER BY range_start LIMIT 1)
            RETURNING next - 1
            """;
        command.Parameters.AddWithValue("$device", device.Value.ToString());
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$series", series);
        return await command.ExecuteScalarAsync(cancellationToken) is long taken ? taken : null;
    }

    /// <summary>
    /// Cedes the top <paramref name="size"/> numbers of this device's range to an emergency
    /// terminal (C4 "Terminal de emergência"): if the Edge dies, the terminal keeps issuing
    /// from its own block, with no coordination - the edge's range simply ends earlier, so
    /// the two can never hand out the same number (partitioning pillar, ADR-0006).
    /// One transaction: the shrink and the new range exist together or not at all.
    /// </summary>
    public async Task<NumberRange?> CedeToTerminalAsync(DeviceId terminal, int model, int series, int size, CancellationToken cancellationToken = default)
    {
        if (size < 1) throw new ArgumentOutOfRangeException(nameof(size), size, "Cede at least one number.");

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var tx = connection.BeginTransaction();

        long start, end;
        await using (var shrink = connection.CreateCommand())
        {
            shrink.Transaction = tx;
            shrink.CommandText = """
                UPDATE fiscal_number_ranges SET range_end = range_end - $size
                WHERE rowid = (
                    SELECT rowid FROM fiscal_number_ranges
                    WHERE device_id = $device AND model = $model AND series = $series AND range_end - next + 1 >= $size + 1
                    ORDER BY range_start DESC LIMIT 1)
                RETURNING range_end + 1, range_end + $size
                """;
            shrink.Parameters.AddWithValue("$size", size);
            shrink.Parameters.AddWithValue("$device", device.Value.ToString());
            shrink.Parameters.AddWithValue("$model", model);
            shrink.Parameters.AddWithValue("$series", series);
            await using var reader = await shrink.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null; // not enough left to share
            (start, end) = (reader.GetInt64(0), reader.GetInt64(1));
        }

        var ceded = NumberRange.Lease(terminal, model, series, start, end);
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO fiscal_number_ranges (device_id, model, series, range_start, range_end, next)
                VALUES ($device, $model, $series, $start, $end, $start)
                """;
            insert.Parameters.AddWithValue("$device", terminal.Value.ToString());
            insert.Parameters.AddWithValue("$model", model);
            insert.Parameters.AddWithValue("$series", series);
            insert.Parameters.AddWithValue("$start", start);
            insert.Parameters.AddWithValue("$end", end);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return ceded;
    }

    /// <summary>What is left; the Cloud Sync Worker leases more before it reaches zero.</summary>
    public async Task<long> RemainingAsync(int model, int series, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(range_end - next + 1), 0) FROM fiscal_number_ranges
            WHERE device_id = $device AND model = $model AND series = $series AND next <= range_end
            """;
        command.Parameters.AddWithValue("$device", device.Value.ToString());
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$series", series);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
