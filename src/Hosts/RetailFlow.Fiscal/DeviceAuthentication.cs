using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace RetailFlow.Fiscal.Host;

/// <summary>
/// Who may call Fiscal over HTTP: a Store Edge, with the device token the Api issued against
/// a proof of possession (ADR-0026). The gateway already checks the token, but its policy
/// accepts any authenticated principal - a consumer's Keycloak login included - and it
/// cannot know that the device asking for numbers is the one named in the body. So Fiscal
/// validates the token itself and takes the device and the store from it, never from the
/// request: a number range is the right to issue fiscal documents.
/// </summary>
public static class DeviceAuthentication
{
    public const string Policy = "device";
    public const string Issuer = "retailflow-devices";
    public const string StoreClaim = "store_id";

    public static WebApplicationBuilder AddDeviceAuthentication(this WebApplicationBuilder builder)
    {
        var key = builder.Configuration["DeviceTokens:SigningKey"]
            ?? throw new InvalidOperationException("Missing required configuration: DeviceTokens:SigningKey.");

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer,
                    ValidAudience = Issuer,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                    ValidateLifetime = true,
                };
            });

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(Policy, policy => policy.RequireAuthenticatedUser().RequireClaim("typ", "device"));
        return builder;
    }

    public static Guid? DeviceOf(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub"), out var device) ? device : null;

    public static Guid? StoreOf(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(StoreClaim), out var store) ? store : null;
}
