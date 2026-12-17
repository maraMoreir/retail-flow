using Npgsql;

namespace RetailFlow.Platform.Tenancy;

/// <summary>
/// Turns row-level security on (ADR-0014), run as the owner at startup after the schema:
/// the application role (from <c>ConnectionStrings:PostgresApp</c>), its grants, and on each
/// tenant table a policy that admits a row only when its <c>tenant_id</c> is the
/// connection's <c>app.tenant_id</c>. Unset means no row - read or written. Idempotent.
/// </summary>
public static class TenantIsolation
{
    public const string Policy = "tenant_isolation";

    public static async Task EnsureAsync(
        NpgsqlDataSource owner, string? appConnectionString, IEnumerable<string> tables, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tables);
        if (string.IsNullOrWhiteSpace(appConnectionString)) return; // single-tenant deployment: nothing to enforce

        var app = new NpgsqlConnectionStringBuilder(appConnectionString);
        var role = app.Username ?? throw new InvalidOperationException("ConnectionStrings:PostgresApp needs a Username.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(role, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new InvalidOperationException($"Application role '{role}' must be a plain lower-case identifier.");
        }

        await using var connection = await owner.OpenConnectionAsync(cancellationToken);

        // Every host runs this at startup, often at once: role and grant changes collide
        // ("tuple concurrently updated"). One transaction, serialised by a transaction-level
        // advisory lock - which, unlike a session lock, survives PgBouncer transaction pooling.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Execute(connection, "select pg_advisory_xact_lock(hashtext('retailflow.tenant_isolation'))", cancellationToken);

        // The role: a login without superuser, BYPASSRLS or ownership - the policies bind it.
        await using (var exists = new NpgsqlCommand("select 1 from pg_roles where rolname = @r", connection))
        {
            exists.Parameters.AddWithValue("r", role);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null)
            {
                await Execute(connection, $"create role {role} login nosuperuser nobypassrls noinherit", cancellationToken);
            }
        }

        await using (var password = new NpgsqlCommand("select format('alter role %I password %L', @r::text, @p::text)", connection))
        {
            password.Parameters.AddWithValue("r", role);
            password.Parameters.AddWithValue("p", app.Password ?? string.Empty);
            await Execute(connection, (string)(await password.ExecuteScalarAsync(cancellationToken))!, cancellationToken);
        }

        // Only when someone gave it either: changing these attributes takes a superuser, which a
        // managed Postgres's owner is not (ADR-0040).
        await using (var elevated = new NpgsqlCommand("select rolsuper or rolbypassrls from pg_roles where rolname = @r", connection))
        {
            elevated.Parameters.AddWithValue("r", role);
            if (await elevated.ExecuteScalarAsync(cancellationToken) is true)
            {
                await Execute(connection, $"alter role {role} nosuperuser nobypassrls", cancellationToken);
            }
        }

        // Data access on every application schema; never DDL.
        var schemas = new List<string>();
        await using (var list = new NpgsqlCommand("""
            select nspname from pg_namespace
            where nspname not like 'pg\_%' and nspname not in ('information_schema', 'public')
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) schemas.Add(reader.GetString(0));
        }

        foreach (var schema in schemas)
        {
            await Execute(connection, $"""
                grant usage on schema "{schema}" to {role};
                grant select, insert, update, delete on all tables in schema "{schema}" to {role};
                grant usage, select on all sequences in schema "{schema}" to {role};
                alter default privileges in schema "{schema}" grant select, insert, update, delete on tables to {role};
                alter default privileges in schema "{schema}" grant usage, select on sequences to {role};
                """, cancellationToken);
        }

        // Schemas and tables the owner creates later (Wolverine's envelopes, a new module) come with the same grants.
        await Execute(connection, $"""
            alter default privileges grant usage on schemas to {role};
            alter default privileges grant select, insert, update, delete on tables to {role};
            alter default privileges grant usage, select on sequences to {role};
            """, cancellationToken);

        // Each table and its partitions: a partition read directly is not covered by its parent's policy.
        var targets = new List<(string Schema, string Name)>();
        foreach (var table in tables)
        {
            var parent = Split(table);
            targets.Add(parent);
            await using var partitions = new NpgsqlCommand("""
                select n.nspname, c.relname from pg_inherits i
                join pg_class c on c.oid = i.inhrelid join pg_namespace n on n.oid = c.relnamespace
                where i.inhparent = (quote_ident(@s) || '.' || quote_ident(@n))::regclass
                """, connection);
            partitions.Parameters.AddWithValue("s", parent.Schema);
            partitions.Parameters.AddWithValue("n", parent.Name);
            await using var reader = await partitions.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) targets.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (schema, name) in targets)
        {
            await ProtectAsync(connection, schema, name, cancellationToken);
        }

        // FORCE binds the owner too, unless it bypasses row security: the system jobs (archive,
        // export, partitions) read every tenant as the owner. A managed Postgres (Neon, RDS)
        // gives the owner that through its own roles - or not, and then those jobs would see
        // nothing, silently. Asked of the database itself: row_security = off fails on a
        // policy that still applies to this role.
        if (targets.Count > 0)
        {
            var (probeSchema, probeName) = targets[0];
            await Execute(connection, "savepoint owner_bypass_probe", cancellationToken);
            try
            {
                await Execute(connection, $"""set local row_security = off; select 1 from "{probeSchema}"."{probeName}" where false""", cancellationToken);
                await Execute(connection, "release savepoint owner_bypass_probe; set local row_security = on", cancellationToken);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new InvalidOperationException(
                    "The owner connection (ConnectionStrings:Postgres) does not bypass row-level security, so the system jobs would read no tenant's rows. "
                    + "Give its role BYPASSRLS (on Neon: the project's owner role, member of neon_superuser) - see docs/DEPLOY-PRODUCTION.md.", e);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Row-level security and the tenant policy on one table, as the owner. Also what a new
    /// partition gets when the partition job creates it (ADR-0010): a partition read directly
    /// is not covered by its parent's policy.
    /// </summary>
    public static async Task ProtectAsync(NpgsqlConnection connection, string schema, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Identifier(schema);
        Identifier(name);
        await Execute(connection, $"""
            alter table "{schema}"."{name}" enable row level security;
            alter table "{schema}"."{name}" force row level security;
            drop policy if exists {Policy} on "{schema}"."{name}";
            create policy {Policy} on "{schema}"."{name}"
                using (tenant_id = nullif(current_setting('{TenantDatabase.Setting}', true), '')::uuid)
                with check (tenant_id = nullif(current_setting('{TenantDatabase.Setting}', true), '')::uuid);
            """, cancellationToken);
    }

    private static void Identifier(string value)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, "^[a-z_][a-z0-9_]*$"))
        {
            throw new ArgumentException($"'{value}' is not a plain lower-case identifier.", nameof(value));
        }
    }

    private static (string Schema, string Name) Split(string table)
    {
        var parts = table.Split('.');
        if (parts.Length != 2 || parts.Any(p => !System.Text.RegularExpressions.Regex.IsMatch(p, "^[a-z_][a-z0-9_]*$")))
        {
            throw new ArgumentException($"'{table}' is not schema.table.", nameof(table));
        }

        return (parts[0], parts[1]);
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
