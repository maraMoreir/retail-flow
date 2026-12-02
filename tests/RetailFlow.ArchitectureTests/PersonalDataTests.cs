using System.Text.RegularExpressions;

namespace RetailFlow.ArchitectureTests;

/// <summary>
/// ADR-0027: "CPF nunca em log, em rótulo de métrica, em URL ou em query string" - and
/// "fácil de violar sem perceber; precisa de verificação automatizada". Read from source,
/// because a structured-log placeholder or a route template is text before it is anything
/// else, and a review that has to remember this rule will one day not remember it.
/// </summary>
public partial class PersonalDataTests
{
    [Fact]
    public void NoLogMessage_HasAPlaceholderForADocument()
    {
        var offenders = SourceLines()
            .Where(l => LogTemplate().IsMatch(l.Text) && DocumentPlaceholder().IsMatch(l.Text))
            .Select(l => $"{l.File}:{l.Line}")
            .ToList();

        Assert.True(offenders.Count == 0, "A CPF placeholder in a log message: " + string.Join(", ", offenders));
    }

    [Fact]
    public void NoRoute_CarriesADocument()
    {
        var offenders = SourceLines()
            .Where(l => DocumentRoute().IsMatch(l.Text))
            .Select(l => $"{l.File}:{l.Line}")
            .ToList();

        Assert.True(offenders.Count == 0, "A CPF in a route or query string - send it in a POST body: " + string.Join(", ", offenders));
    }

    [GeneratedRegex(@"LoggerMessage|\.Log(Trace|Debug|Information|Warning|Error|Critical)\(|Log\.(Verbose|Debug|Information|Warning|Error|Fatal)\(")]
    private static partial Regex LogTemplate();

    [GeneratedRegex(@"\{@?(cpf|document|consumer|taxid)\w*\}", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentPlaceholder();

    [GeneratedRegex(@"Map(Get|Post|Put|Patch|Delete|Group)\(\s*""[^""]*(\{(cpf|document)\w*[:}]|[?&](cpf|document)=)", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentRoute();

    private static IEnumerable<(string File, int Line, string Text)> SourceLines()
    {
        var src = Path.Combine(RepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal)) continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++) yield return (relative, i + 1, lines[i]);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RetailFlow.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("RetailFlow.slnx not found.");
    }
}
