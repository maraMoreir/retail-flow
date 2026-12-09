using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Sales.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialSales : Migration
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
create schema if not exists sales;

create table sales.sales (
    tenant_id           uuid           not null,
    id                  uuid           not null,
    business_date       date           not null,
    store_id            uuid           not null,
    register_id         text           not null,
    tran_seq            bigint         not null check (tran_seq > 0),
    session_id          uuid           not null,
    operator_id         uuid           not null,
    status              text           not null check (status in ('open', 'completed', 'cancelled')),
    currency            varchar(3)     not null,
    gross_amount        numeric(15,2)  not null check (gross_amount >= 0),
    discount_amount     numeric(15,2)  not null check (discount_amount >= 0),
    sale_discount       numeric(15,2)  not null check (sale_discount >= 0),
    net_amount          numeric(15,2)  not null check (net_amount >= 0),
    change_amount       numeric(15,2)  not null check (change_amount >= 0),
    started_at          timestamptz    not null,
    completed_at        timestamptz,
    cancelled_at        timestamptz,
    cancellation_reason text,
    tenders             jsonb          not null,
    constraint ""PK_sales"" primary key (tenant_id, id, business_date),
    constraint sales_natural_key_uk unique (tenant_id, store_id, business_date, register_id, tran_seq),
    constraint sales_completed_ck check ((status = 'completed') = (completed_at is not null))
) partition by range (business_date);

create table sales.sales_2026_11 partition of sales.sales for values from ('2026-11-01') to ('2026-12-01');
create table sales.sales_2026_12 partition of sales.sales for values from ('2026-12-01') to ('2027-01-01');
create table sales.sales_default partition of sales.sales default;

create table sales.sale_items (
    tenant_id           uuid           not null,
    id                  uuid           not null,
    business_date       date           not null,
    sale_id             uuid           not null,
    line_number         int            not null,
    product_code        varchar(64)    not null,
    quantity            numeric(15,4)  not null check (quantity > 0),
    unit_price          numeric(21,10) not null check (unit_price >= 0),
    line_discount       numeric(15,2)  not null check (line_discount >= 0),
    allocated_discount  numeric(15,2)  not null check (allocated_discount >= 0),
    net_amount          numeric(15,2)  not null check (net_amount >= 0),
    cancelled           boolean        not null,
    cancellation_reason text,
    constraint ""PK_sale_items"" primary key (tenant_id, id, business_date),
    constraint sale_items_line_uk unique (tenant_id, sale_id, line_number, business_date),
    constraint ""FK_sale_items_sales_tenant_id_sale_id_business_date""
        foreign key (tenant_id, sale_id, business_date) references sales.sales (tenant_id, id, business_date) on delete cascade
) partition by range (business_date);

create table sales.sale_items_2026_11 partition of sales.sale_items for values from ('2026-11-01') to ('2026-12-01');
create table sales.sale_items_2026_12 partition of sales.sale_items for values from ('2026-12-01') to ('2027-01-01');
create table sales.sale_items_default partition of sales.sale_items default;

create index ""IX_sale_items_tenant_id_sale_id_business_date"" on sales.sale_items (tenant_id, sale_id, business_date);
create index sales_session_ix on sales.sales (tenant_id, session_id);
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"drop table sales.sale_items; drop table sales.sales;");
        }
    }
}
