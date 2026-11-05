# ADR-0003 — Outbox transacional na publicação, Inbox na recepção

**Status:** Proposto · **Data:** 2026-09-30 · **Revisado:** 2026-11-05

> **Revisão 2026-11-05 — o mecanismo mudou, a decisão não.** A primeira versão
> deste ADR desenhava uma outbox própria: tabela `outbox_messages` por schema e um
> `RetailFlow.OutboxRelay` fazendo polling com `FOR UPDATE SKIP LOCKED`. Isso
> contradizia o [ADR-002](002-outbox-pattern-for-reliability.md), que já tinha
> adotado a outbox durável do Wolverine — e o Wolverine já estava na stack. Ao subir a
> API ele criou `wolverine.wolverine_outgoing_envelopes` e
> `wolverine.wolverine_incoming_envelopes` sozinho. Uma tabela própria seria uma
> segunda outbox concorrendo com a primeira. O desenho antigo está no histórico do git.
>
> O `RetailFlow.OutboxRelay` continua existindo como processo, como no C4: em vez de
> fazer polling numa tabela nossa, ele roda o Wolverine sobre a mesma outbox e drena o que
> os outros processos deixaram para trás. Fixar a recuperação só nele (e tirá-la dos pods
> da Api) é configuração do Wolverine, feita no item "outbox" da Fase 1.

## Contexto

O fluxo descrito originalmente é: a Api grava a venda no PostgreSQL e publica
`SaleCompleted` no RabbitMQ. São **dois recursos transacionais distintos sem transação
comum**. Existe uma janela entre o `COMMIT` e o `basic.publish` em que o processo pode
morrer, a rede pode falhar ou o broker pode estar indisponível.

Os dois modos de falha:

- **Commit sem publish:** a venda existe, o estoque nunca baixa, a nota nunca é emitida,
  o relatório nunca vê a venda. Silencioso — ninguém percebe até o inventário divergir.
- **Publish sem commit:** publica e a transação sofre rollback. O estoque baixa de uma
  venda que não existe.

O Outbox estava listado no README como "Future Roadmap".

## Decisão

**Outbox e inbox transacionais, implementadas pelo Wolverine** (`WolverineFx.Postgresql` +
`WolverineFx.EntityFrameworkCore`), configuradas uma vez em `RetailFlow.Platform`:

```csharp
opts.PersistMessagesWithPostgresql(postgresConnectionString);
opts.Services.AddDbContextWithWolverineIntegration<RetailFlowDbContext>(...);
```

**Outbox.** Um evento publicado dentro de um handler que também grava pelo
`RetailFlowDbContext` é persistido como envelope **na mesma transação** do agregado, e só
sai para o RabbitMQ depois do commit. Nenhum código de domínio chama o broker: o agregado
levanta eventos (`AggregateRoot.Raise`) e a infraestrutura os entrega.

**Inbox.** Mensagens recebidas são registradas como envelope antes do processamento, o que
dá ao consumidor a dedupe de reentrega que at-least-once exige.

**O que continua sendo nosso**, porque o Wolverine não resolve:

- **Idempotência da requisição HTTP** do Edge ([ADR-0004](ADR-0004-idempotencia-pdv.md)). A
  inbox do Wolverine protege mensagens do broker, não um `POST /sales` repetido após
  timeout. `shared.idempotency_keys` continua no schema.
- **Idempotência do efeito** em consumidores que tocam terceiros (SEFAZ, TEF, ERP): a inbox
  impede processar duas vezes a mesma mensagem, não impede que o terceiro receba duas
  chamadas se o processo morrer entre a chamada e o commit.
- **A fronteira de domínio.** `RetailFlow.Coordination.EventualConsistency` define o
  contrato; `Platform` o cumpre com o Wolverine. Os módulos não referenciam o Wolverine — e
  o teste de arquitetura garante isso.

## Por quê

**Outbox é a única solução correta** para o dual-write sem transação distribuída. As
alternativas não resolvem:

- *Retry na publicação* não ajuda se o processo morreu — não há quem tente de novo.
- *Publicar antes do commit* inverte o problema, não o elimina.
- *Two-phase commit* entre PostgreSQL e RabbitMQ existe no papel, mas custa disponibilidade
  (coordenador é ponto único e transações em dúvida travam recursos) e o suporte no
  ecossistema .NET é ruim.

**Inbox é obrigatório porque Outbox garante at-least-once, não exactly-once.** O relay pode
publicar e morrer antes de marcar `processed_at`; o broker pode reentregar. Sem dedupe no
consumidor, a mensagem duplicada baixa estoque duas vezes. Publicar ao menos uma vez é
inútil se o consumidor não souber lidar com "mais de uma".

**Por que o relay é processo separado:** polling contínuo tem padrão de acesso ao banco
diferente do da Api, e a cardinalidade desejada é diferente (poucas réplicas, fixas). Dentro
da Api, cada pod novo viraria mais um poller competindo pela mesma tabela.

**`trace_parent` na tabela** é o que mantém o traceId através do broker. Sem isso o trace
distribuído quebra exatamente na fronteira assíncrona — que é onde mais se precisa dele.

## Alternativas descartadas

- **Change Data Capture (Debezium + logical decoding).** Tecnicamente superior: sem polling,
  latência menor. Rejeitada por ora porque adiciona Kafka Connect e uma peça operacional
  inteira ao stack. Reconsiderar se a latência do polling incomodar.
- **Outbox própria** (tabela por schema + `OutboxRelay` com `SKIP LOCKED`). Era o desenho da
  primeira versão deste ADR. Rejeitada: reimplementa o que o Wolverine já faz e cria uma
  segunda fila concorrendo com a dele. O processo relay ficou; a tabela própria, não. Só se justificaria se o
  Wolverine saísse da stack.
- **Publicar direto com retry e log de falha.** Rejeitada: não cobre morte do processo.
- **`TransactionScope` distribuído.** Rejeitada: ver acima.

## Consequências

**Positivas**
- Nenhum evento é perdido, e nenhum evento é publicado para uma transação revertida.
- A tabela de outbox é um log auditável natural do que o sistema afirmou ter acontecido.

**Negativas**
- **Dependência do Wolverine no caminho mais crítico.** A garantia de entrega passa a ser
  dele. Trocar de biblioteca de mensageria vira migração de dados de envelope, não só de
  código.
- **Perdemos o `tenant_id` na linha da outbox.** A primeira versão o previa para ler a fila
  com justiça entre tenants ([ADR-0014](ADR-0014-tenantid-dormente.md)). Os envelopes do
  Wolverine não têm essa coluna. Com um tenant é irrelevante; virando SaaS, a saída é o
  multi-tenancy do próprio Wolverine (banco por tenant), não uma coluna nossa.
- **O schema `wolverine` não é nosso.** Particionamento, retenção e índices dele seguem o
  Wolverine, e precisam entrar no monitoramento — fila parada ali é venda que não chegou.
- **Latência:** o envio é feito por um agente de durabilidade após o commit. Aceitável,
  porque nada no caminho síncrono do caixa espera por ele.
- Ordem **não** é garantida entre agregados diferentes. Consumidores precisam ser
  comutativos ou usar o número de versão do agregado.
