using System.Globalization;
using Microsoft.Data.Sqlite;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Tef;

internal sealed class TefSchema : IEdgeSchema
{
    public string Prefix => "tef_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS tef_transactions (
            idempotency_key    TEXT PRIMARY KEY,
            acquirer_nsu       TEXT NOT NULL,
            concentrator_id    TEXT NOT NULL,
            authorization_code TEXT,
            amount             TEXT NOT NULL,
            authorized_at      TEXT NOT NULL,
            offline            INTEGER NOT NULL DEFAULT 0,
            UNIQUE (acquirer_nsu, concentrator_id)
        );

        -- ADR-0016, step 3: a capture no sale took yet. Closed by the sale's own transaction,
        -- or reversed by TefCompensationWorker once abandoned. Captures from before this table,
        -- and those accepted offline under the floor limit, are never here - never reversed.
        CREATE TABLE IF NOT EXISTS tef_captures (
            concentrator_id    TEXT PRIMARY KEY,
            capture_key        TEXT NOT NULL UNIQUE,
            acquirer_nsu       TEXT NOT NULL,
            authorization_code TEXT,
            method             TEXT NOT NULL,
            amount             TEXT NOT NULL,
            authorized_at      TEXT NOT NULL,
            seen_at            TEXT NOT NULL,
            status             TEXT NOT NULL DEFAULT 'open',
            reversal_key       TEXT,
            reversed_at        TEXT,
            problem            TEXT
        );
        CREATE INDEX IF NOT EXISTS tef_captures_open_ix ON tef_captures (status) WHERE status IN ('open', 'reversing');
        """;
}

internal sealed record TefRequest(IdempotencyKey Key, Money Amount, string Method);

/// <summary>A refund of (part of) an earlier capture, asked against the concentrator's id of that capture.</summary>
internal sealed record TefRefundRequest(IdempotencyKey Key, Money Amount, string Method, TefReference Original);

/// <summary>The concentrator did not answer - not the same as a declined card.</summary>
internal sealed class TefUnavailableException(string message) : Exception(message);

/// <summary>Declined, or above the floor limit while offline: the till must ask for another tender.</summary>
internal sealed class TefDeclinedException(string message) : Exception(message);

/// <summary>A sale brought a capture that was already reversed, or already paid another sale.</summary>
internal sealed class TefCaptureUnavailableException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One compensation pass: captures reversed now, and those still owed to the customer.</summary>
internal sealed record TefReversalPass(int Reversed, int Owed);

/// <summary>A charge no sale took that the acquirer has not let the store give back yet: owed to the customer.</summary>
internal sealed record TefOwedReversal(
    string ConcentratorId, string AcquirerNsu, string? AuthorizationCode, string Method, decimal Amount, DateTimeOffset AuthorizedAt, string? Problem);

/// <summary>
/// The acquirer's floor limit: the most a card may be accepted for while the concentrator
/// cannot reach the acquirer. A rule of the acquirer contract, configured per store -
/// above it, the sale needs another tender (C4 "Floor limit").
/// </summary>
internal sealed record TefOptions(decimal FloorLimit = 0m);

/// <summary>The store's TEF concentrator (SiTef, PayGo...). The pinpad only reads the card.</summary>
internal interface ITefConcentrator
{
    Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Refunds against the original capture. Never under a floor limit: without the acquirer
    /// there is no refund, and the return records it as owed. A concentrator that cannot
    /// refund yet answers as unreachable.
    /// </summary>
    Task<TefReference> RefundAsync(TefRefundRequest request, CancellationToken cancellationToken = default) =>
        throw new TefUnavailableException("This concentrator does not refund.");
}

/// <summary>
/// C4 "TEF Adapter": talks to the store's concentrator. Idempotent by the request's key,
/// stored with the acquirer NSU and the concentrator's transaction id - so a retry after
/// a timeout, a crash or a double tap returns the first authorization instead of
/// charging the customer twice.
/// </summary>
internal sealed class TefAdapter(ITefConcentrator concentrator, LocalDatabase database, TimeProvider time, TefOptions? options = null)
{
    public async Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await FindAsync(request.Key, cancellationToken) is { } earlier) return earlier;

        TefReference reference;
        var offline = false;
        try
        {
            reference = await concentrator.AuthorizeAsync(request, cancellationToken);
        }
        catch (TefUnavailableException) when (request.Amount.Amount <= (options?.FloorLimit ?? 0m))
        {
            // Accepted under the floor limit, to be captured when the concentrator is back.
            // The ids are ours, unique and recognisable, until the real ones replace them.
            reference = new TefReference("OFFLINE-" + request.Key, "OFFLINE-" + request.Key);
            offline = true;
        }
        catch (TefUnavailableException)
        {
            throw new TefDeclinedException($"TEF unavailable and {request.Amount} is above the floor limit; ask for another tender.");
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var tx = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO tef_transactions (idempotency_key, acquirer_nsu, concentrator_id, authorization_code, amount, authorized_at, offline)
            VALUES ($key, $nsu, $concentrator, $auth, $amount, $at, $offline)
            ON CONFLICT (idempotency_key) DO NOTHING;
            INSERT INTO tef_captures (concentrator_id, capture_key, acquirer_nsu, authorization_code, method, amount, authorized_at, seen_at)
            SELECT $concentrator, $key, $nsu, $auth, $method, $amount, $stamp, $stamp WHERE $offline = 0
            ON CONFLICT DO NOTHING;
            """;
        command.Parameters.AddWithValue("$method", request.Method);
        command.Parameters.AddWithValue("$stamp", Stamp(time.GetUtcNow()));
        command.Parameters.AddWithValue("$offline", offline ? 1 : 0);
        command.Parameters.AddWithValue("$key", request.Key.ToString());
        command.Parameters.AddWithValue("$nsu", reference.AcquirerNsu);
        command.Parameters.AddWithValue("$concentrator", reference.ConcentratorTransactionId);
        command.Parameters.AddWithValue("$auth", (object?)reference.AuthorizationCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$amount", request.Amount.Amount.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$at", time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return reference;
    }

    /// <summary>
    /// Before a sale issues its NFC-e: refuses a capture that was reversed or already paid
    /// another sale, and marks the others as seen now - so the compensation, which only
    /// reverses what nobody touched for a while, leaves a sale in progress alone.
    /// </summary>
    public async Task HoldAsync(IEnumerable<TefReference> captures, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(captures);
        await using var connection = await database.OpenAsync(cancellationToken);
        foreach (var capture in captures)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE tef_captures SET seen_at = $now WHERE concentrator_id = $id AND status = 'open';
                SELECT status FROM tef_captures WHERE concentrator_id = $id;
                """;
            command.Parameters.AddWithValue("$id", capture.ConcentratorTransactionId);
            command.Parameters.AddWithValue("$now", Stamp(time.GetUtcNow()));
            Refuse(await command.ExecuteScalarAsync(cancellationToken) as string);
        }
    }

    /// <summary>
    /// In the sale's own transaction: the captures are taken. One reversed in the meantime
    /// throws, and the sale is not written - never a sale paid by money already given back.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Part of the adapter that owns tef_captures; it writes through the sale's transaction, not its own connection.")]
    public async Task SettleAsync(IEnumerable<TefReference> captures, SqliteTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(captures);
        ArgumentNullException.ThrowIfNull(transaction);
        foreach (var capture in captures)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT status FROM tef_captures WHERE concentrator_id = $id;
                """;
            command.Parameters.AddWithValue("$id", capture.ConcentratorTransactionId);
            var status = await command.ExecuteScalarAsync(cancellationToken) as string;
            Refuse(status);
            if (status is null) continue; // from before this table, or accepted offline

            command.CommandText = "UPDATE tef_captures SET status = 'settled' WHERE concentrator_id = $id AND status = 'open'";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// ADR-0016's compensation for step 3: a capture no sale took within
    /// <paramref name="abandonedAfter"/> of its last sighting goes back to the customer. A
    /// refund the acquirer does not confirm stays owed and is tried again on the next pass,
    /// under the same key - so the customer is never refunded twice.
    /// </summary>
    public async Task<TefReversalPass> ReverseAbandonedAsync(TimeSpan abandonedAfter, CancellationToken cancellationToken = default)
    {
        var claimed = new List<(string Id, string Key, string Nsu, string? Auth, string Method, decimal Amount)>();
        await using (var connection = await database.OpenAsync(cancellationToken))
        await using (var tx = connection.BeginTransaction())
        {
            await using (var claim = connection.CreateCommand())
            {
                claim.Transaction = tx;
                claim.CommandText = """
                    UPDATE tef_captures SET status = 'reversing'
                    WHERE status = 'open' AND max(authorized_at, seen_at) < $cutoff;
                    UPDATE tef_captures SET reversal_key = $key || concentrator_id WHERE status = 'reversing' AND reversal_key IS NULL;
                    """;
                claim.Parameters.AddWithValue("$cutoff", Stamp(time.GetUtcNow() - abandonedAfter));
                claim.Parameters.AddWithValue("$key", "reversal:");
                await claim.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var read = connection.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT concentrator_id, reversal_key, acquirer_nsu, authorization_code, method, amount FROM tef_captures WHERE status = 'reversing'";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    claimed.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.GetString(4), decimal.Parse(reader.GetString(5), CultureInfo.InvariantCulture)));
                }
            }

            await tx.CommitAsync(cancellationToken);
        }

        var reversed = 0;
        foreach (var c in claimed)
        {
            string? problem = null;
            try
            {
                await RefundAsync(new TefRefundRequest(IdempotencyKey.From(ReversalGuid(c.Key)), new Money(c.Amount, Currency.BRL), c.Method,
                    new TefReference(c.Nsu, c.Id, c.Auth)), cancellationToken);
                reversed++;
            }
            catch (Exception ex) when (ex is TefUnavailableException or TefDeclinedException or HttpRequestException)
            {
                problem = ex.Message;
            }

            await using var connection = await database.OpenAsync(cancellationToken);
            await using var mark = connection.CreateCommand();
            mark.CommandText = problem is null
                ? "UPDATE tef_captures SET status = 'reversed', reversed_at = $now, problem = NULL WHERE concentrator_id = $id"
                : "UPDATE tef_captures SET problem = $problem WHERE concentrator_id = $id";
            mark.Parameters.AddWithValue("$id", c.Id);
            mark.Parameters.AddWithValue("$now", Stamp(time.GetUtcNow()));
            mark.Parameters.AddWithValue("$problem", (object?)problem ?? DBNull.Value);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        return new TefReversalPass(reversed, claimed.Count - reversed);
    }

    /// <summary>
    /// The charges the compensation job tried and failed to give back - what the cloud's exception
    /// queue shows the back office (ADR-0016). Still retried every minute until they leave this list.
    /// </summary>
    public async Task<IReadOnlyList<TefOwedReversal>> OwedReversalsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var read = connection.CreateCommand();
        read.CommandText = """
            SELECT concentrator_id, acquirer_nsu, authorization_code, method, amount, authorized_at, problem
            FROM tef_captures WHERE status = 'reversing' AND problem IS NOT NULL ORDER BY authorized_at
            """;
        var owed = new List<TefOwedReversal>();
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            owed.Add(new TefOwedReversal(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                decimal.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return owed;
    }

    /// <summary>
    /// The back office gave these back another way (the acquirer's portal, a Pix): stop retrying,
    /// or the customer would be refunded twice. A sale presenting one is still refused.
    /// </summary>
    public async Task StopReversalsAsync(IReadOnlyCollection<string> concentratorIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(concentratorIds);
        await using var connection = await database.OpenAsync(cancellationToken);
        foreach (var id in concentratorIds)
        {
            await using var stop = connection.CreateCommand();
            stop.CommandText = """
                UPDATE tef_captures SET status = 'resolved', reversed_at = $now, problem = 'given back by the back office'
                WHERE concentrator_id = $id AND status = 'reversing'
                """;
            stop.Parameters.AddWithValue("$id", id);
            stop.Parameters.AddWithValue("$now", Stamp(time.GetUtcNow()));
            await stop.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void Refuse(string? status)
    {
        switch (status)
        {
            case "reversing" or "reversed" or "resolved":
                throw new TefCaptureUnavailableException("payments.capture_reversed",
                    "This card charge was left without a sale for too long and was given back to the customer; charge the card again.");
            case "settled":
                throw new TefCaptureUnavailableException("payments.capture_used", "This card charge already paid another sale.");
        }
    }

    /// <summary>The same reversal key on every pass: one refund per abandoned capture, however many attempts.</summary>
    private static Guid ReversalGuid(string key) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));

    // Fixed-width UTC, so text comparison is time comparison.
    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    /// <summary>
    /// A refund, idempotent by its own key like a capture: the till retrying after a timeout
    /// gets the first refund back instead of returning the money twice. Unreachable means
    /// not refunded - the caller records the share as owed.
    /// </summary>
    public async Task<TefReference> RefundAsync(TefRefundRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await FindAsync(request.Key, cancellationToken) is { } earlier) return earlier;

        var reference = await concentrator.RefundAsync(request, cancellationToken);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO tef_transactions (idempotency_key, acquirer_nsu, concentrator_id, authorization_code, amount, authorized_at, offline)
            VALUES ($key, $nsu, $concentrator, $auth, $amount, $at, 0)
            ON CONFLICT (idempotency_key) DO NOTHING
            """;
        command.Parameters.AddWithValue("$key", request.Key.ToString());
        command.Parameters.AddWithValue("$nsu", reference.AcquirerNsu);
        command.Parameters.AddWithValue("$concentrator", reference.ConcentratorTransactionId);
        command.Parameters.AddWithValue("$auth", (object?)reference.AuthorizationCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$amount", (-request.Amount.Amount).ToString(CultureInfo.InvariantCulture)); // negative: money going back
        command.Parameters.AddWithValue("$at", time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return reference;
    }

    private async Task<TefReference?> FindAsync(IdempotencyKey key, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT acquirer_nsu, concentrator_id, authorization_code FROM tef_transactions WHERE idempotency_key = $key";
        command.Parameters.AddWithValue("$key", key.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new TefReference(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2))
            : null;
    }
}
