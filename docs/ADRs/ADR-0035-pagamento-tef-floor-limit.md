# ADR-0035 — Pagamento na loja: concentrador TEF, dois identificadores e floor limit

**Status:** Proposto · **Data:** 2026-12-04

## Contexto

No Brasil o PDV não integra o SDK do adquirente: integra-se um **concentrador TEF** (SiTef, PayGo), que é mais um software
instalado na loja. O pinpad só lê cartão e senha. Isso cria uma dependência local que pode
impedir a venda, e dois identificadores por transação.

## Decisão

1. **O Store Edge fala com o concentrador da loja** pelo `TefAdapter`. O pinpad fica
   cabeado ao terminal e conversa com o concentrador.
2. **Dois identificadores:** `acquirer_nsu` e `tef_transaction_id` em
   `payments.transactions`; cartão e voucher têm os dois ou nenhum
   (`transactions_tef_pair_ck`). É o id do concentrador que se apresenta para estornar.
3. **Idempotência pela chave da requisição:** um retry depois de timeout, queda ou toque
   duplo devolve a primeira autorização em vez de cobrar duas vezes.
4. **Floor limit:** se o concentrador não alcança o adquirente, o cartão é aceito até o teto
   configurado por loja (`EdgeOptions.TefFloorLimit`) e capturado quando voltar. Acima do
   teto, o caixa pede outra forma de pagamento. Concentrador não configurado se comporta
   como inalcançável.

## Por quê

O floor limit é regra do contrato com o adquirente e risco financeiro direto; precisa ser
explícito e configurável, não um comportamento implícito do concentrador.

## Alternativas descartadas

- **Integrar o SDK do adquirente.** Não é como funciona no varejo brasileiro.
- **Recusar todo cartão offline.** Rejeitada: para a loja em queda de link curta.

## Consequências

- O teto hoje é configuração do Edge; deve virar parâmetro escopado Rede → Loja
  ([ADR-0032](ADR-0032-hierarquia-de-parametro.md)).
- Periféricos continuam no Edge até o POS App ([ADR-0029](ADR-0029-fronteiras-internas-do-store-edge.md)).
