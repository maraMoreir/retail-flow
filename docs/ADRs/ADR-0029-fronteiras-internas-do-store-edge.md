# ADR-0029 — Fronteiras internas do Store Edge

**Status:** Proposto · **Data:** 2026-09-30
**Aplica ao Edge o que o [ADR-0022](ADR-0022-grafo-de-dependencia-entre-modulos.md) definiu para a cloud**

## Contexto

O Edge concentra venda, caixa, fiscal, assinatura, contingência, réplica de catálogo,
outbox e sincronização — tudo em um processo, sobre um SQLite.

Isso é um monólito modular, e para uma caixa de PDV está **certo**. O problema não é
estar junto; é estar junto **sem fronteira**, e virar:

```
SalesService → FiscalService → SyncService → SQLite → ERP
```

com todos alcançando tudo. O Edge é onde tudo converge, o que o torna o candidato natural
a apodrecer primeiro — e é o componente que roda em 500 máquinas fora do nosso alcance.

## Decisão

### Módulos internos como namespaces de um assembly

Os módulos do Edge são **namespaces dentro de `RetailFlow.StoreEdge`**, com a fronteira
verificada por teste de arquitetura (`EdgeBoundaryTests`):

```
RetailFlow.StoreEdge
├── Sales        venda e fechamento do dia (EndOfDay)
├── Cashier      sessão de caixa, sangria, fechamento
├── Returns      devolução no balcão
├── Customers    cache mínimo de cliente, sob demanda
├── Fiscal       emissão, contingência, faixa de numeração, transmissão
├── Catalog      réplica de produto e regras de preço
├── Sync         ciclo de sync, deltas, contrato com a cloud
├── Outbox       fila local, estados, confirmação
├── Tef          concentrador TEF (ADR-0035)
├── Telemetry
├── Fleet        identidade e atualização do Edge
├── Peripherals  impressora, gaveta, DANFE ESC/POS
├── Storage      SQLite e retenção
└── LocalApi     raiz de composição: venda, devolução, troca, cliente, gaveta
```

Os módulos de domínio da cloud (Sales, Returns, Cashier, Payments, StoreCatalog, Fiscal,
DeviceManagement) são referenciados como assemblies: o Edge roda as mesmas regras que a
cloud roda de novo quando a mensagem chega.

### O carrinho vive no caixa

O Edge não guarda venda em aberto. O caixa envia o carrinho fechado no checkout
(`POST /sales`), e o `LocalApi` precifica pela réplica, fecha a venda, emite a NFC-e e grava
venda, caixa e outbox numa transação SQLite. O mesmo id de venda devolve a primeira
resposta, então o caixa só repete. Um restart do Edge não perde carrinhos.

`Sales` não chama `Fiscal`: quem orquestra o checkout é o `LocalApi`.

### Devolução no balcão

`Returns` (prefixo `returns_`) faz a devolução funcionar com a cloud fora
([ADR-0005](ADR-0005-store-edge-operacao-offline.md), [ADR-0017](ADR-0017-devolucao-troca-cancelamento.md)).
Ele guarda o que cada devolução tirou da venda, por linha e por forma de pagamento, e com
isso a segunda devolução do mesmo item, ainda offline, é recusada. O `LocalApi` compõe: lê
a venda em `Sales`, o caixa em `Cashier` e enfileira `return.completed.v1` na `Outbox`, tudo
numa transação SQLite. A NF-e de devolução é emitida na cloud
([ADR-0006](ADR-0006-fiscal-contexto-isolado.md)). O estorno em cartão sem o adquirente
fica registrado como não confirmado e continua devido ao cliente.

### Periféricos no Edge, de forma transitória

O lugar dos periféricos é o caixa: impressora, gaveta e pinpad são
cabeados ao terminal. Enquanto o POS App não existe, `Peripherals` mora no Edge com as
interfaces e o DANFE ESC/POS; muda para o POS App na Fase 3.

### SQLite compartilhado, mas não a leitura cruzada

O arquivo é um só — processos separados numa caixa de PDV seriam complexidade operacional
sem contrapartida. Mas **nenhum módulo lê tabela de outro**. A separação é por prefixo de
tabela (`sales_`, `cash_`, `returns_`, `customer_`, `fiscal_`, `catalog_`, `outbox_`,
`tef_`, `device_`), e `EdgeBoundaryTests` falha se um SQL tocar tabela de outro prefixo.

É a versão possível do "schema por módulo" do
[ADR-0001](ADR-0001-modulos-por-contexto.md): SQLite não tem schema, então o prefixo e o
teste fazem o papel.

### Conectividade mora em um lugar só

Apenas `Sync` sabe se há rede. `Sales`, `Cashier` e `Fiscal` **nunca** consultam
estado de conexão — escrevem na `Outbox` e seguem.

A exceção deliberada é `Fiscal`, que precisa saber se a SEFAZ respondeu para decidir
`tpEmis` ([ADR-0006](ADR-0006-fiscal-contexto-isolado.md)). Mas isso é
**"a SEFAZ respondeu?"**, não **"estou online?"** — perguntas diferentes, e confundi-las
produz o bug de a loja entrar em contingência porque a *cloud* caiu, o que não tem
relação nenhuma.

### O mesmo grafo da cloud, reduzido

```
Sales     ──► Catalog · Cashier · Outbox
Cashier   ──► Outbox
Fiscal    ──► Outbox
Sync      ──► Outbox (lê e confirma) · Catalog (aplica deltas) · Fiscal (arrenda faixas)
Fleet     ──► Fiscal (informa o certificado A1 em uso)
Todos (exceto Peripherals) ──► Storage
LocalApi  ──► qualquer módulo (raiz de composição)
```

`Sync` **não** referencia `Sales`, `Cashier` nem `Returns`. Ela lê a `Outbox`, aplica deltas
via API pública de `Catalog` e arrenda faixas de numeração para `Fiscal`. O cache de
cliente é preenchido pelo `LocalApi`, não pela sincronização. Mesma inversão que mantém o
`ErpIntegration` limpo na cloud
([ADR-0022](ADR-0022-grafo-de-dependencia-entre-modulos.md)).

### Não vira microsserviço

Processos separados numa caixa de loja significariam orquestração, IPC, supervisão e
depuração remota de vários processos — em hardware modesto, sem operador técnico no local.
Módulos num processo, com fronteiras verificadas por teste, entregam o que importa (isolamento de
mudança) sem nada disso.

## Por quê

**Por que namespaces com teste, e não um assembly por módulo.** Com o grafo e os prefixos
verificados por teste, a fronteira de compilação acrescentaria mais de dez projetos sem
pegar nada que os testes já não peguem. O que não pode existir é fronteira que dependa só
de disciplina humana, numa base que roda fora do nosso alcance e é atualizada por anéis.

**Por que isolar conectividade em um módulo.** É o que torna o modo offline testável de
verdade: basta impedir `Sync` de sair. Se cada módulo checasse rede, testar
offline exigiria simular falha em oito lugares — e o comportamento divergiria entre eles.

**Por que separar "estou online" de "a SEFAZ respondeu".** São independentes: a SEFAZ pode
estar fora com a internet perfeita, e o link da loja pode cair com a SEFAZ no ar. Um
único booleano de "online" colapsa os dois e produz contingência desnecessária — ou,
pior, deixa de acioná-la quando precisa.

**Por que `Sync` não referencia os módulos de venda.** Mesma razão da cloud:
é o módulo que mais muda (a cada versão de contrato) e não pode arrastar o domínio junto.

## Alternativas descartadas

- **Um único projeto, separação só por pasta.** Rejeitada: a fronteira seria só
  convenção. Por isso o grafo e os prefixos são teste.
- **Um assembly por módulo.** Rejeitada: mais de dez projetos e mais tempo de carga num
  hardware modesto, sem pegar nada que `EdgeBoundaryTests` já não pegue.
- **Microsserviços dentro da loja.** Rejeitada: complexidade operacional
  desproporcional em hardware de loja.
- **Um banco SQLite por módulo.** Tentador para isolar de verdade. Rejeitada: impediria
  transação única entre venda, movimento e outbox — que é exatamente a garantia que o
  [ADR-0003](ADR-0003-outbox-inbox.md) depende. Um arquivo, com fronteira por convenção
  testada.
- **Reaproveitar os módulos da cloud com outro provider de persistência.** Rejeitada: o
  mundo do Edge é uma loja só, com modelo diferente. Compartilhamos domínio e
  `Fiscal.Core` ([ADR-0022](ADR-0022-grafo-de-dependencia-entre-modulos.md)), não
  repositórios.

## Consequências

**Positivas**
- Modo offline testável bloqueando um módulo.
- Contingência fiscal desacoplada de conectividade — decisões independentes, como no mundo real.
- O componente mais crítico do produto tem fronteira verificada no build, não só boa intenção.
- Um restart do Edge não perde venda em andamento, porque o carrinho vive no caixa.

**Negativas**
- Namespaces no mesmo assembly **permitem** referências que o compilador não barra, e um
  SQLite compartilhado permite um `JOIN` entre prefixos. Só `EdgeBoundaryTests` vê isso;
  o teste é a fronteira e precisa ser mantido junto com o grafo.
- Enquanto `Peripherals` mora no Edge, o caixa depende do Edge para imprimir e abrir a gaveta.
- Sem transação distribuída entre módulos — mas também não se quer isso num processo só.
- A distinção entre "online" e "SEFAZ respondeu" é sutil e será confundida por quem chegar
  depois. Precisa estar nomeada explicitamente no código, não só neste ADR.
