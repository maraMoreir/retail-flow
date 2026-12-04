# RetailFlow

> An offline-first **Point of Sale** for Brazilian retail chains, designed to integrate with
> whatever ERP the customer already runs.

![Status](https://img.shields.io/badge/status-IN%20DEVELOPMENT-blue)
![.NET](https://img.shields.io/badge/.NET-10-blueviolet)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17-blue)
![RabbitMQ](https://img.shields.io/badge/RabbitMQ-quorum_queues-orange)
![License](https://img.shields.io/badge/License-MIT-green)

---

## What it is

A POS for physical retail. It owns **what happens at the counter**:

| RetailFlow owns | The customer's ERP owns |
|---|---|
| Sale | Product catalog |
| Fiscal document (NFC-e / NF-e) | Price and commercial policy |
| Cash session | Stock balance |
| Payment / TEF capture | Customers |
| Return and exchange | Accounting and reporting |

RetailFlow **replicates** what the ERP owns so it can sell offline, and **reports back**
what the store did. It never registers a product, never sets a price, and is never the
source of truth for stock.

That boundary is the product.

## What makes it hard

Three things, and they are the whole reason the architecture looks the way it does.

**1. The store must keep selling when the link drops.** Not degrade — sell. That forces a
process running on hardware inside the store (**Store Edge**), a local fiscal number range,
and the A1 certificate on premises. It cannot be retrofitted.

**2. NFC-e must be authorized before the receipt prints**, because the receipt carries the
protocol. And SEFAZ goes down. So emission is **local**, with a short timeout and a fall
back to offline contingency (`tpEmis=9`) — a legal operating mode, not an error handler.

**3. It has to speak to any ERP.** SAP, Protheus, Sankhya — each with its own model,
vocabulary and transport (REST, SOAP, a file on SFTP). Without an anticorruption layer,
the first customer defines the product's domain and the second one requires a rewrite.

---

## Architecture

```
┌─ STORE (one per location) ──────────┐      ┌─ CLOUD ─────────────────────────┐
│                                     │      │                                 │
│   POS App ──► Store Edge ──► SQLite │      │   API Gateway                   │
│                   │                 │      │        │                        │
│                   ├──► Pinpad/TEF   │      │        ├──► Api                 │
│                   │                 │      │        │    Sales · Returns     │
│                   └──► SEFAZ        │      │        │    Cashier · Payments  │
│                        NFC-e signed │      │        │                        │
│                        locally      │      │        └──► Fiscal              │
│                                     │      │             NF-e · ranges       │
│   • catalog + price replica         │      │             reconciliation      │
│   • leased fiscal number range      │      │                                 │
│   • A1 certificate                  │      │   ErpConnector                  │
│   • local outbox                    │      │     canonical model + adapters  │
│   • cash session                    │      │        │                        │
│                                     │      │        └──► customer's ERP      │
└──────────────┬──────────────────────┘      └─────────────────────────────────┘
               │  HTTPS + Idempotency-Key
               └──────────────────────────────────────►
```

Full C4 model — Context, Container, Components, module dependency graph, device lifecycle
and personal-data flow — in [retail-flow.drawio](retail-flow.drawio) (9 pages).

Written overview: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Decisions

Decisions live in [docs/ADRs](docs/ADRs/README.md) — one file per significant,
hard-to-reverse choice, each recording the alternatives rejected and the consequences,
including the bad ones.

| ADR | Decision |
|---|---|
| [001](docs/ADRs/001-saga-pattern-for-transactions.md) | Saga pattern for distributed transactions |
| [002](docs/ADRs/002-outbox-pattern-for-reliability.md) | Outbox pattern for reliable event delivery |
| [004](docs/ADRs/004-cqrs-eventual-consistency.md) | CQRS eventual consistency |
| [006](docs/ADRs/006-messaging-and-mediator-library-choice.md) | Messaging & mediator library choice (Wolverine) |

---

## Stack

**Backend** — .NET 10 · ASP.NET Core · Wolverine (messaging + mediator) · EF Core
· PostgreSQL 17 · Redis · RabbitMQ · SQLite (Store Edge)

**Infrastructure** — Docker · Keycloak · GitHub Actions

**Observability** — OpenTelemetry over OTLP, one pipeline for logs, metrics and traces.

---

## Connecting to SAP S/4HANA

The SAP adapter reads four standard OData v2 APIs and never touches the HANA database
directly. In a real rollout, each step below belongs to a different team on the
customer's side. The **Who** column shows which one.

| Service | Used for |
|---|---|
| `API_PRODUCT_SRV` | Catalog (`A_Product` + descriptions) |
| `API_SLSPRICINGCONDITIONRECORD_SRV` | Prices (`A_SlsPrcgCndnRecdValidity`, conditions `PR00` / `VKP0`, full snapshot: the API has no change timestamp) |
| `API_MATERIAL_STOCK_SRV` | Stock (`A_MatlStkInAcctMod`) |
| `API_BUSINESS_PARTNER` | Customers (`A_BusinessPartner`, people with a CPF only) |

| # | Step | Who | How |
|---|---|---|---|
| 1 | Confirm the release | Basis | *System → Status → component information*: `S4CORE` 105 (2020) or later. On ECC (`SAP_APPL` only), these APIs do not exist. |
| 2 | Decide the route | Integration architect (PI/PO, CPI) | Direct to the S/4 Gateway, or through the customer's middleware when policy says every external system goes through it. Through PI/PO or CPI, the iFlow exposes the same four resources and `BaseUrl` points at the middleware. |
| 3 | Activate the OData services | Basis (SAP Gateway admin) | `/IWFND/MAINT_SERVICE` → *Add Service* (*Inserir serviço*): system alias `LOCAL`, technical service name as above, *Local Object* or a transport request. One per service. |
| 4 | Test inside SAP | Basis | `/IWFND/GW_CLIENT`: `GET /sap/opu/odata/sap/API_PRODUCT_SRV/A_Product?$top=5&$format=json` → `200`. A `403` with `/IWFND/MED/170` means the service is not activated yet. |
| 5 | Expose HTTPS | Basis + network | HTTPS port in `SMICM` (*Goto → Services*), a CA-signed certificate (`STRUST`), and usually SAP Web Dispatcher plus a firewall rule restricted to the connector's egress IP. |
| 6 | Create the technical user | SAP Security (GRC) | User type *System*, so it cannot log in through SAP GUI. A `PFCG` role with `S_SERVICE` for the four services and read-only authorizations on the underlying objects. **Never `SAP_ALL`.** |
| 7 | Expose the Brazilian fiscal fields | Functional (MM / fiscal) as key user | Fiori app *Custom Fields*: `YY1_NCM_PRD`, `YY1_CEST_PRD`, `YY1_ICMS_CST_PRD` and friends on the product, enabled for `API_PRODUCT_SRV`. Without them, products arrive with no tax matrix. |
| 8 | Maintain prices and customers | Functional (SD) | Sales pricing condition records for the store's sales organization, and business partners of category 1 with tax type `BR2` (CPF). |
| 9 | Build the sales inbound service | ABAP developer | `ZRETAILFLOW_SALES_SRV` (SEGW or RAP): `POST /Sales` creates the sale, idempotent by the `Idempotency-Key` header, and `GET /Sales?$filter=BusinessDate eq ...` lists a day's sales for the daily reconciliation. It is the only custom object, and the standard APIs cover everything else. Until it exists, publishing and reconciliation fail with a `403` and the read side keeps working. |
| 10 | Configure the connector | RetailFlow | One `Erp:Clients` entry per tenant. Secrets live in user-secrets in development and in the environment or a vault in production. Never in appsettings. |

```powershell
cd src/Hosts/RetailFlow.ErpConnector
dotnet user-secrets set "Erp:Clients:0:TenantId" "<tenant id>"
dotnet user-secrets set "Erp:Clients:0:Adapter"  "SAP"
dotnet user-secrets set "Erp:Clients:0:BaseUrl"  "https://<host>:<port>/sap/opu/odata/sap/"
dotnet user-secrets set "Erp:Clients:0:Client"   "<mandante>"
dotnet user-secrets set "Erp:Clients:0:Username" "<technical user>"
dotnet user-secrets set "Erp:Clients:0:Password" "<password>"
```

The connector sends the mandante as the `sap-client` header and the user with Basic
authentication on every call. A username without a password stops it at boot.

**Validated against a real system:** an S/4HANA 2020 (`S4CORE` 105) training system,
mandante 400. Steps 1, 3, 4 and 10 were done by hand, and the first sync brought in:

| Entity | Result |
|---|---|
| Catalog | 380 products. The next cycle returned 0, so the delta works. |
| Prices | 10 `PR00` / `VKP0` conditions |
| Stock | 53 material × plant rows |
| Customers | 0. The training data has no business partner with a CPF (`BR2`). |
| Sales reconciliation | `403`: step 9 not built |

The real system also surfaced two bugs that the recorded responses had hidden. Both are
fixed and covered by tests:

- The pricing query filtered on a `LastChangeDateTime` that the entity does not have.
- That entity also returns taxes (`MWST`), discounts and freight alongside prices.

That lab differs from production in two ways: its user has `SAP_ALL` (step 6 is
skipped) and the Gateway answers plain HTTP (step 5 is skipped). Neither is acceptable
outside a lab. CI never depends on it: the contract tests replay recorded SAP responses
(ADR-0030), now in the real payload shape.

---

## When the local environment loses its data

Docker Desktop can lose its disk, and every named volume with it. It happened once, and
the cloud forgot the store's Edge: still enrolled locally, the Edge got `403` on every
token request. Two things now cover that.

**The database comes back by itself.** The `postgres-backup` service in
`docker-compose.yml` dumps the database every 10 minutes to `./.backups/postgres` on the
host (outside Docker's disk; git-ignored). It keeps the last 24 dumps and one per day for
14 days. On start, if the database has no tables at all, it restores the newest dump.
To restore one by hand into an empty database:

```powershell
docker compose exec postgres-backup sh /backup.sh restore retailflow-<timestamp>.dump
```

**An Edge the cloud no longer knows can be enrolled again, keeping its data.** Issue a
token in Admin > Dispositivos for the same store, then run on the Edge:

```powershell
RetailFlow.StoreEdge --reenroll <token>
```

It takes a new key and device id, keeps every local table (including sales not yet
synced), and refuses a token for another store. Restart the Edge afterwards.

---

## Project structure

Mirrors the C4 model (`docs/DesignDocs`, `retail-flow.drawio`): one host per container,
one folder per component, one assembly per module. `ContainerCompositionTests` fails the
build if a host stops matching the drawing.

```
src/
  Shared/
    RetailFlow.SharedKernel      value objects + identity: Money, BusinessDate, TransactionKey
    RetailFlow.Coordination      the three pillars, as code:
                                   Partitioning/         NumberRange, ParameterScope
                                   Idempotency/          IdempotencyKey, IIdempotencyStore
                                   EventualConsistency/  OutboxMessage, IOutbox, IInbox
    RetailFlow.Contracts         versioned integration events
  Modules/                       one assembly each, own schema, edges per ADR-0022
    RetailFlow.Sales             orchestrates the leaves below
    RetailFlow.Returns           above Sales: a return without a sale does not exist
    RetailFlow.Cashier (+ .Persistence) · Payments · StoreCatalog · StockLedger
    RetailFlow.Fiscal            referenced by no module - reached by event
    RetailFlow.DeviceManagement  enrollment, device identity, edge-cloud contract window
    RetailFlow.ErpIntegration    canonical model, segregated ports, strategies, resolver,
                                 De-Para, reconciliation, divergence queue
    RetailFlow.Customers (+ .Persistence)
                                 LGPD: CPF kept only as an HMAC fingerprint (ADR-0027),
                                 audited lookups, erasure by category, retention policy
  Platform/
    RetailFlow.Platform          persistence, messaging, resilience. Knows no module.
  Hosts/                         one per C4 container - the only place that composes modules
    RetailFlow.Gateway           YARP: auth, rate limit per store, routing
    RetailFlow.Admin             Blazor Server: stores, devices, integration, divergences
    RetailFlow.Api               sales, returns, cash, payments, catalog replica, devices
    RetailFlow.Fiscal            return NF-e, number-range leasing, SEFAZ reconciliation
    RetailFlow.Workers           projections, notifications, audit
    RetailFlow.OutboxRelay       drains the durable outbox into RabbitMQ
    RetailFlow.ErpConnector      ERP adapters (SAP, Protheus, Sankhya) + sync orchestrator
    RetailFlow.StoreEdge         in the store: Local API, sale/cash sessions, replica,
                                 NFC-e emitter, signer, number ranges, contingency, TEF,
                                 local outbox (SQLite), cloud sync, telemetry buffer,
                                 customer cache, per-category data retention
tests/
  RetailFlow.UnitTests           domain, coordination, ERP strategies, Store Edge on SQLite
  RetailFlow.ArchitectureTests   module graph (ADR-0022), container composition (C4),
                                 no personal data in logs or routes
  RetailFlow.IntegrationTests    real Postgres behind PgBouncer (transaction mode) and
                                 RabbitMQ, via Testcontainers
  RetailFlow.ChaosTests          ADR-0030: link faults injected at the socket by a TCP
                                 proxy (reset, blackhole, lost/cut response), SQLITE_BUSY
  RetailFlow.PerformanceTests
docker/                          Keycloak realm, OTel Collector config
docker-compose.yml               Postgres, PgBouncer, RabbitMQ, Redis, Object Storage (S3),
                                 OTel Collector, Seq, Keycloak
docs/
  ARCHITECTURE.md
  ADRs/                          30 decision records
  DesignDocs/                    C4 model + reference schema
```

---

## Branches

| Branch | Carries | How it receives changes |
|---|---|---|
| `main` | README, project structure and documentation | Documentation lands here directly |
| `staging` | Homologation | Pull request from `dev` |
| `dev` | Integration — all code | Feature branches |

Code never lands on `main` directly: it goes through a pull request from `dev` into
`staging` for homologation first.

---

## Roadmap

Phase by phase, from skeleton to a complete POS: [docs/CRONOGRAMA.md](docs/CRONOGRAMA.md).
Every phase is delivered on `dev`, including LGPD (customers, retention) and resilience
(PgBouncer, chaos suite). Known gaps in chaos coverage — out-of-order messages, a process
killed mid-saga, a nearly full disk, clock skew — are listed in ADR-0030.

## License

MIT
