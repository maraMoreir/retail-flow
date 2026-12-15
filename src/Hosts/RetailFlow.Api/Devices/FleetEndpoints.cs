using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Api.Tenancy;
using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Devices;

internal sealed record EnrollRequest(string Token, string PublicKey, bool Pilot = false);

internal sealed record TokenRequest(Guid DeviceId, long At, string Nonce, string Signature);

internal sealed record CertificateReport(string Thumbprint, DateTimeOffset NotAfter);

internal sealed record CheckInRequest(
    string Version, int Contract, string UpdateStatus, CertificateReport? Certificate, RetailFlow.Api.Stores.EdgeHealthReport? Health = null,
    IReadOnlyList<OwedReversalReport>? OwedReversals = null);

/// <summary>
/// <see cref="StopReversals"/>: card charges the store reported as owed that the back office has
/// already given back another way - the store stops retrying them (ADR-0016).
/// </summary>
internal sealed record CheckInResponse(Release? Target, string? CertificateStage, IReadOnlyList<string>? StopReversals = null);

/// <summary>
/// The device's access token: short-lived, issued only against a proof of possession of
/// the device's private key, never a long-lived shared secret (ADR-0026). It carries the
/// store the device is installed in, which is what every write is scoped to.
/// </summary>
internal sealed class DeviceTokens(IConfiguration configuration, TimeProvider time)
{
    public const string Scheme = "Device";
    public const string Issuer = "retailflow-devices";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public SymmetricSecurityKey Key { get; } = new(Encoding.UTF8.GetBytes(
        configuration["DeviceTokens:SigningKey"] ?? throw new InvalidOperationException("Missing required configuration: DeviceTokens:SigningKey.")));

    public string Issue(Guid deviceId, Guid storeId, Guid tenantId) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Issuer,
        Audience = Issuer,
        Subject = new ClaimsIdentity([new Claim("sub", deviceId.ToString()), new Claim(RequestContext.StoreClaim, storeId.ToString()), new Claim("tenant", tenantId.ToString()), new Claim("typ", "device")]),
        IssuedAt = time.GetUtcNow().UtcDateTime,
        NotBefore = time.GetUtcNow().UtcDateTime,
        Expires = (time.GetUtcNow() + Lifetime).UtcDateTime,
        SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
    });
}

internal static class FleetEndpoints
{
    public static IEndpointRouteBuilder MapFleetEndpoints(this IEndpointRouteBuilder app)
    {
        // --- the device's own doors: no token yet, so they are anonymous; the enrollment
        // token or the proof of possession is the credential ------------------------------
        var device = app.MapGroup("/device/v1");

        device.MapPost("/enroll", async (EnrollRequest body, DeviceRegistry registry, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.PublicKey)) return Results.Problem(statusCode: 400, title: "devices.public_key_required");
            var enrolled = await registry.EnrollAsync(body.Token, body.PublicKey.Trim(), body.Pilot, ct);
            return enrolled is { } e
                ? Results.Created($"/device/v1/devices/{e.Device}", new { deviceId = e.Device, storeId = e.Store })
                : Results.Problem(statusCode: 401, title: "devices.token_invalid", detail: "Unknown, already used or expired enrollment token.");
        }).AllowAnonymous();

        device.MapPost("/token", async (TokenRequest body, DeviceRegistry registry, DeviceTokens tokens, TimeProvider time, CancellationToken ct) =>
        {
            var found = await registry.GetAsync(body.DeviceId, ct);
            if (found is not { } d || d.Device.Status != DeviceManagement.DeviceStatus.Active)
            {
                return Results.Problem(statusCode: 403, title: "devices.not_active"); // revoked: the next attempt is refused
            }

            var at = DateTimeOffset.FromUnixTimeSeconds(body.At);
            if (!DeviceProof.Verify(d.Device.PublicKey, body.DeviceId, at, body.Nonce, body.Signature, time.GetUtcNow())
                || !await registry.UseNonceAsync(body.DeviceId, body.Nonce, ct))
            {
                return Results.Problem(statusCode: 401, title: "devices.proof_invalid");
            }

            return Results.Ok(new { accessToken = tokens.Issue(body.DeviceId, d.Device.Store.Value, d.Tenant), expiresIn = (int)DeviceTokens.Lifetime.TotalSeconds });
        }).AllowAnonymous();

        // --- the Edge reports in (device token, contract-checked under /edge) ------------
        app.MapPost("/edge/v1/check-in", async (
            CheckInRequest body, HttpContext http, DeviceRegistry registry, RetailFlow.Api.Stores.NetworkHealth network, OwedReversals reversals,
            TimeProvider time, CancellationToken ct) =>
        {
            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var id) || await registry.GetAsync(id, ct) is not { } d)
            {
                return Results.Problem(statusCode: 403, title: "devices.unknown");
            }

            var origin = http.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim() ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var checkedIn = d.Device.CheckIn(body.Version, body.Contract, Enum.Parse<UpdateStatus>(body.UpdateStatus, ignoreCase: true), origin, time.GetUtcNow());
            if (checkedIn.IsFailure) return Results.Problem(statusCode: 403, title: checkedIn.Error.Code);

            await registry.SaveAsync(d.Device, ct);
            if (checkedIn.Value.CloneSuspected) await registry.AlertAsync(id, "clone_suspected", $"second origin {origin} within {DeviceManagement.Device.CloneWindow.TotalMinutes:0} min", ct);
            if (checkedIn.Value.WasSilent) await registry.AlertAsync(id, "was_silent", "back after a long silence", ct);

            if (body.Health is { } health) await network.ReportAsync(id, health, time.GetUtcNow(), ct);

            // Only an Edge that sends the list says what it owes; an older one says nothing, and
            // nothing it owed is taken as refunded.
            IReadOnlyList<string>? stop = null;
            if (body.OwedReversals is { } owed)
            {
                stop = await reversals.ReportAsync(TenantId.From(d.Tenant), id, d.Device.Store.Value, owed, time.GetUtcNow(), ct);
            }

            string? stage = null;
            if (body.Certificate is { } c)
            {
                await registry.ReportCertificateAsync(id, c.Thumbprint, c.NotAfter, ct);
                stage = CertificateLifecycle.Assess(c.NotAfter, time.GetUtcNow()).ToString();
            }

            var target = await registry.TargetForAsync(d.Device.Ring, ct);
            return Results.Ok(new CheckInResponse(target is not null && target.Version != body.Version ? target : null, stage, stop is { Count: > 0 } ? stop : null));
        }).RequireAuthorization();

        // --- operations (Admin through the gateway) ----------------------------------------
        var admin = app.MapGroup("/admin/v1").RequireAuthorization("AdminOnly");

        admin.MapPost("/stores/{storeId:guid}/enrollment-tokens", async (Guid storeId, DeviceRegistry registry, RequestContext context, TimeProvider time, CancellationToken ct) =>
        {
            var token = EnrollmentToken.Issue(StoreId.From(storeId), time.GetUtcNow());
            await registry.SaveTokenAsync(context.Tenant, token, ct);
            return Results.Ok(new { token = token.Value, expiresAt = token.ExpiresAt }); // shown once; only its hash is stored
        });

        admin.MapPost("/devices/{id:guid}/revoke", async (Guid id, DeviceRegistry registry, TimeProvider time, CancellationToken ct) =>
        {
            if (await registry.GetAsync(id, ct) is not { } d) return Results.NotFound();
            var revoked = d.Device.Revoke(time.GetUtcNow());
            if (revoked.IsFailure) return Results.Problem(statusCode: 409, title: revoked.Error.Code);
            await registry.SaveAsync(d.Device, ct);
            return Results.NoContent();
        });

        admin.MapGet("/devices", (DeviceRegistry registry, RequestContext context, CancellationToken ct) => registry.InventoryAsync(context.Tenant.Value, ct));

        admin.MapPost("/rollouts", async (Release release, DeviceRegistry registry, CancellationToken ct) =>
        {
            // JSON binding leaves a missing field null whatever the record says.
            if (string.IsNullOrWhiteSpace(release.Version) || release.PackageUrl is not { IsAbsoluteUri: true }
                || string.IsNullOrWhiteSpace(release.Sha256) || string.IsNullOrWhiteSpace(release.Signature))
            {
                return Results.Problem(statusCode: 400, title: "rollout.invalid", detail: "version, an absolute packageUrl, sha256 and signature are required.");
            }

            await registry.StartRolloutAsync(release, ct);
            return Results.Created($"/admin/v1/rollouts/{release.Version}", release);
        });

        admin.MapPost("/rollouts/{version}/promote", async (string version, DeviceRegistry registry, TimeProvider time, CancellationToken ct) =>
        {
            if (await registry.RolloutAsync(version, ct) is not { } rollout) return Results.NotFound();
            var (promote, why) = RolloutPolicy.CanPromote(rollout, await registry.HealthAsync(rollout, ct), time.GetUtcNow());
            if (!promote) return Results.Problem(statusCode: 409, title: "rollout.not_promotable", detail: why);
            await registry.PromoteAsync(version, rollout.Ring + 1, ct);
            return Results.Ok(new { version, ring = (rollout.Ring + 1).ToString() });
        });

        return app;
    }
}
