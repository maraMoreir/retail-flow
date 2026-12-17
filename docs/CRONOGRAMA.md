# Cronograma — do esqueleto ao PDV completo

> Atualizado em 2026-12-16. Estimativas para **uma pessoa em tempo integral**; são ordens
> de grandeza para planejar, não compromisso. A ordem importa mais que as datas: cada fase
> destrava a seguinte.

## Onde estamos

As fases 1 a 12 e a 14 estão concluídas: venda, resolução no balcão, fiscal, Store Edge
offline, ERP Connector (SAP validado contra um S/4HANA 2020 real), frota, o varejo
completo, o design system, o app do caixa, o Admin completo, o fiscal sem credenciais, a
resiliência que faltava e o deploy com staging, CD, segredos e painéis. São 8 hosts e
cerca de 520 testes (unitários, integração, arquitetura e caos).

O que falta se divide em dois:

| | O que é | Quem destrava |
|---|---|---|
| **Credenciais fiscais** | Certificado A1 (e-CNPJ), CSC e Inscrição Estadual credenciada para NFC-e | o contribuinte - ver [Fase 15](#fase-15--nfc-e-autorizada-de-verdade--quando-houver-as-credenciais) |
| **SAP em condição de cliente** | NCM nos materiais, serviço de vendas e usuário técnico | o time SAP - [Fase 13](#fase-13--sap-em-condição-de-cliente--depende-do-time-sap) |

---

## Estrutura alinhada ao C4 · feito em 2026-11-05

- [x] Um host por container: Gateway (YARP), Admin (Blazor), Api, Fiscal, Workers, OutboxRelay, ErpConnector, StoreEdge
- [x] Fiscal fora da Api e dos Workers; só o container Fiscal carrega o módulo na nuvem
- [x] Módulo `DeviceManagement`: enrollment, identidade por dispositivo, janela de contrato (426 e `/device/recovery`)
- [x] ERP Connector por componente: modelo canônico, portas, estratégias, resolver, De-Para, reconciliação, divergências, adaptadores
- [x] Store Edge por componente, com SQLite local: outbox local, sync, faixas de numeração, TEF idempotente, contingência
- [x] Compose com PgBouncer, Object Storage (S3) e OTel Collector
- [x] `ContainerCompositionTests`: o build quebra se um host divergir do desenho

## Fase 1 — Venda na nuvem · 3 a 4 semanas

O primeiro fluxo de ponta a ponta, sem loja e sem fiscal ainda.

- [x] Agregado `Sale` com itens, totais, arredondamento e invariantes (ADR-0016) — 27 testes
- [x] Agregado `CashSession`: venda sem sessão aberta é rejeitada pelo domínio (ADR-0018) — domínio e 18 testes
- [x] Persistência do `CashSession`: DbContext próprio no schema `cashier`, migração EF, 9 testes de integração em Postgres real
- [x] `Payments`: registro com `TefReference` (NSU + id do concentrador), estorno idempotente
- [x] `StockLedger`: movimento append-only gerado pela venda (ADR-0007) — trigger recusa UPDATE/DELETE
- [x] `IIdempotencyStore` em Postgres, na mesma transação do efeito (ADR-0004), escopado por tenant
- [x] Outbox do **Wolverine** na transação do módulo (`SharedTransaction` + `IDbContextOutbox`); envio só após o commit
- [x] Schema: `business_date` como chave de partição e chave natural da transação — validado no CI por `schema-checks.sql`
- [x] `POST /sales` e `POST /cash-sessions` com `Idempotency-Key` — 9 testes de integração

**Pronto quando:** uma venda repetida com a mesma chave não duplica venda, pagamento nem movimento. ✅ verificado, inclusive com 5 cópias concorrentes e o evento publicado uma única vez.

## Fase 2 — Resolução no balcão · 4 a 6 semanas · **maior risco**

Preço e imposto são o mesmo problema: o ERP é dono da regra, o PDV resolve offline.

- [x] Regras de preço e promoção com vigência, incluindo **promoção de cesta** (combo, leve-3-pague-2) — menor preço vence (Lei 10.962, art. 5)
- [x] **Motor tributário**: CFOP, CST/CSOSN, ICMS, FCP, ST já retido (CST 60), PIS/COFINS por item — ICMS-ST *calculado* e interestadual ficam para quando houver NF-e
- [x] **IBS/CBS** (LC 214/2025) como dado anual (2026: CBS 0,9%, IBS 0,1%) — exclusão dos tributos antigos da base é flag a validar com o tributário
- [x] `pricing_context` gravado na linha da venda; composição fiscal calculada pelo Fiscal a partir do `SaleCompleted` (o imposto não altera o total no varejo)
- [x] Toda regra tributária carrega `LegalReference` (URN LexML) — ver seção de base legal

**Pronto quando:** um carrinho real produz, offline e de forma reproduzível, os valores que a NFC-e exige. ✅ `CounterResolutionTests`.

> Pendente de quem não é código: validar matriz tributária e alíquotas com o time tributário, e assinar uma tabela de carga aproximada (IBPT ou equivalente) para a Lei 12.741.

> Sem esta fase **não é possível emitir NFC-e válida**. É o maior bloqueio do projeto.

## Fase 3 — Fiscal · 5 a 7 semanas

- [x] Núcleo fiscal compartilhado: chave de acesso (DV módulo 11), XML NFC-e 4.00, XMLDSig com A1, QR Code v2 online/offline
- [x] Cliente SEFAZ (SOAP 1.2): autorização síncrona, consulta, status, evento de cancelamento, inutilização — testado com respostas gravadas
- [x] Contingência offline `tpEmis=9` com histerese (ADR-0006): cópia sob o próximo número, original "superseded"
- [x] Reconciliação de estado indeterminado — consulta a chave; original autorizado → cancelar, inexistente → inutilizar; duplicidade nunca é reenviada
- [x] Faixas de numeração arrendadas por dispositivo: cursor atômico + exclusion constraint (sobreposição impossível)
- [x] Guarda de XML por 5 anos em object storage, write-once por hash
- [x] Prazos fiscais por UF como configuração (janela de cancelamento, prazo de transmissão)

**Pronto quando:** uma venda recebe `cStat 100` na homologação, e com a SEFAZ bloqueada cai para `tpEmis=9` e transmite depois.

> ⏳ A queda para `tpEmis=9` e a transmissão posterior estão verificadas contra uma SEFAZ simulada. O `cStat 100` real exige o que só o contribuinte tem: **certificado A1 (e-CNPJ), CSC e IE habilitada para NFC-e**. Também falta validar o XML contra o XSD vigente (grupo IBSCBS da NT 2025.002). O fluxo é ligado ao caixa na Fase 4.

## Fase 4 — Store Edge · 6 a 8 semanas

- [x] SQLite local com prefixo por módulo e cifragem em repouso (SQLCipher) — fronteiras verificadas por `EdgeBoundaryTests`
- [x] API local idêntica online e offline; **carrinho no caixa**: abrir sessão, preço, TEF e checkout
- [x] Réplica de catálogo e preço por delta com marca d'água; outbox local com veredito por mensagem (aceita, já existe, rejeitada)
- [x] Sincronização automática com a nuvem: push da outbox, pull do catálogo, arrendamento de faixas; `POST /edge/v1/sync` na Api
- [x] Camada de periféricos: DANFE NFC-e em ESC/POS com QR Code nativo e gaveta — ⏳ concentrador TEF real (SiTef/PayGo) exige SDK e homologação do fornecedor
- [x] Terminal de emergência: o Edge cede uma sub-faixa do topo da sua faixa, sem coordenação — ⏳ o app do terminal em si
- [x] Floor limit de cartão offline: aceito até o teto, recusado acima, marcado para captura

**Pronto quando:** com a rede derrubada de verdade, a loja vende, emite em contingência e reconcilia ao voltar. ✅ `StoreOfflineAcceptanceTests`: SEFAZ e nuvem fora → venda em `tpEmis=9`; SEFAZ volta → cópia autorizada, número original inutilizado; nuvem volta → outbox drena em ordem.

## Fase 5 — ERP Connector · 4 a 6 semanas

- [x] `Capability Resolver` e estratégias FullSnapshot / Delta / Push (ADR-0024) — `PipelineRunner`; um passo que falha não para os outros
- [x] Modelo canônico versionado (ADR-0028) — V1 com mudanças só aditivas (classificação tributária, preço embutido)
- [x] Adaptador SAP (OData v2), De-Para resistente a corrida, reconciliação diária contra o registro do ERP, fila de divergência (uma aberta por referência)
- [x] Testes de contrato com respostas gravadas no formato de cada ERP (ADR-0030) — ⏳ regravar com o ERP real de cada cliente na homologação
- [x] **Segundo e terceiro adaptadores**: Protheus (REST, preço no catálogo, sem `IPriceProvider`) e Sankhya (arquivo, preço por push, sem estoque) — nenhum `if` de capacidade fora do resolver
- [x] Caminho completo: `SaleCompletedV1` → ERP (publicação única, recusa vira divergência); ERP → `CatalogChangedV1` → réplica `store_catalog` → `GET /edge/v1/catalog` → réplica da loja

## Fase 6 — Frota e operação · 4 a 5 semanas

- [x] `DeviceManagement`: enrollment com token de uso único, chave P-256 gerada no Edge (só a pública sai da loja), token de acesso de 15 min por prova de posse com nonce, revogação que vale no próximo check-in e no próximo sync (ADR-0026)
- [x] Contrato versionado Edge ↔ Cloud e canal `/device/recovery` congelado (ADR-0023) — `X-RetailFlow-Contract` checado por middleware
- [x] Atualização por anéis (ADR-0025): promoção só após o tempo mínimo no anel e com falha abaixo do teto; no Edge, assinatura do publicador fixada na instalação, checksum do pacote recebido, snapshot cifrado do SQLite, staging ao lado da instalação, health check do build novo, ativação ou rollback — e nunca no horário de venda — ⏳ o wrapper de serviço que troca a pasta no restart
- [x] Ciclo de vida do certificado A1: estágio (comprar renovação, distribuir, urgente, vencido) calculado no check-in e exibido no Admin — ⏳ a distribuição do novo A1 depende do cofre de certificados do cliente
- [x] Admin de operação: dispositivos (inventário, enrollment, revogação) e divergências (dono, prazo, fechamento com resolução), tudo pelo gateway com conta de serviço do Keycloak; gateway com rate limit por loja, rota de dispositivo e política de admin que nunca aceita token de dispositivo
- [x] Telemetria OTLP com SLI de negócio (ADR-0013): fechamento de venda p50/p95/p99, taxa de contingência, backlog da outbox, idade do preço, último sync por loja; o Edge exporta pelo gateway com buffer em disco limitado; tail sampling no Collector — ⏳ painéis e alertas no Grafana do ambiente real

**Pronto quando:** um Edge novo entra na frota sem acesso manual ao banco, recebe uma versão pelo seu anel e volta sozinho se ela falhar; e a operação vê, sem abrir log, qual loja está atrasada, em contingência ou com o A1 vencendo. ✅ `FleetTests` (integração: enrollment → prova → check-in → revogação) e `EdgeFleetTests` (identidade, token, assinatura, checksum, rollback com snapshot cifrado, janela de manutenção).

## Fase 7 — Completar o varejo · 3 a 4 semanas

- [x] Devolução e troca com nota de devolução e quarentena (ADR-0017): na cloud (regras, estoque em quarentena por motivo, estorno às formas originais, NF-e modelo 55 emitida pelo container Fiscal a partir da NFC-e autorizada) e no balcão offline (Store Edge registra, devolve o dinheiro, deixa o cartão como devido e sincroniza; troca = devolução em crédito + venda nova, as duas ou nenhuma) — ⏳ devolução entre lojas recusada explicitamente
- [x] Auditoria de vendas e fechamento do dia (batch EOD além do trickle): no Store Edge, sangria, suprimento e conferência cega por meio de pagamento (ADR-0018), fechamento sincronizado e regravado na cloud contra os valores esperados dela; manifesto do dia enviado quando o dia passou e nenhum caixa ainda está nele, e auditoria venda a venda na cloud (`sales.day_audits`: faltando na cloud, desconhecida da loja, valor diferente) listada para a operação — ⏳ tela no Admin e fechamento automático por tempo (o agregado já tem `AutoClose`)
- [x] LGPD (ADR-0027): clientes do ERP minimizados na borda (código, CPF, nome); réplica na cloud sem CPF, só HMAC com chave fora do banco; consulta pontual da loja com trilha de acesso (quem, de onde, por quê) na mesma transação; eliminação por categoria com a base legal do que fica (fiscal 5 anos) e bloqueio de reimportação; no Store Edge, cartão do cliente que sai com a venda, e retenção por categoria (outbox só por confirmação, com alerta; NFC-e só arquivada; venda só com o dia na cloud e fora da janela de devolução); "CPF nunca em log ou URL" verificado por teste — ⏳ devoluções e sessões de caixa ainda sem expurgo (não carregam dado pessoal; é só crescimento), adaptadores Protheus e Sankhya sem clientes
- [x] Testes offline e chaos da lista do ADR-0030; integração através do PgBouncer: a suíte de integração da Api roda inteira por PgBouncer em `transaction` (sessão direta só para o agente do Wolverine e migrações); chaos no Edge com a rede quebrada no socket (reset, travamento, resposta perdida, resposta cortada) e banco travado — achou e corrigiu dois defeitos (JSON quebrado matava o sync; o timeout de 5s do SQLite era 30s); "cloud fora ≠ SEFAZ fora" testado nos dois sentidos — ⏳ mensagem fora de ordem, processo morto no meio da saga, disco cheio e relógio desajustado (ver revisão do ADR-0030)

---

## A seguir · fases 8 a 15

Tudo o que dá para fazer **sem** as credenciais fiscais vem primeiro. A ordem segue o que
destrava o quê: o design system vem antes das telas, o app do caixa antes das telas que
mostram o que ele produz, e o deploy depois que há o que mostrar.

## Fase 8 — Design system e Admin renovado · feito em 2026-12-08

O Admin é a primeira coisa que alguém vê. Hoje é uma tabela sobre fundo cinza.

- [x] Design system próprio em CSS (cores, tipografia, espaçamento, estados), um arquivo, sem framework: o mesmo serve ao Admin e ao app do caixa
- [x] Layout com navegação agrupada por assunto, responsivo até o celular, foco de teclado visível
- [x] **Visão geral que diz o que fazer**: uma fila de atenção (dispositivo silencioso, divergência vencida, produto sem NCM, A1 vencendo) em vez de números soltos
- [x] Dispositivos: escolher a loja em vez de digitar um uuid, copiar o token com um clique, confirmar antes de revogar
- [x] Catálogo e Divergências no novo padrão: situação como etiqueta, vazio e erro que dizem o próximo passo; catálogo paginado no servidor, com filtro por coluna (produto, GTIN, Un., NCM, faixa de preço, situação)

**Pronto quando:** quem nunca viu o sistema abre a Visão geral e sabe, sem ajuda, qual loja precisa de atenção e por quê.

## Fase 9 — App do caixa (PDV) · 4 a 6 semanas · **concluída em 2026-12-10**

A tela do operador, servida pelo próprio Store Edge: abre no navegador do caixa e funciona
sem internet, porque tudo o que ela chama está na loja.

- [x] Abrir caixa com fundo de troco; um caixa aberto só é retomado pelo operador que o abriu. Operadores vindos do Keycloak (papel `operator`, atributo `matricula`) com PIN definido no Admin e conferido pelo Store Edge sem internet; cinco erros travam a matrícula por 5 minutos; tela bloqueada após 5 minutos parado, destravada pelo operador ou por um gerente ([ADR-0038](ADRs/ADR-0038-operadores-do-caixa-offline.md))
- [x] Venda pelo teclado e pelo leitor de código de barras: GTIN, código interno, quantidade (`3*`), peso em quilos ou gramas (`1,25kg*`, `350g*`), busca por nome
- [x] Carrinho com preço da réplica, promoção aplicada visível (o Edge cota o carrinho inteiro a cada mudança), cancelamento de item com motivo, que chega à nuvem como linha cancelada da venda
- [x] Pagamento: dinheiro com troco, cartão pelo TEF simulado (`Tef:Simulated`, só em desenvolvimento), Pix, pagamento misto, CPF na nota
- [x] Cupom: pré-visualização da DANFE NFC-e com o QR Code desenhado e aviso claro quando a venda saiu em contingência; impressão ESC/POS na impressora térmica da loja (`Printer:Address`, TCP 9100), montada a partir do XML assinado, abrindo a gaveta quando entrou dinheiro; sem impressora configurada, o navegador imprime
- [x] Sangria, suprimento e fechamento com conferência cega
- [x] Devolução e troca no balcão (F7): a venda é achada pela chave da NFC-e ou pelo número do cupom; devolução parcial por item e motivo, gerente acima do limite, estorno no cartão/Pix pelo TEF e o resto em dinheiro; na troca o crédito paga a venda nova. A NF-e de devolução continua emitida pela nuvem. Estorno não confirmado pela operadora fica devido e a retaguarda conclui no Admin (*Estornos devidos*), registrando quem e como
- [x] Indicador permanente do nível da loja (ADR-0037), sem bloquear a venda: tudo no ar, nuvem inalcançável, SEFAZ fora ou servidor da loja fora; um clique mostra o que funciona, o que não prometer ao cliente e quantos registros esperam a nuvem

**Pronto quando:** com o cabo de rede desligado, alguém abre o caixa, vende três itens com leitor, recebe em dinheiro e cartão, imprime o cupom e fecha o caixa.

## Fase 10 — Admin completo · 3 a 4 semanas · **concluída**

- [x] **Lojas**: cadastro (`shared.stores`: código, nome, CNPJ com dígito verificador, UF), fuso, início do dia comercial, loja piloto (os Edges da loja mudam de anel na hora, e um Edge registrado depois já entra no piloto); lojas que têm dispositivo e não têm cadastro aparecem para cadastrar — ⏳ o Edge ainda lê fuso e início do dia da própria configuração, até existir o canal de parâmetros do ADR-0032
- [x] **Integração ERP**: capacidades declaradas pelo adaptador e o modo de cada cadastro, até onde cada um foi lido (marca d'água em palavras), resultado do último ciclo por entidade (itens ou o erro), vendas enviadas hoje, busca no De-Para por código do ERP ou id interno, e "rodar um ciclo agora" (um ciclo por vez: o timer e o botão não leem a mesma marca d'água em paralelo) — ⏳ o último ciclo fica em memória no conector; some se ele reiniciar
- [x] **Fechamento do dia**: tela com os dias conferidos (bateu ou as diferenças venda a venda, explicadas) e os dias passados de lojas ativas que ainda não fecharam; caixa esquecido aberto de um dia anterior é fechado sozinho pelo Store Edge depois de 20 h (`Edge:AutoCloseAfterHours`), sem contagem e marcado como automático, e a nuvem registra assim — o manifesto do dia deixa de ficar preso
- [x] **Saúde da rede**: cada Store Edge manda no check-in (a cada 15 min) um resumo dos SLIs — nível de degradação, fila não confirmada e a mensagem mais antiga, p95 do fechamento de venda e notas em contingência na última hora (lidos do mesmo histograma que vai por OTLP), idade do preço — e o Admin mostra por loja contra os limites (sem contato > 35 min, fila > 15 min, p95 > 2 s, preço > 30 min), piores primeiro

## Fase 11 — Fiscal sem credenciais · 1 a 2 semanas · **concluída**

- [x] **XSD oficial no CI**: PL 010i v1.02 (NT 2025.002 v1.60, IBS/CBS; publicado em 07/12/2026) e o pacote do evento de cancelamento, versionados sem alteração em `tests/RetailFlow.UnitTests/Fiscal/Schemas`; validam a NFC-e (normal e contingência), a NF-e de devolução e o evento de cancelamento. A validação achou um erro real: o grupo `IBSCBSTot` estava incompleto (faltavam `gIBSUF`/`gIBSMun`, diferimento, devolução de tributo e créditos presumidos) e foi corrigido — ⏳ o esquema da inutilização não vem nos pacotes recentes e ainda não é validado
- [x] **DANFE no Admin** (`/notas`): busca por chave ou número e situação, paginada; o DANFE sai do XML arquivado (NFC-e no formato de cupom, NF-e simplificada), com carimbo de homologação, contingência e cancelada, e QR code gerado no servidor (QRCoder, MIT)
- [x] **Cancelamento e inutilização pelo Admin** (`/notas` e `/inutilizacao`): assinados na cloud com o A1 do cofre, enviados ao web service do modelo, arquivados com o protocolo antes de mudar o índice; justificativa de 15 a 255 caracteres, janela da UF (`FiscalDeadlines:NfceCancellationMinutes`, NF-e 24 h), números já usados recusados antes da SEFAZ; só papel `admin`, conferido no Gateway e no próprio Fiscal (ADR-0006) — ⏳ sem o A1 no cofre de dev, a tela recusa com a explicação; o envio real à SEFAZ espera o certificado da Fase 13

## Fase 12 — Resiliência que falta · 2 a 3 semanas

- [x] Os quatro testes de caos pendentes do ADR-0030: mensagem fora de ordem, processo morto no meio da saga, disco cheio, relógio desajustado
- [x] Recusa explícita de devolução de outra loja
- [x] Expurgo de devoluções e sessões de caixa antigas
- [x] Clientes nos adaptadores Protheus e Sankhya

## Fase 13 — SAP em condição de cliente · depende do time SAP

- [ ] NCM nos materiais (MM02, aba Comércio exterior) - sem ele o produto não vai para a loja
- [ ] `ZRETAILFLOW_SALES_SRV`: o serviço que recebe as vendas (desenvolvedor ABAP)
- [ ] HTTPS no Gateway SAP e usuário técnico com papel mínimo, sem `SAP_ALL`

## Fase 14 — Deploy e operação · 3 a 4 semanas · **concluída em 2026-12-11**

Staging numa máquina com Docker, escolhido em vez de Kubernetes ou nuvem gerenciada enquanto
o ambiente for um só ([ADR-0039](ADRs/ADR-0039-deploy-staging-e-segredos.md)).

- [x] Imagens dos hosts (`docker/hosts/Dockerfile`, um para os sete) e ambiente de staging de pé (`deploy/staging`); `staging` alinhado ao `dev` por PR
- [x] CD: do merge no `staging` ao ambiente: testes, imagens no GHCR, dump do banco, `api --migrate` uma vez por deploy (migrações só de expansão) e rollback automático para a tag anterior quando os hosts não ficam saudáveis; rollback à mão pelo workflow com a tag antiga
- [x] Segredos fora do repositório e das variáveis de ambiente: um arquivo por chave, montado como Docker secret e lido como configuração (senha do SAP incluída); a chave do banco do Edge gerada no primeiro start e selada com DPAPI. O A1, quando houver, entra do mesmo jeito
- [x] Painéis e alertas no Grafana a partir dos SLIs: fechamento de venda, contingência, idade do preço, loja sem sincronizar, outbox acumulando e 5xx na nuvem, no dev e no staging
- [x] Documentação: `ARCHITECTURE.md` no estado atual e a tabela de ADRs completa no README

**Fica para a produção:** TLS e domínio no Gateway, backup fora da máquina, um cofre de
segredos gerenciado e Loki/Tempo no lugar do Seq. Feito, menos o cofre, na preparação da
produção abaixo.

## Pendências dos ADRs parciais · feito em 2026-12-15

- [x] Quorum queues (ADR-0008): as filas de eventos dos hosts e a de mensagens mortas, com o procedimento para um broker que já tinha filas classic
- [x] Job de partições (ADR-0010): o mês corrente e os três seguintes criados antes de precisar, linhas que caíram na DEFAULT movidas para o mês certo, o que passou da retenção arquivado no schema `archive`. Sem ele, a partir de 1º de janeiro de 2027 toda venda iria para a DEFAULT
- [x] Reserva de estoque por TTL (ADR-0016): descartada na venda de balcão, em que o produto está na mão do cliente; os eventos de reserva, nunca usados, saíram do código
- [x] Fila de exceções de estorno (ADR-0016): a cobrança TEF sem venda que a adquirente recusa chega ao Admin pelo check-in, com prazo de 2 dias; concluída no Admin, a loja para de tentar
- [x] Exportação para Parquet (ADR-0010): cada partição arquivada vai para o object storage, conferida (contagem, rodapé do arquivo e tamanho do objeto) e registrada em `archive.exports`; o descarte é opcional
- [x] COPY no sync do ERP (ADR-0015): cada página entra na réplica de catálogo por COPY binário numa staging temporária e um merge só, no lugar de um INSERT por linha
- [x] Réplica de leitura (ADR-0010): streaming replication em dev e no staging; o feed de catálogo das lojas e a saúde da rede leem dela, e sem ela tudo lê do primário
- [x] Compensação do passo 5 (ADR-0016): a devolução. A NFC-e cancelada é publicada pelo Fiscal e deixa a venda pendente no Admin até tudo voltar ou alguém concluir; a devolução de venda com nota cancelada não emite NF-e (antes, ficava girando na fila para sempre)

## Preparação da produção · feito em 2026-12-16

Uma VM em São Paulo, o Postgres no Neon (`aws-sa-east-1`) e os objetos no Cloudflare R2,
escolhidos em vez de Render + Vercel, que não têm região no Brasil e não rodam o Admin
([ADR-0040](ADRs/ADR-0040-producao-vm-sp-neon-r2.md)).

- [x] `deploy/production`: o compose do staging sem Postgres nem object storage, com o Caddy como única porta e HTTPS automático para o Gateway, o Admin e o login do Keycloak
- [x] Login no Admin: OpenID Connect com o papel `admin` em todas as páginas, "Sair" que encerra a sessão no Keycloak e chaves do cookie num volume
- [x] Realm de produção sem pessoas de demonstração e com HTTPS exigido, gerado do de desenvolvimento e conferido por teste
- [x] Neon: endpoints direto, pooled e de leitura nas connection strings; a configuração do RLS funciona com um dono que não é superusuário, e os hosts se recusam a subir se o dono não ignorar o RLS
- [x] R2 para o XML fiscal e o Parquet (checksums compatíveis, bucket criado por uma pessoa)
- [x] Loki e Tempo no lugar do Seq, ligados pelo trace id no Grafana
- [x] `secrets.sh` e `deploy.sh` de produção, testes de arquitetura (só o Caddy na internet, login ligado, segredos conferidos) e o runbook [DEPLOY-PRODUCTION.md](DEPLOY-PRODUCTION.md)

**Fica para quando o ambiente existir:** criar a VM, o DNS, o projeto no Neon e os buckets
no R2 (o runbook diz o quê); os endpoints de produção da SEFAZ-SP, junto da Fase 15; e o
CD até a produção, com um environment protegido e aprovação.

## Fase 15 — NFC-e autorizada de verdade · quando houver as credenciais

O único passo que não depende de código. Precisa de um CNPJ com atividade de comércio:

1. Inscrição Estadual na SEFAZ do estado e credenciamento como emissor de NFC-e
2. Certificado A1 (e-CNPJ) de uma Autoridade Certificadora ICP-Brasil; o mesmo serve à homologação e à produção
3. CSC e ID Token gerados no portal da SEFAZ, um par para homologação e outro para produção
4. Gravar os três com `dotnet user-secrets` (nunca no repositório) e emitir em homologação (`tpAmb=2`) até o `cStat 100`

**Pronto quando:** uma venda no app do caixa sai com NFC-e autorizada na homologação e, com a SEFAZ derrubada, cai para `tpEmis=9` e é autorizada ao voltar.

---

## Total

**29 a 40 semanas** — sete a dez meses para uma pessoa. As fases 2 e 3 concentram o risco:
são as que dependem de regra fiscal correta, e regra fiscal errada é passivo, não bug.

Para portfólio, o corte de maior retorno é **Fase 1 + núcleo da 2 + núcleo da 3**: uma venda
com imposto calculado e NFC-e autorizada na homologação, mais a queda para contingência.
Isso transforma os ADRs de documento em decisões que sustentaram um sistema funcionando.

---

## Base legal das regras: o repositório `ctresb-leis`

Avaliado em 2026-11-04: [leoparreira21/ctresb-leis](https://github.com/leoparreira21/ctresb-leis),
legislação brasileira em Markdown com cabeçalho YAML (tipo, número, data, situação, URN LexML).
Licença MIT no código; os textos são atos oficiais, sem proteção autoral (Lei 9.610/98, art. 8º, I).

### Serve como

**Referência rastreável**, não como fonte das regras calculáveis. Cada regra do motor
tributário e de retenção aponta para a norma por `LegalReference` (URN LexML), e o repositório
permite abrir o texto. Presentes e utilizáveis:

| Norma | Uso no PDV |
|---|---|
| LC 87/1996 (Lei Kandir) | base do ICMS |
| LC 123/2006 (Simples Nacional) | regime tributário → CSOSN |
| Lei 12.741/2012 | tributos aproximados no cupom |
| Lei 8.078/1990 (CDC) e Lei 10.962/2004 | informação e afixação de preço |
| Lei 13.709/2018 (LGPD) | regras de retenção do ADR-0027 |

### Não serve como fonte das regras, por quatro motivos

1. **LC 214/2025 está incompleta** — o arquivo tem 1,9 KB, só o cabeçalho. É a lei do IBS/CBS
   que a NFC-e passa a carregar.
2. **Faltam as normas que de fato definem o cálculo.** A pasta de convênios do CONFAZ tem
   **um** arquivo; não há Ajustes SINIEF (o da NFC-e é o 19/2016). O RICMS/SP (Decreto
   45.490/2000) não está entre os 392 decretos paulistas de 2000.
3. **Parte do que o PDV precisa não é lei**: Manual de Orientação do Contribuinte, Notas
   Técnicas (códigos `cStat`, layout do XML), tabelas NCM/CEST, alíquotas por UF.
4. **Texto corrido, não regra estruturada.** Transformar "alíquota de X% nas operações com Y"
   em regra executável exige interpretação tributária — e o próprio repositório avisa que os
   textos não substituem o Diário Oficial e vêm de OCR.

### Recomendação

Usar o **URN** como chave da base legal — não o repositório. O URN é o padrão (resolvido em
`normas.leg.br`), o repositório o adota, e uma regra continua rastreável mesmo quando uma cópia
específica está incompleta. As regras em si vêm de fonte tributária estruturada (tabela fiscal
mantida por contador ou serviço de conteúdo fiscal), com cada linha citando seu URN.
