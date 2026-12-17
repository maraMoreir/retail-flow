#!/usr/bin/env bash
# Deploys one image tag to production (ADR-0040) - the staging procedure (ADR-0039) with the
# database on Neon. What the CD runs, and what a person runs to roll back by hand:
# deploy/production/deploy.sh <previous-tag>. Afterwards, ./dc is docker compose on the
# deployed version: ./dc ps, ./dc logs -f api.
#
#   1. infrastructure up and healthy (Caddy, broker, cache, Keycloak, observability)
#   2. a dump of the database, then the migrations, once (`api --migrate`)
#   3. the hosts on the new tag, waiting for their health checks
#   4. if they do not come up healthy: the hosts go back to the previous tag
#
# Neon's point-in-time restore is the backup; the dump is for when the expand-only rule was
# broken and a person wants the schema as it was, without restoring the whole branch.
set -euo pipefail
cd "$(dirname "$0")"

tag="${1:?usage: deploy.sh <image-tag>}"
# ENV_FILE, COMPOSE_EXTRA, EXTRA_INFRA, DEPLOYED_ENV, DUMP_NETWORK, NEON_PGSSLMODE and
# NEON_PGSSLROOTCERT exist for the
# local rehearsal (deploy/production/rehearsal); production leaves them unset.
env_file="${ENV_FILE:-.env}"
[[ -f $env_file ]] || { echo "$env_file missing: copy .env.example and fill it in" >&2; exit 2; }
set -a; . "$env_file"; set +a
deployed="${DEPLOYED_ENV:-.deployed.env}"

./secrets.sh check > /dev/null || { ./secrets.sh check; echo "run: deploy/production/secrets.sh init" >&2; exit 2; }

files=(-f compose.yaml)
[[ -f compose.erp.yaml ]] && files+=(-f compose.erp.yaml)   # the ERP client, when there is one
for extra in ${COMPOSE_EXTRA:-}; do files+=(-f "$extra"); done
compose() { docker compose "${files[@]}" --env-file "$env_file" "$@"; }
infra=(caddy rabbitmq redis keycloak otel-collector loki tempo prometheus grafana ${EXTRA_INFRA:-})
hosts=(gateway api fiscal erp-connector admin workers outbox-relay)
previous="$(sed -n "s/^TAG=//p" "$deployed" 2>/dev/null || true)"
timeout="${DEPLOY_WAIT_SECONDS:-300}"

echo "==> deploying $tag (running now: ${previous:-nothing})"
export TAG="$tag"

if [[ "${REGISTRY:-retailflow}" != retailflow ]]; then
  compose pull --quiet "${hosts[@]}"
  compose --profile migrate pull --quiet migrate
fi

echo "==> infrastructure"
compose up -d --wait --wait-timeout "$timeout" "${infra[@]}"

echo "==> database dump before migrating"
mkdir -p "${BACKUP_DIR:?}"
dump="$BACKUP_DIR/retailflow-$(date -u +%Y%m%dT%H%M%SZ)-before-$tag.dump"
# pg_dump in a throwaway container, on the direct endpoint; the password is read from its
# secret file inside the container, never put on a command line.
docker run --rm --network "${DUMP_NETWORK:-bridge}" \
  --mount "type=bind,src=$SECRETS_DIR/neon_owner_password,dst=/run/secrets/pw,readonly" \
  -e PGHOST="$NEON_HOST" -e PGUSER="$NEON_OWNER" -e PGDATABASE="${NEON_DATABASE:-retailflow}" -e PGSSLMODE="${NEON_PGSSLMODE:-verify-full}" -e PGSSLROOTCERT="${NEON_PGSSLROOTCERT-system}" \
  "${PG_CLIENT_IMAGE:-postgres:17-alpine}" sh -c 'PGPASSWORD="$(cat /run/secrets/pw)" exec pg_dump -Fc' > "$dump"
ls -1t "$BACKUP_DIR"/retailflow-*.dump | tail -n +11 | xargs -r rm -f   # keep the last ten
echo "    $dump"

echo "==> migrations"
compose --profile migrate run --rm migrate

echo "==> hosts on $tag"
if compose up -d --wait --wait-timeout "$timeout" "${hosts[@]}"; then
  echo "TAG=$tag" > "$deployed"   # what ./dc and the next deploy read
  echo "==> $tag is live"
  exit 0
fi

echo "!!> $tag did not come up healthy" >&2
compose ps "${hosts[@]}" >&2 || true
for h in "${hosts[@]}"; do compose logs --tail 30 "$h" >&2 || true; done
if [[ -z "$previous" ]]; then
  echo "!!> nothing to roll back to (first deploy)" >&2
  exit 1
fi

echo "==> rolling back to $previous" >&2
export TAG="$previous"
compose up -d --wait --wait-timeout "$timeout" "${hosts[@]}"
echo "!!> rolled back to $previous; $tag is not deployed" >&2
exit 1
