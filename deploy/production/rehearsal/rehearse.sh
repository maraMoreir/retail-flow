#!/usr/bin/env bash
# Rehearses production on this machine, before there is a VM (docs/DEPLOY-PRODUCTION.md):
# the production compose file, secrets.sh and deploy.sh as they are, with Neon, R2 and
# Let's Encrypt replaced by local stand-ins (compose.rehearsal.yaml).
#
#   deploy/production/rehearsal/rehearse.sh up [tag]   build the images (unless SKIP_BUILD=1),
#                                                     deploy them, check the public doors
#   deploy/production/rehearsal/rehearse.sh check     only the checks
#   deploy/production/rehearsal/rehearse.sh dc ...    docker compose on the rehearsal
#   deploy/production/rehearsal/rehearse.sh down      stop it (volumes are kept)
#
# Everything it makes - CA, certificates, secrets, env file - stays in rehearsal/.state,
# which git ignores. Ports 80 and 443 of this machine are used, like on the VM.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
prod="$(dirname "$here")"
state="$here/.state"
# Docker Desktop on Windows wants C:/... in bind mounts; elsewhere pwd is already right.
native() { (cd "$1" && pwd -W 2>/dev/null || pwd); }

export COMPOSE_PROJECT_NAME=retailflow-rehearsal
export ENV_FILE="$state/rehearsal.env"
export DEPLOYED_ENV="$state/deployed.env"
export COMPOSE_EXTRA="$here/compose.rehearsal.yaml"
export EXTRA_INFRA="neon neon-pooler s3 s3-buckets"
export DUMP_NETWORK="${COMPOSE_PROJECT_NAME}_default"
export NEON_PGSSLMODE=disable NEON_PGSSLROOTCERT=""

gateway_host=api.retailflow.test
admin_host=admin.retailflow.test
auth_host=auth.retailflow.test

random() { head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n'; }

prepare() {
  mkdir -p "$state/secrets" "$state/ca" "$state/certs" "$state/backups"
  chmod 700 "$state/secrets"

  # The env file: production's example with the stand-ins' names.
  sed -e "s|^REGISTRY=.*|REGISTRY=retailflow|" \
      -e "s|^SECRETS_DIR=.*|SECRETS_DIR=$(native "$state/secrets")|" \
      -e "s|^BACKUP_DIR=.*|BACKUP_DIR=$state/backups|" \
      -e "s|^GATEWAY_HOST=.*|GATEWAY_HOST=$gateway_host|" \
      -e "s|^ADMIN_HOST=.*|ADMIN_HOST=$admin_host|" \
      -e "s|^AUTH_HOST=.*|AUTH_HOST=$auth_host|" \
      -e "s|^ACME_EMAIL=.*|ACME_EMAIL=rehearsal@retailflow.test|" \
      -e "s|^NEON_HOST=.*|NEON_HOST=neon|" \
      -e "s|^NEON_POOLER_HOST=.*|NEON_POOLER_HOST=neon-pooler|" \
      -e "s|^NEON_READ_POOLER_HOST=.*|NEON_READ_POOLER_HOST=neon-pooler|" \
      -e "s|^R2_ENDPOINT=.*|R2_ENDPOINT=http://s3:8333|" \
      "$prod/.env.example" > "$ENV_FILE"
  { echo "REHEARSAL_STATE=$(native "$state")"; echo "NEON_SSL_MODE=Disable"; } >> "$ENV_FILE"

  # A CA and one certificate for the three names. The hosts trust the CA (SSL_CERT_DIR).
  if [[ ! -s "$state/certs/site.pem" ]]; then
    echo "==> certificates for $gateway_host, $admin_host, $auth_host"
    MSYS_NO_PATHCONV=1 docker run --rm -v "$(native "$state"):/out" alpine:3.20 sh -c "
      apk add -q openssl >/dev/null && cd /out &&
      openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj '/CN=RetailFlow rehearsal CA' \
        -keyout ca/ca.key -out ca/rehearsal-ca.crt 2>/dev/null &&
      openssl req -newkey rsa:2048 -nodes -subj '/CN=$gateway_host' -keyout certs/site.key -out certs/site.csr 2>/dev/null &&
      printf 'subjectAltName=DNS:$gateway_host,DNS:$admin_host,DNS:$auth_host\nextendedKeyUsage=serverAuth\n' > certs/ext &&
      openssl x509 -req -in certs/site.csr -CA ca/rehearsal-ca.crt -CAkey ca/ca.key -CAcreateserial \
        -days 30 -extfile certs/ext -out certs/site.pem 2>/dev/null &&
      mv ca/ca.key certs/ca.key && chmod 644 certs/site.key"
  fi

  # What a person writes in production comes from the providers; here they are made up.
  local name
  for name in postgres_superuser_password neon_owner_password keycloak_db_password r2_access_key r2_secret_key; do
    [[ -s "$state/secrets/$name" ]] || (umask 077; random > "$state/secrets/$name")
  done
  "$prod/secrets.sh" init > /dev/null
  "$prod/secrets.sh" check > /dev/null
}

check() {
  local ca="$state/ca/rehearsal-ca.crt" fail=0
  probe() { # probe <what> <url> <expected status>
    local code
    code="$(curl -s --ssl-no-revoke --max-time 30 -o /dev/null -w '%{http_code}' --cacert "$ca" \
      --resolve "$gateway_host:443:127.0.0.1" --resolve "$admin_host:443:127.0.0.1" \
      --resolve "$auth_host:443:127.0.0.1" "$2" || true)"
    if [[ "$code" == "$3" ]]; then echo "  ok    $1 ($code)"; else echo "  FAIL  $1: $code, expected $3"; fail=1; fi
  }
  echo "==> the public doors, over HTTPS with the rehearsal CA"
  probe "Gateway alive"                     "https://$gateway_host/health/live" 200
  probe "Gateway asks for a token"          "https://$gateway_host/api/v1/stores" 401
  probe "Admin sends to the login"          "https://$admin_host/" 302
  probe "Keycloak realm discovery"          "https://$auth_host/realms/retailflow/.well-known/openid-configuration" 200
  probe "Keycloak admin console is closed"  "https://$auth_host/admin/" 404
  return $fail
}

case "${1:-}" in
  up)
    tag="${2:-$(git -C "$prod" rev-parse --short=7 HEAD)}"
    prepare
    [[ "${SKIP_BUILD:-0}" == 1 ]] || "$prod/../build-images.sh" "$tag" retailflow
    "$prod/deploy.sh" "$tag"
    check
    ;;
  check) check ;;
  dc) shift; prepare > /dev/null; exec "$prod/dc" "$@" ;;
  down) prepare > /dev/null; "$prod/dc" down ;;
  *) sed -n '2,13p' "$0"; exit 2 ;;
esac
