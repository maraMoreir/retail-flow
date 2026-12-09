# ADR-0020 — RetailFlow é um PDV multi-ERP, não uma plataforma de varejo

**Status:** Proposto · **Data:** 2026-09-30
**Afeta:** ADR-0001 a ADR-0019

## Contexto

**O RetailFlow é um PDV que se integra ao ERP do cliente**, e é vendido como produto de
mercado, logo precisa falar com vários ERPs diferentes. Não é uma plataforma de varejo que
faz também o papel do ERP.

Isso não é um detalhe. Define quem é dono de qual dado, e dono de dado é o que define
bounded context.

## Decisão

### O ERP é dono; o PDV replica e reporta

| Dado | Dono | Papel do RetailFlow |
|---|---|---|
| Catálogo de produtos | **ERP** | Réplica local, somente leitura |
| Preço | **ERP** | Réplica com vigência, somente leitura |
| Estoque (saldo) | **ERP** | Consome disponibilidade; **reporta** movimento |
| Clientes | **ERP** | Réplica |
| **Venda** | **RetailFlow** | Fonte da verdade |
| **Documento fiscal** | **RetailFlow** | Fonte da verdade |
| **Sessão de caixa** | **RetailFlow** | Fonte da verdade |
| **Pagamento / TEF** | **RetailFlow** | Fonte da verdade |

Regra que resolve as dúvidas de fronteira: **o RetailFlow é dono do que acontece no
balcão.** Cadastro, política comercial e contabilidade são do ERP.

### O ErpConnector é contexto de primeira classe

É o componente mais complexo do sistema, com camada de anticorrupção e adaptador por ERP.
Desenho em [ADR-0021](ADR-0021-erp-connector-anticorrupcao.md).

### Como as demais decisões se aplicam

**Valem integralmente**, porque são sobre a operação da loja, que é o núcleo do produto:

| ADR | Papel no PDV |
|---|---|
| [0003](ADR-0003-outbox-inbox.md) Outbox/Inbox | Dual-write contra o broker e contra o ERP |
| [0004](ADR-0004-idempotencia-pdv.md) Idempotência | Retry do caixa e do Edge sem efeito duplicado |
| [0005](ADR-0005-store-edge-operacao-offline.md) Store Edge | O diferencial do produto |
| [0006](ADR-0006-fiscal-contexto-isolado.md) Fiscal partido | NFC-e no Edge, NF-e na cloud |
| [0011](ADR-0011-pgbouncer-isolamento-pools.md) PgBouncer | Pools isolados |
| [0013](ADR-0013-observabilidade-otlp.md) Observabilidade | Telemetria única via OTLP |
| [0016](ADR-0016-saga-venda-compensacao.md) Saga | Compensação explícita na venda |
| [0017](ADR-0017-devolucao-troca-cancelamento.md) Devolução | Devolução, troca e cancelamento |
| [0018](ADR-0018-sessao-de-caixa.md) Caixa | Sessão de caixa |
| [0019](ADR-0019-ciclo-de-vida-certificado-a1.md) Certificado A1 | Ciclo de vida do certificado |

**Valem com o escopo de PDV:**

- **[0001](ADR-0001-modulos-por-contexto.md)**: não há `Catalog`, `Pricing` nem `Inventory`
  como contextos donos; há `StoreCatalog` (réplica), `ErpIntegration` e `Cashier`. A regra
  de schema por módulo vale igual.
- **[0007](ADR-0007-estoque-ledger-append-only.md)**: o ledger é o **registro do que a loja
  movimentou**, reportado ao ERP, e não a fonte da verdade do saldo. Vale pela
  auditabilidade e pela reconciliação.
- **[0009](ADR-0009-pricing-contexto-cache.md)**: o PDV guarda uma **réplica das regras de
  preço com vigência** e as resolve no balcão
  ([ADR-0034](ADR-0034-resolucao-de-preco-e-imposto-no-balcao.md)). O ERP é dono da regra.
- **[0010](ADR-0010-particionamento-retencao.md)**: vale para venda, itens, documento fiscal
  e movimento, que é onde está o volume.
- **[0015](ADR-0015-import-copy-staging.md)**: é a técnica da **sincronização ERP→PDV**
  (COPY binário, staging, merge, retomável).
- **[0014](ADR-0014-tenantid-dormente.md)**: sendo produto de mercado, multi-tenant é
  caminho provável. `TenantId` dormente é a decisão certa, e o inventário de prontidão
  daquele ADR é roteiro de trabalho.

**Não se aplicam:**

- **Motor de busca (o antigo ADR-0012, OpenSearch, removido)**: busca facetada de catálogo é problema
  do ERP ou do e-commerce, não do PDV. O caixa busca por código de barras e por descrição
  curta, e PostgreSQL resolve. Não há motor de busca.
- **Contexto de Reporting**: é o ERP que consolida. O RetailFlow expõe os dados da operação
  de loja e a reconciliação, nada além.

## Por quê

**Por que isso melhora o projeto.** Tentar ser PDV e dono de catálogo/preço/estoque ao
mesmo tempo é competir com o ERP do cliente — que já tem esses dados, já tem os processos
em volta deles, e não vai abrir mão. O produto com fronteira nítida é mais fácil de vender
e muito mais fácil de construir.

**Por que o ledger sobrevive mesmo sem ser dono do saldo.** Porque é o registro do que a
loja fez, e é ele que alimenta a reconciliação contra o ERP. Sem ele, quando o ERP recusar
um movimento não há como saber o que o PDV afirmou ter feito.

**Por que a réplica de preço continua exigindo vigência.** É consequência de P1: a loja
offline precisa aplicar a promoção na hora certa sem depender de estar conectada. A regra
tem de chegar **antes** de valer. Isso é verdade independentemente de quem é o dono do
preço.

## Alternativas descartadas

- **PDV + retaguarda de loja** (RetailFlow dono de catálogo, preço promocional e estoque
  físico; ERP só para financeiro). Rejeitada pelo escopo definido, mas é um caminho
  legítimo de evolução se os clientes pedirem promoção local.
- **Integração direta com um ERP específico.** Rejeitada: é produto de mercado.
- **Não replicar nada, consultar o ERP em tempo real.** Rejeitada por P1 e por R2: o ERP
  cai, e é lento demais para o caminho do caixa.

## Consequências

**Positivas**
- Fronteira de produto nítida: "o que acontece no balcão".
- Muito menos superfície para construir e manter.
- O diferencial (offline + fiscal) fica evidente, em vez de diluído.

**Negativas**
- **A complexidade não sumiu, mudou de lugar.** Saiu do domínio e entrou na integração —
  e integração multi-ERP é mais difícil de testar, porque o sistema do outro lado não é
  controlável nem reproduzível.
- **Cada cliente novo é um projeto de integração**, não um cadastro. Isso é modelo de
  negócio, não só arquitetura.
- Dependência de disponibilidade e qualidade de dado do ERP do cliente. Catálogo ruim no
  ERP vira PDV ruim, e a culpa percebida é do PDV.
