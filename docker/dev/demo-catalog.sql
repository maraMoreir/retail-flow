-- Demo catalog for DEVELOPMENT ONLY: eight products the store can sell, so the till can be
-- exercised while the real ERP's products still lack NCM (CRONOGRAMA, phase 13).
--
-- They live beside the ERP's products under source 'DEMO' and codes 'DEMO-*', so an ERP
-- snapshot never touches them and they are easy to remove (see the bottom of this file).
-- Each run bumps change_seq, so the Store Edge pulls them on its next sync.
--
--   docker exec -i retailflow-postgres-1 psql -U retailflow -d retailflow < docker/dev/demo-catalog.sql

\set tenant '''0196a1d4-0000-7000-8000-000000000001'''

BEGIN;

WITH demo (code, description, gtin, ncm, unit, price) AS (
    VALUES
        ('DEMO-ARROZ',   'ARROZ BRANCO TIPO 1 5KG',      '7891000000014', '10063021', 'UN', 27.90),
        ('DEMO-FEIJAO',  'FEIJAO CARIOCA TIPO 1 1KG',    '7891000000021', '07133399', 'UN',  8.49),
        ('DEMO-CAFE',    'CAFE TORRADO E MOIDO 500G',    '7891000000038', '09012100', 'UN', 18.90),
        ('DEMO-LEITE',   'LEITE UHT INTEGRAL 1L',        '7891000000045', '04012010', 'UN',  5.29),
        ('DEMO-SABAO',   'SABAO EM PO 1KG',              '7891000000069', '34022000', 'UN', 14.50),
        ('DEMO-REFRI',   'REFRIGERANTE COLA 2L',         '7891000000076', '22021000', 'UN',  9.99),
        ('DEMO-BANANA',  'BANANA PRATA',                 NULL,            '08039000', 'KG',  6.99),
        ('DEMO-PAO',     'PAO FRANCES',                  NULL,            '19059090', 'KG', 16.90)
),
products AS (
    INSERT INTO store_catalog.products (tenant_id, code, product_id, description, gtin, ncm, cest, unit, tax, source, active, updated_at, change_seq)
    SELECT :tenant::uuid, code, gen_random_uuid(), description, gtin, ncm, NULL, unit,
           '{"origin":0,"cfop":"5102","icms":"Taxed","icmsRate":18,"fcpRate":0,"icmsBaseReduction":0,"pisCofins":"Standard"}'::jsonb,
           'DEMO', true, now(), nextval('store_catalog.change_seq')
    FROM demo
    ON CONFLICT (tenant_id, code) DO UPDATE
        SET description = EXCLUDED.description, gtin = EXCLUDED.gtin, ncm = EXCLUDED.ncm, unit = EXCLUDED.unit,
            tax = EXCLUDED.tax, active = true, updated_at = now(), change_seq = EXCLUDED.change_seq
    RETURNING code
)
INSERT INTO store_catalog.price_rules (tenant_id, id, product_code, kind, price, valid_from, valid_to, source, active, change_seq)
SELECT :tenant::uuid, 'DEMO:' || d.code, d.code, 'list', d.price, '2026-01-01T00:00:00Z', NULL, 'DEMO', true, nextval('store_catalog.change_seq')
FROM demo d JOIN products p ON p.code = d.code
ON CONFLICT (tenant_id, id) DO UPDATE
    SET kind = EXCLUDED.kind, price = EXCLUDED.price, active = true, change_seq = EXCLUDED.change_seq;

COMMIT;

-- To take them out of the stores again (the Edge drops the prices on its next sync):
--   UPDATE store_catalog.products    SET active = false, change_seq = nextval('store_catalog.change_seq') WHERE source = 'DEMO';
--   UPDATE store_catalog.price_rules SET active = false, change_seq = nextval('store_catalog.change_seq') WHERE source = 'DEMO';
