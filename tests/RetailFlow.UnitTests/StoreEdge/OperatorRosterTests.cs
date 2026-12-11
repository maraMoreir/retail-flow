using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// ADR-0038 at the store: the roster the cloud sent, checked without internet - matrícula and
/// PIN, the manager's role where a step needs it, and a lock after five wrong PINs.
/// </summary>
public sealed class OperatorRosterTests : IAsyncLifetime
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bia = Guid.NewGuid();

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-ops-{Guid.NewGuid():N}.db");
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(-3)));
    private RetailFlow.StoreEdge.Storage.LocalDatabase _db = null!;
    private OperatorRoster _roster = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();
        _roster = new OperatorRoster(_db, _clock);
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private Task ReceiveRosterAsync() => _roster.ReplaceAsync(
    [
        new RosterEntry(Ana, "1001", "Ana Lima", ["operator"], OperatorPin.Hash("2580")),
        new RosterEntry(Bia, "9001", "Bia Reis", ["operator", "manager"], OperatorPin.Hash("73195")),
    ]);

    [Fact]
    public async Task BeforeTheFirstRoster_TheTillGoesOnByMatriculaAlone_AndAfterItThereIsNoWayBack()
    {
        Assert.Equal(OperatorCheck.NoRoster, (await _roster.VerifyAsync("1001", null)).Check);
        await _roster.ReplaceAsync([]); // a network that set no PIN yet
        Assert.Equal(OperatorCheck.NoRoster, (await _roster.VerifyAsync("1001", null)).Check);

        await ReceiveRosterAsync();
        await _roster.ReplaceAsync([]);

        Assert.Equal(OperatorCheck.Invalid, (await _roster.VerifyAsync("1001", "2580")).Check);
    }

    [Fact]
    public async Task MatriculaAndPin_AreChecked_AndAManagerStepNeedsTheRole()
    {
        await ReceiveRosterAsync();

        var ana = await _roster.VerifyAsync("1001", "2580");
        Assert.Equal((OperatorCheck.Ok, Ana, "Ana Lima"), (ana.Check, ana.Operator!.Id, ana.Operator.Name));
        Assert.Equal(OperatorCheck.Invalid, (await _roster.VerifyAsync("1001", "0000")).Check);
        Assert.Equal(OperatorCheck.Invalid, (await _roster.VerifyAsync("5555", "2580")).Check);
        Assert.Equal(OperatorCheck.NotAllowed, (await _roster.VerifyAsync(Ana, "2580", "manager")).Check);
        Assert.Equal(OperatorCheck.Ok, (await _roster.VerifyAsync(Bia, "73195", "manager")).Check);
    }

    [Fact]
    public async Task FiveWrongPins_LockTheMatricula_ForFiveMinutes_EvenForTheRightPin()
    {
        await ReceiveRosterAsync();

        for (var i = 0; i < OperatorRoster.MaxFailures - 1; i++) Assert.Equal(OperatorCheck.Invalid, (await _roster.VerifyAsync("1001", "1111")).Check);
        var fifth = await _roster.VerifyAsync("1001", "1111");
        var rightPinWhileLocked = await _roster.VerifyAsync("1001", "2580");
        _clock.Advance(OperatorRoster.LockFor + TimeSpan.FromSeconds(1));
        var afterTheLock = await _roster.VerifyAsync("1001", "2580");

        Assert.Equal(OperatorCheck.Locked, fifth.Check);
        Assert.Equal(StatusCodes.Status423Locked, OperatorRefusal.Of(rightPinWhileLocked)!.Status);
        Assert.Equal(OperatorCheck.Ok, afterTheLock.Check);
        Assert.Equal(OperatorCheck.Ok, (await _roster.VerifyAsync("9001", "73195")).Check); // other people are not locked
    }

    [Fact]
    public async Task TheTillOpens_OnlyWithTheOperatorsPin_AndThePinNeverReachesTheCloud()
    {
        await ReceiveRosterAsync();
        var options = Options.Create(new EdgeOptions { StoreId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7() });
        var desk = new CashDesk(new EdgeCashSessions(_db), new LocalOutbox(_db), _db, options, _clock, _roster);
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

        var wrong = await desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX01", Ana, today, 100m, "0000"));
        var opened = await desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX01", Ana, today, 100m, "2580"));

        Assert.Equal(StatusCodes.Status401Unauthorized, wrong.Status);
        Assert.Equal(StatusCodes.Status201Created, opened.Status);
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM outbox_messages WHERE payload LIKE '%2580%'";
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan by) => _now += by;
    }
}
