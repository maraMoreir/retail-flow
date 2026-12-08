# ADR-0033 — Fechamento do dia: manifesto de fim de dia além do trickle

**Status:** Proposto · **Data:** 2026-12-04

## Contexto

Cada venda sobe para a cloud sozinha, quando acontece (trickle, pela outbox do Edge). Esse
caminho tem um buraco por desenho: uma mensagem que a cloud recusa por regra de negócio é
posta de lado para não travar a fila, e nada mais perceberia. E sem "fechar o
dia da loja" não há fronteira do dia nem como afirmar que um dia está completo.

## Decisão

1. **O dia fecha no Edge** (`EndOfDay`) quando está no passado **e** nenhum caixa trabalha
   nele. Um caixa aberto depois da meia-noite mantém o dia anterior aberto.
2. Ao fechar, o Edge envia **uma vez por dia de movimento** o manifesto do que vendeu
   (`sales.day_closed.v1`), pela mesma outbox, atrás de todas as mensagens do dia. O
   manifesto é enfileirado na mesma transação que marca o dia como enviado.
3. **A cloud audita o dia** (`DayAuditor`, na Api): compara o manifesto com o que gravou e
   registra `sales.day_audits` com `matched` ou `diverged`. A resposta é sempre 201: uma
   divergência é dado para agir, não motivo para a loja reenviar.
4. As divergências ficam em `GET /admin/v1/day-audits` (papel admin, [ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md)).

## Por quê

A outbox é ordenada; o que falta no manifesto não está atrasado, foi recusado ou perdido.
Um canal batch completo (reenvio do dia inteiro) daria o mesmo diagnóstico com muito mais
tráfego.

## Alternativas descartadas

- **Só trickle.** Rejeitada: confia num único caminho de entrega para dado financeiro.
- **Reenviar o dia inteiro em lote.** Rejeitada por ora: o manifesto basta para detectar.
- **Tier "Sales Audit" separado que segura o dado antes do ERP.** Adiado: hoje a auditoria
  do dia é separada do ErpConnector, mas não bloqueia a integração.

## Consequências

- O dia passa a ser fronteira de negócio explícita, apoiada em `business_date`
  ([ADR-0031](ADR-0031-identidade-da-transacao.md)).
- Ainda não existe ferramenta de reprocessar um dia; a chave natural já permite construí-la.
