# ADR-0016 — Saga de venda com reserva por TTL e compensação explícita

**Status:** Implementado, com as revisões abaixo · **Data:** 2026-09-30 · **Revisão:** 2026-12-15

## Contexto

Uma venda atravessa reserva de estoque, captura de pagamento, emissão fiscal e baixa
definitiva. Cada passo pode falhar, e os passos anteriores já produziram efeito — inclusive
efeito **fora do nosso sistema**, como uma captura no adquirente.

É preciso dizer o que acontece quando o pagamento é aprovado e a reserva de estoque falha.
Sem resposta explícita, o comportamento emerge de detalhes de implementação
— e o resultado típico é dinheiro capturado sem venda registrada, ou estoque baixado sem
pagamento.

## Decisão

A venda é uma **saga de orquestração** (não coreografia), com estado persistido e
compensação explícita em cada passo.

| # | Passo | Compensação |
|---|---|---|
| 1 | Resolver preço (`StoreCatalog.Pricing`) | — (sem efeito colateral) |
| 2 | Reservar estoque (Redis, TTL) | Liberar reserva — ou deixar o TTL expirar |
| 3 | Capturar pagamento (TEF) | **Estornar** — efeito externo, exige ação |
| 4 | Emitir NFC-e (Edge) | Cancelar dentro da janela, ou nota de devolução depois |
| 5 | Confirmar venda + movimento no ledger | Movimento de estorno no ledger |
| 6 | Publicar `SaleCompleted.v1` (outbox) | — |

**Orquestração, não coreografia.** Um `SaleSaga` com estado explícito em
`sales.saga_state`. Nada de cada serviço reagir a eventos e torcer para a sequência
emergir certa.

**Estado persistido a cada transição**, para que a saga sobreviva à morte do processo.
Um job de recuperação retoma sagas paradas além de um limite de tempo.

**Compensação é idempotente.** Pode ser executada mais de uma vez com o mesmo resultado —
porque o job de recuperação pode disparar uma compensação que já rodou.

**A reserva expira sozinha por TTL.** É a compensação preferida do passo 2: não requer
ação, não pode falhar.

**Ponto de não retorno: a emissão da NFC-e** (passo 4). Depois dela, não há mais
compensação técnica — só processo de negócio (cancelamento dentro da janela da UF, ou nota
de devolução). A saga registra esse ponto explicitamente e trata os passos seguintes como
"precisa concluir", nunca "pode reverter".

**Passos 5 e 6 são na mesma transação local** ([ADR-0003](ADR-0003-outbox-inbox.md)),
então não podem falhar parcialmente entre si.

## Por quê

**Por que orquestração e não coreografia.** Coreografia (cada serviço reage a eventos) é
elegante em fluxos de dois ou três passos, e vira impossível de depurar em seis com
compensação. A pergunta "por que essa venda ficou pendente?" precisa de uma resposta em um
lugar só. Com orquestração, é uma linha em `saga_state`. Com coreografia, é reconstruir a
sequência a partir de logs de cinco serviços.

**Por que estado persistido.** Sem ele, um pod reiniciado no meio da saga deixa pagamento
capturado e venda não registrada, sem ninguém para perceber. O estado persistido é o que
permite o job de recuperação existir.

**Por que compensação idempotente.** O job de recuperação não tem como saber com certeza
se a compensação anterior completou — o mesmo problema de estado indeterminado do
[ADR-0006](ADR-0006-fiscal-contexto-isolado.md). Se a compensação for idempotente, ele
pode simplesmente executá-la de novo. Se não for, precisa de consulta prévia a cada passo,
o que multiplica a complexidade.

**Por que marcar o ponto de não retorno.** É a diferença entre um sistema que tenta
"desfazer" uma nota fiscal emitida (impossível, e a tentativa produz inconsistência
fiscal) e um que reconhece que dali em diante o caminho é para frente. Isso tem que estar
no modelo, não no julgamento de quem escreve o código do dia.

**Por que a reserva tem TTL e não compensação ativa.** A melhor compensação é a que não
precisa ser executada. Reserva expirada libera estoque sem nenhuma ação, mesmo que todo o
resto tenha falhado catastroficamente.

## Alternativas descartadas

- **Transação distribuída (2PC) entre os passos.** Rejeitada: o adquirente e a SEFAZ não
  participam de 2PC. Impossível por definição.
- **Coreografia por eventos.** Rejeitada: indepurável com seis passos e compensação.
- **Sem saga — apenas transação local, torcendo para dar certo.** Rejeitada: é o desenho
  original, e produz dinheiro capturado sem venda.
- **Biblioteca de saga pronta (MassTransit Saga State Machine).** **Não rejeitada.** É uma
  escolha razoável e traz persistência de estado e recuperação prontos. Fica como decisão
  de implementação, não de arquitetura — mas se for adotada, adotar por inteiro, não meio
  a meio com orquestração própria.

## Consequências

**Positivas**
- Toda falha parcial tem comportamento definido, escrito, e testável.
- "Por que essa venda ficou pendente" tem resposta em uma consulta.
- Sagas travadas são detectáveis e recuperáveis.

**Negativas**
- **Complexidade real e permanente.** Cada passo novo exige pensar a compensação. É a
  parte mais difícil do sistema de manter correta.
- Estado de saga é mais uma tabela de alta rotatividade, precisando de expurgo.
- **Compensação pode falhar.** Estorno de TEF recusado pelo adquirente exige intervenção
  humana — o que significa uma fila de exceções no Admin com dono e SLA. Não dá para
  fingir que a compensação sempre funciona.
- O ponto de não retorno torna alguns erros irreversíveis por desenho. Correto, mas exige
  que a operação entenda que dali em diante o caminho é devolução, não cancelamento.
- Testar todos os caminhos de falha é caro. É o principal alvo dos
  `tests/RetailFlow.ChaosTests`.

## Revisão 2026-12-10 — compensação do passo 3 na loja

A venda acontece no Store Edge, não na cloud, então a primeira compensação implementada é
a do passo 3, lá. Não há `sales.saga_state`: o estado de cada cobrança fica em
`tef_captures`, no SQLite da loja, que é onde o efeito externo nasce.

- **Toda captura TEF online nasce aberta** (`open`), na mesma transação que a guarda.
- **A venda (ou troca) que usa a captura a fecha** (`settled`) na transação que grava a
  venda. Venda e captura fechada são confirmadas juntas, ou nenhuma das duas.
- **Retomada.** Um processo que morre depois da NFC-e e antes de gravar a venda é retomado
  pelo reenvio do caixa com a mesma venda e a mesma chave TEF. A cobrança acontece uma vez
  e a nota mantém o número.
- **Job de recuperação** (`TefCompensationWorker`). Estorna a captura que ficou aberta por
  30 minutos desde a última vez que uma venda a apresentou. O estorno usa uma chave fixa
  por captura, então repetir é idempotente. Estorno que o adquirente não confirma fica
  `reversing` (devido ao cliente) e é tentado de novo a cada minuto. O job espera uma
  janela inteira depois de subir, para não se adiantar a um caixa que reenvia após o
  reinício do Edge.
- **Venda que chega depois do estorno** é recusada com `payments.capture_reversed`
  antes da NFC-e: nunca uma venda paga com dinheiro já devolvido.
- Capturas anteriores a esta tabela e capturas aceitas offline sob o floor limit nunca
  entram no estorno.

Falta, do que este ADR decide: reserva de estoque por TTL (passo 2), a fila de exceções no
Admin para estorno recusado (hoje é log de aviso, que a telemetria da frota recebe) e a
compensação do passo 5. Cobertura: `TefCompensationTests` e
`TillApiTests.ASaleWhoseProcessDiedAfterTheNfce_*`.

## Revisão 2026-12-15 — sem reserva de estoque na venda de balcão

O passo 2 (reservar estoque no Redis com TTL) foi pensado para uma venda que passa pela
nuvem. Não é o caso: a venda acontece no Store Edge, inclusive sem internet
([ADR-0005](ADR-0005-store-edge-operacao-offline.md)), e o cliente está com o produto na mão.
O produto físico é a reserva. Uma reserva na nuvem colocaria a internet de volta no caminho
do fechamento, e uma reserva no Edge não protegeria nada, porque o Edge não guarda saldo de
estoque.

**Decisão:** na venda presencial não há passo 2. O estoque é baixado pelo movimento do
ledger quando a venda chega à nuvem (passo 5), como já acontecia. Os eventos
`InventoryReservedEvent` e `InventoryReleasedEvent`, que nunca foram publicados nem
consumidos, saíram do código.

A reserva volta a fazer sentido num canal remoto (encomenda, retirada na loja), em que o
cliente compra um produto que não está na mão dele. Se esse canal existir, ganha uma ADR
própria. Continuam faltando, do que este ADR decide: a fila de exceções no Admin para
estorno recusado e a compensação do passo 5.

## Revisão 2026-12-15 (2) — fila de exceções de estorno no Admin

O estorno automático que a adquirente recusa ou não responde deixou de ser só um log. O
check-in da frota leva à nuvem a lista de cobranças que a loja tentou e não conseguiu
devolver, e a nuvem guarda cada uma em `device_management.owed_reversals`, sob RLS:

- **Prazo de 2 dias** desde que a loja avisou. Na página "Estornos devidos" do Admin, as
  vencidas ficam em vermelho, e a visão geral conta quantas existem e quantas passaram do
  prazo.
- **Sai sozinha** quando a loja para de informar, porque a nova tentativa da própria loja deu
  certo.
- **O financeiro conclui o resto à mão** (portal da adquirente, Pix), registrando quem fez e
  como. A resposta do próximo check-in avisa a loja (`stopReversals`), que marca a cobrança
  como resolvida e para de tentar: o cliente nunca recebe duas vezes. Uma venda que chegue com
  essa cobrança continua recusada.
- **Um Edge antigo**, que ainda não manda a lista, não diz nada, e nada do que ele devia é dado
  como estornado.

Falta, do que este ADR decide: a compensação do passo 5. Cobertura: `OwedReversalTests` e
`TefCompensationTests`.

## Revisão 2026-12-15 (3) — a compensação do passo 5 é a devolução

Depois da NFC-e (o ponto de não retorno) nenhuma máquina reverte a venda. A compensação do
passo 5 é a **devolução** ([ADR-0017](ADR-0017-devolucao-troca-cancelamento.md)): ela traz o estoque de
volta com o seu movimento no ledger, devolve o dinheiro e avisa o ERP. Isso já existia. O que
faltava era o caso em que a NFC-e é cancelada na SEFAZ e ninguém faz a devolução: a venda
continuava contando no estoque, no caixa e no ERP, sem ninguém saber.

- **O Fiscal publica `NfceCancelledV1`** pelo outbox, na mesma transação que marca a nota
  como cancelada (a transação Npgsql alistada no outbox do Wolverine).
- **A Api guarda o cancelamento** e mantém a venda na lista "Vendas com NFC-e cancelada, à
  espera de devolução" do Admin enquanto o que foi vendido não tiver voltado todo. Isso vale
  também para uma venda que ainda não chegou à nuvem. Quem resolve de outro jeito (uma nova
  NFC-e para a mesma venda, por exemplo) conclui à mão, dizendo por quê.
- **Uma devolução de venda com NFC-e cancelada não emite NF-e de devolução.** A nota já foi
  anulada, e a SEFAZ não aceita uma devolução que referencie nota cancelada. Antes desta
  revisão, o emissor procurava só a NFC-e autorizada, não achava e tentava de novo **para
  sempre**: essa devolução ficaria girando na fila do Fiscal.

Com isso, todos os passos têm a sua compensação: o 2 deixou de existir na venda de balcão, o 3
é o estorno automático com a fila de exceções, o 4 é o cancelamento dentro da janela, e o 5 é a
devolução com a pendência no Admin. A orquestração ficou no formato das revisões anteriores, o
reenvio idempotente do caixa, e não numa tabela `saga_state`. Cobertura:
`RecordReturnTests.ASaleWhoseNfceWasCancelled_*`, `FiscalAdminTests.CancellingASalesNfce_*`
e `ReturnNfeIssuanceTests.AReturnOfASaleWhoseNfceWasCancelled_*`.
