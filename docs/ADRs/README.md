# Architecture Decision Records (ADRs)

Um arquivo por decisão relevante e difícil de reverter. Não é um design doc: é o registro
do *porquê* algo é como é, para ninguém ter que reconstruir o raciocínio (ou reabrir a
discussão) a partir de histórico de chat.

> ### Dois conjuntos convivem aqui, de propósito
>
> **`NNN-*`**: decisões de implementação, em inglês.
>
> **`ADR-00NN-*`**: a arquitetura do produto, em português, porque o domínio fiscal não se
> traduz bem.
>
> Quando os dois conjuntos tratam do mesmo tema, o status diz qual está valendo. Números e
> nomes de arquivo nunca mudam, para os links continuarem funcionando.

---

## Decisões de implementação

| # | Título | Status |
|---|-------|--------|
| [006](006-messaging-and-mediator-library-choice.md) | Escolha da biblioteca de mensageria e mediator (Wolverine) | Aceita, implementada |
| 003 | Avaliação de Event Sourcing | Não escrita: a [ADR-0008](ADR-0008-rabbitmq-sem-kafka.md) descarta Event Sourcing no núcleo |
| 005 | Estratégia de segurança | Respondida em parte pelas [ADR-0019](ADR-0019-ciclo-de-vida-certificado-a1.md), [ADR-0026](ADR-0026-identidade-do-edge.md), [ADR-0027](ADR-0027-dados-pessoais-e-retencao.md), [ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md), [ADR-0038](ADR-0038-operadores-do-caixa-offline.md), [ADR-0039](ADR-0039-deploy-staging-e-segredos.md) e [ADR-0040](ADR-0040-producao-vm-sp-neon-r2.md) |

---

## Arquitetura do produto

Modelo: [architecture-c4.md](../DesignDocs/architecture-c4.md) ·
Schema: [schema-v1.sql](../DesignDocs/schema-v1.sql)

### Premissas e restrições

> **`P` = Premissa**: uma decisão de negócio, revisável. Mudar uma muda a arquitetura.
> **`R` = Restrição**: um fato do mundo. Não é negociável; o design se adapta a ela.

| # | |
|---|---|
| P1 | A loja precisa continuar vendendo quando o link cai |
| P2 | Sem Event Sourcing no núcleo |
| P3 | O ERP do cliente é dono de catálogo, preço e estoque; o PDV replica e reporta |
| P4 | Produto de mercado: precisa conversar com vários ERPs |
| R1 | SEFAZ e adquirente são terceiros lentos e instáveis |
| R2 | O ERP também cai. Uma venda nunca depende dele em tempo real |

### Índice por papel de arquitetura

Cada ADR aparece uma vez, sob o papel dono da decisão. Papéis ainda sem decisão (por
exemplo, Arquiteto de Cloud, já que o produto é agnóstico de provedor) foram omitidos.
Comece pela **0020**: ela define o escopo dentro do qual todas as outras decisões operam.

#### Arquiteto Corporativo

| ADR | Decisão | Estado |
|---|---|---|
| [0020](ADR-0020-escopo-pdv-multi-erp.md) | **PDV, não plataforma de varejo**: define o escopo das 0001–0019 | Aceita |

#### Arquiteto de Soluções

| ADR | Decisão | Estado |
|---|---|---|
| [0002](ADR-0002-quatro-deployables.md) | Poucos deployables; extrair sob pressão (sete na cloud + Edge) | Implementada |
| [0005](ADR-0005-store-edge-operacao-offline.md) | Store Edge: a loja vende offline | Implementada |
| [0006](ADR-0006-fiscal-contexto-isolado.md) | Fiscal dividido: NFC-e no Edge, NF-e na cloud | Implementada |
| [0016](ADR-0016-saga-venda-compensacao.md) | Saga de venda com reserva por TTL e compensação | Implementada com revisões: retomada pelo reenvio, estorno automático de cobrança TEF com fila de exceções no Admin, reserva por TTL descartada na venda de balcão, e a devolução como compensação do passo 5, com pendência no Admin para NFC-e cancelada sem devolução |
| [0017](ADR-0017-devolucao-troca-cancelamento.md) | Cancelamento, devolução e troca como fluxos distintos | Implementada |
| [0018](ADR-0018-sessao-de-caixa.md) | Sessão de caixa obrigatória, conferência cega | Implementada |
| [0021](ADR-0021-erp-connector-anticorrupcao.md) | ERP Connector: anticorrupção com modelo canônico | Implementada |
| [0023](ADR-0023-contrato-versionado-edge-cloud.md) | Contrato versionado Edge ↔ Cloud | Implementada |
| [0024](ADR-0024-integracao-erp-por-capacidade.md) | Integração com ERP por capacidades | Implementada |
| [0028](ADR-0028-evolucao-do-modelo-canonico.md) | Evolução do modelo canônico | Parcial: contratos versionados pelo nome (`V1`) |
| [0033](ADR-0033-fechamento-do-dia.md) | Manifesto de fim de dia além do trickle | Implementada |
| [0034](ADR-0034-resolucao-de-preco-e-imposto-no-balcao.md) | Preço, promoção e imposto resolvidos no balcão | Implementada |
| [0035](ADR-0035-pagamento-tef-floor-limit.md) | Concentrador TEF, dois identificadores e floor limit | Implementada |
| [0037](ADR-0037-niveis-de-degradacao.md) | Níveis de degradação da loja | Proposta |

#### Arquiteto de Software

| ADR | Decisão | Estado |
|---|---|---|
| [0001](ADR-0001-modulos-por-contexto.md) | Organizar por bounded context, não por camada | Implementada |
| [0022](ADR-0022-grafo-de-dependencia-entre-modulos.md) | Grafo de dependência entre módulos | Implementada |
| [0029](ADR-0029-fronteiras-internas-do-store-edge.md) | Fronteiras internas do Store Edge: namespaces verificados por testes | Implementada |
| [0003](ADR-0003-outbox-inbox.md) | Outbox transacional + inbox | Implementada |
| [0004](ADR-0004-idempotencia-pdv.md) | `Idempotency-Key` obrigatória nas escritas do PDV | Implementada |
| [0009](ADR-0009-pricing-contexto-cache.md) | Preço como regras com vigência, resolvidas por função pura (em StoreCatalog) | Implementada |
| [0030](ADR-0030-estrategia-de-testes-e-resiliencia.md) | Estratégia de testes e resiliência | Implementada |
| [006](006-messaging-and-mediator-library-choice.md) | Wolverine como bus e mediator | Implementada |

#### Arquiteto de Dados e Informação

| ADR | Decisão | Estado |
|---|---|---|
| [0007](ADR-0007-estoque-ledger-append-only.md) | Estoque como ledger append-only | Implementada |
| [0010](ADR-0010-particionamento-retencao.md) | Particionamento temporal e retenção no PostgreSQL | Implementada: job cria os meses à frente, arquiva os antigos e exporta o arquivo para Parquet no object storage; réplica de leitura para o feed de catálogo e a saúde da rede |
| [0014](ADR-0014-tenantid-dormente.md) | `TenantId` presente e dormente desde o dia 0 — revisado: etapa 1 do multi-tenant (tenant do token, RLS, quota por tenant) | Implementada |
| [0015](ADR-0015-import-copy-staging.md) | COPY binário e staging no sync ERP→PDV | Parcial: cada página do ERP entra na réplica de catálogo por COPY binário em staging temporária e um merge só; o import de arquivo com rejeição por linha não existe |
| [0031](ADR-0031-identidade-da-transacao.md) | Identidade da transação: data de movimento + sequência por caixa | Implementada |
| [0032](ADR-0032-hierarquia-de-parametro.md) | Hierarquia de parâmetro com escopo e vigência | Parcial |

#### Arquiteto de Infraestrutura

| ADR | Decisão | Estado |
|---|---|---|
| [0008](ADR-0008-rabbitmq-sem-kafka.md) | RabbitMQ com quorum queues; sem Kafka | Implementada |
| [0011](ADR-0011-pgbouncer-isolamento-pools.md) | PgBouncer e isolamento de pools por workload | Implementada |
| [0013](ADR-0013-observabilidade-otlp.md) | Pipeline único de telemetria via OTLP; Seq só em dev | Implementada: métricas no Prometheus/Grafana; logs e traces no Seq (dev e staging) e no Loki/Tempo (produção) |
| [0025](ADR-0025-atualizacao-frota-edge.md) | Estratégia de atualização da frota de Edges | Implementada |
| [0039](ADR-0039-deploy-staging-e-segredos.md) | Deploy: staging numa máquina com Docker, migração como etapa, rollback e segredos em arquivo | Implementada |
| [0040](ADR-0040-producao-vm-sp-neon-r2.md) | Produção: VM em São Paulo, Postgres no Neon, objetos no R2, HTTPS pelo Caddy e login no Admin | Implementada (sem ambiente no ar) |

#### Arquiteto de Segurança da Informação

| ADR | Decisão | Estado |
|---|---|---|
| [0019](ADR-0019-ciclo-de-vida-certificado-a1.md) | Ciclo de vida do certificado A1 nas lojas | Implementada |
| [0026](ADR-0026-identidade-do-edge.md) | Identidade e autenticação do Edge | Implementada |
| [0036](ADR-0036-identidade-de-pessoas-keycloak.md) | Identidade de pessoas e back-office: Keycloak validado no Gateway | Implementada |
| [0038](ADR-0038-operadores-do-caixa-offline.md) | Operadores do caixa: Keycloak como origem, PIN conferido na loja sem internet | Implementada |
| [0027](ADR-0027-dados-pessoais-e-retencao.md) | Dados pessoais, retenção e ciclo de vida do SQLite | Implementada |

O estado reflete o código. "Parcial" e "Não implementada" aparecem de propósito: a ADR
registra a decisão; o estado diz até onde o código chegou.

---

## Modelo

```markdown
# ADR-NNNN: Título

## Status
Proposta | Aceita | Substituída pela ADR-XXXX

## Contexto
Que problema forçou esta decisão? Quais restrições se aplicavam?

## Decisão
O que foi decidido, dito de forma direta.

## Consequências
O que fica mais fácil, o que fica mais difícil, que risco está sendo aceito.

## Alternativas consideradas
O que mais estava na mesa e por que perdeu.
```
