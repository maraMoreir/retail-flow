-- =============================================================================
-- Provas do schema-v1.sql contra um PostgreSQL real.
--
-- Cada bloco tenta VIOLAR uma decisão de arquitetura e exige que o banco recuse.
-- Roda numa transação desfeita no fim: não deixa dado nenhum.
--
--   docker compose exec -T postgres psql -U retailflow -d <banco> -v ON_ERROR_STOP=1 < schema-checks.sql
--
-- Saída esperada: uma linha "ok:" por verificação e, no fim, "TODAS AS VERIFICACOES PASSARAM".
-- =============================================================================
\set ON_ERROR_STOP on
begin;

-- Helper: executa um comando que DEVE falhar com o SQLSTATE esperado.
create function pg_temp.must_fail(label text, cmd text, expected_state text) returns void
language plpgsql as $$
begin
    begin
        execute cmd;
    exception when others then
        if sqlstate = expected_state then
            raise notice 'ok: % (recusado com %)', label, sqlstate;
            return;
        end if;
        raise exception 'FALHOU: % - erro inesperado % (%)', label, sqlstate, sqlerrm;
    end;
    raise exception 'FALHOU: % - o banco ACEITOU o que devia recusar', label;
end $$;

-- ---------------------------------------------------------------- dados base
insert into shared.tenants (id, name, document)
    values ('00000000-0000-0000-0000-00000000000a', 'Rede Demo', '00000000000191');
insert into shared.stores (tenant_id, id, code, name, document, state_code)
    values ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-0000000000a1', '042', 'Loja 42', '00000000000272', 'SP');

-- ---------------------------------------------------------------- 1. chave natural (C4 p.12)
insert into sales.sales (tenant_id, id, business_date, store_id, register_id, tran_seq, session_id, operator_id)
values ('00000000-0000-0000-0000-00000000000a', gen_random_uuid(), '2026-11-14', '00000000-0000-0000-0000-0000000000a1',
        '003', 1457, gen_random_uuid(), gen_random_uuid());

select pg_temp.must_fail(
  'mesma loja + dia + caixa + sequencia nao pode repetir',
  $q$insert into sales.sales (tenant_id, id, business_date, store_id, register_id, tran_seq, session_id, operator_id)
     values ('00000000-0000-0000-0000-00000000000a', gen_random_uuid(), '2026-11-14', '00000000-0000-0000-0000-0000000000a1',
             '003', 1457, gen_random_uuid(), gen_random_uuid())$q$,
  '23505');

-- Particionar o recurso: a MESMA sequência em outro caixa é outra transação.
insert into sales.sales (tenant_id, id, business_date, store_id, register_id, tran_seq, session_id, operator_id)
values ('00000000-0000-0000-0000-00000000000a', gen_random_uuid(), '2026-11-14', '00000000-0000-0000-0000-0000000000a1',
        '004', 1457, gen_random_uuid(), gen_random_uuid());
do $$ begin raise notice 'ok: mesma sequencia em outro caixa e aceita (sem coordenacao)'; end $$;

select pg_temp.must_fail('sequencia e 1-based',
  $q$insert into sales.sales (tenant_id, id, business_date, store_id, register_id, tran_seq, session_id, operator_id)
     values ('00000000-0000-0000-0000-00000000000a', gen_random_uuid(), '2026-11-14', '00000000-0000-0000-0000-0000000000a1',
             '003', 0, gen_random_uuid(), gen_random_uuid())$q$, '23514');

-- ---------------------------------------------------------------- 2. dia de movimento != relogio (C4 p.08)
-- Venda registrada as 00:30 do dia 15 pertence ao dia 14: cai na particao pelo business_date.
do $$
declare part text;
begin
    insert into sales.sales (tenant_id, id, business_date, started_at, store_id, register_id, tran_seq, session_id, operator_id)
    values ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-0000000000b1', '2026-11-30',
            '2026-12-01 00:30:00-03', '00000000-0000-0000-0000-0000000000a1', '003', 9001,
            gen_random_uuid(), gen_random_uuid());
    select tableoid::regclass::text into part from sales.sales where id = '00000000-0000-0000-0000-0000000000b1';
    if part <> 'sales.sales_2026_11' then
        raise exception 'FALHOU: venda de 01/12 00:30 com dia de movimento 30/11 foi para %', part;
    end if;
    raise notice 'ok: venda de 01/12 00:30 com dia de movimento 30/11 fica na particao de novembro';
end $$;

-- ---------------------------------------------------------------- 3. item herda o dia da venda
select pg_temp.must_fail('item com dia de movimento diferente da venda nao tem pai',
  $q$insert into sales.sale_items (tenant_id, business_date, sale_id, line_number, product_code, quantity, unit_price, net_amount)
     values ('00000000-0000-0000-0000-00000000000a', '2026-11-29', '00000000-0000-0000-0000-0000000000b1',
             1, '7891000100103', 1, 10, 10)$q$, '23503');

insert into sales.sale_items (tenant_id, business_date, sale_id, line_number, product_code, quantity, unit_price, net_amount)
values ('00000000-0000-0000-0000-00000000000a', '2026-11-30', '00000000-0000-0000-0000-0000000000b1', 1, '7891000100103', 1, 10, 10);
select pg_temp.must_fail('mesma linha duas vezes na mesma venda',
  $q$insert into sales.sale_items (tenant_id, business_date, sale_id, line_number, product_code, quantity, unit_price, net_amount)
     values ('00000000-0000-0000-0000-00000000000a', '2026-11-30', '00000000-0000-0000-0000-0000000000b1', 1, '7891000100103', 1, 10, 10)$q$,
  '23505');

-- ---------------------------------------------------------------- 4. TEF: o estorno usa o id do concentrador
insert into payments.transactions (tenant_id, business_date, sale_id, method, amount, acquirer_nsu, tef_transaction_id)
values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', gen_random_uuid(), 'credit', 50, '123456', 'SITEF-77');
select pg_temp.must_fail('id do concentrador TEF nao repete',
  $q$insert into payments.transactions (tenant_id, business_date, sale_id, method, amount, acquirer_nsu, tef_transaction_id)
     values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', gen_random_uuid(), 'credit', 50, '999999', 'SITEF-77')$q$,
  '23505');

-- ---------------------------------------------------------------- 5. hierarquia de parametro (C4 p.11)
select pg_temp.must_fail('parametro de loja sem loja e escopo invalido',
  $q$insert into shared.parameters (tenant_id, key, level, value, valid_from)
     values ('00000000-0000-0000-0000-00000000000a', 'floor_limit', 2, '200', now())$q$, '23514');
select pg_temp.must_fail('parametro nao pode ter dois escopos',
  $q$insert into shared.parameters (tenant_id, key, level, store_id, device_id, value, valid_from)
     values ('00000000-0000-0000-0000-00000000000a', 'floor_limit', 2, gen_random_uuid(), gen_random_uuid(), '200', now())$q$,
  '23514');
insert into shared.parameters (tenant_id, key, level, value, valid_from)
values ('00000000-0000-0000-0000-00000000000a', 'floor_limit', 0, '150', now());
do $$ begin raise notice 'ok: parametro de rede aceito'; end $$;

-- ---------------------------------------------------------------- 6. identidade do dispositivo (ADR-0026)
select pg_temp.must_fail('dispositivo revogado precisa de data de revogacao',
  $q$insert into shared.devices (tenant_id, store_id, kind, status)
     values ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-0000000000a1', 'store_edge', 'revoked')$q$,
  '23514');

-- ---------------------------------------------------------------- 7. idempotencia escopada por tenant (ADR-0004)
insert into shared.tenants (id, name, document)
    values ('00000000-0000-0000-0000-00000000000b', 'Outra Rede', '00000000000353');
insert into shared.idempotency_keys (tenant_id, key, endpoint, request_hash, expires_at)
values ('00000000-0000-0000-0000-00000000000a', '11111111-1111-1111-1111-111111111111', 'POST /sales', '\x01', now() + interval '7 days'),
       ('00000000-0000-0000-0000-00000000000b', '11111111-1111-1111-1111-111111111111', 'POST /sales', '\x02', now() + interval '7 days');
do $$ begin raise notice 'ok: mesma chave de idempotencia em tenants diferentes nao colide'; end $$;
select pg_temp.must_fail('mesma chave no mesmo tenant nao entra duas vezes, em qualquer instante',
  $q$insert into shared.idempotency_keys (tenant_id, key, endpoint, request_hash, created_at, expires_at)
     values ('00000000-0000-0000-0000-00000000000a', '11111111-1111-1111-1111-111111111111', 'POST /sales', '\x01',
             now() + interval '1 day', now() + interval '8 days')$q$, '23505');

-- ---------------------------------------------------------------- 7.1 ledger append-only (ADR-0007)
insert into stock_ledger.movements (tenant_id, business_date, store_id, product_code, kind, quantity, reference_id)
values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', '00000000-0000-0000-0000-0000000000a1', '7891000100103',
        'sale', -2, gen_random_uuid());
select pg_temp.must_fail('movimento de estoque nao se edita',
  $q$update stock_ledger.movements set quantity = -1 where product_code = '7891000100103'$q$, '23001');
select pg_temp.must_fail('movimento de estoque nao se apaga',
  $q$delete from stock_ledger.movements where product_code = '7891000100103'$q$, '23001');

-- ---------------------------------------------------------------- 7.2 TEF: os dois ids, ou nenhum
select pg_temp.must_fail('cartao com NSU e sem id do concentrador nao tem como estornar',
  $q$insert into payments.transactions (tenant_id, business_date, sale_id, method, amount, acquirer_nsu)
     values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', gen_random_uuid(), 'debit', 10, '555')$q$, '23514');

-- ---------------------------------------------------------------- 8. catalogo e replica (ADR-0020)
select pg_temp.must_fail('produto sem codigo do ERP nao entra na replica',
  $q$insert into store_catalog.products (tenant_id, sku, description, replicated_at)
     values ('00000000-0000-0000-0000-00000000000a', 'SKU-1', 'Cafe', now())$q$, '23502');

-- ---------------------------------------------------------------- 8b. devolucao (ADR-0017)
insert into returns.returns (tenant_id, id, business_date, store_id, sale_id, session_id, sale_key, operator_id, status, currency, total, opened_at)
values ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-0000000000e1', '2026-11-14',
        '00000000-0000-0000-0000-0000000000a1', gen_random_uuid(), gen_random_uuid(), 'k', '00000000-0000-0000-0000-0000000000b1',
        'completed', 'BRL', 10, now());

select pg_temp.must_fail('item com defeito nao volta ao estoque vendavel',
  $q$insert into returns.return_items (tenant_id, return_id, business_date, item_number, sale_line, product_code, quantity, reason, to_quarantine, refund)
     values ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-0000000000e1', '2026-11-14', 1, 1, 'SKU-1', 1, 'defect', false, 10)$q$, '23514');

select pg_temp.must_fail('operador nao aprova a propria devolucao',
  $q$insert into returns.returns (tenant_id, id, business_date, store_id, sale_id, session_id, sale_key, operator_id, approved_by, status, currency, total, opened_at)
     values ('00000000-0000-0000-0000-00000000000a', gen_random_uuid(), '2026-11-14', '00000000-0000-0000-0000-0000000000a1',
             gen_random_uuid(), gen_random_uuid(), 'k', '00000000-0000-0000-0000-0000000000b1', '00000000-0000-0000-0000-0000000000b1',
             'completed', 'BRL', 10, now())$q$, '23514');

select pg_temp.must_fail('devolucao nao e venda negativa',
  $q$insert into returns.returns (tenant_id, id, business_date, store_id, sale_id, session_id, sale_key, operator_id, status, currency, total, opened_at)
     values ('00000000-0000-0000-0000-00000000000a', gen_random_uuid(), '2026-11-14', '00000000-0000-0000-0000-0000000000a1',
             gen_random_uuid(), gen_random_uuid(), 'k', gen_random_uuid(), 'completed', 'BRL', -10, now())$q$, '23514');

-- ---------------------------------------------------------------- 8c. documento fiscal arquivado (ADR-0006)
select pg_temp.must_fail('documento autorizado sem XML no arquivo',
  $q$insert into fiscal.documents (tenant_id, business_date, store_id, model, series, number, reference_kind, reference_id, status)
     values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', '00000000-0000-0000-0000-0000000000a1', 65, 1, 1, 'sale', gen_random_uuid(), 'authorized')$q$, '23514');

insert into fiscal.documents (tenant_id, business_date, store_id, model, series, number, reference_kind, reference_id, status)
values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', '00000000-0000-0000-0000-0000000000a1', 55, 2, 1, 'return',
        '00000000-0000-0000-0000-0000000000e1', 'pending');

select pg_temp.must_fail('uma devolucao, uma NF-e',
  $q$insert into fiscal.documents (tenant_id, business_date, store_id, model, series, number, reference_kind, reference_id, status)
     values ('00000000-0000-0000-0000-00000000000a', '2026-11-14', '00000000-0000-0000-0000-0000000000a1', 55, 2, 2, 'return',
             '00000000-0000-0000-0000-0000000000e1', 'pending')$q$, '23505');

-- ---------------------------------------------------------------- 9. nenhuma outbox propria (ADR-0003)
do $$
declare n int;
begin
    select count(*) into n from information_schema.tables
     where table_name like '%outbox%' or table_name like '%inbox%';
    if n > 0 then raise exception 'FALHOU: % tabela(s) de outbox/inbox propria(s) - o Wolverine ja fornece', n; end if;
    raise notice 'ok: nenhuma outbox propria; a do Wolverine e a unica';
end $$;

-- ---------------------------------------------------------------- 10. um schema por modulo (ADR-0001)
do $$
declare faltando text;
begin
    select string_agg(s, ', ') into faltando
      from unnest(array['sales','returns','cashier','payments','stock_ledger','store_catalog','fiscal','erp_integration']) s
     where not exists (select 1 from information_schema.schemata where schema_name = s);
    if faltando is not null then raise exception 'FALHOU: schemas de modulo ausentes: %', faltando; end if;
    raise notice 'ok: os 8 modulos tem schema proprio';
end $$;

do $$ begin raise notice 'TODAS AS VERIFICACOES PASSARAM'; end $$;
rollback;
