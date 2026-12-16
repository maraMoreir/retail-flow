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

    private static string[] ProductionCompose() =>
        File.ReadAllLines(Path.Combine(RepoRoot, "deploy", "production", "compose.yaml"));

    /// <summary>Each service's lines, by the two-space indentation under <c>services:</c>.</summary>
    private static Dictionary<string, List<string>> Services(string[] compose)
    {
        var services = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        var inServices = false;
        foreach (var line in compose)
        {
            if (!line.StartsWith(' ') && line.Length > 0 && !line.StartsWith('#')) inServices = line == "services:";
            if (!inServices) continue;
            var service = System.Text.RegularExpressions.Regex.Match(line, "^  ([a-z][a-z0-9-]*):\\s*$");
            if (service.Success) services[service.Groups[1].Value] = current = [];
            else current?.Add(line);
        }

        return services;
    }

    [Fact]
    public void InProduction_OnlyCaddy_ListensOnTheInternet()
    {
        foreach (var (service, lines) in Services(ProductionCompose()))
        {
            var published = lines.Select(l => System.Text.RegularExpressions.Regex.Match(l, "^\\s+- \"(.+)\"$"))
                .Where(m => m.Success && m.Groups[1].Value.Contains(':', StringComparison.Ordinal)).Select(m => m.Groups[1].Value);
            if (service == "caddy") continue;
            Assert.All(published, port => Assert.StartsWith("127.0.0.1:", port, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void InProduction_TheAdminAsksForALogin_AndNoHostLogsToSeq()
    {
        var text = string.Join('\n', ProductionCompose());
        Assert.Contains("Admin__Login__Enabled: \"true\"", text, StringComparison.Ordinal);
        Assert.Contains("Seq__ServerUrl: \"\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("datalust/seq", text, StringComparison.Ordinal);
        Assert.Contains("realm-production.json", text, StringComparison.Ordinal);
        Assert.DoesNotContain("realm-export.json:/", text.Replace("realm-production.json:/opt/keycloak/data/import/realm-export.json", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void EverySecretFileTheProductionComposeMounts_IsOneSecretsShChecks()
    {
        var files = ProductionCompose()
            .Select(l => System.Text.RegularExpressions.Regex.Match(l, "SECRETS_DIR[^}]*}/([A-Za-z0-9_]+)\""))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).ToArray();
        var script = File.ReadAllText(Path.Combine(RepoRoot, "deploy", "production", "secrets.sh"));
        var checkedNames = System.Text.RegularExpressions.Regex.Match(script, "for name in (.+?); do", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Groups[1].Value.Split([' ', '\\', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.Contains(file, checkedNames));
    }

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RetailFlow.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("RetailFlow.slnx not found above " + AppContext.BaseDirectory);
    }
}
