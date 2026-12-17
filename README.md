# RetailFlow

> Um **PDV** (ponto de venda) offline-first para redes de varejo brasileiras, pensado para se
> integrar ao ERP que o cliente já usa.

![Status](https://img.shields.io/badge/status-EM%20DESENVOLVIMENTO-blue)
![.NET](https://img.shields.io/badge/.NET-10-blueviolet)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16-blue)
![RabbitMQ](https://img.shields.io/badge/RabbitMQ-4-orange)
![License](https://img.shields.io/badge/License-MIT-green)

---

## O que é

Um PDV para o varejo físico. Ele é dono do **que acontece no balcão**:

| O RetailFlow é dono de | O ERP do cliente é dono de |
|---|---|
| Venda | Cadastro de produtos |
| Documento fiscal (NFC-e / NF-e) | Preço e política comercial |
| Sessão de caixa | Saldo de estoque |
| Pagamento / captura TEF | Clientes |
| Devolução e troca | Contabilidade e relatórios |

O RetailFlow **replica** o que pertence ao ERP para conseguir vender offline e **devolve**
ao ERP o que a loja fez. Ele nunca cadastra produto, nunca define preço e nunca é a fonte
da verdade do estoque.

Essa fronteira é o produto.

## O que torna difícil

Três coisas, e elas são o motivo de a arquitetura ser como é.

**1. A loja precisa continuar vendendo quando o link cai.** Não degradar: vender. Isso
exige um processo rodando em hardware dentro da loja (**Store Edge**), uma faixa local de
numeração fiscal e o certificado A1 na loja. Não dá para adaptar depois.

**2. A NFC-e precisa ser autorizada antes de o cupom imprimir**, porque o cupom traz o
protocolo. E a SEFAZ cai. Por isso a emissão é **local**, com timeout curto e queda para a
contingência offline (`tpEmis=9`), que é um modo de operação legal, não um tratamento de erro.

**3. Ele precisa conversar com qualquer ERP.** SAP, Protheus, Sankhya: cada um com seu
modelo, vocabulário e transporte (REST, SOAP, arquivo em SFTP). Sem uma camada de
anticorrupção, o primeiro cliente define o domínio do produto e o segundo exige reescrever.

---

## Arquitetura

```
┌─ LOJA (uma por unidade) ────────────┐      ┌─ CLOUD ─────────────────────────┐
│                                     │      │                                 │
│   App PDV ──► Store Edge ──► SQLite │      │   API Gateway                   │
│                   │                 │      │        │                        │
│                   ├──► Pinpad/TEF   │      │        ├──► Api                 │
│                   │                 │      │        │    Vendas · Devoluções │
│                   └──► SEFAZ        │      │        │    Caixa · Pagamentos  │
│                        NFC-e        │      │        │                        │
│                        assinada     │      │        └──► Fiscal              │
│                        localmente   │      │             NF-e · faixas       │
│                                     │      │             conciliação         │
│   • réplica de catálogo e preço     │      │                                 │
│   • faixa de numeração arrendada    │      │   ErpConnector                  │
│   • certificado A1                  │      │     modelo canônico + adapters  │
│   • outbox local                    │      │        │                        │
│   • sessão de caixa                 │      │        └──► ERP do cliente      │
│                                     │      │                                 │
└──────────────┬──────────────────────┘      └─────────────────────────────────┘
               │  HTTPS + Idempotency-Key
               └──────────────────────────────────────►
```

Visão geral por escrito: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Telas

Capturadas do ambiente de desenvolvimento local, com o catálogo de demonstração e sem SEFAZ
configurada (por isso a nota sai em contingência).

### App do caixa

Servido pelo próprio Store Edge e aberto no navegador do caixa; funciona sem internet.

| | |
|---|---|
| <img src="docs/telas/caixa-abrir.jpg" alt="Abertura do caixa" width="400"><br>**Abertura do caixa**: matrícula, PIN e fundo de troco | <img src="docs/telas/caixa-venda.jpg" alt="Venda em andamento" width="400"><br>**Venda**: leitor, quantidade (`3*`) e peso (`1,25kg*`) |
| <img src="docs/telas/caixa-pagamento.jpg" alt="Pagamento" width="400"><br>**Pagamento**: dinheiro, crédito, débito, Pix e CPF na nota | <img src="docs/telas/caixa-cupom.jpg" alt="Cupom" width="400"><br>**Cupom** (DANFE NFC-e) com QR Code, troco e aviso de contingência; vai para a impressora térmica da loja |
| <img src="docs/telas/caixa-nivel-da-loja.jpg" alt="Nível da loja" width="400"><br>**Nível da loja**: o que funciona agora, sem bloquear a venda | <img src="docs/telas/caixa-bloqueado.jpg" alt="Caixa bloqueado" width="400"><br>**Caixa bloqueado** depois de 5 minutos parado; destrava com o PIN |

### Admin (retaguarda)

| | |
|---|---|
| <img src="docs/telas/admin-visao-geral.jpg" alt="Visão geral" width="400"><br>**Visão geral**: a fila do que precisa de atenção | <img src="docs/telas/admin-lojas.jpg" alt="Lojas" width="400"><br>**Lojas**: CNPJ, UF, fuso, virada do dia e piloto |
| <img src="docs/telas/admin-saude.jpg" alt="Saúde da rede" width="400"><br>**Saúde da rede**: o que cada Store Edge reportou | <img src="docs/telas/admin-fechamento.jpg" alt="Fechamento do dia" width="400"><br>**Fechamento do dia**: conferência venda a venda |
| <img src="docs/telas/admin-notas.jpg" alt="Notas fiscais" width="400"><br>**Notas fiscais**: NFC-e e NF-e, DANFE e cancelamento | <img src="docs/telas/admin-catalogo.jpg" alt="Catálogo" width="400"><br>**Catálogo**: o que o ERP manda e por que não vende |
| <img src="docs/telas/admin-integracao.jpg" alt="Integração ERP" width="400"><br>**Integração ERP**: cadastro a cadastro, último ciclo | <img src="docs/telas/admin-divergencias.jpg" alt="Divergências" width="400"><br>**Divergências**: o que o ERP recusou, com prazo e dono |
| <img src="docs/telas/admin-operadores.jpg" alt="Operadores" width="400"><br>**Operadores**: quem o Keycloak diz que opera o caixa, e o PIN de cada um | |

---

## Decisões

As decisões ficam em [docs/ADRs](docs/ADRs/README.md): um arquivo por escolha relevante e
difícil de reverter, cada um registrando as alternativas descartadas e as consequências,
inclusive as ruins.

| ADR | Decisão |
|---|---|
| [0001](docs/ADRs/ADR-0001-modulos-por-contexto.md) | Organizar o código por bounded context, não por camada |
| [0002](docs/ADRs/ADR-0002-quatro-deployables.md) | Poucos deployables na cloud; extrair sob pressão, não por antecipação |
| [0003](docs/ADRs/ADR-0003-outbox-inbox.md) | Outbox transacional na publicação, Inbox na recepção |
| [0004](docs/ADRs/ADR-0004-idempotencia-pdv.md) | `Idempotency-Key` obrigatória em toda escrita vinda do PDV |
| [0005](docs/ADRs/ADR-0005-store-edge-operacao-offline.md) | Store Edge: a loja vende com o link caído |
| [0006](docs/ADRs/ADR-0006-fiscal-contexto-isolado.md) | Fiscal partido em dois: NFC-e no Edge, NF-e e governança na cloud |
| [0007](docs/ADRs/ADR-0007-estoque-ledger-append-only.md) | Estoque como ledger append-only, com snapshot e reserva efêmera |
| [0008](docs/ADRs/ADR-0008-rabbitmq-sem-kafka.md) | RabbitMQ com quorum queues; sem Kafka, sem Event Sourcing |
| [0009](docs/ADRs/ADR-0009-pricing-contexto-cache.md) | Preço como regras com vigência, resolvidas por função pura |
| [0010](docs/ADRs/ADR-0010-particionamento-retencao.md) | Particionamento temporal e retenção no PostgreSQL desde o schema inicial |
| [0011](docs/ADRs/ADR-0011-pgbouncer-isolamento-pools.md) | PgBouncer em transaction pooling e isolamento de pools por workload |
| [0013](docs/ADRs/ADR-0013-observabilidade-otlp.md) | Telemetria única via OTLP; Seq apenas em desenvolvimento |
| [0014](docs/ADRs/ADR-0014-tenantid-dormente.md) | `TenantId` desde o dia 0; etapa 1 do multi-tenant: tenant pelo token e isolamento por RLS no Postgres |
| [0015](docs/ADRs/ADR-0015-import-copy-staging.md) | Import em massa via COPY binário e tabela de staging |
| [0016](docs/ADRs/ADR-0016-saga-venda-compensacao.md) | Saga de venda com reserva por TTL e compensação explícita |
| [0017](docs/ADRs/ADR-0017-devolucao-troca-cancelamento.md) | Cancelamento, devolução e troca são três fluxos distintos |
| [0018](docs/ADRs/ADR-0018-sessao-de-caixa.md) | Sessão de caixa obrigatória, com conferência cega no fechamento |
| [0019](docs/ADRs/ADR-0019-ciclo-de-vida-certificado-a1.md) | Ciclo de vida do certificado A1 nas lojas |
| [0020](docs/ADRs/ADR-0020-escopo-pdv-multi-erp.md) | RetailFlow é um PDV multi-ERP, não uma plataforma de varejo |
| [0021](docs/ADRs/ADR-0021-erp-connector-anticorrupcao.md) | ERP Connector: camada de anticorrupção com modelo canônico |
| [0022](docs/ADRs/ADR-0022-grafo-de-dependencia-entre-modulos.md) | Grafo de dependência entre módulos |
| [0023](docs/ADRs/ADR-0023-contrato-versionado-edge-cloud.md) | Contrato versionado entre Edge e Cloud |
| [0024](docs/ADRs/ADR-0024-integracao-erp-por-capacidade.md) | Integração com ERP baseada em capacidades |
| [0025](docs/ADRs/ADR-0025-atualizacao-frota-edge.md) | Atualização da frota de Store Edges |
| [0026](docs/ADRs/ADR-0026-identidade-do-edge.md) | Identidade e autenticação do Store Edge |
| [0027](docs/ADRs/ADR-0027-dados-pessoais-e-retencao.md) | Dados pessoais, retenção e ciclo de vida do SQLite |
| [0028](docs/ADRs/ADR-0028-evolucao-do-modelo-canonico.md) | Evolução do modelo canônico |
| [0029](docs/ADRs/ADR-0029-fronteiras-internas-do-store-edge.md) | Fronteiras internas do Store Edge |
| [0030](docs/ADRs/ADR-0030-estrategia-de-testes-e-resiliencia.md) | Estratégia de testes e resiliência |
| [0031](docs/ADRs/ADR-0031-identidade-da-transacao.md) | Identidade da transação: data de movimento e sequência por caixa |
| [0032](docs/ADRs/ADR-0032-hierarquia-de-parametro.md) | Hierarquia de parâmetro com escopo e vigência |
| [0033](docs/ADRs/ADR-0033-fechamento-do-dia.md) | Fechamento do dia: manifesto de fim de dia além do trickle |
| [0034](docs/ADRs/ADR-0034-resolucao-de-preco-e-imposto-no-balcao.md) | Resolução de preço, promoção e imposto no balcão |
| [0035](docs/ADRs/ADR-0035-pagamento-tef-floor-limit.md) | Pagamento na loja: concentrador TEF, dois identificadores e floor limit |
| [0036](docs/ADRs/ADR-0036-identidade-de-pessoas-keycloak.md) | Identidade de pessoas e back-office: Keycloak validado no Gateway |
| [0037](docs/ADRs/ADR-0037-niveis-de-degradacao.md) | Níveis de degradação da loja |
| [0038](docs/ADRs/ADR-0038-operadores-do-caixa-offline.md) | Operadores do caixa: Keycloak como origem, PIN conferido na loja |
| [0039](docs/ADRs/ADR-0039-deploy-staging-e-segredos.md) | Deploy: staging com Docker, migração como etapa, rollback e segredos em arquivo |
| [0040](docs/ADRs/ADR-0040-producao-vm-sp-neon-r2.md) | Produção: VM em São Paulo, Postgres no Neon, objetos no R2, HTTPS pelo Caddy e login no Admin |
| [006](docs/ADRs/006-messaging-and-mediator-library-choice.md) | Wolverine como biblioteca de mensageria e mediator |

As notas de implementação antigas 001, 002 e 004 foram substituídas e removidas.

---

## Stack

Tudo abaixo está em uso hoje; as versões estão fixadas em `Directory.Packages.props`,
`global.json` e `docker-compose.yml`.

| Área | Tecnologia | O que faz aqui |
|---|---|---|
| **Runtime** | .NET 10 (SDK 10.0.400), C# | Todos os hosts e módulos |
| **Web** | ASP.NET Core minimal APIs, OpenAPI | Api, Fiscal, ErpConnector e a API local do Store Edge |
| | Blazor (interactive server) | O Admin |
| | YARP 2.3 | API Gateway: roteamento, rate limit por loja, políticas de dispositivo vs. admin |
| **Mensageria** | WolverineFx 6.29 (+ integrações EF Core, PostgreSQL, RabbitMQ, FluentValidation) | Mediator, outbox/inbox transacional, handlers de mensagens |
| | RabbitMQ 4 (exchange fanout) | Eventos de integração entre hosts |
| **Dados** | PostgreSQL 16, um schema por módulo | Banco da cloud; Row-Level Security por tenant, com um papel de aplicação sem `BYPASSRLS` |
| | EF Core 10 + Npgsql | Persistência e migrations |
| | PgBouncer 1.24 (transaction pooling) | Isolamento de pools entre workloads (ADR-0011) |
| | SQLite + SQLCipher (`SQLitePCLRaw.bundle_e_sqlcipher`) | Banco local criptografado do Store Edge |
| | Redis 7 (StackExchange.Redis) | Cache |
| | SeaweedFS (API S3) + AWS SDK for S3 | Object storage: XML fiscal guardado por cinco anos, arquivos de ERP |
| **Identidade e segurança** | Keycloak 26 | Pessoas e a conta de serviço do Admin (OIDC, client credentials); operadores do caixa com PIN conferido na loja (ADR-0038) |
| | Autenticação JWT bearer | Tokens do Admin e tokens de dispositivo do Edge |
| | ECDSA P-256 (`System.Security.Cryptography`) | Identidade do Edge: chave nascida no dispositivo, prova de posse |
| | XMLDSig (`System.Security.Cryptography.Xml`, `.Pkcs`) | Assinatura da NFC-e/NF-e com o certificado A1 |
| **Fiscal** | Leiaute NFC-e/NF-e 4.00, SOAP 1.2 para a SEFAZ, QR Code v2 | Emissão, contingência (`tpEmis=9`), cancelamento, inutilização |
| | ESC/POS | Impressão do cupom (DANFE NFC-e) e gaveta de dinheiro |
| **Integração com ERP** | SAP S/4HANA OData v2 | Produtos, preços, estoque, clientes |
| | Protheus REST, arquivos Sankhya | Segundo e terceiro adapters: catálogo, preço, estoque (Protheus) e clientes |
| **Resiliência** | Polly 8, `Microsoft.Extensions.Http.Resilience` | Retries, timeouts e circuit breakers nas chamadas externas |
| | FluentValidation 12 | Validação de requisições e mensagens |
| **Observabilidade** | OpenTelemetry (OTLP) + Collector 0.120 com tail sampling | Um único pipeline para logs, métricas e traces |
| | Prometheus 3 + Grafana 11 | Métricas, o painel de SLIs e os alertas provisionados (dev e staging) |
| | Serilog + Seq | Logs e traces em desenvolvimento e no staging |
| | Health checks do ASP.NET Core (Postgres, RabbitMQ, Redis) | Liveness e readiness |
| **Testes** | xUnit 2.9, `Microsoft.AspNetCore.Mvc.Testing` | Testes unitários e de integração; testes de contrato reproduzem respostas gravadas de ERP e SEFAZ (ADR-0030) |
| | Testcontainers (PostgreSQL, RabbitMQ, Redis) | Testes de integração contra infraestrutura real |
| | NetArchTest | Regras de arquitetura: fronteiras de módulo, um host por container |
| | BenchmarkDotNet | Testes de performance |
| | `Microsoft.Extensions.TimeProvider.Testing`, coverlet | Relógio controlado, cobertura |
| **Infraestrutura** | Docker Compose | Dependências locais, mais backup automático do banco; o staging inteiro |
| | Docker (um Dockerfile para os sete hosts), GHCR | Imagens dos hosts, publicadas pelo CD |
| | GitHub Actions | CI (build, testes e schema a cada push) e CD da `staging` para o ambiente |
| | Docker secrets + DPAPI | Segredos do staging em arquivo; a chave do banco do Edge selada no Windows |

---

## Conectando ao SAP S/4HANA

O adapter SAP lê quatro APIs OData v2 padrão e nunca acessa o banco HANA diretamente. Numa
implantação real, cada passo abaixo pertence a uma equipe diferente do lado do cliente. A
coluna **Quem** mostra qual.

| Serviço | Usado para |
|---|---|
| `API_PRODUCT_SRV` | Catálogo (`A_Product` + descrições) |
| `API_SLSPRICINGCONDITIONRECORD_SRV` | Preços (`A_SlsPrcgCndnRecdValidity`, condições `PR00` / `VKP0`, snapshot completo: a API não tem timestamp de alteração) |
| `API_MATERIAL_STOCK_SRV` | Estoque (`A_MatlStkInAcctMod`) |
| `API_BUSINESS_PARTNER` | Clientes (`A_BusinessPartner`, apenas pessoas com CPF) |

O preço é **somente leitura**: o RetailFlow lê as condições do SAP e não escreve de volta.
Alterar preço continua sendo no SAP (`VK11`/`VK12` ou o app Fiori de condições), e a
próxima sincronização leva o novo valor às lojas.

| # | Passo | Quem | Como |
|---|---|---|---|
| 1 | Confirmar a release | Basis | *Sistema → Status → informações de componente*: `S4CORE` 105 (2020) ou superior. No ECC (só `SAP_APPL`) essas APIs não existem. |
| 2 | Definir a rota | Arquiteto de integração (PI/PO, CPI) | Direto no Gateway do S/4, ou pelo middleware do cliente quando a política exige que todo sistema externo passe por ele. Via PI/PO ou CPI, o iFlow expõe os mesmos quatro recursos e `BaseUrl` aponta para o middleware. |
| 3 | Ativar os serviços OData | Basis (admin do SAP Gateway) | `/IWFND/MAINT_SERVICE` → *Inserir serviço*: alias de sistema `LOCAL`, nome técnico do serviço como acima, *Objeto local* ou request de transporte. Um por serviço. |
| 4 | Testar dentro do SAP | Basis | `/IWFND/GW_CLIENT`: `GET /sap/opu/odata/sap/API_PRODUCT_SRV/A_Product?$top=5&$format=json` → `200`. Um `403` com `/IWFND/MED/170` significa que o serviço ainda não foi ativado. |
| 5 | Expor HTTPS | Basis + rede | Porta HTTPS no `SMICM` (*Ir para → Serviços*), certificado assinado por CA (`STRUST`) e, normalmente, SAP Web Dispatcher mais regra de firewall restrita ao IP de saída do conector. |
| 6 | Criar o usuário técnico | Segurança SAP (GRC) | Tipo de usuário *Sistema*, para não logar pelo SAP GUI. Uma role `PFCG` com `S_SERVICE` para os quatro serviços e autorizações somente leitura nos objetos subjacentes. **Nunca `SAP_ALL`.** |
| 7 | Expor os campos fiscais brasileiros | Funcional (MM / fiscal) como key user | App Fiori *Campos personalizados*: `YY1_NCM_PRD`, `YY1_CEST_PRD`, `YY1_ICMS_CST_PRD` e afins no produto, habilitados para `API_PRODUCT_SRV`. Sem eles, os produtos chegam sem matriz tributária. |
| 8 | Manter preços e clientes | Funcional (SD) | Registros de condição de preço de venda para a organização de vendas da loja, e parceiros de negócio da categoria 1 com tipo de imposto `BR2` (CPF). |
| 9 | Construir o serviço de entrada de vendas | Desenvolvedor ABAP | `ZRETAILFLOW_SALES_SRV` (SEGW ou RAP): `POST /Sales` cria a venda, idempotente pelo header `Idempotency-Key`, e `GET /Sales?$filter=BusinessDate eq ...` lista as vendas de um dia para a conciliação diária. É o único objeto customizado; as APIs padrão cobrem o resto. Enquanto não existir, publicação e conciliação falham com `403` e a leitura continua funcionando. |
| 10 | Configurar o conector | RetailFlow | Uma entrada `Erp:Clients` por tenant. Segredos ficam no user-secrets em desenvolvimento e no ambiente ou num cofre em produção. Nunca no appsettings. |

```powershell
cd src/Hosts/RetailFlow.ErpConnector
dotnet user-secrets set "Erp:Clients:0:TenantId" "<tenant id>"
dotnet user-secrets set "Erp:Clients:0:Adapter"  "SAP"
dotnet user-secrets set "Erp:Clients:0:BaseUrl"  "https://<host>:<porta>/sap/opu/odata/sap/"
dotnet user-secrets set "Erp:Clients:0:Client"   "<mandante>"
dotnet user-secrets set "Erp:Clients:0:Username" "<usuário técnico>"
dotnet user-secrets set "Erp:Clients:0:Password" "<senha>"
```

O conector envia o mandante no header `sap-client` e o usuário com autenticação Basic em
toda chamada. Um usuário sem senha faz o conector parar na inicialização.

**Validado contra um sistema real:** um S/4HANA 2020 (`S4CORE` 105) de treinamento,
mandante 400. Os passos 1, 3, 4 e 10 foram feitos à mão, e a primeira sincronização trouxe:

| Entidade | Resultado |
|---|---|
| Catálogo | 380 produtos. O ciclo seguinte retornou 0, então o delta funciona. |
| Preços | 10 condições `PR00` / `VKP0` |
| Estoque | 53 linhas material × centro |
| Clientes | 0. Os dados de treinamento não têm parceiro de negócio com CPF (`BR2`). |
| Conciliação de vendas | `403`: passo 9 não construído |

O sistema real também revelou dois bugs que as respostas gravadas escondiam. Ambos estão
corrigidos e cobertos por testes:

- A consulta de preços filtrava por um `LastChangeDateTime` que a entidade não tem.
- Essa entidade também retorna impostos (`MWST`), descontos e frete junto com os preços.

Esse laboratório difere da produção em dois pontos: o usuário tem `SAP_ALL` (passo 6
pulado) e o Gateway responde em HTTP puro (passo 5 pulado). Nenhum dos dois é aceitável fora
de laboratório. O CI nunca depende dele: os testes de contrato reproduzem respostas gravadas
do SAP (ADR-0030), já no formato real do payload.

---

## Rodando localmente

Pré-requisitos: .NET SDK 10.0.400 (ver `global.json`) e Docker Desktop.

```powershell
docker compose up -d
dotnet build RetailFlow.slnx
```

Cada host sobe com `dotnet run --project src/Hosts/<Host>`, usando a porta do seu
`launchSettings.json`:

| Host | Porta | O que é |
|---|---|---|
| `RetailFlow.Gateway` | 5100 | Porta de entrada da cloud (YARP): rate limit por loja e por tenant |
| `RetailFlow.Api` | 5148 | Vendas, devoluções, caixa, catálogo, clientes, frota |
| `RetailFlow.Fiscal` | 5150 | NF-e de devolução, faixas de numeração, conciliação |
| `RetailFlow.ErpConnector` | 5160 | Sincronização com o ERP (SAP, Protheus, Sankhya) |
| `RetailFlow.Admin` | 5200 | Retaguarda (Blazor), login pelo Keycloak |
| `RetailFlow.StoreEdge` | 5300 | O servidor da loja; o app do caixa abre em `http://localhost:5300` |

Na primeira subida, a Api aplica as migrations e cria o papel `retailflow_app`, com que
Api, Fiscal e ErpConnector acessam o banco sob RLS. Os usuários de desenvolvimento estão
no realm do Keycloak em `docker/keycloak/realm-export.json`.

Para entrar no caixa, a pessoa precisa de papel `operator` (ou `manager`) e do atributo
`matricula` no Keycloak; o realm de desenvolvimento traz `operador.demo` (1001) e
`admin.demo` (9001, gerente). O PIN de cada um é definido no Admin, em *Operadores*, e
chega à loja em até 5 minutos. Enquanto a loja não recebeu nenhum PIN, o caixa entra só com
a matrícula. A impressora térmica é configurada em `Printer:Address` no Store Edge
(`host:9100`); sem ela, o cupom sai pela impressão do navegador.

Um realm já importado não é reimportado: depois de mudar o `realm-export.json`, recrie o
Keycloak (`docker compose rm -sf keycloak && docker compose up -d keycloak`) ou aplique a
mudança pelo console de administração. É o caso do client `retailflow-admin-web`, do login do Admin
(ADR-0040): num Keycloak de desenvolvimento anterior a ele, o Admin cai numa página de erro
do Keycloak até o realm ser recriado.

O compose de desenvolvimento também sobe a observabilidade:

| Ferramenta | Endereço |
|---|---|
| Grafana (painel de SLIs e alertas; admin/admin) | http://localhost:3000 |
| Prometheus | http://localhost:9090 |
| Seq (logs e traces) | http://localhost:8081 |
| RabbitMQ management | http://localhost:15672 |
| Keycloak | http://localhost:8080 |

## Staging e deploy

O staging roda inteiro numa máquina com Docker: infraestrutura, os sete hosts a partir das
imagens e a observabilidade ([ADR-0039](docs/ADRs/ADR-0039-deploy-staging-e-segredos.md)).
Cada merge na branch `staging` passa pelo CD: build e testes, imagens no GHCR com o commit
como tag e o deploy por SSH.

Na máquina de staging, uma vez:

```bash
cp deploy/staging/.env.example deploy/staging/.env   # registro, pasta de segredos, portas
deploy/staging/secrets.sh init                       # gera os segredos; nunca os imprime
```

O deploy, que o CD roda e que também serve para voltar a uma versão anterior:

```bash
deploy/staging/deploy.sh <tag>   # dump do banco, api --migrate, hosts novos; rollback se não ficarem saudáveis
deploy/staging/dc ps             # docker compose na versão que está no ar
deploy/staging/dc logs -f api
```

- **Segredos** são arquivos, um por chave, montados como Docker secrets e lidos pelos hosts
  como configuração. A senha do ERP é escrita por uma pessoa
  (`deploy/staging/compose.erp.example.yaml`).
- **Migrações** rodam uma vez por deploy, antes da versão nova, e são só de expansão: a
  versão anterior continua rodando sobre o schema novo, e é isso que permite o rollback.
- **Rollback**: automático quando os hosts novos não ficam saudáveis; à mão, rodando o
  workflow *CD* com a tag anterior ou `deploy.sh <tag-anterior>` na máquina.
- **Acesso**: só o Gateway escuta para fora (as lojas se conectam nele). Admin, Grafana e Seq
  ficam em `127.0.0.1`; use um túnel SSH.
- **O CD precisa**, em *Settings > Secrets and variables > Actions*, das variáveis
  `STAGING_HOST`, `STAGING_USER` e `STAGING_PATH` e dos segredos `STAGING_SSH_KEY` e
  `STAGING_KNOWN_HOSTS`. Sem `STAGING_HOST`, as imagens são publicadas e o deploy é pulado.

## Produção

A produção ([ADR-0040](docs/ADRs/ADR-0040-producao-vm-sp-neon-r2.md)) é o procedimento do
staging com três diferenças:

- **Onde roda**: uma VM em São Paulo para os hosts, o broker, o cache, o Keycloak e a
  observabilidade; o Postgres no **Neon em São Paulo** (pooler, réplica de leitura e PITR);
  o XML fiscal e o Parquet no **Cloudflare R2**.
- **Acesso**: só o Caddy escuta na internet, com HTTPS automático para o Gateway, o Admin
  e o login do Keycloak. O Admin pede login com o papel `admin`, e o realm de produção não
  traz nenhuma pessoa de demonstração.
- **Logs e traces** vão para o Loki e o Tempo, no Grafana, no lugar do Seq.

O passo a passo, do projeto no Neon ao primeiro acesso, está em
[docs/DEPLOY-PRODUCTION.md](docs/DEPLOY-PRODUCTION.md):

```bash
deploy/production/secrets.sh init     # depois de escrever as senhas do Neon e a chave do R2
deploy/production/deploy.sh <tag>     # uma tag que já passou pelo staging
```

A NF-e de devolução continua em homologação até a Fase 15, porque só os endpoints de
homologação da SEFAZ-SP estão configurados.

<img src="docs/telas/grafana-slis.jpg" alt="Painel de SLIs no Grafana" width="800">

**Painel de SLIs no Grafana**: fechamento de venda, contingência, sincronização, backlog do
outbox, idade do preço e erros da nuvem, por loja. Os alertas do mesmo nome estão em
*Alerting*; aponte o *contact point* para e-mail, Teams ou um webhook.

No Store Edge, a chave do banco não fica mais na configuração: no primeiro start ele a gera
e guarda ao lado do banco (`<banco>.key`), selada com DPAPI no Windows. O backup da loja
precisa levar os dois arquivos juntos.

## Multi-tenant

Cada linha de negócio na cloud carrega `tenant_id`, e o tenant vem do claim `tenant` do
token, nunca de um parâmetro. O Postgres impõe o isolamento: cada transação declara o
tenant com `SET LOCAL app.tenant_id` (compatível com o PgBouncer em modo transação), e a
política de RLS nega tudo quando ele falta. O Gateway carimba o tenant nas chamadas ao
ErpConnector e limita requisições por tenant. Em modo `Single`, um token sem o claim vale
como o tenant configurado; em `Multi`, o claim é obrigatório. Detalhes e o que fica para a
etapa 2 em [ADR-0014](docs/ADRs/ADR-0014-tenantid-dormente.md).

## Quando o ambiente local perde os dados

O Docker Desktop pode perder seu disco, e todos os volumes nomeados junto. Isso já
aconteceu uma vez, e a cloud esqueceu o Edge da loja: ainda registrado localmente, o Edge
recebia `403` em todo pedido de token. Duas coisas cobrem isso agora.

**O banco volta sozinho.** O serviço `postgres-backup` do `docker-compose.yml` faz dump do
banco a cada 10 minutos em `./.backups/postgres` no host (fora do disco do Docker; ignorado
pelo git). Ele mantém os últimos 24 dumps e um por dia durante 14 dias. Ao subir, se o banco
não tiver nenhuma tabela, restaura o dump mais recente. Para restaurar um manualmente num
banco vazio:

```powershell
docker compose exec postgres-backup sh /backup.sh restore retailflow-<timestamp>.dump
```

**Um Edge que a cloud não conhece mais pode ser registrado de novo, mantendo os dados.**
Emita um token em Admin > Dispositivos para a mesma loja e rode no Edge:

```powershell
RetailFlow.StoreEdge --reenroll <token>
```

Ele gera nova chave e novo id de dispositivo, mantém todas as tabelas locais (inclusive
vendas ainda não sincronizadas) e recusa token de outra loja. Reinicie o Edge depois.

---

## Estrutura do projeto

Espelha o modelo C4 (`docs/DesignDocs`): um host por container, uma pasta por componente,
um assembly por módulo. `ContainerCompositionTests` quebra o build se um host deixar de
corresponder ao modelo.

```
src/
  Shared/
    RetailFlow.SharedKernel      value objects + identidade: Money, BusinessDate, TransactionKey
    RetailFlow.Coordination      os três pilares, em código:
                                   Partitioning/         NumberRange, ParameterScope
                                   Idempotency/          IdempotencyKey, IIdempotencyStore
                                   EventualConsistency/  OutboxMessage, IOutbox, IInbox
    RetailFlow.Contracts         eventos de integração versionados
  Modules/                       um assembly cada, schema próprio, dependências conforme ADR-0022
    RetailFlow.Sales             orquestra as folhas abaixo
    RetailFlow.Returns           acima de Sales: devolução sem venda não existe
    RetailFlow.Cashier (+ .Persistence) · Payments · StoreCatalog · StockLedger
    RetailFlow.Fiscal            nenhum módulo o referencia - alcançado por evento
    RetailFlow.DeviceManagement  registro, identidade do dispositivo, janela de contrato edge-cloud
    RetailFlow.ErpIntegration    modelo canônico, portas segregadas, estratégias, resolver,
                                 De-Para, conciliação, fila de divergências
    RetailFlow.Customers (+ .Persistence)
                                 LGPD: CPF guardado só como impressão HMAC (ADR-0027),
                                 consultas auditadas, exclusão por categoria, política de retenção
  Platform/
    RetailFlow.Platform          persistência, mensageria, resiliência. Não conhece nenhum módulo.
  Hosts/                         um por container C4 - o único lugar que compõe módulos
    RetailFlow.Gateway           YARP: autenticação, rate limit por loja, roteamento
    RetailFlow.Admin             Blazor Server: lojas, dispositivos, integração, divergências
    RetailFlow.Api               vendas, devoluções, caixa, pagamentos, réplica de catálogo, dispositivos
    RetailFlow.Fiscal            NF-e de devolução, arrendamento de faixas, conciliação com a SEFAZ
    RetailFlow.Workers           projeções, notificações, auditoria
    RetailFlow.OutboxRelay       drena o outbox durável para o RabbitMQ
    RetailFlow.ErpConnector      adapters de ERP (SAP, Protheus, Sankhya) + orquestrador de sync
    RetailFlow.StoreEdge         na loja: API local, sessões de venda/caixa, réplica,
                                 emissor NFC-e, assinador, faixas de numeração, contingência, TEF,
                                 outbox local (SQLite), sync com a cloud, buffer de telemetria,
                                 cache de clientes, retenção de dados por categoria
tests/
  RetailFlow.UnitTests           domínio, coordenação, estratégias de ERP, Store Edge em SQLite
  RetailFlow.ArchitectureTests   grafo de módulos (ADR-0022), composição de containers (C4),
                                 nenhum dado pessoal em logs ou rotas
  RetailFlow.IntegrationTests    Postgres real atrás do PgBouncer (modo transaction) e
                                 RabbitMQ, via Testcontainers
  RetailFlow.ChaosTests          ADR-0030: falhas de link injetadas no socket por um proxy TCP
                                 (reset, blackhole, resposta perdida/cortada), SQLITE_BUSY
  RetailFlow.PerformanceTests
deploy/
  build-images.sh                as imagens dos sete hosts (PUSH=1 publica)
  staging/                       compose do staging, deploy.sh, secrets.sh, dc (ADR-0039)
  production/                    compose de produção, Caddyfile, deploy.sh, secrets.sh, realm.js (ADR-0040)
docker/
  hosts/Dockerfile               um Dockerfile para todos os hosts da nuvem
  keycloak/                      realms de dev e de produção (segredos de client como placeholders)
  otel/                          config do OTel Collector
  observability/                 Prometheus, o painel e os alertas do Grafana; Loki e Tempo (production/)
docker-compose.yml               Postgres, PgBouncer, RabbitMQ, Redis, Object Storage (S3),
                                 OTel Collector, Prometheus, Grafana, Seq, Keycloak
docs/
  ARCHITECTURE.md
  DEPLOY-PRODUCTION.md           runbook da produção (ADR-0040)
  ADRs/                          registros de decisão
  DesignDocs/                    modelo C4 + schema de referência
```

---

## Branches

| Branch | Contém | Como recebe mudanças |
|---|---|---|
| `main` | README, estrutura do projeto e documentação | Documentação entra direto |
| `staging` | Homologação; cada merge vai para o ambiente de staging pelo CD | Pull request a partir de `dev` |
| `dev` | Integração — todo o código | Branches de feature |

Código nunca entra direto na `main`: passa antes por um pull request de `dev` para
`staging`, para homologação.

---

## Roadmap

Fase a fase, do esqueleto a um PDV completo: [docs/CRONOGRAMA.md](docs/CRONOGRAMA.md).

Concluídas: as fases 1 a 7 (venda, resolução no balcão, fiscal, o Store Edge
offline, o ERP Connector com SAP validado contra um S/4HANA 2020 real, frota e o restante
do varejo, incluindo LGPD), o design system e o Admin renovado (8), o app do caixa (9), o
Admin completo (10), o fiscal sem credenciais (11), a resiliência que faltava (12), o deploy
e a operação (14) e a etapa 1 do multi-tenant.

A fase 14 levou o RetailFlow para fora da máquina de desenvolvimento: uma imagem por host,
um staging inteiro numa máquina com Docker, CD a partir da branch `staging` com migração
como etapa e rollback automático, segredos em arquivo (e a chave do banco do Edge selada
com DPAPI) e o painel de SLIs com alertas no Grafana (ADR-0039).

Depois dela, três pendências de ADRs parciais: as filas do RabbitMQ viraram quorum queues
(ADR-0008); um job cria as partições dos próximos meses e arquiva as antigas (ADR-0010) — sem
ele, a partir de janeiro de 2027 toda venda iria para a partição DEFAULT; e a reserva de
estoque por TTL foi descartada na venda de balcão, em que o produto está na mão do cliente
(ADR-0016). Em seguida, mais três: a cobrança de cartão que a loja não consegue estornar
sozinha vira item com prazo na fila "Estornos devidos" do Admin (ADR-0016), as partições
arquivadas vão para Parquet no object storage, conferidas (ADR-0010), e o sync do ERP grava
cada página no catálogo por COPY binário (ADR-0015). Por fim, as duas últimas: uma réplica de
leitura recebe o feed de catálogo das lojas e a saúde da rede (ADR-0010), e uma NFC-e cancelada
sem devolução deixa a venda pendente no Admin, já que depois da nota a compensação é a
devolução (ADR-0016).

A fase 9 fechou o app do caixa: operadores vindos do Keycloak, com PIN definido no Admin e
conferido pela loja sem internet, e a tela que bloqueia sozinha (ADR-0038); cupom impresso
na impressora térmica da loja, com o QR Code; itens cancelados chegando à nuvem com o motivo;
e o estorno que a operadora não confirmou, concluído pela retaguarda.

A fase 12 fechou a tabela de falhas do ADR-0030: evento de catálogo fora de ordem não
desfaz um preço mais novo; venda cujo processo morreu depois da NFC-e é retomada pelo
reenvio do caixa sem cobrar nem numerar duas vezes; disco acabando avisa antes e recusa
venda nova sem deixar nada pela metade; relógio da loja desajustado aparece no status.
Também entraram a recusa explícita de cupom de outra loja, o expurgo de devoluções e
sessões de caixa antigas no Edge e clientes no Protheus e no Sankhya.

A seguir: SAP em condições de cliente (13), que depende do time SAP. A autorização real de
NFC-e vem por último: ela exige o certificado A1
do contribuinte, o CSC e uma inscrição estadual habilitada para NFC-e, que nenhum código
substitui.

## Licença

MIT
