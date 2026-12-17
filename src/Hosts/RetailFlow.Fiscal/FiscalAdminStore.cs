using RetailFlow.Platform.Tenancy;
using Npgsql;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.SharedKernel.Identity;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;

namespace RetailFlow.Fiscal.Host;

/// <summary>A fiscal document as the back office lists it.</summary>
public sealed record FiscalDocumentRow(
    Guid Id, DateOnly BusinessDate, DateTimeOffset CreatedAt, Guid StoreId, int Model, int Series, long Number, string? AccessKey,
    string ReferenceKind, string Status, string? SefazStatus, string? SefazReason, string? Protocol, string? XmlUri,
    DateTimeOffset? CancelledAt, string? CancelProtocol, string? CancelReason);

/// <summary>A range of numbers SEFAZ accepted as never to be used.</summary>
public sealed record InutilizationRow(
    Guid Id, DateTimeOffset CreatedAt, string Cnpj, int StateCode, int Model, int Series, long First, long Last, string Reason,
    string Protocol, string XmlUri, string RequestedBy);

/// <summary>
/// The back office's side of the fiscal index (ADR-0006): finding a document, recording a
/// cancellation done by hand, and the inutilizações - each with the SEFAZ protocol and the
/// archived XML that prove it.
/// </summary>
public sealed class FiscalAdminStore(TenantDatabase database, IWolverineRuntime? messaging = null)
{
    public const string Schema = """
        alter table fiscal.documents add column if not exists cancelled_at    timestamptz;
        alter table fiscal.documents add column if not exists cancel_protocol varchar(15);
        alter table fiscal.documents add column if not exists cancel_reason   text;
        alter table fiscal.documents add column if not exists cancel_xml_uri  text;
        alter table fiscal.documents add column if not exists cancelled_by    text;

        create table if not exists fiscal.inutilizations (
            tenant_id    uuid        not null,
            id           uuid        not null primary key,
            created_at   timestamptz not null default now(),
            cnpj         char(14)    not null,
            state_code   smallint    not null,
            model        smallint    not null check (model in (55, 65)),
            series       int         not null,
            first_number bigint      not null,
            last_number  bigint      not null,
            reason       text        not null,
            protocol     varchar(15) not null,
            xml_uri      text        not null,
            requested_by text        not null,
            constraint inutilizations_range_ck check (first_number > 0 and last_number >= first_number)
        );
        create index if not exists inutilizations_numbering_ix
            on fiscal.inutilizations (tenant_id, cnpj, model, series, first_number);
        """;

    private const string Columns = """
        id, business_date, created_at, store_id, model, series, number, access_key, reference_kind, status,
        sefaz_status, sefaz_reason, protocol, xml_uri, cancelled_at, cancel_protocol, cancel_reason
        """;

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var command = database.System.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Most recent first. <paramref name="search"/> matches the access key (any part of it) or the number.</summary>
    public async Task<(IReadOnlyList<FiscalDocumentRow> Items, int Total)> SearchAsync(
        TenantId tenant, string? search, string? status, int skip, int take, CancellationToken cancellationToken = default)
    {
        var digits = new string((search ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        await using var command = database.For(tenant).CreateCommand($"""
            select {Columns}, count(*) over() from fiscal.documents
            where tenant_id = @t
              and (@status::text is null or status = @status)
              and (@q::text is null or access_key like '%' || @q || '%' or number::text = @q)
            order by created_at desc, number desc
            offset @skip limit @take
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.Add(new NpgsqlParameter<string?>("status", string.IsNullOrWhiteSpace(status) ? null : status));
        command.Parameters.Add(new NpgsqlParameter<string?>("q", digits.Length == 0 ? null : digits));
        command.Parameters.AddWithValue("skip", skip);
        command.Parameters.AddWithValue("take", take);

        var items = new List<FiscalDocumentRow>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(Row(reader));
            total = (int)reader.GetInt64(17);
        }

        return (items, total);
    }

    public async Task<FiscalDocumentRow?> DocumentAsync(TenantId tenant, Guid id, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand($"select {Columns} from fiscal.documents where tenant_id = @t and id = @id");
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Row(reader) : null;
    }

    /// <summary>Only an authorised document becomes cancelled; false when it was not (any more) authorised.</summary>
    /// <summary>
    /// Records the cancellation and, for a sale's NFC-e, publishes <see cref="RetailFlow.Contracts.Fiscal.NfceCancelledV1"/>
    /// through the outbox in the same transaction: the sale is never left counted without anyone
    /// being told (ADR-0016, step 5). False when the document was no longer authorised.
    /// </summary>
    public async Task<bool> MarkCancelledAsync(
        TenantId tenant, FiscalDocumentRow document, string protocol, string reason, string xmlUri, string by, DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        await using var tx = await database.For(tenant).BeginAsync(cancellationToken);
        MessageContext? outbox = null;
        if (messaging is not null)
        {
            outbox = new MessageContext(messaging);
            await outbox.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction((IMessageDatabase)messaging.Storage, tx.Transaction));
        }

        Guid? sale = null;
        var cancelled = false;
        await using (var command = tx.Command("""
            update fiscal.documents
            set status = 'cancelled', cancelled_at = @at, cancel_protocol = @p, cancel_reason = @reason,
                cancel_xml_uri = @uri, cancelled_by = @by
            where tenant_id = @t and id = @id and business_date = @bd and status = 'authorized'
            returning reference_kind, reference_id
            """))
        {
            command.Parameters.AddWithValue("t", tenant.Value);
            command.Parameters.AddWithValue("id", document.Id);
            command.Parameters.AddWithValue("bd", document.BusinessDate);
            command.Parameters.AddWithValue("at", at.ToUniversalTime());
            command.Parameters.AddWithValue("p", protocol);
            command.Parameters.AddWithValue("reason", reason);
            command.Parameters.AddWithValue("uri", xmlUri);
            command.Parameters.AddWithValue("by", by);
            await using var r = await command.ExecuteReaderAsync(cancellationToken);
            if (await r.ReadAsync(cancellationToken))
            {
                cancelled = true;
                if (r.GetString(0) == "sale" && !r.IsDBNull(1)) sale = r.GetGuid(1);
            }
        }

        if (cancelled && sale is { } saleId && document.Model == 65 && outbox is not null)
        {
            await outbox.PublishAsync(new RetailFlow.Contracts.Fiscal.NfceCancelledV1(
                Guid.CreateVersion7(), tenant.Value, document.StoreId, saleId, document.BusinessDate, document.AccessKey ?? string.Empty,
                at.ToUniversalTime(), by, reason));
        }

        await tx.CommitAsync(cancellationToken);
        if (outbox is not null) await outbox.FlushOutgoingMessagesAsync();
        return cancelled;
    }

    /// <summary>Numbers of the range that a document already carries - those can never be inutilised.</summary>
    public async Task<IReadOnlyList<long>> NumbersInUseAsync(
        TenantId tenant, string cnpj, int model, int series, long first, long last, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand("""
            select distinct number from fiscal.documents
            where tenant_id = @t and model = @m and series = @s and number between @first and @last
              and substr(access_key, 7, 14) = @cnpj
            order by number
            limit 20
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("m", (short)model);
        command.Parameters.AddWithValue("s", series);
        command.Parameters.AddWithValue("first", first);
        command.Parameters.AddWithValue("last", last);
        command.Parameters.AddWithValue("cnpj", cnpj);
        var numbers = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) numbers.Add(reader.GetInt64(0));
        return numbers;
    }

    public async Task RecordInutilizationAsync(TenantId tenant, InutilizationRow row, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var command = database.For(tenant).CreateCommand("""
            insert into fiscal.inutilizations (tenant_id, id, created_at, cnpj, state_code, model, series, first_number, last_number,
                                               reason, protocol, xml_uri, requested_by)
            values (@t, @id, @at, @cnpj, @uf, @m, @s, @first, @last, @reason, @p, @uri, @by)
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("id", row.Id);
        command.Parameters.AddWithValue("at", row.CreatedAt.ToUniversalTime());
        command.Parameters.AddWithValue("cnpj", row.Cnpj);
        command.Parameters.AddWithValue("uf", (short)row.StateCode);
        command.Parameters.AddWithValue("m", (short)row.Model);
        command.Parameters.AddWithValue("s", row.Series);
        command.Parameters.AddWithValue("first", row.First);
        command.Parameters.AddWithValue("last", row.Last);
        command.Parameters.AddWithValue("reason", row.Reason);
        command.Parameters.AddWithValue("p", row.Protocol);
        command.Parameters.AddWithValue("uri", row.XmlUri);
        command.Parameters.AddWithValue("by", row.RequestedBy);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(IReadOnlyList<InutilizationRow> Items, int Total)> InutilizationsAsync(
        TenantId tenant, int skip, int take, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand("""
            select id, created_at, cnpj, state_code, model, series, first_number, last_number, reason, protocol, xml_uri, requested_by,
                   count(*) over()
            from fiscal.inutilizations where tenant_id = @t
            order by created_at desc
            offset @skip limit @take
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("skip", skip);
        command.Parameters.AddWithValue("take", take);
        var items = new List<InutilizationRow>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new InutilizationRow(
                reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2), reader.GetInt16(3), reader.GetInt16(4),
                reader.GetInt32(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetString(8), reader.GetString(9),
                reader.GetString(10), reader.GetString(11)));
            total = (int)reader.GetInt64(12);
        }

        return (items, total);
    }

    private static FiscalDocumentRow Row(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetFieldValue<DateOnly>(1), r.GetFieldValue<DateTimeOffset>(2), r.GetGuid(3), r.GetInt16(4), r.GetInt32(5),
        r.GetInt64(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8), r.GetString(9),
        r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12),
        r.IsDBNull(13) ? null : r.GetString(13), r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14),
        r.IsDBNull(15) ? null : r.GetString(15), r.IsDBNull(16) ? null : r.GetString(16));
}
