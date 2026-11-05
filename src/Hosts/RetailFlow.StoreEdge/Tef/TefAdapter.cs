using System.Globalization;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Tef;

internal sealed record TefRequest(IdempotencyKey Key, Money Amount, string Method);

/// <summary>The store's TEF concentrator (SiTef, PayGo...). The pinpad only reads the card.</summary>
internal interface ITefConcentrator
{
    Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// C4 "TEF Adapter": talks to the store's concentrator. Idempotent by the request's key,
/// stored with the acquirer NSU and the concentrator's transaction id - so a retry after
/// a timeout, a crash or a double tap returns the first authorization instead of
/// charging the customer twice.
/// </summary>
internal sealed class TefAdapter(ITefConcentrator concentrator, LocalDatabase database, TimeProvider time)
{
    public async Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await FindAsync(request.Key, cancellationToken) is { } earlier) return earlier;

        var reference = await concentrator.AuthorizeAsync(request, cancellationToken);

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO tef_transactions (idempotency_key, acquirer_nsu, concentrator_id, authorization_code, amount, authorized_at)
            VALUES ($key, $nsu, $concentrator, $auth, $amount, $at)
            ON CONFLICT (idempotency_key) DO NOTHING
            """;
        command.Parameters.AddWithValue("$key", request.Key.ToString());
        command.Parameters.AddWithValue("$nsu", reference.AcquirerNsu);
        command.Parameters.AddWithValue("$concentrator", reference.ConcentratorTransactionId);
        command.Parameters.AddWithValue("$auth", (object?)reference.AuthorizationCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$amount", request.Amount.Amount.ToString(CultureInfo.InvariantCulture));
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
