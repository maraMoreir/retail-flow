using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Fleet;

/// <summary>How the staged build proves it works before it is activated.</summary>
internal interface IStagedHealthCheck
{
    Task<bool> PassesAsync(string stagedFolder, CancellationToken cancellationToken);
}

/// <summary>Runs the staged build with --health-check: it opens the database and signs a test NFC-e, exit 0 or nothing.</summary>
internal sealed class ProcessHealthCheck : IStagedHealthCheck
{
    public async Task<bool> PassesAsync(string stagedFolder, CancellationToken cancellationToken)
    {
        var exe = Path.Combine(stagedFolder, OperatingSystem.IsWindows() ? "RetailFlow.StoreEdge.exe" : "RetailFlow.StoreEdge");
        if (!File.Exists(exe)) return false;
        using var process = Process.Start(new ProcessStartInfo(exe, "--health-check") { UseShellExecute = false, CreateNoWindow = true })!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return false;
        }
    }
}

/// <summary>
/// The Edge's side of ADR-0025, in the order the ADR draws it: verify the signature
/// against the pinned publisher key before anything else; download; check the checksum
/// of the bytes actually received; snapshot the database; unpack into staging next to -
/// never over - the running install; run the staged build's health check; then activate
/// (point the service at the new folder) or roll back, keeping the snapshot either way.
/// The Edge never picks a version: it applies the one the cloud assigned to its ring.
/// </summary>
internal sealed class UpdateAgent(
    LocalDatabase database, IHttpClientFactory clients, IStagedHealthCheck healthCheck, UpdateSettings settings, TimeProvider time)
{
    public UpdateStatus Status { get; private set; } = UpdateStatus.Idle;

    public async Task<UpdateStatus> ApplyAsync(Release release, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!ReleaseSignature.Verify(settings.PublisherPublicKey, release))
        {
            return await RecordAsync(release, UpdateStatus.Failed, "signature does not match the pinned publisher key", null, ct);
        }

        Status = UpdateStatus.Downloading;
        Directory.CreateDirectory(settings.Root);
        var package = Path.Combine(settings.Root, $"{release.Version}.zip");
        using (var response = await clients.CreateClient(CloudPackages).GetAsync(release.PackageUrl, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var file = File.Create(package);
            await response.Content.CopyToAsync(file, ct);
        }

        string received;
        await using (var downloaded = File.OpenRead(package))
        {
            received = ReleaseSignature.Sha256Of(downloaded);
        }

        if (!string.Equals(received, release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(package);
            return await RecordAsync(release, UpdateStatus.Failed, "checksum of the downloaded package does not match", null, ct);
        }

        var snapshot = await SnapshotAsync(release.Version, ct);
        var staged = Path.Combine(settings.Root, "staged", release.Version);
        if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
        ZipFile.ExtractToDirectory(package, staged);

        if (!await healthCheck.PassesAsync(staged, ct))
        {
            Directory.Delete(staged, recursive: true);
            return await RecordAsync(release, UpdateStatus.RolledBack, "staged build failed its health check; staying on the current version", snapshot, ct);
        }

        // Activation is a pointer the service wrapper reads on restart: the running
        // install is never touched, so a failure up to here changes nothing.
        await File.WriteAllTextAsync(Path.Combine(settings.Root, "current"), staged, ct);
        return await RecordAsync(release, UpdateStatus.Staged, "activated on next restart", snapshot, ct);
    }

    /// <summary>A copy of the encrypted database, through SQLite's backup API, with the same key.</summary>
    private async Task<string> SnapshotAsync(string version, CancellationToken ct)
    {
        var folder = Directory.CreateDirectory(Path.Combine(settings.Root, "snapshots")).FullName;
        var path = Path.Combine(folder, $"before-{version}-{time.GetUtcNow():yyyyMMddHHmmss}.db");
        await using var source = await database.OpenAsync(ct);
        await using var target = new SqliteConnection(database.ConnectionStringFor(path));
        await target.OpenAsync(ct);
        source.BackupDatabase(target);
        return path;
    }

    private async Task<UpdateStatus> RecordAsync(Release release, UpdateStatus status, string detail, string? snapshot, CancellationToken ct)
    {
        Status = status;
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO device_updates (version, status, detail, snapshot, at) VALUES ($v, $s, $d, $snap, $at)
            ON CONFLICT (version) DO UPDATE SET status = $s, detail = $d, snapshot = coalesce($snap, snapshot), at = $at
            """;
        command.Parameters.AddWithValue("$v", release.Version);
        command.Parameters.AddWithValue("$s", status.ToString());
        command.Parameters.AddWithValue("$d", detail);
        command.Parameters.AddWithValue("$snap", (object?)snapshot ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
        return status;
    }

    public const string CloudPackages = "packages";
}

internal sealed class UpdateSettings
{
    /// <summary>The publisher's release key (SPKI, base64), pinned at install - never fetched.</summary>
    public string PublisherPublicKey { get; init; } = string.Empty;

    public string Root { get; init; } = "updates";
}
