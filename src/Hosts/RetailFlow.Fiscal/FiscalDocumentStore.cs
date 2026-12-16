using RetailFlow.Platform.Tenancy;
using Npgsql;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

/// <summary>A return NF-e as the index holds it. <see cref="PendingXml"/> is the signed document while it is still in flight.</summary>
public sealed record ReturnDocument(Guid Id, DateOnly BusinessDate, AccessKey Key, string Status, string? PendingXml, string? XmlUri);

/// <summary>
/// The cloud's index of fiscal documents (ADR-0006): key, numbering, what it refers to,
/// status and where the XML lives. The XML itself is in object storage, never here; a
/// document still in flight to SEFAZ is the one exception, and it leaves this table the
/// moment it is authorised and archived.
///
/// Partitioned by business date like every high-volume table (ADR-0010); the DEFAULT
/// partition catches whatever month the partition job has not created yet.
/// </summary>
public sealed class FiscalDocumentStore(TenantDatabase database)
{
    public const string Schema = """
        create schema if not exists fiscal;

        create table if not exists fiscal.documents (
            tenant_id      uuid        not null,
            id             uuid        not null,
            business_date  date        not null,
            created_at     timestamptz not null default now(),
            store_id       uuid        not null,
            model          smallint    not null check (model in (55, 65)),
            series         int         not null,
            number         bigint      not null,
            access_key     char(44),
            reference_kind text        not null check (reference_kind in ('sale', 'return', 'transfer', 'purchase')),
            reference_id   uuid        not null,
            emission_type  smallint    not null default 1,
            status         text        not null default 'pending'
                           check (status in ('pending', 'authorized', 'rejected',
                                             'cancelled', 'contingency_pending', 'indeterminate')),
            sefaz_status   varchar(3),
            sefaz_reason   text,
            protocol       varchar(15),
            xml_uri        text,
            pending_xml    text,
            transmitted_at timestamptz,
            authorized_at  timestamptz,
            deadline_at    timestamptz,
            primary key (tenant_id, id, business_date),
            constraint documents_number_ck check (number > 0),
            constraint documents_archived_ck check (status <> 'authorized' or (xml_uri is not null and pending_xml is null))
        ) partition by range (business_date);

        create table if not exists fiscal.documents_default partition of fiscal.documents default;

        create unique index if not exists documents_numbering_uk
            on fiscal.documents (tenant_id, store_id, model, series, number, business_date);
        create unique index if not exists documents_access_key_uk
            on fiscal.documents (tenant_id, access_key, business_date) where access_key is not null;
        create unique index if not exists documents_return_uk
            on fiscal.documents (tenant_id, reference_id, business_date) where reference_kind = 'return';
        create index if not exists documents_reference_ix
            on fiscal.documents (tenant_id, reference_kind, reference_id);
        """;

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var command = database.System.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>An NFC-e the store issued and SEFAZ authorised, now in the archive. A second report of the same key is a no-op.</summary>
    public async Task RecordAuthorizedNfceAsync(
        TenantId tenant, Guid storeId, AccessKey key, Guid saleId, DateTimeOffset issuedAt, string protocol, string xmlUri,
        CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand("""
            insert into fiscal.documents (tenant_id, id, business_date, store_id, model, series, number, access_key,
                                          reference_kind, reference_id, emission_type, status, protocol, xml_uri)
            values (@t, @id, @bd, @store, @model, @series, @number, @key, 'sale', @sale, @mode, 'authorized', @protocol, @uri)
            on conflict do nothing
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("bd", DateOnly.FromDateTime(issuedAt.DateTime)); // the store's local date
        command.Parameters.AddWithValue("store", storeId);
        command.Parameters.AddWithValue("model", (short)key.Model);
        command.Parameters.AddWithValue("series", key.Series);
        command.Parameters.AddWithValue("number", key.Number);
        command.Parameters.AddWithValue("key", key.Value);
        command.Parameters.AddWithValue("sale", saleId);
        command.Parameters.AddWithValue("mode", (short)key.Mode);
        command.Parameters.AddWithValue("protocol", protocol);
        command.Parameters.AddWithValue("uri", xmlUri);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The return NF-e of a return, in whatever state it reached, or null if none was numbered yet.</summary>
    public async Task<ReturnDocument?> ReturnDocumentAsync(TenantId tenant, Guid returnId, DateOnly businessDate, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand("""
            select id, access_key, status, pending_xml, xml_uri from fiscal.documents
            where tenant_id = @t and reference_kind = 'return' and reference_id = @r and business_date = @bd
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("r", returnId);
        command.Parameters.AddWithValue("bd", businessDate);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new ReturnDocument(
            reader.GetGuid(0), businessDate, AccessKey.Parse(reader.GetString(1)), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    /// <summary>
    /// Records a signed return NF-e before it goes to SEFAZ, so a crash mid-call finds it
    /// again instead of numbering a second one. If the same return was recorded meanwhile
    /// (the event delivered twice at once), that one wins and is returned.
    /// </summary>
    public async Task<ReturnDocument> AddReturnDocumentAsync(
        TenantId tenant, Guid storeId, Guid returnId, DateOnly businessDate, AccessKey key, string signedXml,
        CancellationToken cancellationToken = default)
    {
        await using (var command = database.For(tenant).CreateCommand("""
            insert into fiscal.documents (tenant_id, id, business_date, store_id, model, series, number, access_key,
                                          reference_kind, reference_id, status, pending_xml)
            values (@t, @id, @bd, @store, @model, @series, @number, @key, 'return', @r, 'pending', @xml)
            on conflict do nothing
            """))
        {
            command.Parameters.AddWithValue("t", tenant.Value);
            command.Parameters.AddWithValue("id", Guid.CreateVersion7());
            command.Parameters.AddWithValue("bd", businessDate);
            command.Parameters.AddWithValue("store", storeId);
            command.Parameters.AddWithValue("model", (short)key.Model);
            command.Parameters.AddWithValue("series", key.Series);
            command.Parameters.AddWithValue("number", key.Number);
            command.Parameters.AddWithValue("key", key.Value);
            command.Parameters.AddWithValue("r", returnId);
            command.Parameters.AddWithValue("xml", signedXml);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return await ReturnDocumentAsync(tenant, returnId, businessDate, cancellationToken)
            ?? throw new InvalidOperationException($"Return {returnId} has no fiscal document after inserting it.");
    }

    /// <summary>What SEFAZ said. Authorised means archived: the in-flight XML leaves the table in the same statement.</summary>
    public async Task MarkAsync(
        TenantId tenant, ReturnDocument document, string status, int? sefazStatus, string? reason, string? protocol = null, string? xmlUri = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        await using var command = database.For(tenant).CreateCommand("""
            update fiscal.documents
            set status = @s, sefaz_status = @c, sefaz_reason = @reason,
                protocol = coalesce(@p, protocol), xml_uri = coalesce(@u, xml_uri),
                pending_xml = case when @s = 'authorized' then null else pending_xml end,
                transmitted_at = coalesce(transmitted_at, now()),
                authorized_at = case when @s = 'authorized' then now() else authorized_at end
            where tenant_id = @t and id = @id and business_date = @bd
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("id", document.Id);
        command.Parameters.AddWithValue("bd", document.BusinessDate);
        command.Parameters.AddWithValue("s", status);
        command.Parameters.Add(new NpgsqlParameter<string?>("c", sefazStatus?.ToString("000", System.Globalization.CultureInfo.InvariantCulture)));
        command.Parameters.Add(new NpgsqlParameter<string?>("reason", reason));
        command.Parameters.Add(new NpgsqlParameter<string?>("p", protocol));
        command.Parameters.Add(new NpgsqlParameter<string?>("u", xmlUri));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Where the authorised NFC-e of a sale is archived, or null while the store has not sent it yet.</summary>
    /// <summary>The sale's NFC-e was cancelled, and no other authorised one replaced it.</summary>
    public async Task<bool> SaleNfceCancelledAsync(TenantId tenant, Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand("""
            select coalesce(bool_or(status = 'cancelled') and not bool_or(status = 'authorized'), false) from fiscal.documents
            where tenant_id = @t and reference_kind = 'sale' and reference_id = @sale and model = 65
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("sale", saleId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<string?> AuthorizedNfceOfSaleAsync(TenantId tenant, Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(tenant).CreateCommand("""
            select xml_uri from fiscal.documents
            where tenant_id = @t and reference_kind = 'sale' and reference_id = @sale and model = 65 and status = 'authorized'
            order by created_at desc
            limit 1
            """);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("sale", saleId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}
