# Architecture Decision Records

One file per significant, hard-to-reverse decision — not a design doc, a record of
*why* something is the way it is, so nobody has to reconstruct the reasoning (or
re-litigate it) from Slack history later.

> ### Two sets live here, on purpose
>
> **`NNN-*`** — implementation decisions, in English.
>
> **`ADR-00NN-*`** — the product architecture. Portuguese, because the fiscal domain does
> not translate cleanly.
>
> Where both sets cover the same topic, the status says which one is in force. Numbers and
> file names never change, so links keep working.

---

## Implementation decisions

| # | Title | Status |
|---|-------|--------|
| [006](006-messaging-and-mediator-library-choice.md) | Messaging & mediator library choice (Wolverine) | Accepted, implemented |
| 003 | Event sourcing consideration | Not written — [ADR-0008](ADR-0008-rabbitmq-sem-kafka.md) rules out Event Sourcing in the core |
| 005 | Security strategy | Partially answered by [ADR-0019](ADR-0019-ciclo-de-vida-certificado-a1.md), [ADR-0026](ADR-0026-identidade-do-edge.md), [ADR-0027](ADR-0027-dados-pessoais-e-retencao.md) and [ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md) |

---

## Product architecture

Model: [architecture-c4.md](../DesignDocs/architecture-c4.md) ·
Schema: [schema-v1.sql](../DesignDocs/schema-v1.sql)

### Premises and constraints

> **`P` = Premise** — a business decision, revisitable. Changing one changes the architecture.
> **`R` = Constraint** — a fact about the world. Not negotiable; design around it.

| # | |
|---|---|
| P1 | The store must keep selling when the link drops |
| P2 | No Event Sourcing in the core |
| P3 | The customer's ERP owns catalog, price and stock — the POS replicates and reports |
| P4 | Market product: it has to speak to several ERPs |
| R1 | SEFAZ and the acquirer are slow, unstable third parties |
| R2 | The ERP goes down too. A sale never depends on it in real time |

### Index by architecture role

Each ADR appears once, under the role that owns the decision. Roles with no decision yet
(e.g. Cloud Architect — the product is provider-agnostic) are omitted. Start with
**0020**: it sets the scope every other decision works within.

#### Arquiteto Corporativo (Enterprise Architect)

| ADR | Decision | State |
|---|---|---|
| [0020](ADR-0020-escopo-pdv-multi-erp.md) | **POS, not a retail platform** — sets the scope for 0001–0019 | Accepted |

#### Arquiteto de Soluções (Solution Architect)

| ADR | Decision | State |
|---|---|---|
| [0002](ADR-0002-quatro-deployables.md) | Few deployables; extract under pressure (seven in the cloud + Edge) | Implemented |
| [0005](ADR-0005-store-edge-operacao-offline.md) | Store Edge: the store sells offline | Implemented |
| [0006](ADR-0006-fiscal-contexto-isolado.md) | Fiscal split: NFC-e at the Edge, NF-e in the cloud | Implemented |
| [0016](ADR-0016-saga-venda-compensacao.md) | Sale saga with TTL reservation and compensation | Not implemented — only reservation events exist |
| [0017](ADR-0017-devolucao-troca-cancelamento.md) | Cancellation, return and exchange as distinct flows | Implemented |
| [0018](ADR-0018-sessao-de-caixa.md) | Mandatory cash session, blind count | Implemented |
| [0021](ADR-0021-erp-connector-anticorrupcao.md) | ERP Connector: anticorruption with a canonical model | Implemented |
| [0023](ADR-0023-contrato-versionado-edge-cloud.md) | Versioned Edge ↔ Cloud contract | Implemented |
| [0024](ADR-0024-integracao-erp-por-capacidade.md) | Capability-based ERP integration | Implemented |
| [0028](ADR-0028-evolucao-do-modelo-canonico.md) | Canonical model evolution | Partial — contracts versioned by name (`V1`) |
| [0033](ADR-0033-fechamento-do-dia.md) | End-of-day manifest beside the trickle | Implemented |
| [0034](ADR-0034-resolucao-de-preco-e-imposto-no-balcao.md) | Price, promotion and tax resolved at the counter | Implemented |
| [0035](ADR-0035-pagamento-tef-floor-limit.md) | TEF concentrator, two ids and floor limit | Implemented |
| [0037](ADR-0037-niveis-de-degradacao.md) | Store degradation levels | Proposed |

#### Arquiteto de Software (Software Architect)

| ADR | Decision | State |
|---|---|---|
| [0001](ADR-0001-modulos-por-contexto.md) | Organise by bounded context, not by layer | Implemented |
| [0022](ADR-0022-grafo-de-dependencia-entre-modulos.md) | Module dependency graph | Implemented |
| [0029](ADR-0029-fronteiras-internas-do-store-edge.md) | Store Edge internal boundaries: namespaces checked by tests | Implemented |
| [0003](ADR-0003-outbox-inbox.md) | Transactional outbox + inbox | Implemented |
| [0004](ADR-0004-idempotencia-pdv.md) | `Idempotency-Key` required on POS writes | Implemented |
| [0009](ADR-0009-pricing-contexto-cache.md) | Price as rules with validity, resolved by a pure function (in StoreCatalog) | Implemented |
| [0030](ADR-0030-estrategia-de-testes-e-resiliencia.md) | Testing and resilience strategy | Implemented |
| [006](006-messaging-and-mediator-library-choice.md) | Wolverine as bus and mediator | Implemented |

#### Arquiteto de Dados & Informação (Data/Information Architect)

| ADR | Decision | State |
|---|---|---|
| [0007](ADR-0007-estoque-ledger-append-only.md) | Stock as an append-only ledger | Implemented |
| [0010](ADR-0010-particionamento-retencao.md) | Temporal partitioning and retention in PostgreSQL | Partial — monthly partitions by `business_date`; partition retention not automated |
| [0014](ADR-0014-tenantid-dormente.md) | `TenantId` present and dormant from day 0 | Implemented |
| [0015](ADR-0015-import-copy-staging.md) | Binary COPY and staging for ERP→POS sync | Not implemented |
| [0031](ADR-0031-identidade-da-transacao.md) | Transaction identity: business date + per-register sequence | Implemented |
| [0032](ADR-0032-hierarquia-de-parametro.md) | Parameter hierarchy with scope and validity | Partial |
| [0012](ADR-0012-opensearch-busca-catalogo.md) | OpenSearch for catalog search | Superseded by [ADR-0020](ADR-0020-escopo-pdv-multi-erp.md) |

#### Arquiteto de Infraestrutura (Infrastructure Architect)

| ADR | Decision | State |
|---|---|---|
| [0008](ADR-0008-rabbitmq-sem-kafka.md) | RabbitMQ quorum queues; no Kafka | Partial — RabbitMQ in use; quorum queues not declared |
| [0011](ADR-0011-pgbouncer-isolamento-pools.md) | PgBouncer and pool isolation per workload | Implemented |
| [0013](ADR-0013-observabilidade-otlp.md) | Single telemetry pipeline over OTLP; Seq in dev only | Implemented for dev (collector → Seq); prod backends not configured yet |
| [0025](ADR-0025-atualizacao-frota-edge.md) | Edge fleet update strategy | Implemented |

#### Arquiteto de Segurança (Information Security Architect)

| ADR | Decision | State |
|---|---|---|
| [0019](ADR-0019-ciclo-de-vida-certificado-a1.md) | A1 certificate lifecycle in stores | Implemented |
| [0026](ADR-0026-identidade-do-edge.md) | Edge identity and authentication | Implemented |
| [0036](ADR-0036-identidade-de-pessoas-keycloak.md) | People and back-office identity: Keycloak validated at the Gateway | Implemented |
| [0027](ADR-0027-dados-pessoais-e-retencao.md) | Personal data, retention and SQLite lifecycle | Implemented |

State reflects the code. "Partial" and "Not implemented" are listed on purpose: an ADR
records the decision; the state says how far the code got.

---

## Template

```markdown
# ADR-NNN: Title

## Status
Proposed | Accepted | Superseded by ADR-XXX

## Context
What problem forced this decision? What constraints applied?

## Decision
What was decided, stated plainly.

## Consequences
What gets easier, what gets harder, what risk is being accepted.

## Alternatives Considered
What else was on the table and why it lost.
```
