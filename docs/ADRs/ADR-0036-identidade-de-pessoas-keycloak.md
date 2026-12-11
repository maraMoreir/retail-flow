# ADR-0036 — Identidade de pessoas e back-office: Keycloak validado no Gateway

**Status:** Implementado · **Data:** 2026-12-04 · **Revisão:** 2026-12-10
**Complementa:** [ADR-0026](ADR-0026-identidade-do-edge.md)

## Contexto

O [ADR-0026](ADR-0026-identidade-do-edge.md) resolveu a identidade do **dispositivo**.
Este ADR trata a de **pessoas** (operação, gerentes, clientes) e de sistemas de back-office, como
o Admin.

## Decisão

1. **Keycloak** (OIDC) é o provedor de identidade de pessoas e serviços. Papéis de realm:
   `admin`, `manager`, `customer`.
2. **O API Gateway (YARP) valida os dois tipos de token** antes de qualquer backend: JWT do
   Keycloak e o token curto de dispositivo emitido pela Api (ADR-0026). Rotas de
   back-office exigem o papel `admin` e nunca aceitam token de dispositivo.
3. A Api converte os papéis do Keycloak em claims de papel
   (`KeycloakRoleClaimsTransformation`) e protege as rotas `/admin/v1` com a policy
   `AdminOnly`.
4. **O Admin (Blazor Server) não lê banco de módulo:** tudo passa pelo Gateway, com conta
   de serviço própria (client credentials, papel `admin`).
5. Rate limit no Gateway é **por loja**, não por IP.

## Por quê

Dispositivo e pessoa têm ciclos de vida e riscos diferentes: o dispositivo prova posse de
uma chave e recebe token curto; a pessoa entra, sai, troca de função. Validar os dois no
Gateway garante que token forjado ou expirado nunca chega a um backend, e um provedor único
evita usuários duplicados entre hosts.

## Alternativas descartadas

- **ASP.NET Identity em cada host.** Rejeitada: duplica usuários e sessão entre hosts.
- **Mesmo token para dispositivo e pessoa.** Rejeitada: ciclos de vida e riscos diferentes.

## Consequências

- Permissão granular de operador de PDV (desconto acima de X%, cancelamento, sangria,
  devolução acima de um valor) **ainda não existe**: `authorized_by` em devolução e
  movimento de caixa continua sendo um uuid sem modelo. Deve ser regra de domínio, com
  escopo hierárquico ([ADR-0032](ADR-0032-hierarquia-de-parametro.md)).

## Revisão 2026-12-10 — o operador do caixa

O [ADR-0038](ADR-0038-operadores-do-caixa-offline.md) estende esta decisão ao balcão: o papel
`operator` e o atributo `matricula` vêm do Keycloak, o PIN do caixa é definido no Admin e
conferido pelo Store Edge sem internet. `authorized_by` em devolução e movimento de caixa
agora aponta para uma pessoa do Keycloak. Permissões finas por valor continuam pendentes.
