using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.StockLedger.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialStockLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Hand-written: EF cannot create partitioned tables. The model (snapshot) is
            // EF's; the DDL is the same tables PARTITION BY RANGE (business_date), as in
            // docs/DesignDocs/schema-v1.sql. Monthly partitions here for the near term plus
            // a DEFAULT one so no business date is ever rejected; in production pg_partman
            // creates them ahead (ADR-0010).
            migrationBuilder.Sql(@"
create schema if not exists stock_ledger;

create table stock_ledger.movements (
    tenant_id     uuid           not null,
    id            uuid           not null,
    business_date date           not null,
    occurred_at   timestamptz    not null,
    store_id      uuid           not null,
    product_code  varchar(64)    not null,
    location      text           not null check (location in ('sales_floor', 'quarantine', 'transit')),
    kind          text           not null check (kind in ('sale', 'purchase', 'adjustment', 'transfer_in', 'transfer_out', 'return', 'loss')),
    quantity      numeric(15,4)  not null check (quantity <> 0),
    reference_id  uuid           not null,
    reason        text,
    constraint ""PK_movements"" primary key (tenant_id, id, business_date)
) partition by range (business_date);

create table stock_ledger.movements_2026_11 partition of stock_ledger.movements for values from ('2026-11-01') to ('2026-12-01');
create table stock_ledger.movements_2026_12 partition of stock_ledger.movements for values from ('2026-12-01') to ('2027-01-01');
create table stock_ledger.movements_default partition of stock_ledger.movements default;

create index movements_balance_ix on stock_ledger.movements (tenant_id, store_id, product_code, business_date, occurred_at);

-- Append-only (ADR-0007): a correction is a new movement, never an edit.
create function stock_ledger.reject_mutation() returns trigger language plpgsql as $$
begin
    raise exception 'stock_ledger.movements is append-only: % is not allowed', tg_op
        using errcode = 'restrict_violation';
end $$;

create trigger movements_append_only
    before update or delete on stock_ledger.movements
    for each row execute function stock_ledger.reject_mutation();
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"drop table stock_ledger.movements; drop function stock_ledger.reject_mutation();");
        }
    }
}
