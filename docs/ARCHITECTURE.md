# Arquitetura do RetailFlow

O mapa do sistema como ele está hoje (dezembro de 2026, fases 1 a 12 e 14 concluídas). O raciocínio por trás de cada escolha está nos
[ADRs](ADRs/README.md); a ordem do trabalho, no [CRONOGRAMA.md](CRONOGRAMA.md).

## Forma do sistema

O RetailFlow é um **monólito modular**: módulos divididos por contexto de negócio,
implantados como poucos hosts (ADR-0001, ADR-0002). Um módulo nunca é dividido por camada
técnica; um host só é extraído quando algo obriga: modo de falha, perfil de escala ou
lugar de execução diferente.

```
┌─ LOJA (uma por unidade) ─────────────────┐     ┌─ CLOUD ───────────────────────────────┐
│                                          │     │                                       │
│  Caixa ─► Store Edge (API local)         │     │  Gateway (YARP) ─┬─► Api              │
│              │  SQLite + SQLCipher       │     │                  ├─► Fiscal           │
│              ├─► Pinpad / TEF            │HTTPS│                  ├─► ErpConnector     │
│              ├─► Impressora (ESC/POS)    │────►│                  └─► OTel Collector   │
│              └─► SEFAZ (NFC-e assinada   │     │  Admin (Blazor) ─► Gateway            │
│                  e enviada pela loja)    │     │  Workers, OutboxRelay                 │
│                                          │     │  ErpConnector ─► ERP do cliente       │
│                                          │     │  OTel Collector ─► Prometheus/Grafana │
│                                          │     │                 └► Seq                │
└──────────────────────────────────────────┘     └───────────────────────────────────────┘
```

| Host | Roda em | Do que é dono |
|---|---|---|
| **Gateway** | Cloud | A única porta de entrada: rotas, rate limit por loja, políticas de dispositivo e admin |
| **Api** | Cloud | Vendas, devoluções, sessões de caixa, pagamentos, réplica de catálogo, registro de dispositivos, o feed do Edge |
| **Fiscal** | Cloud | NF-e, faixas de numeração, conciliação, arquivo de XML por cinco anos (ADR-0006) |
| **ErpConnector** | Cloud | A camada de anticorrupção com o ERP de cada cliente (ADR-0021) |
| **Workers** | Cloud | Handlers de mensagens assíncronas |
| **OutboxRelay** | Cloud | Drena o outbox durável para o RabbitMQ |
| **Admin** | Cloud | Console de operação; lê tudo através do Gateway |
| **StoreEdge** | Loja | Vende com o link caído: API local, emissão fiscal local, sincronização (ADR-0005) |

`ContainerCompositionTests` quebra o build se um host deixar de corresponder a esta tabela.

## Módulos

Cada módulo é um assembly, com um irmão `.Persistence` quando tem tabelas próprias, e um
schema no PostgreSQL.

| Módulo | Schema | Responsabilidade |
|---|---|---|
| Sales | `sales` | O agregado `Sale`, recepção idempotente, auditoria do dia |
| Returns | `returns` | Cancelamento, devolução e troca como três fluxos (ADR-0017) |
| Cashier | `cashier` | Sessão de caixa, conferência cega no fechamento (ADR-0018) |
| Payments | `payments` | Pagamentos com referências TEF, estornos idempotentes (ADR-0035) |
| StockLedger | `stock_ledger` | Movimentações de estoque append-only (ADR-0007) |
| StoreCatalog | `store_catalog` | Réplica dos produtos e regras de preço do ERP |
| Customers | `customers` | Réplica minimizada de clientes, LGPD (ADR-0027) |
| Fiscal | `fiscal` | Núcleo fiscal compartilhado entre o Edge e a cloud |
| ErpIntegration | `erp_integration` | Modelo canônico, capacidades, De-Para, divergências |
| DeviceManagement | `device_management` | Registro, identidade do dispositivo, rollout da frota (ADR-0025, ADR-0026) |

O código compartilhado é pequeno e estável:

- `RetailFlow.SharedKernel`: identidades (`TenantId`, `StoreId`, `DeviceId`), `BusinessDate`, `Result`.
- `RetailFlow.Contracts`: os eventos de integração, a única coisa que os módulos compartilham em tempo de execução.
- `RetailFlow.Coordination`: faixas de numeração, parâmetros, chaves de idempotência.
- `RetailFlow.Platform` e `RetailFlow.Telemetry`: a ligação dos hosts (banco, Wolverine, Redis, health checks, OpenTelemetry).

`ModuleDependencyTests` garante o grafo de dependências da ADR-0022: nenhum módulo acessa
o interior de outro; eles conversam por contratos e eventos.

## Eventos de integração

Records versionados em `RetailFlow.Contracts` (`...V1`), publicados pelo outbox numa
exchange fanout do RabbitMQ; cada host liga a sua própria fila.

| Evento | Publicado por | Consumido para |
|---|---|---|
| `SaleCompletedV1` | Api | Movimento de estoque, composição fiscal, envio da venda ao ERP |
| `ReturnCompletedV1` | Api | NF-e de devolução no Fiscal, quarentena de estoque |
| `CatalogChangedV1`, `CatalogSnapshotCompletedV1` | ErpConnector | Réplica de catálogo |
| `PriceSnapshotCompletedV1` | ErpConnector | Desativar preços que sumiram do ERP |
| `CustomersChangedV1` | ErpConnector | Réplica de clientes |
| `NfceCancelledV1` | Fiscal | Venda com NFC-e cancelada fica pendente de devolução no Admin |

## Confiabilidade

- **Outbox e inbox** (ADR-0003): um evento só sai junto com a transação que o gerou, e um
  handler nunca age duas vezes sobre a mesma mensagem. Os dois são do Wolverine, no
  PostgreSQL.
- **Idempotência** (ADR-0004): toda escrita vinda da loja traz uma `Idempotency-Key`,
  gravada na mesma transação do seu efeito.
- **Saga de venda com compensação** (ADR-0016): uma cobrança TEF sem venda registrada é
  estornada sozinha na loja, e uma venda cujo
  processo morreu depois da NFC-e é retomada pelo reenvio do caixa. O estorno que a
  adquirente recusa vira item com prazo na fila "Estornos devidos" do Admin. Não há reserva de
  estoque: na venda de balcão o produto está na mão do cliente. Depois da NFC-e, a compensação
  é a devolução; uma NFC-e cancelada sem devolução fica pendente no Admin.
  Cada consumidor de `SaleCompletedV1` age por conta própria, de forma idempotente.
- **Filas** (ADR-0008): quorum queues, replicadas por Raft, inclusive a de mensagens mortas.
- **Identidade da transação** (ADR-0031): data de movimento e sequência por caixa, para que
  uma venda seja a mesma venda onde quer que seja reprocessada.
- **Chamadas externas**: retry, circuit breaker e timeout (Polly) em todo cliente HTTP para
  sistemas externos.

## O Store Edge

Um processo em hardware dentro da loja, com seu próprio SQLite criptografado (SQLCipher).
Suas fronteiras internas espelham os módulos da cloud, um prefixo de tabela cada
(ADR-0029, `EdgeBoundaryTests`).

- **Vende offline**: réplica local de catálogo e preço, sessão de caixa local, outbox local.
- **Serve a tela do caixa** (`wwwroot/`): HTML, CSS e JavaScript sem dependências externas,
  abertos no navegador do caixa; tudo o que a tela chama está na loja.
- **Emite NFC-e localmente** com o certificado A1, caindo para a contingência offline
  (`tpEmis=9`) quando a SEFAZ está fora e conciliando quando ela volta.
- **Numera sem pedir**: faixas de numeração fiscal arrendadas por dispositivo, então dois
  dispositivos nunca emitem o mesmo número.
- **Sincroniza** quando o link está de pé: envia o outbox, puxa o catálogo por watermark.
- **Identidade** (ADR-0026): uma chave P-256 nascida no dispositivo no registro; a cloud só
  vê a metade pública e provas assinadas. `--reenroll` recupera um Edge que a cloud não
  conhece mais, mantendo os dados.
- **Confere o operador sem internet** (ADR-0038): a lista de operadores vem do Keycloak
  pela nuvem, com o hash do PIN; matrícula e PIN são conferidos na loja, com trava após
  cinco erros e tela bloqueada após cinco minutos parada.
- **Imprime na impressora da loja**: o cupom é montado a partir do XML assinado e enviado em
  ESC/POS por TCP, abrindo a gaveta quando entrou dinheiro.
- **Guarda a própria chave** (ADR-0039): a chave do SQLCipher é gerada no primeiro start e
  selada com DPAPI ao lado do banco.
- **Degrada em níveis** (ADR-0037): cloud fora e SEFAZ fora são situações diferentes, com
  comportamentos diferentes.
- **Contrato** (ADR-0023): versionado pelo header `X-RetailFlow-Contract`; um Edge fora da
  janela suportada recebe ordem de atualizar.

## Integração com ERP

O ErpConnector traduz cada ERP para um modelo canônico (ADR-0021, ADR-0028). Cada adapter
declara suas **capacidades** (snapshot completo, delta ou push, por entidade) e um resolver
escolhe a estratégia (ADR-0024); não existe `if` por ERP específico fora dele.

| Adapter | Transporte | Observações |
|---|---|---|
| SAP S/4HANA | OData v2 | Validado contra um S/4HANA 2020 real; preços como snapshot (ver o README) |
| Protheus | REST | O preço vem junto com o catálogo |
| Sankhya | Arquivos | Preço por push, sem estoque |

A integração é de **leitura** para catálogo, preço, estoque e clientes: o ERP continua
sendo a fonte da verdade (ADR-0020). A única escrita no ERP é a publicação das vendas.

O que o ERP recusa, ou o que não bate na conciliação diária, vira uma **divergência** com
dono e prazo, exibida no Admin.

## Segurança

- **Pessoas e o Admin**: Keycloak (OIDC), validado no Gateway (ADR-0036). O Admin usa sua
  própria conta de serviço; a política de admin nunca aceita token de dispositivo.
- **Operadores do caixa** (ADR-0038): papel `operator` ou `manager` e matrícula no Keycloak;
  o PIN é definido no Admin e só o hash PBKDF2 sai da nuvem.
- **Tenant** (ADR-0014): vem do token; o PostgreSQL isola as linhas por Row-Level Security,
  com um papel de aplicação sem `BYPASSRLS`.
- **Dispositivos**: tokens de acesso de 15 minutos obtidos por prova de posse com nonce; a
  revogação vale no próximo check-in e na próxima sincronização.
- **Dados pessoais** (ADR-0027): CPF nunca em logs ou URLs (`PersonalDataTests`); a réplica
  da cloud guarda só um HMAC dele; retenção por categoria de dado.
- **Segredos**: nunca no repositório. Em desenvolvimento, `dotnet user-secrets`; no staging,
  um arquivo por chave montado como Docker secret e lido como configuração (ADR-0039); na
  produção, as senhas do Neon e a chave do R2 são escritas por uma pessoa (ADR-0040).
- **Admin**: login OpenID Connect no Keycloak com o papel `admin` em todas as páginas,
  inclusive no circuito do Blazor; sem o papel, "Sem acesso" (ADR-0040). Desligado só onde
  o Admin é alcançável apenas por túnel SSH.

## Observabilidade

Um único pipeline OpenTelemetry (OTLP) para logs, métricas e traces (ADR-0013), passando
por um Collector com tail sampling. SLIs de negócio: fechamento de venda p50/p95/p99, taxa
de contingência, backlog do outbox, idade do preço, última sincronização por loja. O Edge
exporta através do Gateway com um buffer em disco limitado.

As métricas vão do Collector para o Prometheus, com `service_name` e `store_id` como labels;
o Grafana sobe com o painel *RetailFlow — SLIs da loja e da nuvem* e seis alertas
provisionados (`docker/observability`). Logs e traces vão para o Seq no desenvolvimento e
no staging, e para o Loki e o Tempo na produção, ligados pelo trace id no Grafana (ADR-0040).

## Dados

PostgreSQL 16, um schema por módulo, atrás do PgBouncer em transaction pooling (ADR-0011);
recursos de nível de sessão (o agente do Wolverine, migrations) usam conexão direta.
Tabelas grandes têm partições mensais por `business_date` (ADR-0010). Um job na Api cria o
mês corrente e os três seguintes e arquiva no schema `archive` o que passou da retenção (13
meses; 60 para documentos fiscais), sem apagar. Outro job exporta cada partição arquivada
para Parquet no object storage, conferida, e só a descarta se `ArchiveExport:DropAfterExport`
estiver ligado. O sync do ERP grava cada página no catálogo por COPY binário numa staging
temporária e um único merge (ADR-0015). Uma réplica por streaming replication recebe as
leituras que podem estar um instante atrasadas, o feed de catálogo das lojas e a saúde da rede
(`ConnectionStrings:PostgresRead`; sem ela, tudo lê do primário). Na produção, o banco é o
Neon em São Paulo: dono e sessão do Wolverine no endpoint direto, papel da aplicação no
pooled, leituras na réplica nativa; o dono precisa de `BYPASSRLS`, e os hosts conferem
isso ao subir (ADR-0040).
As versões dos pacotes são fixadas num só lugar, `Directory.Packages.props`.

## Testes

| Suíte | Cobre |
|---|---|
| Unitários | Domínio, Edge, adapters; testes de contrato reproduzem respostas gravadas de ERP e SEFAZ (ADR-0030) |
| Integração | PostgreSQL, RabbitMQ e Redis reais via Testcontainers, a Api através do PgBouncer |
| Arquitetura | Grafo de módulos, um host por container, fronteiras do Edge, dados pessoais |
| Caos | Sockets quebrados, banco travado, cloud fora vs. SEFAZ fora |
| Performance | BenchmarkDotNet |

## Implantação

Um Dockerfile (`docker/hosts/Dockerfile`) gera a imagem de cada host da nuvem. O staging
roda numa máquina com Docker (`deploy/staging`), e cada merge na branch `staging` passa
pelo CD: build e testes, imagens no GHCR e `deploy.sh` por SSH (ADR-0039). A produção
(`deploy/production`, ADR-0040) usa as mesmas imagens e o mesmo procedimento numa VM em
São Paulo, atrás do Caddy com HTTPS, com o banco no Neon e os objetos no R2. O deploy é
manual, com uma tag que já passou pelo staging
([DEPLOY-PRODUCTION.md](DEPLOY-PRODUCTION.md)).

```
merge em staging ─► testes ─► imagens (GHCR) ─► deploy.sh <tag>
                                                   ├─ infraestrutura saudável
                                                   ├─ pg_dump
                                                   ├─ api --migrate (uma vez, só expansão)
                                                   ├─ hosts na tag nova, esperando os health checks
                                                   └─ se não ficarem saudáveis: hosts de volta à tag anterior
```

O Store Edge não está no staging: ele roda na loja, atualizado pela frota (ADR-0025).

## Desenvolvimento local

```powershell
docker compose up -d
```

Depois rode cada host com `dotnet run --project src/Hosts/RetailFlow.<Host>`.

| Host | Porta |
|---|---|
| Gateway | 5100 |
| Api | 5148 |
| Fiscal | 5150 |
| ErpConnector | 5160 |
| Admin | 5200 |
| StoreEdge (API local e app do caixa em http://localhost:5300) | 5300 |

Enquanto os produtos do ERP não tiverem NCM, nenhum deles chega à loja. Para exercitar o
caixa em desenvolvimento há um catálogo de demonstração (oito produtos `DEMO-*`, fora dos
dados do ERP):

```powershell
Get-Content docker/dev/demo-catalog.sql | docker exec -i retailflow-postgres-1 psql -U retailflow -d retailflow
```

Em Development, sem certificado A1 configurado, o Edge assina com um certificado
descartável e o cartão passa por um TEF simulado: toda NFC-e sai em contingência, que é o
retrato honesto de uma loja sem o A1.

O compose também sobe o `postgres-backup`, que guarda dumps do banco no host e restaura o
mais recente num banco vazio (ver o README).

| Ferramenta | Endereço |
|---|---|
| Grafana (SLIs e alertas) | http://localhost:3000 |
| Prometheus | http://localhost:9090 |
| Seq (logs e traces) | http://localhost:8081 |
| RabbitMQ management | http://localhost:15672 |
| Keycloak | http://localhost:8080 |

## O que ainda não foi construído

Veja o [CRONOGRAMA.md](CRONOGRAMA.md). Em resumo:

- **SAP em condição de cliente** (fase 13): NCM nos materiais, o serviço que recebe as
  vendas e um usuário técnico mínimo, que dependem do time SAP.
- **NFC-e autorizada de verdade** (fase 15): exige o certificado A1 do contribuinte, o CSC e
  a inscrição estadual.
- **Produção**: TLS e domínio no Gateway, backup fora da máquina, um cofre de segredos de
  verdade, Loki e Tempo no lugar do Seq.
