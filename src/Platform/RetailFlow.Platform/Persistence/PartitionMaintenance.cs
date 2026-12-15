using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RetailFlow.Platform.Tenancy;

namespace RetailFlow.Platform.Persistence;

/// <summary>How far ahead partitions are made and how long they stay in the hot tables (ADR-0010).</summary>
public sealed class PartitionSettings
{
    public const string SectionName = "Partitions";

    /// <summary>Months made ahead of the current one, so the 1st of a month never writes to DEFAULT.</summary>
    public int MonthsAhead { get; init; } = 3;

    /// <summary>Months a partition stays attached; older ones go to the archive schema.</summary>
    public int RetentionMonths { get; init; } = 13;

    /// <summary>Per-table retention (schema.table), for what the law keeps longer: fiscal documents, five years.</summary>
    public Dictionary<string, int> RetentionByTable { get; init; } = new(StringComparer.Ordinal) { ["fiscal.documents"] = 60 };

    /// <summary>Where detached partitions go: out of every query and the application role's reach, not deleted.</summary>
    public string ArchiveSchema { get; init; } = "archive";

    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(6);

    public int RetentionFor(string table) => RetentionByTable.TryGetValue(table, out var months) ? months : RetentionMonths;
}

/// <summary>What one run did.</summary>
public sealed record PartitionReport(IReadOnlyList<string> Created, IReadOnlyList<string> Archived, int RowsMovedFromDefault);

/// <summary>
/// The partition job of ADR-0010, without pg_partman: every table partitioned by month on a
/// date column is found in the catalog - no list to keep in step with the migrations.
/// <list type="bullet">
/// <item>The current month and <see cref="PartitionSettings.MonthsAhead"/> after it get their
/// partition. Rows that already fell into DEFAULT for that month are moved in first: Postgres
/// refuses to attach a partition whose range DEFAULT still holds.</item>
/// <item>Partitions older than the retention are detached and moved to the archive schema,
/// out of the hot path and of the application role's reach. They are not dropped: exporting
/// them (Parquet, object storage) and dropping them is an operator's decision.</item>
/// </list>
/// A new partition gets the tenant policy when its parent has row-level security. Each table
/// is one transaction under a transaction-level advisory lock, so replicas never race and
/// PgBouncer's transaction pooling is no obstacle. Idempotent.
/// </summary>
public sealed partial class PartitionMaintenance(
    NpgsqlDataSource owner, PartitionSettings settings, TimeProvider time, ILogger<PartitionMaintenance> log, string? appRole = null)
{
    public async Task<PartitionReport> RunAsync(CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        var created = new List<string>();
        var archived = new List<string>();
        var moved = 0;

        foreach (var table in await PartitionedTablesAsync(cancellationToken))
        {
            await using var connection = await owner.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await Execute(connection, "select pg_advisory_xact_lock(hashtext('retailflow.partitions'))", cancellationToken);

            var partitions = await PartitionsOfAsync(connection, table, cancellationToken);
            for (var i = 0; i <= settings.MonthsAhead; i++)
            {
                var month = thisMonth.AddMonths(i);
                if (partitions.Any(p => p.Covers(month))) continue;
                moved += await CreateAsync(connection, table, partitions, month, cancellationToken);
                created.Add($"{table.Qualified}_{month:yyyy_MM}");
            }

            var keepFrom = thisMonth.AddMonths(-settings.RetentionFor(table.Qualified));
            foreach (var old in partitions.Where(p => !p.IsDefault && p.To <= keepFrom))
            {
                await ArchiveAsync(connection, table, old, cancellationToken);
                archived.Add($"{table.Schema}.{old.Name}");
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if ((created.Count > 0 || archived.Count > 0) && log.IsEnabled(LogLevel.Information))
        {
            log.LogInformation("Partitions: created {Created}, archived {Archived}, {Moved} rows moved out of DEFAULT",
                created, archived, moved);
        }

        return new PartitionReport(created, archived, moved);
    }

    private static async Task<int> CreateAsync(
        NpgsqlConnection connection, PartitionedTable table, List<Partition> partitions, DateOnly month, CancellationToken cancellationToken)
    {
        var name = $"{table.Name}_{month:yyyy_MM}";
        var from = month.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = month.AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var target = $"\"{table.Schema}\".\"{name}\"";

        await Execute(connection, $"""
            create table {target} (like {table.Quoted} including defaults including constraints including storage)
            """, cancellationToken);

        // Rows for this month already in DEFAULT move with the attach, in this transaction;
        // DEFAULT is locked against writes meanwhile so none slips in between.
        var moved = 0;
        if (partitions.FirstOrDefault(p => p.IsDefault) is { } fallback)
        {
            var defaultTable = $"\"{table.Schema}\".\"{fallback.Name}\"";
            var range = $"\"{table.Key}\" >= '{from}' and \"{table.Key}\" < '{to}'";
            await Execute(connection, $"lock table {defaultTable} in exclusive mode", cancellationToken);
            moved = await Execute(connection, $"insert into {target} select * from {defaultTable} where {range}", cancellationToken);
            if (moved > 0) await Execute(connection, $"delete from {defaultTable} where {range}", cancellationToken);
        }

        await Execute(connection, $"alter table {table.Quoted} attach partition {target} for values from ('{from}') to ('{to}')", cancellationToken);
        if (table.RowSecurity) await TenantIsolation.ProtectAsync(connection, table.Schema, name, cancellationToken);

        partitions.Add(new Partition(name, month, month.AddMonths(1)));
        return moved;
    }

    private async Task ArchiveAsync(NpgsqlConnection connection, PartitionedTable table, Partition old, CancellationToken cancellationToken)
    {
        var archive = settings.ArchiveSchema;
        var archivedName = $"{table.Schema}__{old.Name}"; // unique across schemas once they share the archive
        await Execute(connection, $"""
            alter table {table.Quoted} detach partition "{table.Schema}"."{old.Name}";
            create schema if not exists "{archive}";
            revoke all on schema "{archive}" from public;
            alter table "{table.Schema}"."{old.Name}" rename to "{archivedName}";
            alter table "{table.Schema}"."{archivedName}" set schema "{archive}";
            """, cancellationToken);

        // The default privileges hand every new schema to the application role; the archive is not for it.
        if (appRole is { Length: > 0 } role && IdentifierPattern().IsMatch(role))
        {
            await Execute(connection, $"""
                revoke usage on schema "{archive}" from {role};
                revoke all on "{archive}"."{archivedName}" from {role};
                """, cancellationToken);
        }
    }

    private async Task<List<PartitionedTable>> PartitionedTablesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await owner.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            select n.nspname, c.relname, a.attname, c.relrowsecurity
            from pg_partitioned_table p
            join pg_class c on c.oid = p.partrelid
            join pg_namespace n on n.oid = c.relnamespace
            join pg_attribute a on a.attrelid = c.oid and a.attnum = p.partattrs[0]
            where p.partstrat = 'r' and p.partnatts = 1 and a.atttypid = 'date'::regtype and n.nspname <> @archive
            order by 1, 2
            """, connection);
        command.Parameters.AddWithValue("archive", settings.ArchiveSchema);
        var tables = new List<PartitionedTable>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add(new PartitionedTable(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        }

        return tables;
    }

    private static async Task<List<Partition>> PartitionsOfAsync(NpgsqlConnection connection, PartitionedTable table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select c.relname, pg_get_expr(c.relpartbound, c.oid)
            from pg_inherits i join pg_class c on c.oid = i.inhrelid
            where i.inhparent = (quote_ident(@s) || '.' || quote_ident(@n))::regclass
            """, connection);
        command.Parameters.AddWithValue("s", table.Schema);
        command.Parameters.AddWithValue("n", table.Name);
        var partitions = new List<Partition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var bound = reader.GetString(1);
            if (bound == "DEFAULT")
            {
                partitions.Add(new Partition(reader.GetString(0), DateOnly.MinValue, DateOnly.MinValue, IsDefault: true));
            }
            else if (BoundPattern().Match(bound) is { Success: true } match)
            {
                partitions.Add(new Partition(reader.GetString(0),
                    DateOnly.ParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DateOnly.ParseExact(match.Groups[2].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture)));
            }
        }

        return partitions;
    }

    private static async Task<int> Execute(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex(@"FROM \('(\d{4}-\d{2}-\d{2})'\) TO \('(\d{4}-\d{2}-\d{2})'\)")]
    private static partial Regex BoundPattern();

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex IdentifierPattern();

    private sealed record PartitionedTable(string Schema, string Name, string Key, bool RowSecurity)
    {
        public string Qualified => $"{Schema}.{Name}";

        public string Quoted => $"\"{Schema}\".\"{Name}\"";
    }

    private sealed record Partition(string Name, DateOnly From, DateOnly To, bool IsDefault = false)
    {
        public bool Covers(DateOnly day) => !IsDefault && From <= day && day < To;
    }
}

/// <summary>Runs <see cref="PartitionMaintenance"/> at startup and then every few hours; a failure is logged, never fatal.</summary>
public sealed class PartitionMaintenanceWorker(PartitionMaintenance maintenance, PartitionSettings settings, TimeProvider time, ILogger<PartitionMaintenanceWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await maintenance.RunAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The DEFAULT partitions keep every write working; the next run tries again.
                log.LogError(ex, "Partition maintenance failed; retrying in {Interval}", settings.Interval);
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

public static class PartitionMaintenanceRegistration
{
    /// <summary>
    /// The partition job, as the owner (DDL), for the host that owns the migrations. The
    /// application role, when configured, is kept out of the archive schema.
    /// </summary>
    public static IServiceCollection AddPartitionMaintenance(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var settings = configuration.GetSection(PartitionSettings.SectionName).Get<PartitionSettings>() ?? new PartitionSettings();
        var appRole = configuration.GetConnectionString(TenantDatabase.AppConnectionName) is { Length: > 0 } app
            ? new NpgsqlConnectionStringBuilder(app).Username
            : null;

        services.AddSingleton(settings);
        services.AddSingleton(sp => new PartitionMaintenance(
            sp.GetRequiredService<TenantDatabase>().System, settings, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PartitionMaintenance>>(), appRole));
        services.AddHostedService<PartitionMaintenanceWorker>();
        return services;
    }
}
