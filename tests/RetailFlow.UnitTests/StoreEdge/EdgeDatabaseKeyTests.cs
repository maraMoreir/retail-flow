using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// ADR-0039: the store's database key is made once, kept sealed next to the database, and
/// never silently replaced.
/// </summary>
public sealed class EdgeDatabaseKeyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("rf-edge-key-").FullName;

    private string Database => Path.Combine(_folder, "edge.db");

    [Fact]
    public void AConfiguredKey_Wins_AndNoFileIsWritten()
    {
        Assert.Equal("dev-key", EdgeDatabaseKey.Resolve("dev-key", Database, null));

        Assert.False(File.Exists(Database + ".key"));
    }

    [Fact]
    public void OnTheFirstStart_AKeyIsMade_AndTheNextStartReadsTheSameOne()
    {
        var first = EdgeDatabaseKey.Resolve(null, Database, null);

        Assert.Equal(64, first.Length);
        Assert.Equal(first, EdgeDatabaseKey.Resolve(null, Database, null));
    }

    [Fact]
    public void TheKeyFile_DoesNotHoldTheKeyInTheClear_OnWindows()
    {
        var key = EdgeDatabaseKey.Resolve(null, Database, null);

        var stored = File.ReadAllText(Database + ".key");
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain(key, stored, StringComparison.OrdinalIgnoreCase);
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Database + ".key"));
    }

    [Fact]
    public void ADatabaseWithoutItsKey_IsRefused_InsteadOfGettingANewKey()
    {
        File.WriteAllText(Database, "an encrypted database");

        var refused = Assert.Throws<InvalidOperationException>(() => EdgeDatabaseKey.Resolve(null, Database, null));

        Assert.Contains("key file", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Database + ".key"));
    }

    [Fact]
    public void AConfiguredKeyPath_IsWhereTheKeyLives()
    {
        var path = Path.Combine(_folder, "secrets", "edge.key");

        var key = EdgeDatabaseKey.Resolve(null, Database, path);

        Assert.True(File.Exists(path));
        Assert.Equal(key, EdgeDatabaseKey.Resolve(null, Database, path));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
