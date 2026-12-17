# Produção: do zero ao primeiro deploy

Este é o runbook do [ADR-0040](ADRs/ADR-0040-producao-vm-sp-neon-r2.md). O desenho:

- uma VM em São Paulo com o compose de `deploy/production`;
- o Postgres no Neon, também em São Paulo;
- os objetos no Cloudflare R2.

As tags implantadas aqui já passaram pelo staging.

Nada abaixo pede para colar senha num chat, num `.env` ou numa variável de ambiente. Cada
segredo é um arquivo em `SECRETS_DIR`, escrito assim:

```bash
(umask 077; printf '%s' '<valor>' > "$SECRETS_DIR/<nome>")
```

## 0. Ensaio local (antes de ter a VM)

`deploy/production/rehearsal/rehearse.sh` sobe a produção nesta máquina com o mesmo
`compose.yaml`, o mesmo `secrets.sh` e o mesmo `deploy.sh`. Só troca o que fica fora da VM:

- Neon por um Postgres local, com um dono sem superusuário nem BYPASSRLS, igual ao Neon,
  e um PgBouncer em modo transação no lugar do endpoint `-pooler`;
- R2 pelo gateway S3 do SeaweedFS, com os dois buckets criados antes;
- Let's Encrypt por uma CA própria para `api.`, `admin.` e `auth.retailflow.test`.

```bash
deploy/production/rehearsal/rehearse.sh up        # constrói, faz o deploy e confere as portas públicas
deploy/production/rehearsal/rehearse.sh dc ps     # docker compose do ensaio
deploy/production/rehearsal/rehearse.sh down
```

Usa as portas 80 e 443. Tudo o que ele gera fica em `rehearsal/.state`, que o git ignora.
Não reproduz o TLS até o banco, a réplica de leitura nem a latência até o Neon e o R2.

## 1. Fora do repositório (uma vez)

### VM
- Ubuntu 24.04 em São Paulo (AWS `sa-east-1`, GCP `southamerica-east1`, Azure Brazil South,
  Oracle São Paulo ou Magalu Cloud). Para começar, 4 vCPU e 8 GB, com disco de 80 GB para
  os logs e traces.
- Docker Engine e o plugin compose. Um usuário de deploy no grupo `docker` e com acesso SSH
  só por chave.
- No firewall, só 22 (de preferência restrito ao seu IP), 80 e 443.

### DNS
Três registros A apontando para o IP da VM, por exemplo `api.`, `admin.` e `auth.` no seu
domínio. O Caddy só obtém os certificados depois que os três resolverem.

### Neon
1. Crie um projeto na região **AWS São Paulo (`aws-sa-east-1`)**, com Postgres 16 ou 17.
2. Crie o banco `retailflow`. O papel dono do projeto é o `NEON_OWNER` do `.env`.
3. Crie um papel `keycloak` e um banco `keycloak` cujo dono seja esse papel.
4. **Desligue o scale-to-zero (autosuspend)** do compute principal: o Wolverine fica
   conectado, e um compute que dorme derruba o outbox.
5. Crie uma **réplica de leitura** (*Add read replica*). O host `-pooler` dela vai em
   `NEON_READ_POOLER_HOST`.
6. Confirme o PITR (*Settings > Storage*) com a janela que o plano permite.
7. Anote os hosts direto e `-pooler` do compute principal.

O dono do projeto precisa ignorar o RLS (ADR-0040, decisão 7). Os hosts conferem isso ao
subir e se recusam a subir se não for o caso. Para conferir antes, com o `psql` do próprio
console do Neon:

```sql
select rolbypassrls, pg_has_role(current_user, 'neon_superuser', 'member') from pg_roles where rolname = current_user;
```

O papel da aplicação (`retailflow_app`) é criado pela Api na primeira subida, sem
`BYPASSRLS`. Não o crie pelo console.

### Cloudflare R2
1. Crie dois buckets: `retailflow-fiscal-xml` e `retailflow-archive`.
2. Crie um **API token do R2** com *Object Read & Write* restrito a esses dois buckets.
3. Anote o endpoint `https://<account id>.r2.cloudflarestorage.com`.
4. No bucket fiscal, uma regra de ciclo de vida, se quiser, só **depois** dos 5 anos de
   guarda legal.

## 2. Na VM (uma vez)

```bash
sudo mkdir -p /opt/retailflow /etc/retailflow/secrets /var/backups/retailflow
sudo chown -R deploy: /opt/retailflow /etc/retailflow /var/backups/retailflow
git clone https://github.com/maraMoreir/retail-flow /opt/retailflow
cd /opt/retailflow
cp deploy/production/.env.example deploy/production/.env    # preencha nomes, hosts do Neon e do R2
```

Os segredos que só os provedores dão:

```bash
. deploy/production/.env
(umask 077; printf '%s' '<senha do dono no Neon>'    > "$SECRETS_DIR/neon_owner_password")
(umask 077; printf '%s' '<senha do papel keycloak>'  > "$SECRETS_DIR/keycloak_db_password")
(umask 077; printf '%s' '<Access Key ID do R2>'      > "$SECRETS_DIR/r2_access_key")
(umask 077; printf '%s' '<Secret Access Key do R2>'  > "$SECRETS_DIR/r2_secret_key")
```

Depois, o resto é gerado. Nada é impresso, e nada que já existe é sobrescrito:

```bash
deploy/production/secrets.sh init
```

Se houver ERP, copie `deploy/staging/compose.erp.example.yaml` para
`deploy/production/compose.erp.yaml`, preencha os dados e escreva a senha como
`Erp__Clients__0__Password`.

Para puxar as imagens do GHCR, faça login uma vez com um token que tenha só
`read:packages`:

```bash
docker login ghcr.io
```

## 3. Deploy

As imagens são publicadas pelo workflow `Images` (`.github/workflows/images.yml`)
depois que o CI passa na `main`: `ghcr.io/maramoreir/retail-flow/<host>:<sha>`.
A tag é o sha curto do commit (o mesmo que aparece no GitHub). Os pacotes nascem
privados no GHCR; por isso o `docker login` acima.

```bash
deploy/production/deploy.sh <tag>      # sha curto do commit da main (7 caracteres)
deploy/production/dc ps
deploy/production/dc logs -f api
```

O script segue esta ordem:

1. sobe a infraestrutura e espera ficar saudável;
2. faz um dump do Neon em `BACKUP_DIR` (guarda os dez últimos);
3. roda `api --migrate` uma vez;
4. sobe os hosts na tag nova;
5. se eles não ficarem saudáveis, volta os hosts para a tag anterior.

Para voltar à mão, rode o mesmo script com a tag anterior.

## 4. Primeiro acesso

1. Abra o console do Keycloak pelo túnel:

   ```bash
   ssh -L 18080:127.0.0.1:18080 -L 13000:127.0.0.1:13000 deploy@<vm>
   ```

   O endereço é http://localhost:18080. O usuário é `admin`, e a senha está em
   `keycloak_admin_password`; leia o arquivo na VM.
2. No realm `retailflow`, crie as pessoas: quem administra recebe o papel `admin`, e quem
   opera caixa recebe `operator`, com a matrícula. O realm de produção não traz nenhum
   usuário de demonstração.
3. Abra `https://<ADMIN_HOST>` e entre com uma pessoa que tenha o papel `admin`.
4. O Grafana fica em http://localhost:13000, pelo mesmo túnel. O usuário é `admin`, com a
   senha em `grafana_admin_password`. Logs (Loki) e traces (Tempo) estão em *Explore*.

## 5. Conferências depois do primeiro deploy

- `curl -I https://<GATEWAY_HOST>/health/live` responde 200 com um certificado válido.
- `https://<AUTH_HOST>/admin` responde 404: o console não está na internet.
- Sem login, `https://<ADMIN_HOST>` leva ao Keycloak.
- No Neon, há conexões do `retailflow_app` no endpoint pooled e na réplica.
- No R2, o primeiro XML fiscal e o primeiro Parquet aparecem quando houver dados para isso.
  O Parquet só sai quando uma partição passar da retenção.

## Pendente antes de emitir em produção

- **SEFAZ em produção.** Só os endpoints de homologação da SEFAZ-SP estão configurados, e
  por isso o compose fixa `ReturnNfe__Environment=2`. A emissão real depende da
  [Fase 15](CRONOGRAMA.md#fase-15--nfc-e-autorizada-de-verdade--quando-houver-as-credenciais)
  (A1, CSC, credenciamento) e dos endpoints de produção no `SoapSefazClients`.
- **CD para a produção.** Hoje o deploy é manual, com uma tag que já passou pelo staging.
  Automatizar exige um environment protegido no GitHub, com aprovação.
