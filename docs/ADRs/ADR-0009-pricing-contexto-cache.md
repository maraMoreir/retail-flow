# ADR-0009 — Preço como regras com vigência, resolvidas por função pura

**Status:** Proposto · **Data:** 2026-09-30

## Contexto

Preço em varejo não é um campo do produto. É o resultado de uma resolução:

```
preço final = f(sku, loja, quantidade, cesta, promoção vigente, data/hora,
                regra de arredondamento)
```

Uma rede tem tabela de preço por região, preço promocional com vigência, desconto por
quantidade e combinações ("leve 3 pague 2") que não são desconto percentual. Tudo isso com
data de início e fim.

É simultaneamente **o dado mais lido do sistema** (toda leitura de item no caixa) e **o
mais crítico em correção** (preço errado é prejuízo direto ou problema com o consumidor).
E o dono comercial do preço é o ERP do cliente ([ADR-0020](ADR-0020-escopo-pdv-multi-erp.md)).

## Decisão

**Preço é o namespace `Pricing` dentro de `StoreCatalog`**, uma réplica das regras do ERP
com vigência. Não é um contexto próprio nem uma sub-rotina de Sales.

**Modelo:** regras de preço são declarativas e versionadas por vigência (`ListPrice`,
`PromotionalPrice`, `QuantityPrice`, `BuyXPayY`, `ComboPrice`); a resolução é uma função
pura sobre elas (`PriceResolver`), executada no balcão
([ADR-0034](ADR-0034-resolucao-de-preco-e-imposto-no-balcao.md)). O resultado é
determinístico e reproduzível: dado o mesmo contexto e o mesmo instante, o preço é sempre o
mesmo. O que foi aplicado fica em `sale_items.pricing_context`.

**Distribuição:**

| Camada | Conteúdo | Atualização |
|---|---|---|
| ERP | Regras de origem | Dono comercial |
| Postgres (`StoreCatalog`) | Réplica das regras, via `IPriceProvider` ([ADR-0024](ADR-0024-integracao-erp-por-capacidade.md)) | Sincronização pelo ErpConnector |
| Edge (SQLite) | **Regras** com vigência, não preço resolvido por SKU | Delta sync; regra com vigência futura já vai no delta |

**Vigência é do domínio, não do cache.** Toda regra tem início e fim de validade. O Edge
recebe regras com vigência futura **antes** de elas valerem e as aplica no horário correto
sem depender de estar online naquele instante.

**Dinheiro é `decimal`**, nunca `double`. Arredondamento é regra explícita do contexto,
aplicada num único lugar.

## Por quê

**Por que dentro de StoreCatalog.** O PDV não é dono do preço: ele recebe as regras do ERP e
as resolve. Preço e catálogo chegam pela mesma sincronização e vão juntos para a loja; um
contexto separado só acrescentaria uma fronteira sem dono próprio.

**Por que fora de Sales.** Preço muda por razões comerciais, numa cadência que não tem nada
a ver com a do fluxo de venda. Misturar os dois significaria que cada campanha promocional
toca o código do caixa.

**Por que regras e não preço resolvido.** Promoção de cesta é função do carrinho inteiro;
um preço por SKU não a comporta. Com regras no Edge, a resolução completa roda offline.

**Por que vigência no domínio e não invalidação no horário.** Se a promoção começasse com
uma invalidação à meia-noite, uma loja offline naquele momento continuaria vendendo pelo
preço velho. Com vigência, o Edge já tem a regra e a aplica na hora certa, offline ou não.
Isso é consequência direta de P1.

**Por que a resolução tem que ser pura e determinística.** Sem isso, é impossível
responder a "por que esse cupom saiu por R$ 19,90?", pergunta que aparece em toda
reclamação de cliente e em toda auditoria de margem. Com resolução determinística, basta
reexecutar com o contexto da venda.

## Alternativas descartadas

- **Preço como coluna em `products`.** Rejeitada: não comporta loja, quantidade, cesta nem
  vigência. É o modelo que todo sistema de varejo abandona no primeiro ano.
- **Pricing como contexto próprio, com schema próprio.** Rejeitada: o dono do preço é o ERP;
  no PDV ele é réplica que viaja junto com o catálogo.
- **Desconto calculado no Sales.** Rejeitada: acopla campanha comercial ao caixa.
- **Cache Redis de preço resolvido na cloud, invalidado por evento.** Não adotada: a
  resolução roda no balcão sobre regras locais, então não há leitura de preço resolvido na
  cloud que justifique o cache. Reconsiderar se surgir um canal que consulte preço na cloud.
- **Motor de regras genérico (ex.: engine de scripts).** Rejeitada por ora: flexível demais,
  impossível de auditar e de otimizar. Regras declarativas tipadas cobrem os casos reais.

## Consequências

**Positivas**
- Campanha promocional não toca o código do caixa.
- Preço auditável e reproduzível.
- Loja offline aplica promoção na hora certa.

**Negativas**
- **Mais complexo que um campo de preço.** Justificado, mas é custo real.
- A réplica no Edge pode ficar velha. Precisa de uma métrica de *idade da última
  sincronização de preço em cada Edge* e alerta quando passar do limiar: é o sinal de que
  uma loja está servindo preço velho.
- Regras com vigência exigem relógio confiável no Edge. NTP na loja vira requisito, e
  desvio de relógio precisa de alerta.
- Resolução determinística obriga a guardar o **contexto** da venda (quais regras se
  aplicaram), não só o valor final. Mais dado por item vendido.
