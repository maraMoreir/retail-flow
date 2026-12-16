using System.Text.Json.Nodes;

namespace RetailFlow.ArchitectureTests;

/// <summary>
/// ADR-0040: what production must never inherit from development. The production realm is
/// the development realm without the demo people; nobody with a known password reaches it.
/// </summary>
public sealed class ProductionDeploymentTests
{
    private static JsonObject Realm(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot, "docker", "keycloak", file)))!.AsObject();

    [Fact]
    public void TheProductionRealm_HasNoOneWithAPassword_AndRequiresHttpsOutsideThePrivateNetwork()
    {
        var production = Realm("realm-production.json");

        Assert.Equal("external", (string?)production["sslRequired"]);
        foreach (var user in production["users"]!.AsArray())
        {
            Assert.Null(user!["credentials"]);
            Assert.NotNull(user["serviceAccountClientId"]); // only the clients' own accounts
        }
    }

    [Fact]
    public void TheProductionRealm_IsTheDevelopmentRealm_WithoutTheDemoPeople()
    {
        var development = Realm("realm-export.json");
        var production = Realm("realm-production.json");

        // Regenerate with: node deploy/production/realm.js
        development["sslRequired"] = "external";
        var serviceAccounts = development["users"]!.AsArray().Where(u => u!["serviceAccountClientId"] is not null).Select(u => u!.DeepClone()).ToArray();
        development["users"] = new JsonArray(serviceAccounts);
        Assert.True(JsonNode.DeepEquals(development, production), "realm-production.json is out of date: run node deploy/production/realm.js");
    }

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RetailFlow.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("RetailFlow.slnx not found above " + AppContext.BaseDirectory);
    }
}
