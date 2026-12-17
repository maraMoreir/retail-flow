using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.Cashier;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// ADR-0027's table, category by category, on the real encrypted SQLite: each leaves the
/// store on its own condition - and the outbox never by age.
/// </summary>
public sealed class EdgeRetentionTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-ret-{Guid.NewGuid():N}.db");
    private readonly RetentionSettings _settings = new();
    private LocalDatabase _db = null!;
    private OutboxRetention _outbox = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();
        _outbox = new OutboxRetention(_db, _settings);
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private RetentionWorker Worker(params IEdgeRetention[] extra) => new(
        [_outbox, new FiscalRetention(_db, _settings), new SalesRetention(_db, _settings), new CustomerRetention(new EdgeCustomers(_db), _settings),
         new ReturnsRetention(_db, _settings), new CashSessionRetention(_db, _settings), .. extra],
        _outbox, TimeProvider.System, NullLogger<RetentionWorker>.Instance);

    [Fact]
    public async Task TheOutbox_LetsGoOnlyOfWhatTheCloudConfirmed_AndAlertsOnWhatItDidNot()
    {
        var outbox = new LocalOutbox(_db);
        await outbox.EnqueueAsync(Message(Now.AddDays(-10)));   // 1: confirmed long ago
        await outbox.EnqueueAsync(Message(Now.AddDays(-10)));   // 2: refused long ago
        await outbox.EnqueueAsync(Message(Now.AddDays(-2)));    // 3: never confirmed
        await outbox.ConfirmAsync([1], Now.AddDays(-9));
        await outbox.RejectAsync(2, "sales.unknown_product", Now.AddDays(-9));

        var result = (await Worker().RunOnceAsync())["sync"];

        Assert.Equal(1, result.Purged);
        Assert.NotNull(result.Alert);
        Assert.Single(await outbox.RejectedAsync());          // set aside for a person, not purged
        Assert.Equal(1, await outbox.PendingCountAsync());    // two days old, still there
        Assert.Equal(Now.AddDays(-2), (await _outbox.OldestUnsettledAsync())!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ASale_LeavesWhenItsDayReachedTheCloud_AndItIsPastTheReturnWindow_NeverByAgeAlone()
    {
        var old = DateOnly.FromDateTime(Now.AddDays(-120).UtcDateTime);
        var oldUnsent = old.AddDays(1);
        var oldStuck = old.AddDays(2);
        var recent = DateOnly.FromDateTime(Now.AddDays(-5).UtcDateTime);
        await SaleOnAsync(old);
        await SaleOnAsync(oldUnsent);          // manifest never sent
        await SaleOnAsync(oldStuck);           // manifest sent, but still behind an unconfirmed message
        await SaleOnAsync(recent);
        await DaySentAsync(old, Now.AddDays(-119));
        await DaySentAsync(oldStuck, Now.AddDays(-1));
        await DaySentAsync(recent, Now.AddDays(-4));
        await new LocalOutbox(_db).EnqueueAsync(Message(Now.AddDays(-3))); // the link has been down for three days

        var result = (await Worker().RunOnceAsync())["transactions"];

        Assert.Equal(1, result.Purged);
        Assert.Equal([oldUnsent, oldStuck, recent], await DaysWithSalesAsync());
    }

    [Fact]
    public async Task AnNfce_LeavesOnlyOnceAuthorisedAndArchived_PastTheReprintWindow()
    {
        await DocumentAsync("k-archived-old", "Authorized", archivedAt: Now.AddDays(-31));
        await DocumentAsync("k-archived-new", "Authorized", archivedAt: Now.AddDays(-1));
        await DocumentAsync("k-not-archived", "Authorized", archivedAt: null);
        await DocumentAsync("k-contingency", "AwaitingAuthorization", archivedAt: null);

        var result = (await Worker().RunOnceAsync())["fiscal"];

        Assert.Equal(1, result.Purged);
        Assert.Equal(3, await CountAsync("SELECT COUNT(*) FROM fiscal_documents"));
        Assert.Equal(2, await CountAsync("SELECT COUNT(*) FROM fiscal_archive")); // the index stays
    }

    [Fact]
    public async Task ACustomerCardNoSaleCameFor_IsGoneWithinADay()
    {
        var cards = new EdgeCustomers(_db);
        await cards.RememberAsync("52998224725", new CustomerCard(Guid.CreateVersion7(), "1", "ANA"), Now.AddHours(-30));
        await cards.RememberAsync("12345678909", new CustomerCard(Guid.CreateVersion7(), "2", "JOAO"), Now.AddHours(-1));

        Assert.Equal(1, (await Worker().RunOnceAsync())["customer_cache"].Purged);
        Assert.Null(await cards.GetAsync("52998224725"));
        Assert.NotNull(await cards.GetAsync("12345678909"));
    }

    [Fact]
    public async Task AReturn_LeavesOncePastTheWindowAndInTheCloud_ANewOneIsOnlyStamped()
    {
        var old = Guid.CreateVersion7().ToString();
        var exchange = Guid.CreateVersion7().ToString();
        var fresh = Guid.CreateVersion7().ToString();
        await ReturnAsync(old);
        await ReturnAsync(fresh);
        await ExecAsync("INSERT INTO returns_exchanges (id, response) VALUES ($a, '{}')", exchange);
        // Seen by a pass long ago - a return without a stamp is the one this pass meets for the first time.
        await ExecAsync("INSERT INTO returns_recorded (id, recorded_at) VALUES ($a, $b), ($c, $b)", old, Stamp(Now.AddDays(-100)), exchange);

        var result = (await Worker().RunOnceAsync())["returns"];

        Assert.Equal(2, result.Purged);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM returns_returns"));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM returns_items"));      // only the fresh return's line
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM returns_exchanges"));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM returns_recorded"));   // the fresh one, stamped now
    }

    [Fact]
    public async Task AReturnNotYetInTheCloud_Stays_HoweverOld()
    {
        var old = Guid.CreateVersion7().ToString();
        await ReturnAsync(old);
        await ExecAsync("INSERT INTO returns_recorded (id, recorded_at) VALUES ($a, $b)", old, Stamp(Now.AddDays(-100)));
        await new LocalOutbox(_db).EnqueueAsync(Message(Now.AddDays(-120))); // the link has been down since before it

        Assert.Equal(0, (await Worker().RunOnceAsync())["returns"].Purged);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM returns_returns"));
    }

    [Fact]
    public async Task ACashSession_LeavesClosedAndOld_NeverOpen()
    {
        var sessions = new EdgeCashSessions(_db);
        await sessions.AddAsync(Session("001", closedAt: Now.AddDays(-100)));
        await sessions.AddAsync(Session("002", closedAt: Now.AddDays(-5)));
        await sessions.AddAsync(Session("003", closedAt: null)); // forgotten open for months: an alert elsewhere, never a purge

        var result = (await Worker().RunOnceAsync())["cash_sessions"];

        Assert.Equal(1, result.Purged);
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM cash_sessions"));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM cash_sessions WHERE status = 'Open'"));
    }

    private static CashSession Session(string register, DateTimeOffset? closedAt)
    {
        var openedAt = (closedAt ?? Now).AddDays(-200);
        var session = CashSession.Open(CashSessionId.New(), TenantId.From(Guid.CreateVersion7()), StoreId.From(Guid.CreateVersion7()),
            RegisterId.From(register), Guid.CreateVersion7(), BusinessDate.From(DateOnly.FromDateTime(openedAt.UtcDateTime)), new Money(100, Currency.BRL), openedAt);
        if (closedAt is { } at) Assert.True(session.AutoClose(at).IsSuccess);
        return session;
    }

    private async Task ReturnAsync(string id)
    {
        var sale = Guid.CreateVersion7().ToString();
        await ExecAsync("INSERT INTO returns_returns (id, sale_id, response) VALUES ($a, $b, '{}')", id, sale);
        await ExecAsync("INSERT INTO returns_items (return_id, sale_id, sale_line, quantity) VALUES ($a, $b, 1, '1')", id, sale);
    }

    [Fact]
    public async Task OneCategoryFailing_DoesNotStopTheOthers()
    {
        await new EdgeCustomers(_db).RememberAsync("52998224725", new CustomerCard(Guid.CreateVersion7(), "1", "ANA"), Now.AddDays(-2));

        var results = await new RetentionWorker([new Broken(), new CustomerRetention(new EdgeCustomers(_db), _settings)],
            _outbox, TimeProvider.System, NullLogger<RetentionWorker>.Instance).RunOnceAsync();

        Assert.False(results.ContainsKey("broken"));
        Assert.Equal(1, results["customer_cache"].Purged);
    }

    private sealed class Broken : IEdgeRetention
    {
        public string Category => "broken";

        public Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("disk full");
    }

    private static OutboxMessage Message(DateTimeOffset at) => new()
    {
        Tenant = TenantId.From(Guid.CreateVersion7()),
        OccurredAt = at,
        AggregateId = Guid.CreateVersion7(),
        Type = "sale.completed.v1",
        Payload = "{}",
    };

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private Task SaleOnAsync(DateOnly day) => ExecAsync(
        "INSERT INTO sales_sales (id, register, business_date, sequence, document, response) VALUES ($a, '001', $b, abs(random()) % 1000000, '{}', '{}')",
        Guid.CreateVersion7().ToString(), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    private Task DaySentAsync(DateOnly day, DateTimeOffset at) =>
        ExecAsync("INSERT INTO sales_days (business_date, sent_at) VALUES ($a, $b)", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Stamp(at));

    private async Task DocumentAsync(string key, string status, DateTimeOffset? archivedAt)
    {
        await ExecAsync(
            "INSERT INTO fiscal_documents (access_key, sale_id, issued_at, status, follow_up, signed_xml) VALUES ($a, $b, $c, $d, 'none', '<NFe/>')",
            key, Guid.CreateVersion7().ToString(), Stamp(Now.AddDays(-40)), status);
        if (archivedAt is { } at) await ExecAsync("INSERT INTO fiscal_archive (access_key, archived_at, xml_uri) VALUES ($a, $b, 'x')", key, Stamp(at));
    }

    private async Task<List<DateOnly>> DaysWithSalesAsync()
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT business_date FROM sales_sales ORDER BY business_date";
        var days = new List<DateOnly>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) days.Add(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        return days;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecAsync(string sql, params string[] values)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (char)('a' + i), values[i]);
        await command.ExecuteNonQueryAsync();
    }
}
