using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Npgsql;
using RetailFlow.Api.Devices;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Operators;

/// <summary>A person who may work a till (ADR-0038), as Keycloak knows them.</summary>
public sealed record OperatorRecord(Guid Id, string Username, string Name, string? Matricula, IReadOnlyList<string> Roles);

/// <summary>Who may operate a till: the realm's members of the operator and manager roles.</summary>
public interface IOperatorSource
{
    Task<IReadOnlyList<OperatorRecord>> ListAsync(CancellationToken cancellationToken = default);
}

public sealed class OperatorDirectorySettings
{
    /// <summary>Keycloak realm URL, the same as the token authority (<c>.../realms/retailflow</c>).</summary>
    public string Authority { get; init; } = string.Empty;

    /// <summary>A confidential client whose service account has realm-management <c>view-users</c>.</summary>
    public string DirectoryClientId { get; init; } = "retailflow-directory";

    public string DirectoryClientSecret { get; init; } = string.Empty;

    internal Uri TokenUrl => new($"{Authority.TrimEnd('/')}/protocol/openid-connect/token");

    internal Uri AdminRealm => new(Authority.TrimEnd('/').Replace("/realms/", "/admin/realms/", StringComparison.Ordinal) + "/");
}

/// <summary>
/// Reads the operators from Keycloak's admin API with a service account that can only view
/// users. Roles <c>operator</c> and <c>manager</c>; the matrícula is the user attribute
/// <c>matricula</c>. Disabled users are left out.
/// </summary>
internal sealed class KeycloakOperatorSource(IHttpClientFactory clients, OperatorDirectorySettings settings, TimeProvider time) : IOperatorSource, IDisposable
{
    public const string HttpClientName = "keycloak-directory";
    public static readonly string[] TillRoles = ["operator", "manager"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public async Task<IReadOnlyList<OperatorRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        var http = clients.CreateClient(HttpClientName);
        var token = await TokenAsync(http, cancellationToken);
        var people = new Dictionary<Guid, (KeycloakUser User, List<string> Roles)>();

        foreach (var role in TillRoles)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.AdminRealm, $"roles/{role}/users?first=0&max=2000&briefRepresentation=false"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) continue; // the realm does not have this role yet
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                _token = null; // roles granted after the token was issued only show up in a new one
            }

            response.EnsureSuccessStatusCode();

            foreach (var user in await response.Content.ReadFromJsonAsync<List<KeycloakUser>>(cancellationToken) ?? [])
            {
                if (!user.Enabled) continue;
                if (!people.TryGetValue(user.Id, out var entry)) people[user.Id] = entry = (user, []);
                entry.Roles.Add(role);
            }
        }

        return [.. people.Values.Select(p => new OperatorRecord(
            p.User.Id,
            p.User.Username,
            string.Join(' ', new[] { p.User.FirstName, p.User.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } name ? name : p.User.Username,
            p.User.Attributes?.GetValueOrDefault("matricula")?.FirstOrDefault()?.Trim() is { Length: > 0 } m ? m : null,
            p.Roles))
            .OrderBy(o => o.Name, StringComparer.CurrentCulture)];
    }

    public void Dispose() => _gate.Dispose();

    private async Task<string> TokenAsync(HttpClient http, CancellationToken ct)
    {
        if (_token is not null && time.GetUtcNow() < _expires) return _token;
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && time.GetUtcNow() < _expires) return _token;
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.DirectoryClientId,
                ["client_secret"] = settings.DirectoryClientSecret,
            });
            using var response = await http.PostAsync(settings.TokenUrl, form, ct);
            response.EnsureSuccessStatusCode();
            var issued = (await response.Content.ReadFromJsonAsync<TokenResponse>(ct))!;
            (_token, _expires) = (issued.AccessToken, time.GetUtcNow().AddSeconds(Math.Max(issued.ExpiresIn - 30, 5)));
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record KeycloakUser(
        Guid Id, string Username, string? FirstName, string? LastName, bool Enabled, Dictionary<string, List<string>>? Attributes);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>The till PIN hashes (ADR-0038), one per person, under the tenant's row-level security.</summary>
internal sealed class OperatorPins(DeviceDataSource db)
{
    public const string Schema = """
        create schema if not exists shared;

        create table if not exists shared.operator_pins (
            tenant_id   uuid         not null,
            user_id     uuid         not null,  -- the Keycloak user (sub)
            pin_hash    text         not null,  -- pbkdf2-sha256$iterations$salt$hash; the PIN itself is never stored
            updated_at  timestamptz  not null default now(),
            updated_by  varchar(120) not null,
            primary key (tenant_id, user_id)
        );
        """;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyDictionary<Guid, (string Hash, DateTimeOffset UpdatedAt)>> AllAsync(TenantId tenant, CancellationToken ct = default)
    {
        var pins = new Dictionary<Guid, (string, DateTimeOffset)>();
        await using var command = db.For(tenant).CreateCommand("select user_id, pin_hash, updated_at from shared.operator_pins where tenant_id = $1");
        command.Parameters.AddWithValue(tenant.Value);
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) pins[r.GetGuid(0)] = (r.GetString(1), r.GetFieldValue<DateTimeOffset>(2));
        return pins;
    }

    public async Task SetAsync(TenantId tenant, Guid user, string hash, string by, CancellationToken ct = default)
    {
        await using var command = db.For(tenant).CreateCommand("""
            insert into shared.operator_pins (tenant_id, user_id, pin_hash, updated_by) values ($1, $2, $3, $4)
            on conflict (tenant_id, user_id) do update set pin_hash = excluded.pin_hash, updated_at = now(), updated_by = excluded.updated_by
            """);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(user);
        command.Parameters.AddWithValue(hash);
        command.Parameters.AddWithValue(by[..Math.Min(by.Length, 120)]);
        await command.ExecuteNonQueryAsync(ct);
    }
}
