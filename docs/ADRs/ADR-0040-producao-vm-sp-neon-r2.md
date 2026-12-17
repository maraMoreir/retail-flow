# ADR-0040 — Produção: uma VM em São Paulo, Postgres no Neon e objetos no Cloudflare R2

**Status:** Implementado (sem ambiente no ar ainda) · **Data:** 2026-12-16
**Complementa:** [ADR-0039](ADR-0039-deploy-staging-e-segredos.md), [ADR-0010](ADR-0010-particionamento-retencao.md), [ADR-0011](ADR-0011-pgbouncer-isolamento-pools.md), [ADR-0013](ADR-0013-observabilidade-otlp.md), [ADR-0014](ADR-0014-tenantid-dormente.md), [ADR-0036](ADR-0036-identidade-de-pessoas-keycloak.md)

## Contexto

O ADR-0039 deixou o staging numa máquina com Docker e listou o que faltava para produção:
TLS e domínio, backup fora da máquina, um cofre de segredos e Loki/Tempo no lugar do Seq.

As lojas falam com a nuvem o dia inteiro, e a latência do Gateway entra no tempo do caixa
quando ele está online. Por isso a região importa mais que a marca do provedor. As
alternativas olhadas foram:

- **Render** (hosts) + **Neon** (banco) + **Vercel** (front). O Render não tem região na
  América do Sul (Oregon, Ohio, Virgínia, Frankfurt, Singapura), então cada chamada de loja
  iria aos EUA. A Vercel não roda o Admin: é Blazor Server, com um circuito WebSocket
  longo por pessoa, e não um site estático nem funções curtas.
- **Nuvem gerenciada em São Paulo** (Container Apps, ECS). Resolve a região, mas traz custo
  e conta num provedor antes de haver cliente, e o ADR-0039 já tinha descartado essa opção
  pelo mesmo motivo.
- **Uma VM em São Paulo** com o compose do staging, o banco gerenciado no **Neon em São
  Paulo** (`aws-sa-east-1`, GA desde fevereiro de 2025) e os objetos no **R2**.

## Decisão

1. **Uma VM em São Paulo roda o que não é banco nem objeto**: os sete hosts, o RabbitMQ, o
   Redis, o Keycloak e a observabilidade, a partir das mesmas imagens do staging
   (`deploy/production/compose.yaml`). O procedimento de deploy é o mesmo do ADR-0039:
   dump, `api --migrate` uma vez, hosts na tag nova e rollback automático.
2. **O Caddy é a única porta** (80/443), com certificados Let's Encrypt obtidos e renovados
   por ele mesmo para três nomes:
   - o do **Gateway** (lojas, dispositivos e integrações);
   - o do **Admin**;
   - o do **Keycloak**, só com `/realms/retailflow` e os recursos do tema de login.

   O console de administração do Keycloak e o Grafana ficam em `127.0.0.1`, acessados por
   túnel SSH.
3. **Dentro da rede do compose, o nome público do Keycloak responde no Caddy** (alias de
   rede), com o mesmo certificado. Os hosts validam os tokens pelo mesmo emissor que o
   navegador vê, sem sair da VM e sem `RequireHttpsMetadata=false`.
4. **O Admin pede login.** Ele fala com o Gateway pela conta de serviço dele, e sem um
   login próprio qualquer um que o alcançasse operaria a rede com essa conta. O login é
   OpenID Connect contra o client `retailflow-admin-web` (code + PKCE, cookie de 8 horas),
   e exige o papel `admin` do realm. Sem o papel, a pessoa vê "Sem acesso". "Sair" encerra
   a sessão no Keycloak também. As chaves do cookie ficam num volume, para que um restart
   não derrube as sessões.

   No staging, onde o Admin só é alcançável pelo túnel, o login fica desligado
   (`Admin:Login:Enabled=false`).
5. **O realm de produção é o de desenvolvimento sem as pessoas de demonstração**
   (`docker/keycloak/realm-production.json`, gerado por `deploy/production/realm.js`):
   - ficam só as contas de serviço;
   - `sslRequired=external`;
   - nenhuma senha conhecida.

   Um teste de arquitetura falha se os dois realms divergirem ou se alguém com senha entrar
   nele.
6. **O banco é o Neon em São Paulo**, assim:

   | Conexão | Papel | Endpoint |
   |---|---|---|
   | `Postgres` (migrações, RLS, jobs de sistema) e `PostgresSession` (o agente do Wolverine, que usa advisory lock de sessão) | dono | direto |
   | `PostgresApp` | papel da aplicação | pooled (PgBouncer em modo transaction, como o ADR-0011 já pressupunha) |
   | `PostgresRead` | papel da aplicação | pooled da réplica de leitura nativa do Neon |

   O Keycloak tem o próprio banco no mesmo projeto. O backup é o PITR do Neon. O dump antes
   de cada migração continua, para quando a regra de migração só de expansão tiver sido
   quebrada.
7. **O dono do banco precisa ignorar o RLS.** Com `FORCE ROW LEVEL SECURITY` (ADR-0014), a
   política vale também para o dono, a não ser que ele tenha `BYPASSRLS`, e os jobs de
   sistema leem todos os tenants como dono. Num Postgres gerenciado o dono não é
   superusuário: no Neon, o papel do projeto herda os privilégios de `neon_superuser`.

   Por isso, ao subir, o próprio banco responde se o dono ignora o RLS: `row_security=off`
   numa tabela protegida falha quando a política ainda se aplica. Se não ignorar, o host se
   recusa a subir, com uma mensagem que diz o que conceder. Antes disso, os jobs veriam zero
   linhas sem nenhum erro.
8. **Objetos no Cloudflare R2**: o XML fiscal e o Parquet das partições arquivadas.
   - Os buckets são criados por uma pessoa, e o token do R2 só escreve neles
     (`ArchiveExport:CreateBucket=false`).
   - Os clientes S3 mandam checksum só onde o S3 exige, o que o R2 e o SeaweedFS aceitam.
   - O R2 não cobra a saída dos dados.
9. **Logs no Loki e traces no Tempo**, os dois no disco da VM (30 e 14 dias), ligados um ao
   outro no Grafana pelo trace id. Com `Seq:ServerUrl` vazio, os hosts não tentam o Seq.
10. **Segredos continuam em arquivo**, como no ADR-0039:
    - `deploy/production/secrets.sh` gera o que pode ser gerado e monta as connection
      strings do Neon;
    - as senhas do Neon, a chave do R2 e a senha do ERP são escritas por uma pessoa;
    - um teste confere que cada arquivo que o compose monta é um que o `secrets.sh` verifica.

## Alternativas descartadas

- **Render + Vercel**: sem região no Brasil, e o Admin (Blazor Server) não roda na Vercel.
- **Postgres na própria VM**: backup, PITR, réplica e atualização de versão ficariam com
  quem opera. O Neon entrega isso em São Paulo, e o código já separava os endpoints
  direto, pooled e de leitura.
- **SeaweedFS na VM para os objetos**: os XML fiscais têm guarda legal de 5 anos e não
  podem morar no mesmo disco que a VM.
- **Expor o console do Keycloak**: é a chave de todo o resto. Pelo túnel, só quem tem SSH
  chega nele.
- **Cofre gerenciado (Key Vault, Secrets Manager)**: com uma máquina só, o cofre protegeria
  segredos que ela mesma lê. O formato de arquivo por chave é o que esses cofres entregam
  montados, então a troca continua sem mudar código.

## Consequências

- O primeiro deploy depende de providências fora do repositório: VM, DNS dos três nomes,
  projeto no Neon (com o autosuspend desligado, porque o Wolverine fica conectado), réplica
  de leitura, buckets e token no R2. Tudo isso está em
  [DEPLOY-PRODUCTION.md](../DEPLOY-PRODUCTION.md).
- A VM continua sendo um ponto único para os hosts, o broker e o Keycloak. Perder a VM
  não perde dados (banco e objetos estão fora dela), mas derruba a nuvem até subir outra
  com o mesmo compose. As lojas seguem vendendo offline nesse intervalo (ADR-0037).
- **A emissão de NF-e de devolução segue em homologação** (`ReturnNfe:Environment=2`): só
  os endpoints de homologação da SEFAZ-SP estão configurados. A produção fiscal depende da
  [Fase 15](../CRONOGRAMA.md#fase-15--nfc-e-autorizada-de-verdade--quando-houver-as-credenciais)
  e dos endpoints de produção no `SoapSefazClients`.
- Quem tem root na VM lê os segredos e as chaves do cookie do Admin. Com mais de uma
  máquina, um cofre de verdade e o Kubernetes voltam à mesa.
- O CD continua indo só até o staging. A produção é implantada à mão com
  `deploy/production/deploy.sh <tag>`, com uma tag que já passou pelo staging.
