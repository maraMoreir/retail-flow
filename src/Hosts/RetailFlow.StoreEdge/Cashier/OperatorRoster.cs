using System.Globalization;
using System.Text.Json;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Cashier;

/// <summary>Someone who may sign in at a till of this store (ADR-0038).</summary>
internal sealed record EdgeOperator(Guid Id, string Matricula, string Name, IReadOnlyList<string> Roles);

/// <summary>One entry of the roster as the cloud sends it.</summary>
internal sealed record RosterEntry(Guid Id, string Matricula, string Name, IReadOnlyList<string> Roles, string PinHash);

internal enum OperatorCheck
{
    Ok,

    /// <summary>This store never received a roster: the till still works by matrícula alone.</summary>
    NoRoster,

    /// <summary>Unknown matrícula or wrong PIN - the till is not told which.</summary>
    Invalid,

    Locked,

    /// <summary>The person exists, but not with the role this step needs.</summary>
    NotAllowed,
}

internal sealed record OperatorVerdict(OperatorCheck Check, EdgeOperator? Operator = null, DateTimeOffset? LockedUntil = null);

/// <summary>
/// The store's copy of who may work its tills, checked without internet (ADR-0038): the
/// cloud's roster replaced whole on each sync, the PIN checked against its PBKDF2 hash, and
/// five wrong PINs in a row lock that matrícula for five minutes. Once a roster with
/// someone on it has arrived, the store never goes back to matrícula alone; an empty one
/// before that (a network that set no PIN yet) changes nothing, or nobody could open a till.
/// </summary>
internal sealed class OperatorRoster(LocalDatabase database, TimeProvider time)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(5);

    public async Task<bool> IsEnforcedAsync(CancellationToken ct = default)
    {
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM cash_operator_state WHERE key = 'roster_received_at'";
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    public async Task ReplaceAsync(IReadOnlyList<RosterEntry> roster, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(roster);
        if (roster.Count == 0 && !await IsEnforcedAsync(ct)) return;

        await using var connection = await database.OpenAsync(ct);
        await using var tx = connection.BeginTransaction();
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM cash_operators";
            await clear.ExecuteNonQueryAsync(ct);
        }

        foreach (var entry in roster)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR REPLACE INTO cash_operators (id, matricula, name, roles, pin_hash) VALUES ($id, $m, $n, $r, $h)";
            insert.Parameters.AddWithValue("$id", entry.Id.ToString());
            insert.Parameters.AddWithValue("$m", entry.Matricula.Trim());
            insert.Parameters.AddWithValue("$n", entry.Name);
            insert.Parameters.AddWithValue("$r", JsonSerializer.Serialize(entry.Roles));
            insert.Parameters.AddWithValue("$h", entry.PinHash);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await using (var state = connection.CreateCommand())
        {
            state.Transaction = tx;
            state.CommandText = "INSERT INTO cash_operator_state (key, value) VALUES ('roster_received_at', $at) ON CONFLICT (key) DO UPDATE SET value = $at";
            state.Parameters.AddWithValue("$at", time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            await state.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public Task<OperatorVerdict> VerifyAsync(string matricula, string? pin, string? role = null, CancellationToken ct = default) =>
        VerifyAsync("matricula = $key", matricula?.Trim() ?? string.Empty, pin, role, ct);

    public Task<OperatorVerdict> VerifyAsync(Guid id, string? pin, string? role = null, CancellationToken ct = default) =>
        VerifyAsync("id = $key", id.ToString(), pin, role, ct);

    private async Task<OperatorVerdict> VerifyAsync(string where, string key, string? pin, string? role, CancellationToken ct)
    {
        if (!await IsEnforcedAsync(ct)) return new OperatorVerdict(OperatorCheck.NoRoster);

        await using var connection = await database.OpenAsync(ct);
        EdgeOperator? found = null;
        string? hash = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT id, matricula, name, roles, pin_hash FROM cash_operators WHERE {where}";
            command.Parameters.AddWithValue("$key", key);
            await using var r = await command.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                found = new EdgeOperator(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? []);
                hash = r.GetString(4);
            }
        }

        // Failures count per matrícula; a typo in an unknown one is counted too, under what was typed.
        var counter = found?.Matricula ?? key;
        var now = time.GetUtcNow();
        if (await LockedUntilAsync(connection, counter, ct) is { } until && until > now) return new OperatorVerdict(OperatorCheck.Locked, LockedUntil: until);

        if (found is null || !OperatorPin.Verify(pin, hash))
        {
            var lockedUntil = await FailAsync(connection, counter, now, ct);
            return lockedUntil is null ? new OperatorVerdict(OperatorCheck.Invalid) : new OperatorVerdict(OperatorCheck.Locked, LockedUntil: lockedUntil);
        }

        await using (var reset = connection.CreateCommand())
        {
            reset.CommandText = "DELETE FROM cash_operator_failures WHERE matricula = $m";
            reset.Parameters.AddWithValue("$m", counter);
            await reset.ExecuteNonQueryAsync(ct);
        }

        return role is not null && !found.Roles.Contains(role)
            ? new OperatorVerdict(OperatorCheck.NotAllowed, found)
            : new OperatorVerdict(OperatorCheck.Ok, found);
    }

    private static async Task<DateTimeOffset?> LockedUntilAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string matricula, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT locked_until FROM cash_operator_failures WHERE matricula = $m";
        command.Parameters.AddWithValue("$m", matricula);
        return await command.ExecuteScalarAsync(ct) is string s ? DateTimeOffset.Parse(s, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Counts a failure; on the fifth in a row, locks and starts counting again.</summary>
    private static async Task<DateTimeOffset?> FailAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string matricula, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO cash_operator_failures (matricula, failures, locked_until) VALUES ($m, 1, NULL)
            ON CONFLICT (matricula) DO UPDATE SET failures = failures + 1
            RETURNING failures
            """;
        command.Parameters.AddWithValue("$m", matricula);
        var failures = Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        if (failures < MaxFailures) return null;

        var until = now.Add(LockFor);
        await using var locking = connection.CreateCommand();
        locking.CommandText = "UPDATE cash_operator_failures SET failures = 0, locked_until = $u WHERE matricula = $m";
        locking.Parameters.AddWithValue("$u", until.ToString("O", CultureInfo.InvariantCulture));
        locking.Parameters.AddWithValue("$m", matricula);
        await locking.ExecuteNonQueryAsync(ct);
        return until;
    }
}
