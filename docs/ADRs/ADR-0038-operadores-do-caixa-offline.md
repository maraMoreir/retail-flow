# ADR-0038 — Operadores do caixa: Keycloak como origem, PIN conferido na loja

**Status:** Aceito · **Data:** 2026-12-10
**Complementa:** [ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md)

## Contexto

Até aqui o app do caixa aceitava qualquer matrícula: ela virava um id estável e pronto. Não
havia como saber se a pessoa existia, se era gerente ao autorizar uma devolução, nem
bloquear a tela quando o operador se afastava.

O caixa precisa conferir o operador **sem internet** (a loja vende offline), então não dá
para fazer login no Keycloak a cada abertura de caixa.

## Decisão

1. **O Keycloak é a origem de quem pode operar.** Papéis de realm `operator` e `manager`; a
   matrícula é o atributo `matricula` do usuário. Entrou ou saiu da empresa, muda no Keycloak.
2. **O PIN do caixa é do RetailFlow, não do Keycloak.** A retaguarda define o PIN pelo Admin
   (tela *Operadores*); a Api guarda só o hash (PBKDF2-SHA256, sal próprio) em
   `shared.operator_pins`, sob RLS. A senha do Keycloak nunca chega à loja.
3. **A loja recebe a lista de operadores** (`GET /edge/v1/operators`): id do Keycloak,
   matrícula, nome, papéis e hash do PIN, só de quem tem matrícula e PIN. O Store Edge guarda
   em `cash_operators` (banco cifrado) e troca a lista inteira a cada sincronização.
4. **O Edge confere matrícula + PIN** na abertura do caixa, na autorização do gerente
   (papel `manager`) e no desbloqueio da tela. A conferência é no servidor da loja, não no
   navegador: abrir caixa e autorizar devolução recusam PIN errado mesmo que alguém chame a
   API local direto. Cinco erros seguidos travam a matrícula por 5 minutos.
5. **Bloqueio por inatividade:** sem uso por 5 minutos, a tela do caixa trava e só o
   operador do caixa (ou um gerente) destrava com o PIN. O carrinho fica intacto.
6. **Loja que nunca recebeu uma lista com alguém** (instalação nova, ou rede que ainda não
   definiu nenhum PIN) segue no modo antigo, matrícula sem PIN. Depois que a primeira lista
   com pelo menos uma pessoa chega, não há volta.

## Por quê

- O caixa continua vendendo sem internet: a conferência é local.
- Um PIN curto é o que funciona no balcão; a senha do Keycloak é longa e não deve ir para a
  loja.
- O id do operador passa a ser o do Keycloak, o mesmo da retaguarda, então devolução,
  sangria e fechamento apontam para uma pessoa de verdade.

## Alternativas descartadas

- **Login no Keycloak no caixa.** Rejeitada: não funciona offline.
- **PIN como atributo do Keycloak.** Rejeitada: exigiria dar à Api permissão de alterar
  usuários no Keycloak; com o hash na base do RetailFlow, a Api só precisa ler.
- **Conferir o PIN no navegador.** Rejeitada: qualquer chamada direta à API local passaria.

## Consequências

- O hash do PIN vai para a loja. Um PIN de 4 a 8 dígitos é adivinhável por força bruta se
  alguém copiar o banco do Edge; por isso o banco é cifrado (SQLCipher), o PIN só vale no
  caixa e a trava de tentativas fica no Edge. Trocar o PIN pelo Admin invalida o anterior na
  próxima sincronização.
- A Api precisa de uma conta de serviço no Keycloak só de leitura (`retailflow-directory`):
  `view-users` para ler as pessoas e `view-realm`, que o Keycloak exige para listar os
  membros de um papel.
- Permissões finas (desconto acima de X%, cancelamento) continuam pendentes, como diz o
  [ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md); agora há o papel para ancorá-las.
