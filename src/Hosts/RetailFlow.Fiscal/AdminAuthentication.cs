using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace RetailFlow.Fiscal.Host;

/// <summary>
/// Who may fix documents by hand: a person or service account with the Keycloak realm role
/// <c>admin</c>. The gateway checks it too (route <c>fiscal-admin</c>), but Fiscal validates
/// the token itself - as it does the device token - because cancelling a fiscal document
/// is signed with the store's own certificate and cannot be undone.
/// </summary>
public static class AdminAuthentication
{
    public const string Scheme = "keycloak";
    public const string Policy = "fiscal-admin";

    public static WebApplicationBuilder AddAdminAuthentication(this WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication().AddJwtBearer(Scheme, options =>
        {
            options.Authority = builder.Configuration["Keycloak:Authority"];
            options.Audience = builder.Configuration["Keycloak:Audience"];
            options.MapInboundClaims = false;
            // Keycloak in dev serves its realm over plain HTTP; never in a real environment.
            // HTTPS to the issuer, except in development and where it sits on a private network
            // with the hosts (staging, ADR-0039: Keycloak:RequireHttpsMetadata=false).
            options.RequireHttpsMetadata = builder.Configuration.GetValue("Keycloak:RequireHttpsMetadata", !builder.Environment.IsDevelopment());
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
            };
        });

        builder.Services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context => HasRealmRole(context.User, "admin")));
        return builder;
    }

    /// <summary>Who to record as having done it: the person's login, else the service account's client.</summary>
    public static string Who(ClaimsPrincipal user) =>
        user.FindFirstValue("preferred_username") ?? user.FindFirstValue("azp") ?? user.FindFirstValue("sub") ?? "unknown";

    public static bool HasRealmRole(ClaimsPrincipal user, string role)
    {
        ArgumentNullException.ThrowIfNull(user);
        foreach (var claim in user.FindAll("realm_access"))
        {
            try
            {
                using var json = JsonDocument.Parse(claim.Value);
                if (json.RootElement.TryGetProperty("roles", out var roles)
                    && roles.EnumerateArray().Any(r => r.GetString() == role)) return true;
            }
            catch (JsonException)
            {
                // a malformed claim grants nothing
            }
        }

        return false;
    }
}
