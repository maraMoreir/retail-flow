#!/usr/bin/env bash
# The staging secrets (ADR-0039): one file per secret in $SECRETS_DIR, owner-only.
#
#   deploy/staging/secrets.sh init     create what is missing; never overwrites
#   deploy/staging/secrets.sh check    list what is there and what is missing
#
# Generated: database, broker and cache passwords, signing and fingerprint keys, client
# secrets. Not generated, because only a person has them: the ERP password (SAP etc.)
# and, when there is one, the A1 certificate. Values are never printed.
set -euo pipefail
cd "$(dirname "$0")"
[[ -f .env ]] && set -a && . ./.env && set +a
dir="${SECRETS_DIR:?set SECRETS_DIR in deploy/staging/.env}"

random() { head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n'; }

put() { # put <name> <value>: only when the file does not exist yet
  local file="$dir/$1"
  if [[ -e "$file" ]]; then echo "  kept      $1"; return; fi
  (umask 077; printf '%s' "$2" > "$file")
  echo "  created   $1"
}

read_secret() { cat "$dir/$1"; }

init() {
  (umask 077; mkdir -p "$dir")
  put postgres_password "$(random)"
  put rabbitmq_password "$(random)"
  put redis_password "$(random)"
  put app_role_password "$(random)"
  put keycloak_admin_password "$(random)"
  put grafana_admin_password "$(random)"
  put DeviceTokens__SigningKey "$(random)"
  put Customers__FingerprintKey "$(random)"
  put Admin__ClientSecret "$(random)"
  put Keycloak__DirectoryClientSecret "$(random)"

  # Connection strings, built from the passwords above. No GSS/Kerberos to the database:
  # it is on the private network, and the runtime image has no Kerberos library to try.
  put ConnectionStrings__Postgres "Host=postgres;Port=5432;Database=retailflow;Username=retailflow;Password=$(read_secret postgres_password);GSS Encryption Mode=Disable"
  put ConnectionStrings__PostgresApp "Host=postgres;Port=5432;Database=retailflow;Username=retailflow_app;Password=$(read_secret app_role_password);GSS Encryption Mode=Disable"
  put ConnectionStrings__PostgresRead "Host=postgres-replica;Port=5432;Database=retailflow;Username=retailflow_app;Password=$(read_secret app_role_password);GSS Encryption Mode=Disable"
  put RabbitMq__Uri "amqp://retailflow:$(read_secret rabbitmq_password)@rabbitmq:5672"
  put Redis__ConnectionString "redis:6379,password=$(read_secret redis_password)"
  check
}

check() {
  echo "Secrets in $dir:"
  local missing=0
  for name in postgres_password rabbitmq_password redis_password app_role_password keycloak_admin_password \
              grafana_admin_password DeviceTokens__SigningKey Customers__FingerprintKey Admin__ClientSecret \
              Keycloak__DirectoryClientSecret ConnectionStrings__Postgres ConnectionStrings__PostgresApp ConnectionStrings__PostgresRead \
              RabbitMq__Uri Redis__ConnectionString; do
    if [[ -s "$dir/$name" ]]; then echo "  ok        $name"; else echo "  MISSING   $name"; missing=1; fi
  done
  echo "Provided by a person, when used (see compose.erp.example.yaml): Erp__Clients__0__Password"
  return $missing
}

case "${1:-check}" in
  init) init ;;
  check) check ;;
  *) echo "usage: $0 init|check" >&2; exit 2 ;;
esac
