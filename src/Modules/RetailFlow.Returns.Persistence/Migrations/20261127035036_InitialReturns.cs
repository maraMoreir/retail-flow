using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Returns.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialReturns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Hand-written: EF cannot create partitioned tables. The model (snapshot) is
            // EF's; the DDL is the same tables PARTITION BY RANGE (business_date), as in
            // docs/DesignDocs/schema-v1.sql (ADR-0010, ADR-0017), with a DEFAULT partition so
            // no business date is ever rejected.
            migrationBuilder.Sql(@"
create schema if not exists returns;

create table returns.returns (
    tenant_id      uuid           not null,
    id             uuid           not null,
    business_date  date           not null,
    store_id       uuid           not null,
    sale_id        uuid           not null,
    session_id     uuid           not null,
    sale_key       varchar(200)   not null,
    exchange_id    uuid,
    operator_id    uuid           not null,
    approved_by    uuid,
    status         varchar(20)    not null check (status in ('completed')),
    currency       varchar(3)     not null,
    total          numeric(15,2)  not null,
    opened_at      timestamptz    not null,
    completed_at   timestamptz,
    constraint ""PK_returns"" primary key (tenant_id, id, business_date),
    constraint returns_total_ck check (total > 0),
    -- The manager approves someone else's return, never their own (ADR-0017).
    constraint returns_approval_ck check (approved_by is null or approved_by <> operator_id)
) partition by range (business_date);

create table returns.returns_2026_11 partition of returns.returns for values from ('2026-11-01') to ('2026-12-01');
create table returns.returns_2026_12 partition of returns.returns for values from ('2026-12-01') to ('2027-01-01');
create table returns.returns_default partition of returns.returns default;

create index returns_sale_ix on returns.returns (tenant_id, sale_id);
create index returns_exchange_ix on returns.returns (tenant_id, exchange_id) where exchange_id is not null;

create table returns.return_items (
    tenant_id      uuid           not null,
    return_id      uuid           not null,
    business_date  date           not null,
    item_number    int            not null,
    sale_line      int            not null,
    product_code   varchar(64)    not null,
    quantity       numeric(15,4)  not null,
    reason         varchar(20)    not null,
    to_quarantine  boolean        not null,
    refund         numeric(15,2)  not null,
    constraint ""PK_return_items"" primary key (tenant_id, return_id, item_number, business_date),
    constraint return_items_quantity_ck check (quantity > 0),
    constraint return_items_reason_ck check (reason in ('defect', 'regret', 'divergence', 'warranty')),
    -- A defect never goes back to sellable stock (ADR-0017): the row cannot say otherwise.
    constraint return_items_quarantine_ck check (reason <> 'defect' or to_quarantine),
    constraint ""FK_return_items_returns_tenant_id_return_id_business_date"" foreign key (tenant_id, return_id, business_date)
        references returns.returns (tenant_id, id, business_date) on delete cascade
) partition by range (business_date);

create table returns.return_items_2026_11 partition of returns.return_items for values from ('2026-11-01') to ('2026-12-01');
create table returns.return_items_2026_12 partition of returns.return_items for values from ('2026-12-01') to ('2027-01-01');
create table returns.return_items_default partition of returns.return_items default;

create table returns.return_refunds (
    tenant_id      uuid           not null,
    return_id      uuid           not null,
    business_date  date           not null,
    payment_index  int            not null,
    method         varchar(20)    not null check (method in ('cash', 'credit', 'debit', 'pix', 'voucher', 'store_credit')),
    amount         numeric(15,2)  not null,
    constraint ""PK_return_refunds"" primary key (tenant_id, return_id, payment_index, business_date),
    constraint return_refunds_amount_ck check (amount > 0),
    constraint ""FK_return_refunds_returns_tenant_id_return_id_business_date"" foreign key (tenant_id, return_id, business_date)
        references returns.returns (tenant_id, id, business_date) on delete cascade
) partition by range (business_date);

create table returns.return_refunds_2026_11 partition of returns.return_refunds for values from ('2026-11-01') to ('2026-12-01');
create table returns.return_refunds_2026_12 partition of returns.return_refunds for values from ('2026-12-01') to ('2027-01-01');
create table returns.return_refunds_default partition of returns.return_refunds default;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"drop table returns.return_refunds; drop table returns.return_items; drop table returns.returns;");
        }
    }
}
