using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Coordination.Idempotency;

/// <summary>
/// A client-generated key identifying one <em>attempt</em>, not one request.
///
/// Second pillar. Store networks time out, so the Edge retries - that is correct client
/// behaviour, not a defect. Without dedupe, a timed-out response turns into a duplicate
/// sale, a duplicate stock movement and a duplicate receipt.
///
/// The key has to come from the client, because only the client knows that two requests
/// are the same attempt. A server-generated key answers nothing.
///
/// See docs/ADRs/ADR-0004-idempotencia-pdv.md.
/// </summary>
public readonly record struct IdempotencyKey(Guid Value)
{
    public static IdempotencyKey From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("IdempotencyKey cannot be empty.", nameof(value))
        : new IdempotencyKey(value);

    public static IdempotencyKey New() => new(Guid.CreateVersion7());

    public override string ToString() => Value.ToString();
}

/// <summary>What a dedupe check concluded.</summary>
public enum IdempotencyOutcome
{
    /// <summary>First time seen. Proceed.</summary>
    Proceed,

    /// <summary>Seen and finished. Replay the recorded response.</summary>
    AlreadyCompleted,

    /// <summary>Seen and still running elsewhere. The caller should back off.</summary>
    InFlight,

    /// <summary>
    /// Same key, different payload. That is a client bug, never a retry - answering it
    /// with the first response would silently discard the second sale.
    /// </summary>
    PayloadMismatch,
}

/// <summary>
/// What <see cref="IIdempotencyStore.TryBeginAsync"/> found: the outcome and, for a
/// completed attempt, the response to replay.
/// </summary>
public sealed record IdempotencyBegin(IdempotencyOutcome Outcome, int? StatusCode, string? ResponseJson)
{
    public static readonly IdempotencyBegin Proceed = new(IdempotencyOutcome.Proceed, null, null);
}

/// <summary>
/// Records attempts so a retry is safe.
///
/// The implementation must write the key in the <em>same transaction</em> as the effect
/// it guards. Recording it separately - in a cache, or in its own transaction -
/// reintroduces precisely the dual-write window the outbox exists to remove.
///
/// Scoped by tenant: the key comes from a client, so nothing makes it unique across
/// tenants, and an unscoped lookup would replay one tenant's response to another
/// (ADR-0004, ADR-0014).
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>
    /// Claims the key for this attempt, comparing <paramref name="payloadHash"/> against
    /// what was recorded before.
    /// </summary>
    Task<IdempotencyBegin> TryBeginAsync(
        TenantId tenant,
        IdempotencyKey key,
        string endpoint,
        ReadOnlyMemory<byte> payloadHash,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the attempt finished and stores the response, so a later retry replays it
    /// instead of re-executing.
    /// </summary>
    Task CompleteAsync(
        TenantId tenant,
        IdempotencyKey key,
        int statusCode,
        string responseJson,
        CancellationToken cancellationToken = default);
}
