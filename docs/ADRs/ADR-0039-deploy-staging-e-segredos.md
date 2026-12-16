# ADR-0039 — Deploy: staging numa máquina com Docker, migração como etapa e segredos em arquivo

**Status:** Implementado · **Data:** 2026-12-11
**Complementa:** [ADR-0002](ADR-0002-quatro-deployables.md), [ADR-0013](ADR-0013-observabilidade-otlp.md), [ADR-0027](ADR-0027-dados-pessoais-e-retencao.md)

## Contexto

Até a fase 13 o RetailFlow só rodava com `dotnet run` contra o `docker compose` de
desenvolvimento. Faltava o caminho até um ambiente: imagens dos hosts, um staging que
receba cada merge, migrações que não dependam de cada réplica migrar ao subir, um jeito de
voltar atrás e um lugar para os segredos que não seja `appsettings` nem variável de
ambiente.

O ambiente ainda é um só, pequeno, e quem opera é uma pessoa. Um cluster Kubernetes ou um
provedor de nuvem gerenciado resolveriam o mesmo problema com mais peças, mais custo mensal
e mais coisa para aprender antes do primeiro deploy.

## Decisão

1. **Uma imagem por host, de um único Dockerfile** (`docker/hosts/Dockerfile`), com o
   projeto do host como argumento. Runtime ASP.NET em Ubuntu (ICU e fuso horário para o
   pt-BR e as lojas), usuário sem root, health check em `/health/live` sem curl. O
   `ENTRYPOINT` chama `dotnet` direto, sem shell, porque o `sh` descarta variáveis cujo
   nome não é identificador de shell, como as rotas do Gateway (`...__api-1__Address`).
2. **Staging numa máquina com Docker** (`deploy/staging/compose.yaml`): infraestrutura,
   os sete hosts e a observabilidade. Só o Gateway escuta em todas as interfaces, porque é
   onde as lojas se conectam; Admin, Grafana e Seq ficam em `127.0.0.1` e são acessados por
   túnel SSH.
3. **Segredos são arquivos, um por chave**, numa pasta só do dono (`SECRETS_DIR`), montados
   como Docker secrets em `/run/secrets`. Todo host lê essa pasta como configuração
   (`AddKeyPerFile`): o arquivo `ConnectionStrings__Postgres` é `ConnectionStrings:Postgres`.
   `secrets.sh init` gera o que pode ser gerado (senhas, chaves, segredos de client) e nunca
   sobrescreve nem imprime um valor. A senha do ERP e o A1 são escritos por uma pessoa. O
   realm do Keycloak é o mesmo do desenvolvimento, com os segredos de client como
   *placeholders* `${VAR:valor-de-dev}` preenchidos na importação.
4. **A chave do banco do Edge sai da configuração.** No primeiro start o Edge gera a chave
   do SQLCipher e a guarda ao lado do banco, selada com DPAPI para a conta que roda o
   serviço no Windows (só o dono lê o arquivo nos outros sistemas). Um banco sem o
   arquivo da chave é recusado: gerar outra chave esconderia que os dados ficaram
   ilegíveis. Em desenvolvimento a chave continua no `appsettings.Development.json`.
5. **Migração é uma etapa do deploy, não do start.** `RetailFlow.Api --migrate` aplica as
   migrações de cada módulo, cria as tabelas dos hosts e as políticas de RLS e sai. Roda
   uma vez, antes da versão nova subir, depois de um `pg_dump`. As migrações são
   **só de expansão** (coluna nova anulável, tabela nova, índice): a versão anterior roda
   sobre o schema novo, e é isso que torna o rollback seguro.
6. **Deploy com rollback** (`deploy.sh <tag>`): infraestrutura saudável, dump, migração, os
   hosts na tag nova, esperando os health checks. Se não ficarem saudáveis, os hosts voltam
   para a tag anterior sozinhos e o deploy falha. Voltar à mão é rodar o mesmo script com a
   tag antiga.
7. **CD pela branch `staging`.** Um merge em `staging` (que chega da `dev` por PR) roda o
   build e os testes, publica as imagens no GHCR com o commit como tag e executa o
   `deploy.sh` na máquina por SSH. Rodar o workflow à mão com uma tag já publicada faz o
   rollback pelo GitHub.
8. **Métricas no Prometheus e no Grafana.** O Collector expõe as métricas com os atributos de
   recurso como labels (`service_name`, `store_id`); o Grafana sobe com o painel de SLIs e os
   alertas já provisionados, no desenvolvimento e no staging. Logs e traces continuam no Seq.

## Alternativas descartadas

- **Kubernetes (Helm) já agora**: resolve múltiplas máquinas e réplicas, que o staging não
  tem. O compose e o Dockerfile são o ponto de partida de um chart quando houver produção
  com mais de uma máquina.
- **Nuvem gerenciada (Container Apps, ECS) com cofre gerenciado**: custo mensal e conta
  num provedor antes de haver cliente. O formato dos segredos (um por chave, lidos como
  configuração) é o mesmo que o Key Vault e o Secrets Manager entregam montados em
  arquivo, então a troca não muda o código.
- **Segredos em variáveis de ambiente ou num `.env`**: aparecem em `docker inspect`, em
  dumps de processo e no histórico do shell.
- **HashiCorp Vault na própria máquina**: mais um serviço para destravar e manter a cada
  reinício, protegendo segredos que estão no mesmo disco.
- **Migrar no start de cada host**: duas réplicas migrando ao mesmo tempo e uma versão
  quebrada que já alterou o banco antes de saber que não sobe.

## Consequências

- O staging inteiro sobe numa máquina com Docker e um usuário com SSH; o primeiro deploy é
  `secrets.sh init` mais um `deploy.sh`.
- Toda migração nova precisa ser de expansão. Remover ou renomear coluna vira duas versões:
  a primeira para de usar, a seguinte remove.
- A pasta de segredos é o cofre: quem tem root na máquina lê tudo. Produção com mais de uma
  máquina pede um cofre de verdade (Key Vault, Secrets Manager ou Vault) entregando os
  mesmos arquivos.
- O Keycloak do staging fala HTTP na rede interna do compose (`Keycloak:RequireHttpsMetadata
  = false`); fora dela, o padrão continua exigindo HTTPS.
- Perder o arquivo da chave do Edge torna o banco da loja ilegível. O que já sincronizou está
  na nuvem; o que não sincronizou se perde. O backup da loja precisa levar a chave junto
  com o banco.
- O ambiente de produção (TLS no Gateway, domínio, backup fora da máquina) ficou para o
  [ADR-0040](ADR-0040-producao-vm-sp-neon-r2.md): uma VM em São Paulo com este mesmo
  procedimento, o banco no Neon e os objetos no R2.
