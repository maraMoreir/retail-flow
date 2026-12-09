# ADR-0002 — Poucos deployables na cloud; extrair sob pressão, não por antecipação

**Status:** Proposto · **Data:** 2026-09-30

## Contexto

O RetailFlow precisa de fronteiras de processo na cloud sem ter, ainda, tráfego, time
definido nem perfil de carga medido. Separar cada contexto num serviço próprio desde o
início (Sales, Inventory, Fiscal, Notification, Reporting, Worker) cobraria o custo de um
sistema distribuído sem nenhum dos benefícios.

## Decisão

Poucos executáveis na cloud, cada um justificado por perfil de escala, de falha ou de
release diferente, mais um na loja:

| Executável | Conteúdo | Motivo de existir separado |
|---|---|---|
| `RetailFlow.Api` | Sales, Returns, Cashier, Payments, StockLedger, StoreCatalog, Customers, DeviceManagement (frota e identidade do Edge), auditoria do dia ([ADR-0033](ADR-0033-fechamento-do-dia.md)) | Caminho síncrono. Escala por RPS. |
| `RetailFlow.Fiscal` (`Fiscal.Host`) | NF-e de devolução, faixas de numeração, arquivo do XML, reconciliação com a SEFAZ. Só ele carrega o módulo Fiscal | Depende de terceiro lento com limite de taxa. Isolamento de falha. |
| `RetailFlow.Workers` | Host de consumidores de fila (Wolverine). Ainda sem consumidores: projeções e notificação entram aqui | Escala por profundidade de fila, não por RPS. |
| `RetailFlow.OutboxRelay` | Recuperação da outbox durável do Wolverine ([ADR-0003](ADR-0003-outbox-inbox.md)): o que ficou para trás quando quem gravou morreu antes de publicar, ou quando o broker estava fora | Poucas réplicas, fixas; padrão de acesso ao banco diferente da Api. |
| `RetailFlow.ErpConnector` | Camada de anticorrupção com o ERP ([ADR-0021](ADR-0021-erp-connector-anticorrupcao.md), [ADR-0024](ADR-0024-integracao-erp-por-capacidade.md)) | Perfil de falha próprio: depende do ERP do cliente. |
| `RetailFlow.Gateway` | YARP: validação de token e rate limit por loja ([ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md)) | Borda única de entrada. |
| `RetailFlow.Admin` | Blazor Server, só via Gateway | Interface de operação, release independente do caixa. |
| `RetailFlow.StoreEdge` | Roda na loja | [ADR-0005](ADR-0005-store-edge-operacao-offline.md). |

Carga em massa não tem executável próprio: a carga vinda do ERP é feita pelo ErpConnector,
e a carga por `COPY` do [ADR-0015](ADR-0015-import-copy-staging.md) ainda não está
implementada.

Critério objetivo para extrair um módulo depois: **perfil de escala diferente**, **perfil de
falha diferente** ou **cadência de release conflitante**. Não "porque é microsserviço".

## Por quê

Um serviço por contexto sem tráfego não é arquitetura distribuída — é monolito distribuído. Sales
chamando Inventory por HTTP paga latência de rede, serialização, timeout, retry,
inconsistência parcial e rastreamento distribuído para resolver um problema que ainda não
existe. E como os dois seriam versionados e implantados juntos de qualquer forma, não há
nem o benefício de autonomia de release.

O custo de não separar agora é baixo porque [ADR-0001](ADR-0001-modulos-por-contexto.md)
já mantém a fronteira: módulos com schema próprio e comunicação por interface pública. A
extração é trocar uma chamada in-process por um cliente HTTP atrás da mesma interface.

O custo de separar cedo é alto e permanente: cada fronteira de processo vira um contrato
que precisa de versionamento, teste de contrato e compatibilidade retroativa.

**Fiscal é a exceção justificada.** É o único cujo tempo de resposta depende de um sistema
fora do nosso controle, com limite de taxa e indisponibilidade frequente. Dentro da Api,
uma parada da SEFAZ prenderia threads e conexões de banco que a venda precisa — falha de um
terceiro derrubando o caixa. A separação aqui compra isolamento de falha real, hoje.

## Alternativas descartadas

- **Monolito único (tudo num processo).** Rejeitada: workers de fila e API síncrona têm
  modelos de escala incompatíveis; e Fiscal precisa de isolamento de falha.
- **Um serviço por contexto desde o dia 0.** Rejeitada pelos motivos acima.
- **Serverless por função.** Rejeitada: cold start no caminho do caixa e dificuldade de
  manter pool de conexões contra PostgreSQL.

## Consequências

**Positivas**
- Menos superfície operacional para depurar durante o desenvolvimento.
- Transação local ainda disponível dentro da Api enquanto os módulos convivem — mas o
  código não deve assumi-la (ver consequências do ADR-0001).

**Negativas**
- A Api concentra oito módulos: um bug de memória em StoreCatalog derruba Sales junto. Aceito
  enquanto o volume não justificar o contrário.
- Escala é grosseira: escalar Sales significa escalar StoreCatalog junto, desperdiçando recurso.
  É o primeiro sintoma que deve disparar a extração.
- Exige disciplina contínua. Sem os testes de arquitetura, os módulos viram um monolito
  comum em poucos meses.
