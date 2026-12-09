using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RetailFlow.Cashier;
using RetailFlow.Cashier.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests.Cashier;

/// <summary>Real Postgres, real migration. One container per class, one migration.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public ServiceProvider Services { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        Services = new ServiceCollection().AddCashierPersistence(_postgres.GetConnectionString()).BuildServiceProvider();
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CashierDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await Services.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}

public sealed class CashSessionPersistenceTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static readonly TenantId Tenant = TenantId.From(Guid.CreateVersion7());
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 8, 0, 0, TimeSpan.FromHours(-3));
    private static readonly Guid Manager = Guid.CreateVersion7();

    private static Money Brl(decimal v) => new(v, Currency.BRL);

    private static CashSession NewSession(StoreId? store = null, string register = "003") => CashSession.Open(
        CashSessionId.New(), Tenant, store ?? StoreId.From(Guid.CreateVersion7()), RegisterId.From(register),
        Guid.CreateVersion7(), BusinessDate.From(new DateOnly(2026, 11, 14)), Brl(100), T0);

    /// <summary>Each step in its own scope and DbContext, like separate requests.</summary>
    private async Task<T> InScope<T>(Func<CashierDbContext, ICashSessionRepository, Task<T>> work)
    {
        await using var scope = db.Services.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<CashierDbContext>();
        var result = await work(ctx, scope.ServiceProvider.GetRequiredService<ICashSessionRepository>());
        await ctx.SaveChangesAsync();
        return result;
    }

    private async Task InScope(Func<CashierDbContext, ICashSessionRepository, Task> work) =>
        await InScope(async (c, r) => { await work(c, r); return true; });

    [Fact]
    public async Task Session_RoundTrips_WithMovementsAndFloat()
    {
        var s = NewSession();
        s.RecordPayment(PaymentMethod.Pix, Brl(80));
        s.Supply(Brl(30), "troco", Manager, T0);
        s.Withdraw(Brl(50), "cofre", Manager, T0);
        await InScope((_, repo) => repo.AddAsync(s));

        var loaded = await InScope((_, repo) => repo.GetByIdAsync(s.Id));

        Assert.NotNull(loaded);
        Assert.Equal(CashSessionStatus.Open, loaded.Status);
        Assert.Equal(Tenant, loaded.Tenant);
        Assert.Equal(Brl(100), loaded.OpeningFloat);
        Assert.Equal("003", loaded.Register.Value);
        Assert.Equal(2, loaded.Movements.Count);
        Assert.Contains(loaded.Movements, m => m.Kind == CashMovementKind.Withdrawal && m.Amount == Brl(50));
    }

    [Fact]
    public async Task ExpectedFigures_ArePersisted_SoTheBlindCountIsRightAfterReload()
    {
        var s = NewSession();
        s.RecordPayment(PaymentMethod.Cash, Brl(40));
        s.RecordPayment(PaymentMethod.Debit, Brl(200));
        await InScope((_, repo) => repo.AddAsync(s));

        var counts = await InScope(async (_, repo) =>
        {
            var loaded = (await repo.GetByIdAsync(s.Id))!;
            loaded.BeginClosing();
            return loaded.Declare(new Dictionary<PaymentMethod, decimal>
            {
                [PaymentMethod.Cash] = 140m,
                [PaymentMethod.Debit] = 200m,
            }, T0).Value;
        });

        Assert.Equal(140m, counts.Single(c => c.Method == PaymentMethod.Cash).Expected);
        Assert.Equal(200m, counts.Single(c => c.Method == PaymentMethod.Debit).Expected);
    }

    [Fact]
    public async Task InPlaceChangeToExpectedFigures_IsDetectedAndSaved()
    {
        // The bug the ValueComparer prevents: the dictionary is mutated in place, and
        // without a snapshotting comparer EF would keep the old figures on disk.
        var s = NewSession();
        await InScope((_, repo) => repo.AddAsync(s));

        await InScope(async (_, repo) => (await repo.GetByIdAsync(s.Id))!.RecordPayment(PaymentMethod.Cash, Brl(25)));

        var cash = await InScope(async (_, repo) =>
        {
            var loaded = (await repo.GetByIdAsync(s.Id))!;
            loaded.BeginClosing();
            return loaded.Declare(new Dictionary<PaymentMethod, decimal> { [PaymentMethod.Cash] = 125m }, T0).Value.Single();
        });

        Assert.Equal(125m, cash.Expected); // 100 de fundo + 25 gravados num carregamento anterior
        Assert.True(cash.Balances);
    }

    [Fact]
    public async Task CountsAndJustification_SurviveTheClose()
    {
        var s = NewSession();
        s.BeginClosing();
        s.Declare(new Dictionary<PaymentMethod, decimal> { [PaymentMethod.Cash] = 80m }, T0);
        s.Close(tolerance: 5m, "falta conferida com o gerente", T0.AddHours(8));
        await InScope((_, repo) => repo.AddAsync(s));

        var loaded = await InScope((_, repo) => repo.GetByIdAsync(s.Id));

        Assert.Equal(CashSessionStatus.Closed, loaded!.Status);
        Assert.Equal("falta conferida com o gerente", loaded.Justification);
        var cash = Assert.Single(loaded.Counts);
        Assert.Equal(-20m, cash.Difference);
        Assert.NotNull(loaded.CountedAt);
    }

    [Fact]
    public async Task TheCountOnceRule_SurvivesAReload()
    {
        // If a reload reset "already counted", the blind count could be redone after the
        // expected figures were revealed - exactly what it exists to prevent.
        var s = NewSession();
        s.BeginClosing();
        s.Declare(new Dictionary<PaymentMethod, decimal> { [PaymentMethod.Cash] = 90m }, T0);
        await InScope((_, repo) => repo.AddAsync(s));

        var again = await InScope(async (_, repo) =>
            (await repo.GetByIdAsync(s.Id))!.Declare(new Dictionary<PaymentMethod, decimal> { [PaymentMethod.Cash] = 100m }, T0));

        Assert.Equal("cashier.already_counted", again.Error.Code);
    }

    [Fact]
    public async Task ANotYetCountedSession_CanStillBeCountedAfterAReload()
    {
        // The other direction: an empty collection loaded from the database must not be
        // mistaken for a declared count.
        var s = NewSession();
        s.BeginClosing();
        await InScope((_, repo) => repo.AddAsync(s));

        var counted = await InScope(async (_, repo) =>
            (await repo.GetByIdAsync(s.Id))!.Declare(new Dictionary<PaymentMethod, decimal> { [PaymentMethod.Cash] = 100m }, T0));

        Assert.True(counted.IsSuccess);
    }

    [Fact]
    public async Task OnlyOneActiveSessionPerRegister_IsEnforcedByTheDatabase()
    {
        var store = StoreId.From(Guid.CreateVersion7());
        var first = NewSession(store, "007");
        await InScope((_, repo) => repo.AddAsync(first));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() =>
            InScope((_, repo) => repo.AddAsync(NewSession(store, "007"))));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);

        // Another register in the same store is fine.
        await InScope((_, repo) => repo.AddAsync(NewSession(store, "008")));

        // Once the first is closed, the register can open again.
        await InScope(async (_, repo) => (await repo.GetByIdAsync(first.Id))!.AutoClose(T0.AddHours(20)));
        await InScope((_, repo) => repo.AddAsync(NewSession(store, "007")));
    }

    [Fact]
    public async Task GetActive_FindsOpenOrClosing_NeverClosed()
    {
        var store = StoreId.From(Guid.CreateVersion7());
        var s = NewSession(store, "011");
        await InScope((_, repo) => repo.AddAsync(s));

        Assert.Equal(s.Id, (await InScope((_, repo) => repo.GetActiveAsync(store, RegisterId.From("011"))))!.Id);

        await InScope(async (_, repo) => (await repo.GetByIdAsync(s.Id))!.AutoClose(T0));

        Assert.Null(await InScope((_, repo) => repo.GetActiveAsync(store, RegisterId.From("011"))));
    }

    [Fact]
    public async Task ConcurrentEdits_DoNotSilentlyOverwriteEachOther()
    {
        // Offline sync and an online close racing on the same session.
        var s = NewSession();
        await InScope((_, repo) => repo.AddAsync(s));

        await using var a = db.Services.CreateAsyncScope();
        await using var b = db.Services.CreateAsyncScope();
        var ctxA = a.ServiceProvider.GetRequiredService<CashierDbContext>();
        var ctxB = b.ServiceProvider.GetRequiredService<CashierDbContext>();
        var viaA = (await a.ServiceProvider.GetRequiredService<ICashSessionRepository>().GetByIdAsync(s.Id))!;
        var viaB = (await b.ServiceProvider.GetRequiredService<ICashSessionRepository>().GetByIdAsync(s.Id))!;

        viaA.RecordPayment(PaymentMethod.Cash, Brl(10));
        await ctxA.SaveChangesAsync();

        viaB.RecordPayment(PaymentMethod.Cash, Brl(99));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxB.SaveChangesAsync());
    }
}
