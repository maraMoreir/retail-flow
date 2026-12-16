using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Platform.Tenancy;
using RetailFlow.SharedKernel.Identity;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests.Tenancy;

/// <summary>
/// ADR-0014, stage 1: row-level security on real Postgres. The application role is neither
/// owner nor BYPASSRLS; each tenant sees and changes only its own rows; a connection with
/// no tenant sees nothing and writes nothing; the setting dies with its transaction, so a
/// pooled connection does not carry one tenant into the next caller.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "xUnit disposes it through IAsyncLifetime.DisposeAsync.")]
public sealed class RowLevelSecurityTests : IAsyncLifetime
{
    private const string AppRole = "retailflow_app";
    private static readonly TenantId A = TenantId.From(Guid.CreateVersion7());
    private static readonly TenantId B = TenantId.From(Guid.CreateVersion7());

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private TenantDatabase _database = null!;
    private NpgsqlDataSource _owner = null!;
    private NpgsqlDataSource _bareApp = null!;
    private string _app = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var owner = _postgres.GetConnectionString();
        // One physical connection: every test that reuses it proves the setting did not stay behind.
        _app = new NpgsqlConnectionStringBuilder(owner) { Username = AppRole, Password = "app-only-secret", MaxPoolSize = 1 }.ConnectionString;
        _owner = NpgsqlDataSource.Create(owner);

        await using (var schema = _owner.CreateCommand("""
            create schema t;
            create table t.items (tenant_id uuid not null, id int not null, name text not null, primary key (tenant_id, id));
            create table t.parted (tenant_id uuid not null, n int not null) partition by range (n);
            create table t.parted_low partition of t.parted for values from (0) to (100);
            """))
        {
            await schema.ExecuteNonQueryAsync();
        }

        await TenantIsolation.EnsureAsync(_owner, _app, ["t.items", "t.parted"]);
        await TenantIsolation.EnsureAsync(_owner, _app, ["t.items", "t.parted"]); // idempotent: a restart runs it again

        _database = new TenantDatabase(owner, _app);
        _bareApp = NpgsqlDataSource.Create(_app);

        await Insert(A, 1, "a-one");
        await Insert(A, 2, "a-two");
        await Insert(B, 1, "b-one");
    }

    public async Task DisposeAsync()
    {
        await _bareApp.DisposeAsync();
        await _owner.DisposeAsync();
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task TheApplicationRole_OwnsNothingAndBypassesNothing()
    {
        await using var command = _owner.CreateCommand("""
            select r.rolsuper, r.rolbypassrls, c.relowner = r.oid, c.relrowsecurity, c.relforcerowsecurity
            from pg_roles r, pg_class c where r.rolname = @r and c.oid = 't.items'::regclass
            """);
        command.Parameters.AddWithValue("r", AppRole);
        await using var row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.False(row.GetBoolean(0), "superuser");
        Assert.False(row.GetBoolean(1), "bypassrls");
        Assert.False(row.GetBoolean(2), "owns the table");
        Assert.True(row.GetBoolean(3), "row level security enabled");
        Assert.True(row.GetBoolean(4), "forced, so the owner is bound too");
    }

    [Fact]
    public async Task AnOwnerThatDoesNotBypassRowSecurity_IsRefusedAtStartup_InsteadOfSystemJobsSeeingNothing()
    {
        // A managed Postgres whose owner role lacks BYPASSRLS (ADR-0040): its own database, its own tables.
        foreach (var statement in new[] { "create role plain_owner login password 'owner-only-secret' createrole nosuperuser nobypassrls", "create database plain_owned owner plain_owner" })
        {
            await using var setup = _owner.CreateCommand(statement); // create database runs alone, outside any batch
            await setup.ExecuteNonQueryAsync();
        }

        var plain = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "plain_owned", Username = "plain_owner", Password = "owner-only-secret" }.ConnectionString;
        await using var plainOwner = NpgsqlDataSource.Create(plain);
        await using (var schema = plainOwner.CreateCommand("create schema s; create table s.rows (tenant_id uuid not null, n int not null)"))
        {
            await schema.ExecuteNonQueryAsync();
        }

        var app = new NpgsqlConnectionStringBuilder(plain) { Username = "plain_app", Password = "app-only-secret" }.ConnectionString;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => TenantIsolation.EnsureAsync(plainOwner, app, ["s.rows"]));
        Assert.Contains("BYPASSRLS", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachTenant_SeesOnlyItsOwnRows_WhateverTheQueryForgets()
    {
        // No "where tenant_id": the filter a developer forgets is the one RLS adds.
        Assert.Equal(2L, await Count(A));
        Assert.Equal(1L, await Count(B));

        // Positional and named parameters travel by different paths; both are scoped.
        await using var named = _database.For(B).CreateCommand("select name from t.items where id = @id");
        named.Parameters.AddWithValue("id", 2);
        Assert.Null(await named.ExecuteScalarAsync()); // A's row 2 does not exist for B
    }

    [Fact]
    public async Task TheReadPath_GoesToTheReadConnection_UnderTheSamePolicies_AndFallsBackToTheAppOne()
    {
        // The read connection stands in for a replica: the same role, told apart by its application name.
        var read = new NpgsqlConnectionStringBuilder(_app) { ApplicationName = "rf-read-replica", MaxPoolSize = 1 }.ConnectionString;
        await using var withReplica = new TenantDatabase(_postgres.GetConnectionString(), _app, read);
        Assert.True(withReplica.ReadsFromReplica);

        await using (var command = withReplica.ForRead(A).CreateCommand("select count(*) || ':' || current_setting('application_name') from t.items"))
        {
            Assert.Equal("2:rf-read-replica", await command.ExecuteScalarAsync()); // A's rows only, on the read connection
        }

        await using (var command = withReplica.ForRead(B).CreateCommand("select count(*) from t.items"))
        {
            Assert.Equal(1L, await command.ExecuteScalarAsync()); // the same pooled connection, B's scope: nothing left behind
        }

        await using (var command = withReplica.For(A).CreateCommand("select current_setting('application_name')"))
        {
            Assert.NotEqual("rf-read-replica", await command.ExecuteScalarAsync()); // writes and fresh reads stay on the primary
        }

        Assert.False(_database.ReadsFromReplica); // none configured: reads go where everything else goes
        await using var fallback = _database.ForRead(A).CreateCommand("select count(*) from t.items");
        Assert.Equal(2L, await fallback.ExecuteScalarAsync());
    }

    [Fact]
    public async Task TenantA_CannotWriteIntoTenantB_NorChangeOrDeleteItsRows()
    {
        var insert = await Assert.ThrowsAsync<PostgresException>(() => Insert(A, 99, "smuggled", owner: B));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, insert.SqlState); // new row violates row-level security policy

        await using (var own = _database.For(A).CreateCommand("update t.items set name = name where id in (1, 2)"))
        {
            Assert.Equal(2, await own.ExecuteNonQueryAsync()); // the count is the statement's, not the SET's
        }

        await using (var update = _database.For(A).CreateCommand("update t.items set name = 'hijacked' where tenant_id = $1"))
        {
            update.Parameters.AddWithValue(B.Value);
            Assert.Equal(0, await update.ExecuteNonQueryAsync());
        }

        await using (var delete = _database.For(A).CreateCommand("delete from t.items where tenant_id = $1"))
        {
            delete.Parameters.AddWithValue(B.Value);
            Assert.Equal(0, await delete.ExecuteNonQueryAsync());
        }

        await using (var move = _database.For(A).CreateCommand("update t.items set tenant_id = $1 where id = 1"))
        {
            move.Parameters.AddWithValue(B.Value);
            var moved = await Assert.ThrowsAsync<PostgresException>(() => move.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, moved.SqlState);
        }

        await using var check = _owner.CreateCommand("select name from t.items where tenant_id = $1 and id = 1");
        check.Parameters.AddWithValue(B.Value);
        Assert.Equal("b-one", await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task WithoutATenant_NothingIsVisible_AndNothingIsWritten()
    {
        await using (var count = _bareApp.CreateCommand("select count(*) from t.items"))
        {
            Assert.Equal(0L, await count.ExecuteScalarAsync());
        }

        await using var insert = _bareApp.CreateCommand("insert into t.items (tenant_id, id, name) values ($1, 50, 'orphan')");
        insert.Parameters.AddWithValue(A.Value);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    [Fact]
    public async Task TheSetting_DiesWithItsTransaction_SoAPooledConnectionCarriesNoTenant()
    {
        Assert.Equal(2L, await Count(A)); // autocommit-shaped command
        await using (var scoped = await _database.For(A).BeginAsync())
        {
            await using var inside = scoped.Command("select count(*) from t.items");
            Assert.Equal(2L, await inside.ExecuteScalarAsync());
            await scoped.CommitAsync();
        }

        // Same single pooled connection, next caller, no tenant of its own.
        await using var setting = _bareApp.CreateCommand("select coalesce(current_setting('app.tenant_id', true), '')");
        Assert.Equal(string.Empty, await setting.ExecuteScalarAsync());
        await using var count = _bareApp.CreateCommand("select count(*) from t.items");
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task APartition_ReadDirectly_IsNoWayAroundThePolicy()
    {
        await using (var insert = _database.For(A).CreateCommand("insert into t.parted (tenant_id, n) values ($1, 7)"))
        {
            insert.Parameters.AddWithValue(A.Value);
            await insert.ExecuteNonQueryAsync();
        }

        await using (var direct = _bareApp.CreateCommand("select count(*) from t.parted_low"))
        {
            Assert.Equal(0L, await direct.ExecuteScalarAsync());
        }

        await using (var other = _database.For(B).CreateCommand("select count(*) from t.parted_low"))
        {
            Assert.Equal(0L, await other.ExecuteScalarAsync());
        }

        await using var own = _database.For(A).CreateCommand("select count(*) from t.parted_low");
        Assert.Equal(1L, await own.ExecuteScalarAsync());
    }

    [Fact]
    public async Task EfCore_QueriesAndSaves_AreScopedToTheRequestsTenant()
    {
        var scope = new TenantScope { Current = A };
        await using (var db = Context(scope))
        {
            Assert.Equal(2, await db.Items.CountAsync()); // a query outside any transaction: the batch path
            db.Items.Add(new Item { TenantId = A.Value, Id = 3, Name = "a-three" }); // SaveChanges: the transaction path
            await db.SaveChangesAsync();
            Assert.Equal(3, await db.Items.CountAsync());

            // A bulk update outside SaveChanges: the batch path, and its row count is the update's.
            Assert.Equal(3, await db.Items.ExecuteUpdateAsync(set => set.SetProperty(i => i.Name, i => i.Name + "!")));
        }

        scope.Current = B;
        await using (var db = Context(scope))
        {
            Assert.Equal(["b-one"], await db.Items.Select(i => i.Name).ToListAsync());
            db.Items.Add(new Item { TenantId = A.Value, Id = 4, Name = "smuggled" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        scope.Current = null;
        await using (var db = Context(scope))
        {
            Assert.Equal(0, await db.Items.CountAsync());
        }
    }

    private ItemsContext Context(TenantScope scope) => new(new DbContextOptionsBuilder<ItemsContext>()
        .UseNpgsql(_database.AppConnectionString)
        .AddInterceptors(new TenantTransactionInterceptor(scope), new TenantCommandInterceptor(scope), new TenantSaveChangesInterceptor())
        .Options);

    private async Task<long> Count(TenantId tenant)
    {
        await using var command = _database.For(tenant).CreateCommand("select count(*) from t.items");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task Insert(TenantId tenant, int id, string name, TenantId? owner = null)
    {
        await using var command = _database.For(tenant).CreateCommand("insert into t.items (tenant_id, id, name) values ($1, $2, $3)");
        command.Parameters.AddWithValue((owner ?? tenant).Value);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(name);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Item
    {
        public Guid TenantId { get; set; }
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class ItemsContext(DbContextOptions<ItemsContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Item>(e =>
        {
            e.ToTable("items", "t");
            e.HasKey(i => new { i.TenantId, i.Id });
            e.Property(i => i.TenantId).HasColumnName("tenant_id");
            e.Property(i => i.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(i => i.Name).HasColumnName("name");
        });
    }
}
