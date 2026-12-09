using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Payments.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialPayments : Migration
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
create schema if not exists payments;

create table payments.transactions (
    tenant_id          uuid           not null,
    id                 uuid           not null,
    business_date      date           not null,
    sale_id            uuid,
    return_id          uuid,
    method             text           not null check (method in ('cash', 'credit', 'debit', 'pix', 'voucher', 'store_credit')),
    status             text           not null check (status in ('pending', 'approved', 'declined', 'refunded', 'refund_failed')),
    installments       int            not null check (installments >= 1),
    created_at         timestamptz    not null,
    refunded_at        timestamptz,
    amount             numeric(15,2)  not null check (amount > 0),
    currency           varchar(3)     not null,
    acquirer_nsu       text,
    tef_transaction_id text,
    authorization_code text,
    constraint ""PK_transactions"" primary key (tenant_id, id, business_date),
    constraint transactions_reference_ck check ((sale_id is not null) <> (return_id is not null)),
    -- Card and voucher carry both TEF ids, or neither.
    constraint transactions_tef_pair_ck check ((acquirer_nsu is null) = (tef_transaction_id is null))
) partition by range (business_date);

create table payments.transactions_2026_11 partition of payments.transactions for values from ('2026-11-01') to ('2026-12-01');
create table payments.transactions_2026_12 partition of payments.transactions for values from ('2026-12-01') to ('2027-01-01');
create table payments.transactions_default partition of payments.transactions default;

create index transactions_sale_ix on payments.transactions (tenant_id, sale_id) where sale_id is not null;
-- The same authorization cannot be recorded twice, whatever the idempotency key says.
create unique index transactions_nsu_uk on payments.transactions (tenant_id, acquirer_nsu, business_date) where acquirer_nsu is not null;
create unique index transactions_tef_uk on payments.transactions (tenant_id, tef_transaction_id, business_date) where tef_transaction_id is not null;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"drop table payments.transactions;");
        }
    }
}
