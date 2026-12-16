using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace RetailFlow.Admin;

/// <summary>
/// Who may open the back office (section "Admin:Login"). The Admin talks to the gateway under
/// its own service account, so without a login of its own anyone who reached it would operate
/// the network with that account. Every page asks for a Keycloak login with the realm's
/// <c>admin</c> role.
/// </summary>
public sealed class AdminLoginSettings
{
    public const string SectionName = "Admin:Login";

    /// <summary>
    /// On by default. Off only where the Admin is unreachable from outside - a test host, or a
    /// machine where it listens on localhost behind an SSH tunnel - and never in production.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>The realm as the browser reaches it - the issuer of the tokens.</summary>
    public Uri Authority { get; init; } = new("http://localhost:8080/realms/retailflow");

    /// <summary>Where the Admin itself reads the realm's metadata, when that is a private address (the compose network).</summary>
    public Uri? MetadataAddress { get; init; }

    public string ClientId { get; init; } = "retailflow-admin-web";

    /// <summary>Development value only; a real deployment injects it from the secret store.</summary>
    public string ClientSecret { get; init; } = "retailflow-admin-web-dev-secret";

    public bool RequireHttpsMetadata { get; init; }

    /// <summary>Where the cookie keys live, so a restart does not sign everybody out. Empty: in memory.</summary>
    public string? KeysPath { get; init; }
}

internal static class AdminLogin
{
    public const string AdminRole = "admin";

    public static AdminLoginSettings AddAdminLogin(this WebApplicationBuilder builder)
    {
        var settings = builder.Configuration.GetSection(AdminLoginSettings.SectionName).Get<AdminLoginSettings>() ?? new AdminLoginSettings();
        builder.Services.AddSingleton(settings);
        if (!string.IsNullOrWhiteSpace(settings.KeysPath))
        {
            builder.Services.AddDataProtection().SetApplicationName("RetailFlow.Admin").PersistKeysToFileSystem(new DirectoryInfo(settings.KeysPath));
        }

        if (!settings.Enabled)
        {
            builder.Services.AddAuthentication(); // no scheme: everyone is anonymous, and no page asks
            builder.Services.AddAuthorization();
            builder.Services.AddCascadingAuthenticationState();
            return settings;
        }

        builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(options =>
            {
                options.Cookie.Name = "retailflow.admin";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromHours(8); // a working day; then Keycloak again
                options.SlidingExpiration = false;
                options.AccessDeniedPath = "/sem-acesso";
            })
            .AddOpenIdConnect(options =>
            {
                options.Authority = settings.Authority.ToString();
                if (settings.MetadataAddress is { } metadata) options.MetadataAddress = metadata.ToString();
                options.RequireHttpsMetadata = settings.RequireHttpsMetadata;
                options.ClientId = settings.ClientId;
                options.ClientSecret = settings.ClientSecret;
                options.ResponseType = "code";
                options.UsePkce = true;
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                options.MapInboundClaims = false;
                options.SaveTokens = false; // the Admin never calls anything with the person's token
                options.GetClaimsFromUserInfoEndpoint = false;
                options.TokenValidationParameters.NameClaimType = "name";
                options.TokenValidationParameters.RoleClaimType = ClaimTypes.Role;
                options.Events = new OpenIdConnectEvents
                {
                    // Keycloak puts the realm roles in the access token (realm_access.roles), not in the ID token.
                    OnTokenValidated = context =>
                    {
                        if (context.Principal?.Identity is ClaimsIdentity identity && context.TokenEndpointResponse?.AccessToken is { } access)
                        {
                            foreach (var role in RealmRoles(access)) identity.AddClaim(new Claim(ClaimTypes.Role, role));
                        }

                        // Only the ID token is kept: Keycloak's logout asks for it as id_token_hint.
                        if (context.TokenEndpointResponse?.IdToken is { } id && context.Properties is { } properties)
                        {
                            properties.StoreTokens([new AuthenticationToken { Name = "id_token", Value = id }]);
                        }

                        return Task.CompletedTask;
                    },
                };
            });

        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireRole(AdminRole).Build());
        builder.Services.AddCascadingAuthenticationState();
        return settings;
    }

    public static void MapAdminLogin(this WebApplication app, AdminLoginSettings settings)
    {
        app.MapGet("/sair", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (settings.Enabled)
            {
                await http.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties { RedirectUri = "/" });
            }
            else
            {
                http.Response.Redirect("/");
            }
        }).AllowAnonymous();

        app.MapGet("/sem-acesso", () => Results.Content(
            """
            <!doctype html><html lang="pt-BR"><meta charset="utf-8"><title>Sem acesso · RetailFlow Admin</title>
            <body style="font-family:system-ui;margin:3rem"><h1>Sem acesso</h1>
            <p>Sua conta entrou, mas não tem o papel <strong>admin</strong> no Keycloak. Peça a quem administra os acessos.</p>
            <p><a href="/sair">Sair e entrar com outra conta</a></p></body></html>
            """, "text/html; charset=utf-8")).AllowAnonymous();
    }

    /// <summary>The realm roles in a Keycloak access token; nothing for a token that does not parse.</summary>
    internal static IReadOnlyList<string> RealmRoles(string accessToken)
    {
        try
        {
            var token = new JsonWebToken(accessToken);
            if (!token.TryGetPayloadValue<JsonElement>("realm_access", out var access)) return [];
            return access.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array
                ? [.. roles.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)]
                : [];
        }
        catch (ArgumentException)
        {
            return [];
        }
    }
}
