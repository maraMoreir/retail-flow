# ADR-0031 — Identidade da transação: data de movimento e sequência por caixa

**Status:** Proposto · **Data:** 2026-12-04

## Contexto

Identificar a venda só por `(tenant_id, id, created_at)`, com `id` UUID e partição por
`created_at`, tem dois problemas que ficam caros depois de existir dado:

- Ninguém fora do sistema consegue nomear uma transação. "Reprocessar a loja 42 no dia
  14/03" vira varredura por intervalo de timestamp, que atravessa a fronteira do dia.
- O relógio não é o dia de negócio. Uma venda às 00h30 com o caixa aberto desde a noite
  anterior pertence ao dia anterior. Fechamento de caixa, Z, apuração e conciliação dependem
  do dia de negócio, não do instante.

PDVs de produção (por exemplo a chave de `TRAN_HEAD` do Oracle Retail Sales Audit) usam
loja + data de movimento + caixa + sequência.

## Decisão

1. **`business_date date not null`** em toda tabela transacional: venda, item, pagamento,
   movimento de estoque, devolução e documento fiscal. É a **chave de partição**
   (`partition by range (business_date)`), não o timestamp.
2. **Chave natural única:** `unique (tenant_id, store_id, business_date, register_id, tran_seq)`
   em `sales.sales` (`sales_natural_key_uk`).
3. **`tran_seq`**: sequencial por caixa, maior que zero, entregue pelo Store Edge. Mesmo
   movimento das faixas fiscais por dispositivo ([ADR-0006](ADR-0006-fiscal-contexto-isolado.md)):
   particionar o recurso em vez de coordenar.
4. **`register_id`** (`RegisterId` no SharedKernel) identifica o **caixa**. Não é o
   `DeviceId` do [ADR-0026](ADR-0026-identidade-do-edge.md): um Edge atende vários caixas.
5. O **UUID continua** como identidade técnica e chave primária
   `(tenant_id, id, business_date)`: idempotência ([ADR-0004](ADR-0004-idempotencia-pdv.md)) e
   referência entre módulos por id ([ADR-0022](ADR-0022-grafo-de-dependencia-entre-modulos.md)).
6. O instante real (`started_at`, `created_at`) continua gravado: é o que a auditoria usa
   para saber quando de fato aconteceu.

## Por quê

Custava uma coluna e uma constraint antes do primeiro dado. Depois, custaria reparticionar
venda, item, documento e movimento em operação, e fazer retrofit de identidade em dado
histórico e em integração já publicada.

## Alternativas descartadas

- **Manter só UUID + `created_at`.** Rejeitada pelos motivos acima.
- **Chave natural como primary key.** Rejeitada: a PK técnica por UUID mantém idempotência e
  referência por id simples; a chave natural é garantida por constraint única.
- **Sequência global da loja.** Rejeitada: exigiria coordenar caixas entre si.

## Consequências

- Reprocessar ou auditar um dia de loja é varredura de prefixo.
- Fechamento do dia ([ADR-0033](ADR-0033-fechamento-do-dia.md)) é uma partição, não um intervalo.
- Toda consulta e FK entre tabelas particionadas carrega `business_date`.
