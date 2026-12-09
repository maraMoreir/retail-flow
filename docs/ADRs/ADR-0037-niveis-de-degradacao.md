# ADR-0037 — Níveis de degradação da loja

**Status:** Proposto · **Data:** 2026-12-04

## Contexto

O Edge trata a conectividade com a cloud como binária, e a contingência fiscal como uma
decisão separada ([ADR-0005](ADR-0005-store-edge-operacao-offline.md),
[ADR-0006](ADR-0006-fiscal-contexto-isolado.md)). PDV de produção declara níveis, e para
cada nível o que deixa de funcionar, porque isso é contrato com a operação da loja.

## Decisão

| Nível | Situação | Funciona | Perde |
|---|---|---|---|
| 0 | Tudo no ar | Operação plena | — |
| 1 | Nuvem inalcançável | Venda, fiscal, caixa, devolução; fila local acumula | Preço e catálogo congelam na réplica; consulta de cliente novo |
| 2 | SEFAZ fora | NFC-e em contingência (tpEmis=9) | Autorização em tempo real; prazo de transmissão corre |
| 3 | Edge fora | Proposto: terminal de emergência vende com faixa própria | Tudo, sem a proposta |
| 4 | Tudo fora | Nada eletrônico | Procedimento manual e reentrada |

O operador precisa ver, na tela, em que nível está e o que não pode prometer ao cliente.

## Estado da implementação

- Nível 2 está implementado (contingência com histerese e `FiscalTransmissionWorker`).
- Nível 3: o `NumberRangeStore` já cede o topo da faixa do Edge para um terminal de
  emergência; o terminal em si não existe.
- Níveis 0, 1 e 2 são estado nomeado: `CloudLink` (no módulo `Sync`, o único que sabe se há rede) diz se a nuvem respondeu no último ciclo, o `ContingencyController` diz se a SEFAZ respondeu, e `GET /local/v1/status` compõe o nível, as condições ativas e a fila à espera da nuvem. Nada que vende lê esse estado.
- O app do caixa mostra o nível no topo e, ao clicar, o que funciona e o que não prometer ao cliente. O nível 3 é conclusão do próprio caixa: o `/status` não respondeu.

## Por quê

Tratar offline como booleano esconde o que o operador pode prometer ao cliente em cada
situação. Declarar níveis transforma isso em contrato com a operação da loja, não em
detalhe técnico.

## Alternativas descartadas

- **Manter online/offline binário.** Rejeitada: não diz o que deixa de funcionar.
- **Um Edge redundante por loja.** Rejeitada por ora: custo de hardware em toda loja para
  cobrir o nível 3, quando uma faixa cedida ao terminal de emergência resolve a venda.

## Consequências

Quando aceito, cada nível vira estado nomeado no código e no contrato com o POS App.
