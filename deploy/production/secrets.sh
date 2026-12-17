#!/usr/bin/env bash
# The production secrets (ADR-0040): one file per secret in $SECRETS_DIR, owner-only.
#
#   deploy/production/secrets.sh init     create what is missing; never overwrites
#   deploy/production/secrets.sh check    list what is there and what is missing
#
# Generated here: broker and cache passwords, the application role's password, signing and
# fingerprint keys, client secrets. Written by a person, because only the providers hand
# them out (docs/DEPLOY-PRODUCTION.md):
#
#   neon_owner_password     the Neon project's owner role (Neon console > Roles)
#   keycloak_db_password    the Neon role Keycloak uses on its "keycloak" database
#   r2_access_key           an R2 API token scoped to the two buckets
#   r2_secret_key
#   Erp__Clients__0__Password, when there is an ERP (compose.erp.yaml)
#
#   (umask 077; printf '%s' '<value>' > "$SECRETS_DIR/<name>")     - never in .env
#
# Values are never printed.
set -euo pipefail
cd "$(dirname "$0")"
env_file="${ENV_FILE:-.env}"   # another file only in the local rehearsal
[[ -f $env_file ]] && set -a && . "$env_file" && set +a
dir="${SECRETS_DIR:?set SECRETS_DIR in deploy/production/.env}"

random() { head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n'; }

put() { # put <name> <value>: only when the file does not exist yet
  local file="$dir/$1"
  if [[ -e "$file" ]]; then echo "  kept      $1"; return; fi
  (umask 077; printf '%s' "$2" > "$file")
  echo "  created   $1"
}

read_secret() { cat "$dir/$1"; }

# Npgsql to Neon: TLS checked against the system CAs. On the pooled endpoints (PgBouncer in
# transaction mode, ADR-0011) the reset on close means nothing, so it is not sent.
neon() { # neon <host> <user> <password> [pooled]
  local extra=""
  [[ "${4:-}" == pooled ]] && extra=";No Reset On Close=true;Max Auto Prepare=0"
  printf 'Host=%s;Port=5432;Database=%s;Username=%s;Password=%s;SSL Mode=%s;GSS Encryption Mode=Disable%s' \
    "$1" "${NEON_DATABASE:-retailflow}" "$2" "$3" "${NEON_SSL_MODE:-VerifyFull}" "$extra"
}

init() {
  (umask 077; mkdir -p "$dir")
  put rabbitmq_password "$(random)"
  put redis_password "$(random)"
  put app_role_password "$(random)"
  put keycloak_admin_password "$(random)"
  put grafana_admin_password "$(random)"
  put DeviceTokens__SigningKey "$(random)"
  put Customers__FingerprintKey "$(random)"
  put Admin__ClientSecret "$(random)"
  put Admin__Login__ClientSecret "$(random)"
  put Keycloak__DirectoryClientSecret "$(random)"
  put RabbitMq__Uri "amqp://retailflow:$(read_secret rabbitmq_password)@rabbitmq:5672"
  put Redis__ConnectionString "redis:6379,password=$(read_secret redis_password)"

  if [[ -s "$dir/neon_owner_password" ]]; then
    local owner="${NEON_OWNER:?NEON_OWNER}" owner_password app_password
    owner_password="$(read_secret neon_owner_password)"
    app_password="$(read_secret app_role_password)"
    # The owner (migrations, RLS setup, system jobs) and Wolverine's session: direct endpoint.
    put ConnectionStrings__Postgres "$(neon "${NEON_HOST:?NEON_HOST}" "$owner" "$owner_password")"
    put ConnectionStrings__PostgresSession "$(neon "$NEON_HOST" "$owner" "$owner_password")"
    # The application role, created by the Api at startup: pooled; reads on the read replica.
    put ConnectionStrings__PostgresApp "$(neon "${NEON_POOLER_HOST:?NEON_POOLER_HOST}" retailflow_app "$app_password" pooled)"
    put ConnectionStrings__PostgresRead "$(neon "${NEON_READ_POOLER_HOST:-$NEON_POOLER_HOST}" retailflow_app "$app_password" pooled)"
  else
    echo "  waiting   neon_owner_password - write it, then run init again for the connection strings"
  fi
  check
}

check() {
  echo "Secrets in $dir:"
  local missing=0
  for name in neon_owner_password keycloak_db_password r2_access_key r2_secret_key \
              rabbitmq_password redis_password app_role_password keycloak_admin_password grafana_admin_password \
              DeviceTokens__SigningKey Customers__FingerprintKey Admin__ClientSecret Admin__Login__ClientSecret \
              Keycloak__DirectoryClientSecret ConnectionStrings__Postgres ConnectionStrings__PostgresSession \
              ConnectionStrings__PostgresApp ConnectionStrings__PostgresRead RabbitMq__Uri Redis__ConnectionString; do
    if [[ -s "$dir/$name" ]]; then echo "  ok        $name"; else echo "  MISSING   $name"; missing=1; fi
  done
  echo "Provided by a person, when used (compose.erp.yaml): Erp__Clients__0__Password"
  return $missing
}

case "${1:-check}" in
  init) init ;;
  check) check ;;
  *) echo "usage: $0 init|check" >&2; exit 2 ;;
esac
