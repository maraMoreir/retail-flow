# RetailFlow Architecture

The map of the system as it exists on `dev`. The reasoning behind each choice lives in
the [ADRs](ADRs/README.md); the order of the work, in [CRONOGRAMA.md](CRONOGRAMA.md).

## Shape of the system

RetailFlow is a **modular monolith**: modules split by business context, deployed as a
handful of hosts (ADR-0001, ADR-0002). A module is never split by technical layer; a
host is extracted only when something forces it - a different failure mode, scaling
profile or place to run.

```
┌─ STORE (one per location) ───────────────┐     ┌─ CLOUD ───────────────────────────────┐
│                                          │     │                                       │
│  Cashier ─► Store Edge (local API)       │     │  Gateway (YARP) ─┬─► Api              │
│              │  SQLite + SQLCipher       │     │                  ├─► Fiscal           │
│              ├─► Pinpad / TEF            │HTTPS│                  ├─► ErpConnector     │
│              ├─► Printer (ESC/POS)       │────►│                  └─► OTel Collector   │
│              └─► SEFAZ (NFC-e, signed    │     │  Admin (Blazor) ─► Gateway            │
│                  and sent from the store)│     │  Workers, OutboxRelay                 │
│                                          │     │  ErpConnector ─► customer's ERP       │
└──────────────────────────────────────────┘     └───────────────────────────────────────┘
```

| Host | Runs | What it owns |
|---|---|---|
| **Gateway** | Cloud | The only door in: routes, per-store rate limit, device and admin policies |
| **Api** | Cloud | Sales, returns, cash sessions, payments, catalog replica, device registry, the Edge feed |
| **Fiscal** | Cloud | NF-e, number ranges, reconciliation, five-year XML archive (ADR-0006) |
| **ErpConnector** | Cloud | The anticorruption layer to each customer's ERP (ADR-0021) |
| **Workers** | Cloud | Asynchronous message handlers |
| **OutboxRelay** | Cloud | Drains the durable outbox into RabbitMQ |
| **Admin** | Cloud | Operations console; reads everything through the Gateway |
| **StoreEdge** | Store | Sells with the link down: local API, local fiscal emission, sync (ADR-0005) |

`ContainerCompositionTests` fails the build if a host stops matching this table.

## Modules

Each module is one assembly, with a `.Persistence` sibling when it has its own tables,
and one PostgreSQL schema.

| Module | Schema | Responsibility |
|---|---|---|
| Sales | `sales` | The `Sale` aggregate, idempotent intake, day audit |
| Returns | `returns` | Cancellation, return and exchange as three flows (ADR-0017) |
| Cashier | `cashier` | Cash session, blind count at closing (ADR-0018) |
| Payments | `payments` | Payments with TEF references, idempotent refunds (ADR-0035) |
| StockLedger | `stock_ledger` | Append-only stock movements (ADR-0007) |
| StoreCatalog | `store_catalog` | Replica of the ERP's products and price rules |
| Customers | `customers` | Minimized customer replica, LGPD (ADR-0027) |
| Fiscal | `fiscal` | Fiscal core shared by the Edge and the cloud |
| ErpIntegration | `erp_integration` | Canonical model, capabilities, De-Para, divergences |
| DeviceManagement | `device_management` | Enrollment, device identity, fleet rollout (ADR-0025, ADR-0026) |

Shared code is kept small and stable:

- `RetailFlow.SharedKernel`: identities (`TenantId`, `StoreId`, `DeviceId`), `BusinessDate`, `Result`.
- `RetailFlow.Contracts`: the integration events, the only thing modules share at runtime.
- `RetailFlow.Coordination`: number ranges, parameters, idempotency keys.
- `RetailFlow.Platform` and `RetailFlow.Telemetry`: wiring for hosts (database, Wolverine, Redis, health checks, OpenTelemetry).

`ModuleDependencyTests` enforces the dependency graph of ADR-0022: no module reaches
into another; they talk through contracts and events.

## Integration events

Versioned records in `RetailFlow.Contracts` (`...V1`), published through the outbox to a
RabbitMQ fanout exchange; every host binds its own queue.

| Event | Published by | Consumed for |
|---|---|---|
| `SaleCompletedV1` | Api | Stock movement, fiscal composition, sending the sale to the ERP |
| `ReturnCompletedV1` | Api | Return invoice (NF-e) in Fiscal, stock quarantine |
| `CatalogChangedV1`, `CatalogSnapshotCompletedV1` | ErpConnector | Catalog replica |
| `PriceSnapshotCompletedV1` | ErpConnector | Deactivating prices that vanished from the ERP |
| `CustomersChangedV1` | ErpConnector | Customer replica |

## Reliability

- **Outbox and inbox** (ADR-0003): an event leaves only with the transaction that made
  it, and a handler never acts twice on the same message. Both are Wolverine's, in
  PostgreSQL.
- **Idempotency** (ADR-0004): every write from the store carries an `Idempotency-Key`,
  stored in the same transaction as its effect.
- **Sale saga with compensation** (ADR-0016): decided, not built yet. Today each
  consumer of `SaleCompletedV1` acts on its own, idempotently; only the stock
  reservation events exist.
- **Transaction identity** (ADR-0031): business date and per-register sequence, so a sale
  is the same sale wherever it is replayed.
- **Outbound calls**: retry, circuit breaker and timeout (Polly) on every HTTP client to
  an external system.

## The Store Edge

A process on hardware inside the store, with its own encrypted SQLite (SQLCipher). Its
internal boundaries mirror the cloud's modules, one table prefix each (ADR-0029,
`EdgeBoundaryTests`).

- **Sells offline**: local catalog and price replica, local cash session, local outbox.
- **Emits NFC-e locally** with the A1 certificate, falling back to offline contingency
  (`tpEmis=9`) when SEFAZ is down, and reconciling when it returns.
- **Numbers without asking**: fiscal number ranges leased per device, so two devices can
  never issue the same number.
- **Syncs** when the link is up: pushes the outbox, pulls the catalog by watermark.
- **Identity** (ADR-0026): a P-256 key born on the device at enrollment; the cloud only
  sees the public half and signed proofs. `--reenroll` recovers an Edge the cloud no
  longer knows, keeping its data.
- **Degrades in levels** (ADR-0037): cloud down and SEFAZ down are different situations
  with different behavior.
- **Contract** (ADR-0023): versioned through `X-RetailFlow-Contract`; an Edge outside the
  supported window is told to update.

## ERP integration

The ErpConnector translates each ERP into a canonical model (ADR-0021, ADR-0028). Each
adapter declares its **capabilities** - full snapshot, delta or push, per entity - and a
resolver picks the strategy (ADR-0024); no `if` on a specific ERP exists outside it.

| Adapter | Transport | Notes |
|---|---|---|
| SAP S/4HANA | OData v2 | Validated against a real S/4HANA 2020; prices as a snapshot (see the README) |
| Protheus | REST | Price comes with the catalog |
| Sankhya | Files | Price by push, no stock |

What the ERP refuses, or what does not match in the daily reconciliation, becomes a
**divergence** with an owner and a deadline, shown in the Admin.

## Security

- **People and the Admin**: Keycloak (OIDC), validated at the Gateway (ADR-0036). The
  Admin uses its own service account; the admin policy never accepts a device token.
- **Devices**: 15-minute access tokens obtained by proof of possession with a nonce;
  revocation takes effect at the next check-in and the next sync.
- **Personal data** (ADR-0027): CPF never in logs or URLs (`PersonalDataTests`); the cloud
  replica keeps only an HMAC of it; retention per data category.
- **Secrets**: never in the repository. In development, `dotnet user-secrets`.

## Observability

One OpenTelemetry pipeline (OTLP) for logs, metrics and traces (ADR-0013), through a
Collector with tail sampling. Business SLIs: sale closing p50/p95/p99, contingency
rate, outbox backlog, price age, last sync per store. The Edge exports through the
Gateway with a bounded disk buffer. Seq receives logs in development.

## Data

PostgreSQL 16, one schema per module, behind PgBouncer in transaction pooling
(ADR-0011); session-level features (Wolverine's agent, migrations) use a direct
connection. Large tables have monthly partitions by `business_date` (ADR-0010); dropping
old partitions is not automated yet.
Package versions are pinned once in `Directory.Packages.props`.

## Tests

| Suite | Covers |
|---|---|
| Unit | Domain, Edge, adapters; contract tests replay recorded ERP and SEFAZ responses (ADR-0030) |
| Integration | Real PostgreSQL, RabbitMQ and Redis through Testcontainers, the Api through PgBouncer |
| Architecture | Module graph, one host per container, Edge boundaries, personal data |
| Chaos | Broken sockets, locked database, cloud down vs. SEFAZ down |
| Performance | BenchmarkDotNet |

## Local development

```powershell
docker compose up -d
```

Then run each host with `dotnet run --project src/Hosts/RetailFlow.<Host>`.

| Host | Port |
|---|---|
| Gateway | 5100 |
| Api | 5148 |
| Fiscal | 5150 |
| ErpConnector | 5160 |
| Admin | 5200 |
| StoreEdge | 5300 |

The compose file also runs `postgres-backup`, which keeps dumps of the database on the
host and restores the newest into an empty database (see the README).

| Tool | Address |
|---|---|
| Seq (logs) | http://localhost:8081 |
| RabbitMQ management | http://localhost:15672 |
| Keycloak | http://localhost:8080 |

## What is not built yet

See [CRONOGRAMA.md](CRONOGRAMA.md), phases 8 to 15. In short: the cashier app, the rest
of the Admin, the missing chaos tests, deployment, and a real NFC-e authorization,
which needs the taxpayer's A1 certificate, CSC and state registration.
