using System.Data;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Npgsql;
using Parquet;
using Parquet.Schema;

namespace RetailFlow.Api.Archive;

/// <summary>Where the archived partitions go and what happens to them after (section "ArchiveExport").</summary>
internal sealed class ArchiveExportSettings
{
    public const string SectionName = "ArchiveExport";

    /// <summary>Off by default: without object storage configured there is nowhere to put the files.</summary>
    public bool Enabled { get; init; }

    public Uri ServiceUrl { get; init; } = new("http://localhost:8333");

    public string Bucket { get; init; } = "retailflow-archive";

    public string AccessKey { get; init; } = "dev";

    public string SecretKey { get; init; } = "dev";

    /// <summary>
    /// Drop the table from the archive schema once its file is verified in object storage.
    /// Off by default: ADR-0010 leaves discarding to whoever operates the database.
    /// </summary>
    public bool DropAfterExport { get; init; }

    /// <summary>
    /// Creates the bucket when it is missing. Off where the bucket is made by a person and the
    /// key may only write into it (an R2 token scoped to one bucket, ADR-0040).
    /// </summary>
    public bool CreateBucket { get; init; } = true;

    public int RowGroupSize { get; init; } = 50_000;

    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(6);
}

/// <summary>One archived partition as it now sits in object storage.</summary>
internal sealed record PartitionExportResult(string Table, string ObjectKey, long Rows, long Bytes, string Sha256, bool Dropped);

/// <summary>
/// ADR-0010's cold tier: every partition the partition job moved to the <c>archive</c> schema
/// is written to Parquet - columnar, compressed, readable by any analytics tool - and put in
/// object storage. A file counts only once it is verified: the rows read, the rows in the
/// file's own footer and the table's count agree, and the stored object has the file's size.
/// Each export is recorded in <c>archive.exports</c>, so a partition is exported once.
///
/// Runs as the owner, with row security off for the session: a role that cannot see every
/// tenant's rows fails here instead of exporting a silent subset.
/// </summary>
internal sealed partial class PartitionExporter(
    NpgsqlDataSource owner, IAmazonS3 s3, ArchiveExportSettings settings, TimeProvider time, ILogger<PartitionExporter> log)
{
    private const string ArchiveSchema = "archive";

    public async Task<IReadOnlyList<PartitionExportResult>> RunAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await owner.OpenConnectionAsync(cancellationToken);
        await ExecAsync(connection, """
            create schema if not exists archive;
            revoke all on schema archive from public;
            create table if not exists archive.exports (
                table_name  text primary key,
                object_key  text not null,
                row_count   bigint not null,
                bytes       bigint not null,
                sha256      text not null,
                exported_at timestamptz not null,
                dropped_at  timestamptz
            );
            set row_security = off;
            """, cancellationToken);

        var pending = new List<string>();
        await using (var find = new NpgsqlCommand("""
            select c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where n.nspname = 'archive' and c.relkind = 'r' and c.relname <> 'exports'
              and not exists (select 1 from archive.exports e where e.table_name = c.relname)
            order by c.relname
            """, connection))
        await using (var r = await find.ExecuteReaderAsync(cancellationToken))
        {
            while (await r.ReadAsync(cancellationToken)) pending.Add(r.GetString(0));
        }

        try
        {
            if (pending.Count == 0) return [];
            if (settings.CreateBucket) await EnsureBucketAsync(cancellationToken);

            var results = new List<PartitionExportResult>();
            foreach (var table in pending)
            {
                var result = await ExportAsync(connection, table, cancellationToken);
                results.Add(result);
                if (log.IsEnabled(LogLevel.Information))
                {
                    LogExported(log, table, result.Rows, result.ObjectKey, result.Dropped);
                }
            }

            return results;
        }
        finally
        {
            await ExecAsync(connection, "reset row_security", CancellationToken.None); // the pooled connection goes back as it came
        }
    }

    private async Task<PartitionExportResult> ExportAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        var columns = await ColumnsAsync(connection, table, cancellationToken);
        var schema = new ParquetSchema(columns.Select(c => c.Field).ToArray());
        var expected = (long)(await ScalarAsync(connection, $"select count(*) from {ArchiveSchema}.{Quote(table)}", cancellationToken))!;
        var file = Path.Combine(Path.GetTempPath(), $"rf-archive-{Guid.NewGuid():N}.parquet");
        try
        {
            long rows = 0;
            await using (var output = File.Create(file))
            await using (var writer = await ParquetWriter.CreateAsync(schema, output, new ParquetOptions { CompressionMethod = CompressionMethod.Zstd }, cancellationToken: cancellationToken))
            {
                var select = $"select {string.Join(", ", columns.Select(c => c.Select))} from {ArchiveSchema}.{Quote(table)}";
                await using var command = new NpgsqlCommand(select, connection);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
                var buffers = columns.Select(c => c.NewBuffer(settings.RowGroupSize)).ToArray();
                var inGroup = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    for (var i = 0; i < columns.Count; i++) buffers[i].Add(reader, i);
                    inGroup++;
                    rows++;
                    if (inGroup == settings.RowGroupSize)
                    {
                        await WriteGroupAsync(writer, columns, buffers, cancellationToken);
                        inGroup = 0;
                    }
                }

                if (inGroup > 0 || rows == 0) await WriteGroupAsync(writer, columns, buffers, cancellationToken);
            }

            long inFile;
            await using (var check = File.OpenRead(file))
            await using (var reader = await ParquetReader.CreateAsync(check, cancellationToken: cancellationToken))
            {
                inFile = reader.RowGroups.Sum(g => g.RowCount);
            }

            if (rows != expected || inFile != expected)
            {
                throw new InvalidOperationException($"{table}: {expected} rows in the table, {rows} read, {inFile} in the file - not exported.");
            }

            var bytes = new FileInfo(file).Length;
            string sha256;
            await using (var hash = File.OpenRead(file))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(hash, cancellationToken));
            }

            var key = ObjectKey(table);
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = settings.Bucket,
                Key = key,
                FilePath = file,
                ContentType = "application/vnd.apache.parquet",
                Metadata = { ["sha256"] = sha256, ["rows"] = rows.ToString(System.Globalization.CultureInfo.InvariantCulture) },

                // Plain body, as the fiscal XML: a store that does not decode aws-chunked SigV4
                // framing keeps the framing in the object - the size check below catches it.
                UseChunkEncoding = false,
            }, cancellationToken);
            var stored = await s3.GetObjectMetadataAsync(settings.Bucket, key, cancellationToken);
            if (stored.ContentLength != bytes)
            {
                throw new InvalidOperationException($"{table}: object storage holds {stored.ContentLength} bytes of a {bytes}-byte file - not exported.");
            }

            await using var tx = await connection.BeginTransactionAsync(cancellationToken);
            await using (var record = new NpgsqlCommand("""
                insert into archive.exports (table_name, object_key, row_count, bytes, sha256, exported_at) values ($1, $2, $3, $4, $5, $6)
                """, connection, tx))
            {
                record.Parameters.Add(new NpgsqlParameter { Value = table });
                record.Parameters.Add(new NpgsqlParameter { Value = key });
                record.Parameters.Add(new NpgsqlParameter { Value = rows });
                record.Parameters.Add(new NpgsqlParameter { Value = bytes });
                record.Parameters.Add(new NpgsqlParameter { Value = sha256 });
                record.Parameters.Add(new NpgsqlParameter { Value = time.GetUtcNow() });
                await record.ExecuteNonQueryAsync(cancellationToken);
            }

            if (settings.DropAfterExport)
            {
                await using (var drop = new NpgsqlCommand($"drop table {ArchiveSchema}.{Quote(table)}", connection, tx))
                {
                    await drop.ExecuteNonQueryAsync(cancellationToken);
                }

                await using var dropped = new NpgsqlCommand("update archive.exports set dropped_at = $2 where table_name = $1", connection, tx);
                dropped.Parameters.Add(new NpgsqlParameter { Value = table });
                dropped.Parameters.Add(new NpgsqlParameter { Value = time.GetUtcNow() });
                await dropped.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return new PartitionExportResult(table, key, rows, bytes, sha256, settings.DropAfterExport);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary><c>shop__sales_2025_10</c> (the partition job's archive name) → <c>partitions/shop.sales/2025_10.parquet</c>.</summary>
    internal static string ObjectKey(string table) =>
        ArchivedName().Match(table) is { Success: true } m
            ? $"partitions/{m.Groups[1].Value}.{m.Groups[2].Value}/{m.Groups[3].Value}.parquet"
            : $"partitions/{table}.parquet";

    private static async Task WriteGroupAsync(ParquetWriter writer, List<ExportColumn> columns, IColumnBuffer[] buffers, CancellationToken cancellationToken)
    {
        using var group = writer.CreateRowGroup();
        for (var i = 0; i < columns.Count; i++)
        {
            await buffers[i].WriteAsync(group, columns[i].Field, cancellationToken);
            buffers[i].Clear();
        }
    }

    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        try
        {
            await s3.PutBucketAsync(settings.Bucket, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
            // already there
        }
    }

    private static async Task<List<ExportColumn>> ColumnsAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select a.attname, t.typname, a.atttypmod
            from pg_attribute a join pg_type t on t.oid = a.atttypid
            where a.attrelid = format('%I.%I', 'archive', $1)::regclass and a.attnum > 0 and not a.attisdropped
            order by a.attnum
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        var columns = new List<ExportColumn>();
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            columns.Add(ExportColumn.For(r.GetString(0), r.GetString(1), r.GetInt32(2)));
        }

        return columns;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    [GeneratedRegex("^([a-z_][a-z0-9_]*?)__([a-z_][a-z0-9_]*)_([0-9]{4}_[0-9]{2})$")]
    private static partial Regex ArchivedName();

    [LoggerMessage(Level = LogLevel.Information, Message = "Archived partition {Table} exported: {Rows} rows to {Key} (dropped: {Dropped})")]
    private static partial void LogExported(ILogger logger, string table, long rows, string key, bool dropped);
}

/// <summary>How one Postgres column becomes one Parquet column: the select expression, the field and its buffer.</summary>
internal sealed record ExportColumn(string Select, DataField Field, Func<int, IColumnBuffer> NewBuffer)
{
    public static ExportColumn For(string name, string type, int typmod)
    {
        var quoted = "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return type switch
        {
            "int2" or "int4" => new(quoted + "::int4", new DataField<int?>(name), n => new ColumnBuffer<int>(n, (r, i) => r.GetInt32(i))),
            "int8" => new(quoted, new DataField<long?>(name), n => new ColumnBuffer<long>(n, (r, i) => r.GetInt64(i))),
            "bool" => new(quoted, new DataField<bool?>(name), n => new ColumnBuffer<bool>(n, (r, i) => r.GetBoolean(i))),
            "float4" or "float8" => new(quoted + "::float8", new DataField<double?>(name), n => new ColumnBuffer<double>(n, (r, i) => r.GetDouble(i))),
            "numeric" => Decimal(quoted, name, typmod),
            "timestamptz" or "timestamp" => new(quoted, new DateTimeDataField(name, DateTimeFormat.DateAndTimeMicros, isAdjustedToUTC: type == "timestamptz", isNullable: true),
                n => new ColumnBuffer<DateTime>(n, (r, i) => r.GetFieldValue<DateTime>(i))),
            "date" => new(quoted + "::timestamp", new DateTimeDataField(name, DateTimeFormat.Date, isNullable: true),
                n => new ColumnBuffer<DateTime>(n, (r, i) => r.GetFieldValue<DateTime>(i))),
            _ => new(quoted + "::text", new DataField<string>(name), n => new TextBuffer(n)), // uuid, text, jsonb, ...
        };
    }

    private static ExportColumn Decimal(string quoted, string name, int typmod)
    {
        // numeric(p, s) keeps its own precision; an unconstrained numeric is written as (38, 9).
        var (precision, scale) = typmod >= 4 ? (((typmod - 4) >> 16) & 0xFFFF, (typmod - 4) & 0xFFFF) : (38, 9);
        return new(quoted, new DecimalDataField(name, precision, scale, isNullable: true), n => new ColumnBuffer<decimal>(n, (r, i) => r.GetDecimal(i)));
    }
}

internal interface IColumnBuffer
{
    void Add(NpgsqlDataReader reader, int ordinal);

    Task WriteAsync(ParquetRowGroupWriter group, DataField field, CancellationToken cancellationToken);

    void Clear();
}

internal sealed class ColumnBuffer<T>(int capacity, Func<NpgsqlDataReader, int, T> read) : IColumnBuffer
    where T : struct
{
    private readonly List<T?> _values = new(capacity);

    public void Add(NpgsqlDataReader reader, int ordinal) => _values.Add(reader.IsDBNull(ordinal) ? null : read(reader, ordinal));

    public Task WriteAsync(ParquetRowGroupWriter group, DataField field, CancellationToken cancellationToken) =>
        group.WriteAsync(field, (ReadOnlyMemory<T?>)_values.ToArray(), cancellationToken: cancellationToken);

    public void Clear() => _values.Clear();
}

internal sealed class TextBuffer(int capacity) : IColumnBuffer
{
    private readonly List<string?> _values = new(capacity);

    public void Add(NpgsqlDataReader reader, int ordinal) => _values.Add(reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal));

    public Task WriteAsync(ParquetRowGroupWriter group, DataField field, CancellationToken cancellationToken) =>
        group.WriteAsync(field, _values);

    public void Clear() => _values.Clear();
}

internal sealed class PartitionExportWorker(PartitionExporter exporter, ArchiveExportSettings settings, TimeProvider time, ILogger<PartitionExportWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await exporter.RunAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Nothing is dropped unless verified; the partition stays in the archive schema and is tried again.
                log.LogError(ex, "Archived partition export failed; retrying in {Interval}", settings.Interval);
            }

            try
            {
                await Task.Delay(settings.Interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

internal static class PartitionExportRegistration
{
    public static IServiceCollection AddPartitionExport(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(ArchiveExportSettings.SectionName).Get<ArchiveExportSettings>() ?? new ArchiveExportSettings();
        services.AddSingleton(settings);
        if (!settings.Enabled) return services;

        services.AddSingleton(sp => new PartitionExporter(
            sp.GetRequiredService<RetailFlow.Platform.Tenancy.TenantDatabase>().System,
            new AmazonS3Client(settings.AccessKey, settings.SecretKey, new AmazonS3Config
            {
                ServiceURL = settings.ServiceUrl.ToString(),
                ForcePathStyle = true,
                // Checksums only where S3 requires them: what Cloudflare R2 and SeaweedFS both accept (ADR-0040).
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            }),
            settings, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PartitionExporter>>()));
        services.AddHostedService<PartitionExportWorker>();
        return services;
    }
}
