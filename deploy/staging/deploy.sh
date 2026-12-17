#!/usr/bin/env bash
# Deploys one image tag to staging (ADR-0039). What the CD runs, and what a person runs to
# roll back by hand: deploy/staging/deploy.sh <previous-tag>. Afterwards, ./dc is docker
# compose on the deployed version: ./dc ps, ./dc logs -f api.
#
#   1. infrastructure up and healthy
#   2. a dump of the database, then the migrations, once (`api --migrate`)
#   3. the hosts on the new tag, waiting for their health checks
#   4. if they do not come up healthy: the hosts go back to the previous tag
#
# Migrations are expand-only (ADR-0039): the previous version still runs on the migrated
# schema, which is what makes step 4 safe. The dump is for when that rule was broken.
set -euo pipefail
cd "$(dirname "$0")"

tag="${1:?usage: deploy.sh <image-tag>}"
[[ -f .env ]] || { echo ".env missing: copy .env.example and fill it in" >&2; exit 2; }
set -a; . ./.env; set +a

./secrets.sh check > /dev/null || { ./secrets.sh check; echo "run: deploy/staging/secrets.sh init" >&2; exit 2; }

files=(-f compose.yaml)
[[ -f compose.erp.yaml ]] && files+=(-f compose.erp.yaml)   # the ERP client, when there is one
compose() { docker compose "${files[@]}" --env-file .env "$@"; }
infra=(postgres rabbitmq redis keycloak object-storage seq otel-collector prometheus grafana)
hosts=(gateway api fiscal erp-connector admin workers outbox-relay)
previous="$(sed -n "s/^TAG=//p" .deployed.env 2>/dev/null || true)"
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
compose exec -T postgres pg_dump -U retailflow -d retailflow -Fc > "$dump"
ls -1t "$BACKUP_DIR"/retailflow-*.dump | tail -n +11 | xargs -r rm -f   # keep the last ten
echo "    $dump"

echo "==> migrations"
compose --profile migrate run --rm migrate

echo "==> hosts on $tag"
if compose up -d --wait --wait-timeout "$timeout" "${hosts[@]}"; then
  echo "TAG=$tag" > .deployed.env   # what ./dc and the next deploy read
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
