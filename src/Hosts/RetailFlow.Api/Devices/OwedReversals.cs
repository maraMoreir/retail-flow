using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Devices;

/// <summary>
/// A card charge no sale took, that the store's compensation job (ADR-0016, step 3) could not
/// give back: the acquirer refused or did not answer. As the Edge reports it on check-in.
/// </summary>
internal sealed record OwedReversalReport(
    string ConcentratorId, string AcquirerNsu, string? AuthorizationCode, string Method, decimal Amount,
    DateTimeOffset AuthorizedAt, string? Problem);

/// <summary>One owed reversal as the back office sees it, with its deadline.</summary>
internal sealed record OwedReversalView(
    Guid DeviceId, Guid StoreId, string ConcentratorId, string AcquirerNsu, string? AuthorizationCode, string Method,
    decimal Amount, DateTimeOffset AuthorizedAt, string? Problem, DateTimeOffset FirstReportedAt, DateTimeOffset DueAt);

/// <summary>
/// The exception queue ADR-0016 asks for: card charges the store owes back to a customer and
/// could not refund by itself. Each check-in replaces what the device owes - a charge that
/// stops being reported was refunded by the store's own retries. The back office concludes
/// the rest by hand (the acquirer's portal, a Pix); the next check-in's answer tells the
/// store to stop trying, so the customer is never refunded twice.
/// </summary>
internal sealed class OwedReversals(DeviceDataSource db)
{
    /// <summary>The service level: a customer waits at most this long for money taken by mistake.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromDays(2);

    public const string Schema = """
        create table if not exists device_management.owed_reversals (
            tenant_id          uuid not null,
            device_id          uuid not null,
            store_id           uuid not null,
            concentrator_id    text not null,
            acquirer_nsu       text not null,
            authorization_code text,
            method             text not null,
            amount             numeric(12, 2) not null,
            authorized_at      timestamptz not null,
            problem            text,
            first_reported_at  timestamptz not null,
            last_reported_at   timestamptz not null,
            cleared_at         timestamptz,
            resolved_by        varchar(120),
            resolution         varchar(500),
            resolved_at        timestamptz,
            primary key (device_id, concentrator_id)
        );
        create index if not exists owed_reversals_open_ix on device_management.owed_reversals (tenant_id)
            where cleared_at is null and resolved_at is null;
        """;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// What the device owes now. New ones are queued, known ones refreshed; one it stopped
    /// reporting was refunded by the store itself and leaves the queue. Returns the ones the
    /// back office already concluded that the store still reports: the store must stop on them.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReportAsync(
        TenantId tenant, Guid device, Guid store, IReadOnlyList<OwedReversalReport> owed, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owed);
        await using var tx = await db.For(tenant).BeginAsync(ct);
        foreach (var o in owed)
        {
            await using var upsert = tx.Command("""
                insert into device_management.owed_reversals
                    (tenant_id, device_id, store_id, concentrator_id, acquirer_nsu, authorization_code, method, amount, authorized_at,
                     problem, first_reported_at, last_reported_at)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $11)
                on conflict (device_id, concentrator_id) do update set problem = $10, last_reported_at = $11, cleared_at = null
                """);
            upsert.Parameters.AddWithValue(tenant.Value);
            upsert.Parameters.AddWithValue(device);
            upsert.Parameters.AddWithValue(store);
            upsert.Parameters.AddWithValue(o.ConcentratorId);
            upsert.Parameters.AddWithValue(o.AcquirerNsu);
            upsert.Parameters.AddWithValue((object?)o.AuthorizationCode ?? DBNull.Value);
            upsert.Parameters.AddWithValue(o.Method);
            upsert.Parameters.AddWithValue(o.Amount);
            upsert.Parameters.AddWithValue(o.AuthorizedAt.ToUniversalTime());
            upsert.Parameters.AddWithValue((object?)Trim(o.Problem, 500) ?? DBNull.Value);
            upsert.Parameters.AddWithValue(at);
            await upsert.ExecuteNonQueryAsync(ct);
        }

        // Not reported any more: the store's own retry got the money back.
        await using (var cleared = tx.Command("""
            update device_management.owed_reversals set cleared_at = $2
            where device_id = $1 and cleared_at is null and not (concentrator_id = any($3))
            """))
        {
            cleared.Parameters.AddWithValue(device);
            cleared.Parameters.AddWithValue(at);
            cleared.Parameters.AddWithValue(owed.Select(o => o.ConcentratorId).ToArray());
            await cleared.ExecuteNonQueryAsync(ct);
        }

        var stop = new List<string>();
        await using (var resolved = tx.Command("""
            select concentrator_id from device_management.owed_reversals
            where device_id = $1 and resolved_at is not null and concentrator_id = any($2)
            """))
        {
            resolved.Parameters.AddWithValue(device);
            resolved.Parameters.AddWithValue(owed.Select(o => o.ConcentratorId).ToArray());
            await using var r = await resolved.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) stop.Add(r.GetString(0));
        }

        await tx.CommitAsync(ct);
        return stop;
    }

    public async Task<IReadOnlyList<OwedReversalView>> OpenAsync(TenantId tenant, CancellationToken ct = default)
    {
        await using var command = db.For(tenant).CreateCommand("""
            select device_id, store_id, concentrator_id, acquirer_nsu, authorization_code, method, amount, authorized_at, problem, first_reported_at
            from device_management.owed_reversals
            where tenant_id = $1 and cleared_at is null and resolved_at is null
            order by first_reported_at
            """);
        command.Parameters.AddWithValue(tenant.Value);
        var list = new List<OwedReversalView>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var first = r.GetFieldValue<DateTimeOffset>(9);
            list.Add(new OwedReversalView(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetString(5), r.GetDecimal(6), r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetString(8), first, first + Deadline));
        }

        return list;
    }

    /// <summary>The back office gave the money back another way. False when there is no such open reversal.</summary>
    public async Task<bool> ResolveAsync(
        TenantId tenant, Guid device, string concentratorId, string resolvedBy, string resolution, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var command = db.For(tenant).CreateCommand("""
            update device_management.owed_reversals set resolved_by = $4, resolution = $5, resolved_at = $6
            where tenant_id = $1 and device_id = $2 and concentrator_id = $3 and cleared_at is null and resolved_at is null
            """);
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(device);
        command.Parameters.AddWithValue(concentratorId);
        command.Parameters.AddWithValue(Trim(resolvedBy, 120)!);
        command.Parameters.AddWithValue(Trim(resolution, 500)!);
        command.Parameters.AddWithValue(at);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private static string? Trim(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
}

/// <summary>How the back office gave the money back; <see cref="OnBehalfOf"/> names the person behind a service account.</summary>
internal sealed record ResolveReversalRequest(string Resolution, string? OnBehalfOf = null);

internal static class OwedReversalEndpoints
{
    public static IEndpointRouteBuilder MapOwedReversalEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin/v1/reversals").RequireAuthorization("AdminOnly");

        admin.MapGet("/owed", async (OwedReversals reversals, RetailFlow.Api.Tenancy.RequestContext context, CancellationToken ct) =>
            Results.Ok(await reversals.OpenAsync(context.Tenant, ct)));

        admin.MapPost("/{deviceId:guid}/{concentratorId}/resolve", async (
            Guid deviceId, string concentratorId, ResolveReversalRequest body, HttpContext http, OwedReversals reversals,
            RetailFlow.Api.Tenancy.RequestContext context, TimeProvider time, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Resolution))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "payments.resolution_required",
                    detail: "Say how the customer got the money back (the acquirer's portal, a Pix, ...).");
            }

            var actor = EdgeCaller.ActorOf(http.User);
            var resolvedBy = string.IsNullOrWhiteSpace(body.OnBehalfOf) ? actor : $"{body.OnBehalfOf.Trim()} (via {actor})";
            return await reversals.ResolveAsync(context.Tenant, deviceId, concentratorId, resolvedBy, body.Resolution.Trim(), time.GetUtcNow(), ct)
                ? Results.NoContent()
                : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "payments.not_owed",
                    detail: "Nothing is owed on that charge any more: the store refunded it, or it was already concluded.");
        });

        return app;
    }
}
