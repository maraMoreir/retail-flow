using System.Globalization;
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
        """;
}

internal sealed record TefRequest(IdempotencyKey Key, Money Amount, string Method);

/// <summary>A refund of (part of) an earlier capture, asked against the concentrator's id of that capture.</summary>
internal sealed record TefRefundRequest(IdempotencyKey Key, Money Amount, string Method, TefReference Original);

/// <summary>The concentrator did not answer - not the same as a declined card.</summary>
internal sealed class TefUnavailableException(string message) : Exception(message);

/// <summary>Declined, or above the floor limit while offline: the till must ask for another tender.</summary>
internal sealed class TefDeclinedException(string message) : Exception(message);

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
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO tef_transactions (idempotency_key, acquirer_nsu, concentrator_id, authorization_code, amount, authorized_at, offline)
            VALUES ($key, $nsu, $concentrator, $auth, $amount, $at, $offline)
            ON CONFLICT (idempotency_key) DO NOTHING
            """;
        command.Parameters.AddWithValue("$offline", offline ? 1 : 0);
        command.Parameters.AddWithValue("$key", request.Key.ToString());
        command.Parameters.AddWithValue("$nsu", reference.AcquirerNsu);
        command.Parameters.AddWithValue("$concentrator", reference.ConcentratorTransactionId);
        command.Parameters.AddWithValue("$auth", (object?)reference.AuthorizationCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$amount", request.Amount.Amount.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$at", time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);

        return reference;
    }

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
