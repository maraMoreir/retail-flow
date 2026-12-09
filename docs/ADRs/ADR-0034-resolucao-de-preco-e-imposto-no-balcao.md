# ADR-0034 — Resolução de preço, promoção e imposto no balcão

**Status:** Proposto · **Data:** 2026-12-04
**Complementa:** [ADR-0009](ADR-0009-pricing-contexto-cache.md), [ADR-0020](ADR-0020-escopo-pdv-multi-erp.md)

## Contexto

Preço e imposto têm a mesma forma: dependem do carrinho inteiro, precisam rodar offline no
instante da venda e ser auditáveis depois. Preço unitário por
produto e as entradas da classificação fiscal (NCM, CEST, origem), sem regra tributária, não
bastam para emitir NFC-e com imposto por item nem aplicar promoção de cesta.

## Decisão

**O ERP é dono da regra; o PDV faz a resolução.** O Edge recebe regras com vigência, nunca
resultados prontos.

### Preço e promoção (`StoreCatalog.Pricing`)

- Regras: `ListPrice`, `PromotionalPrice`, `QuantityPrice` (a partir de N unidades) e
  promoções de cesta `BuyXPayY` (leve 3, pague 2) e `ComboPrice` (kit), cada uma com loja
  opcional e vigência.
- `PriceResolver` resolve o preço unitário e depois aplica as promoções de cesta por
  prioridade; cada unidade participa de no máximo uma.
- Uma regra mais específica nunca vence um preço válido menor (Lei 10.962).
- O que foi aplicado fica em `sale_items.pricing_context` (regra e promoções).

### Imposto (`Fiscal.Taxation`)

- `TaxEngine`: função pura de (item, perfil tributário da loja, alíquotas do ano). Entrada
  por produto em `TaxClassification` (NCM, CEST, origem, CFOP, tratamento de ICMS e
  PIS/COFINS); perfil da loja em `StoreTaxProfile` (UF, regime).
- Produz CST/CSOSN, bases, ICMS, FCP, PIS/COFINS, IBS/CBS (2026) e a carga aproximada da
  Lei 12.741. Arredonda por imposto e por item.
- Roda no Edge na emissão da NFC-e. A composição por item vai no XML, arquivado por 5 anos.
- Produto sem classificação fiscal não vai para a loja.

## Por quê

Se o Edge recebesse resultados em vez de regras, nem a promoção de cesta nem o imposto
funcionariam offline: resultado por SKU não comporta função de cesta, e imposto depende de
contexto que só existe no fechamento. A diferença é a gravidade: preço errado é problema
comercial, imposto errado é passivo fiscal.

### Fora do escopo, de propósito

Operação interestadual, DIFAL e cálculo de ICMS-ST (ST já retida é suportada): pertencem à
NF-e. Desconto progressivo sobre o total, preço por convênio/fidelidade e preço por canal
ainda não existem.

## Alternativas descartadas

- **Receber preço e imposto já calculados do ERP.** Rejeitada: resultado por SKU não
  comporta função de cesta, e imposto depende de contexto que só existe no fechamento.
- **Calcular imposto na cloud.** Rejeitada: a NFC-e é emitida no Edge, inclusive offline
  ([ADR-0006](ADR-0006-fiscal-contexto-isolado.md)).

## Consequências

- Mesmo contexto e mesmo instante produzem sempre o mesmo resultado, na loja e numa auditoria.
- Pendente: capacidades de regra promocional e de perfil tributário no conector por ERP
  ([ADR-0024](ADR-0024-integracao-erp-por-capacidade.md)); hoje a classificação fiscal chega
  pelo cadastro do catálogo.
