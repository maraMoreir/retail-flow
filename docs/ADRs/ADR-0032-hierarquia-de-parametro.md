# ADR-0032 — Hierarquia de parâmetro com escopo e vigência

**Status:** Proposto · **Data:** 2026-12-04

## Contexto

Escopo só de loja (`shared.stores`) não basta. Perfil tributário, promoção, permissão de
operador, configuração de periférico e floor limit precisam valer para a rede, uma região,
uma loja ou um terminal, com exceções. Sem um modelo, cada parâmetro vira coluna na tabela
de loja e a primeira configuração por região vira migração.

## Decisão

1. **Eixo organizacional com herança e override:** Rede → Região → Loja → Dispositivo
   (`ScopeLevel` 0–3). Vence o valor mais específico; empate desempata pelo `valid_from`
   mais recente.
2. **Vigência faz parte do valor** (`ScopedValue<T>` com `ValidFrom`/`ValidTo`). A loja
   offline aplica a mudança na hora certa sem depender de estar conectada.
3. **Resolução é função pura** (`ParameterResolver`) sobre valores que o dispositivo já
   tem: funciona com o link caído.
4. **A UF fica fora da hierarquia.** Regras fiscais por estado são um eixo ortogonal
   (`shared.fiscal_state_rules` no schema de desenho): uma região comercial pode atravessar UFs.
5. Persistência: `shared.parameters (tenant_id, key, level, region_id, store_id, device_id,
   value, valid_from, valid_to)` com check de escopo, descrita em `schema-v1.sql`.

## Estado da implementação

- **Implementado:** `ParameterScope`, `ScopedValue` e `ParameterResolver` em
  `RetailFlow.Coordination/Partitioning`, cobertos por `ParameterResolverTests`.
- **Ainda não:** a migração de `shared.parameters` e a distribuição de parâmetros para o
  Edge. Floor limit ([ADR-0035](ADR-0035-pagamento-tef-floor-limit.md)) e periféricos ainda
  são configuração do Edge e migram para cá quando a tabela entrar.

## Por quê

Decidir o formato antes de existir parâmetro em produção é barato. Depois, cada parâmetro
que nasceu como coluna precisaria ser migrado um por um.

## Alternativas descartadas

- **Coluna por parâmetro em `shared.stores`.** Rejeitada: sem região, sem terminal, sem vigência.
- **Distribuir parâmetro pelo pipeline de binário do [ADR-0025](ADR-0025-atualizacao-frota-edge.md).**
  Rejeitada: binário anda por anéis em dias; parâmetro muda todo dia.

## Consequências

- Todo parâmetro novo nasce com escopo e vigência.
- Fica pendente um canal de distribuição de parâmetro separado do de software.
