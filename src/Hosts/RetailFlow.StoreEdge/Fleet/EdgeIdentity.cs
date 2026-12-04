using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Fleet;

internal sealed class DeviceSchema : IEdgeSchema
{
    public string Prefix => "device_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS device_identity (
            slot         INTEGER PRIMARY KEY CHECK (slot = 1),
            device_id    TEXT NOT NULL,
            store_id     TEXT NOT NULL,
            private_key  BLOB NOT NULL,
            enrolled_at  TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS device_updates (
            version   TEXT PRIMARY KEY,
            status    TEXT NOT NULL,
            detail    TEXT,
            snapshot  TEXT,
            at        TEXT NOT NULL
        );
        """;
}

/// <summary>
/// The Edge's identity (ADR-0026): a P-256 key pair generated on this machine at
/// enrollment; the private key lives in the encrypted local database and never crosses
/// the network. The cloud only ever sees the public half and proofs signed with the
/// private one.
/// </summary>
internal sealed class EdgeIdentity(LocalDatabase database, TimeProvider time)
{
    private (Guid Device, Guid Store, byte[] Key)? _cached;

    public async Task<(Guid Device, Guid Store)?> CurrentAsync(CancellationToken ct = default)
    {
        var loaded = await LoadAsync(ct);
        return loaded is { } l ? (l.Device, l.Store) : null;
    }

    /// <summary>
    /// The identity --enroll wrote, read at startup before the container is built: it is the
    /// source of truth for which device and store this is, so the sync, the number ranges and
    /// the telemetry all speak for the device the cloud issued tokens to.
    /// </summary>
    public static async Task<(Guid Device, Guid Store)?> ReadEnrolledAsync(string dataSource, string key, CancellationToken ct = default)
    {
        var database = new LocalDatabase(dataSource, key, [new DeviceSchema()]);
        await database.EnsureCreatedAsync(ct);
        return await new EdgeIdentity(database, TimeProvider.System).CurrentAsync(ct);
    }

    /// <summary>
    /// First run: the technician types the Admin's token; the key is born here.
    ///
    /// <paramref name="replace"/> is the way back when the cloud no longer knows this
    /// device (revoked, or the cloud lost its registry): a new key and a new device id from
    /// a fresh token, and every local table - sales not yet synced, catalog, fiscal
    /// documents - stays. Only for the same store: the local data belongs to it. The number
    /// ranges leased to the old id are not used again (a gap is fixable, a duplicate is not).
    /// </summary>
    public async Task<Guid> EnrollAsync(HttpClient anonymousGateway, string enrollmentToken, bool replace = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(anonymousGateway);
        var current = await LoadAsync(ct);
        if (current is not null && !replace) throw new InvalidOperationException("This Edge is already enrolled. To enroll it again keeping its local data, use --reenroll <token>.");

        using var key = DeviceProof.NewKey();
        using var response = await anonymousGateway.PostAsJsonAsync("device/v1/enroll", new { token = enrollmentToken, publicKey = DeviceProof.PublicKeyOf(key) }, ct);
        response.EnsureSuccessStatusCode();
        var enrolled = await response.Content.ReadFromJsonAsync<Enrolled>(ct) ?? throw new InvalidOperationException("Empty enrollment answer.");
        if (current is { } c && c.Store != enrolled.StoreId)
        {
            throw new InvalidOperationException(
                $"The token is for store {enrolled.StoreId}, but this Edge's local data belongs to store {c.Store}. " +
                $"Kept the old identity; revoke device {enrolled.DeviceId} in the Admin and issue a token for store {c.Store}.");
        }

        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO device_identity (slot, device_id, store_id, private_key, enrolled_at) VALUES (1, $d, $s, $k, $at)
            ON CONFLICT (slot) DO UPDATE SET device_id = excluded.device_id, store_id = excluded.store_id,
                                             private_key = excluded.private_key, enrolled_at = excluded.enrolled_at
            """;
        command.Parameters.AddWithValue("$d", enrolled.DeviceId.ToString());
        command.Parameters.AddWithValue("$s", enrolled.StoreId.ToString());
        command.Parameters.AddWithValue("$k", key.ExportPkcs8PrivateKey());
        command.Parameters.AddWithValue("$at", time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
        _cached = null;
        return enrolled.DeviceId;
    }

    /// <summary>A fresh proof for the token endpoint.</summary>
    public async Task<object> ProofAsync(CancellationToken ct = default)
    {
        var (device, _, pkcs8) = await LoadAsync(ct) ?? throw new InvalidOperationException("This Edge is not enrolled.");
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        var at = time.GetUtcNow();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return new { deviceId = device, at = at.ToUnixTimeSeconds(), nonce, signature = DeviceProof.Sign(key, device, at, nonce) };
    }

    private async Task<(Guid Device, Guid Store, byte[] Key)?> LoadAsync(CancellationToken ct)
    {
        if (_cached is not null) return _cached;
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT device_id, store_id, private_key FROM device_identity WHERE slot = 1";
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        _cached = (Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), (byte[])r[2]);
        return _cached;
    }

    private sealed record Enrolled(Guid DeviceId, Guid StoreId);
}

/// <summary>
/// Attaches the device's access token to every call through the gateway, renewing it by
/// proof of possession before it expires. The enrollment and token doors themselves go
/// out bare.
/// </summary>
internal sealed class DeviceTokenHandler(EdgeIdentity identity, IHttpClientFactory clients, TimeProvider time) : DelegatingHandler
{
    public const string AnonymousClient = "gateway-anonymous";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await identity.CurrentAsync(cancellationToken) is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancellationToken));
        }

        return await base.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// The OTLP exporter sends synchronously, and DelegatingHandler.Send goes straight to the
    /// inner handler: without this override every telemetry export left without a token and
    /// the gateway answered 401. It runs on the exporter's own background thread.
    /// </summary>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (identity.CurrentAsync(cancellationToken).GetAwaiter().GetResult() is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TokenAsync(cancellationToken).GetAwaiter().GetResult());
        }

        return base.Send(request, cancellationToken);
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && time.GetUtcNow() < _expires - TimeSpan.FromMinutes(2)) return _token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && time.GetUtcNow() < _expires - TimeSpan.FromMinutes(2)) return _token;
            using var response = await clients.CreateClient(AnonymousClient).PostAsJsonAsync("device/v1/token", await identity.ProofAsync(ct), ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                // Revoked, or a cloud that lost its registry: nothing to sync with until enrolled again.
                throw new HttpRequestException(
                    "The cloud does not know this device or has revoked it. Sales keep working and stay queued locally; " +
                    "enroll it again with --reenroll <token> (Admin > Dispositivos) - the local data is kept.",
                    null, response.StatusCode);
            }

            response.EnsureSuccessStatusCode();
            var issued = await response.Content.ReadFromJsonAsync<Issued>(ct) ?? throw new InvalidOperationException("Empty token answer.");
            (_token, _expires) = (issued.AccessToken, time.GetUtcNow().AddSeconds(issued.ExpiresIn));
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gate.Dispose();
        base.Dispose(disposing);
    }

    private sealed record Issued(string AccessToken, int ExpiresIn);
}
