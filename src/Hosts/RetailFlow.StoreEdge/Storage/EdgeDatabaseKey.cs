using System.Security.Cryptography;

namespace RetailFlow.StoreEdge.Storage;

/// <summary>
/// Where the SQLCipher key of the local database comes from (ADR-0027, ADR-0039). A key in
/// configuration wins: development, and a container that mounts it as a secret file
/// (<c>Edge__DatabaseKey</c> under <c>/run/secrets</c>). Otherwise the key lives in a file
/// next to the database, written on the first start: on Windows it is sealed with DPAPI
/// for the account the Edge runs as, so the file copied to another machine opens nothing;
/// elsewhere it is readable by the owner only.
/// </summary>
internal static class EdgeDatabaseKey
{
    // Not a secret: it only ties the sealed blob to this purpose, so another program using
    // DPAPI for the same account cannot be tricked into unsealing it for something else.
    private static readonly byte[] Purpose = "RetailFlow.StoreEdge/database-key/v1"u8.ToArray();

    public static string KeyPathFor(string databasePath, string? configuredKeyPath) =>
        string.IsNullOrWhiteSpace(configuredKeyPath) ? databasePath + ".key" : configuredKeyPath;

    public static string Resolve(string? configuredKey, string databasePath, string? configuredKeyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        if (!string.IsNullOrWhiteSpace(configuredKey)) return configuredKey;

        var keyPath = KeyPathFor(databasePath, configuredKeyPath);
        if (File.Exists(keyPath)) return Unseal(File.ReadAllBytes(keyPath));

        // A database without its key is one nobody can open again. Making a new key would
        // hide that until the first read failed; saying so now points at the backup.
        if (File.Exists(databasePath))
        {
            throw new InvalidOperationException(
                $"The local database '{databasePath}' exists but its key file '{keyPath}' does not. " +
                "Restore the key file from the store's backup, or re-enroll the Edge with an empty database.");
        }

        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Write(keyPath, Seal(key));
        return key;
    }

    private static byte[] Seal(string key)
    {
        var plain = System.Text.Encoding.UTF8.GetBytes(key);
        return OperatingSystem.IsWindows()
            ? ProtectedData.Protect(plain, Purpose, DataProtectionScope.CurrentUser)
            : plain;
    }

    private static string Unseal(byte[] stored)
    {
        var plain = OperatingSystem.IsWindows()
            ? ProtectedData.Unprotect(stored, Purpose, DataProtectionScope.CurrentUser)
            : stored;
        return System.Text.Encoding.UTF8.GetString(plain).Trim();
    }

    private static void Write(string path, byte[] content)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(path, content);
            return;
        }

        // Owner read/write only, from the moment the file exists.
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        stream.Write(content);
    }
}
