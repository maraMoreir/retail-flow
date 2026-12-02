using Microsoft.Data.Sqlite;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.ChaosTests;

/// <summary>
/// ADR-0030: "banco travado (SQLITE_BUSY) - retry sem corromper". The till writes while the
/// sync worker, the end-of-day job and the retention job write too; one of them holding the
/// file for a moment must cost a wait, and one holding it too long must cost a clean
/// failure the till can retry - never a half-written sale.
/// </summary>
public sealed class LocalDatabaseChaosTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-chaos-db-{Guid.NewGuid():N}.db");
    private LocalDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new LocalDatabase(_file, "chaos-only-key", [new OutboxSchema()]);
        await _db.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" })
        {
            if (File.Exists(f)) File.Delete(f);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task AWriterHoldingTheFileForAMoment_CostsAWait_NotAFailure()
    {
        var holding = await HoldTheWriteLockAsync(TimeSpan.FromSeconds(1));

        await new LocalOutbox(_db).EnqueueAsync(Message());

        await holding;
        Assert.Equal(1, await new LocalOutbox(_db).PendingCountAsync());
        Assert.Equal("ok", await IntegrityAsync());
    }

    [Fact]
    public async Task AWriterHoldingItTooLong_FailsTheWholeUnit_AndTheRetrySucceeds()
    {
        var holding = await HoldTheWriteLockAsync(TimeSpan.FromSeconds(LocalDatabase.BusyTimeoutSeconds + 3)); // well past the busy limit
        var outbox = new LocalOutbox(_db);

        // A sale and its message: two writes that must land together or not at all.
        var busy = await Assert.ThrowsAsync<SqliteException>(() => WriteTogetherAsync(outbox));
        Assert.Equal(5, busy.SqliteErrorCode); // SQLITE_BUSY - a clean refusal, said as such

        await holding;
        Assert.Equal(0, await outbox.PendingCountAsync()); // nothing half-written

        await WriteTogetherAsync(outbox);
        Assert.Equal(2, await outbox.PendingCountAsync());
        Assert.Equal("ok", await IntegrityAsync());
    }

    private async Task WriteTogetherAsync(LocalOutbox outbox)
    {
        await using var connection = await _db.OpenAsync();
        await using var tx = connection.BeginTransaction();
        await outbox.EnqueueAsync(Message(), tx);
        await outbox.EnqueueAsync(Message(), tx);
        await tx.CommitAsync();
    }

    /// <summary>Takes the write lock on another connection and returns once it is held; the returned task ends when it is released.</summary>
    private async Task<Task> HoldTheWriteLockAsync(TimeSpan forHowLong)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = Task.Run(async () =>
        {
            await using var connection = await _db.OpenAsync();
            await using (var begin = connection.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE";
                await begin.ExecuteNonQueryAsync();
            }

            held.SetResult();
            await Task.Delay(forHowLong);
            await using var commit = connection.CreateCommand();
            commit.CommandText = "COMMIT";
            await commit.ExecuteNonQueryAsync();
        });

        await Task.WhenAny(held.Task, released);
        if (!held.Task.IsCompleted) await released; // the lock could not even be taken: let that exception be the failure
        return released;
    }

    private async Task<string> IntegrityAsync()
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static OutboxMessage Message() => new()
    {
        Tenant = TenantId.From(Guid.CreateVersion7()),
        OccurredAt = DateTimeOffset.UtcNow,
        AggregateId = Guid.CreateVersion7(),
        Type = "sale.completed.v1",
        Payload = "{}",
    };
}
