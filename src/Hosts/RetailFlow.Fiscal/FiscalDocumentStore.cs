using Npgsql;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

/// <summary>
/// The cloud's index of fiscal documents (ADR-0006): key, numbering, what it refers to,
/// status and where the XML lives. The XML itself is in object storage, never here; a
/// document still in flight to SEFAZ is the one exception, and it leaves this table the
/// moment it is authorised and archived.
///
/// Partitioned by business date like every high-volume table (ADR-0010); the DEFAULT
/// partition catches whatever month the partition job has not created yet.
/// </summary>
public sealed class FiscalDocumentStore(NpgsqlDataSource db)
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
        await using var command = db.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>An NFC-e the store issued and SEFAZ authorised, now in the archive. A second report of the same key is a no-op.</summary>
    public async Task RecordAuthorizedNfceAsync(
        TenantId tenant, Guid storeId, AccessKey key, Guid saleId, DateTimeOffset issuedAt, string protocol, string xmlUri,
        CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand("""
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

    /// <summary>Where the authorised NFC-e of a sale is archived, or null while the store has not sent it yet.</summary>
    public async Task<string?> AuthorizedNfceOfSaleAsync(TenantId tenant, Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand("""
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
