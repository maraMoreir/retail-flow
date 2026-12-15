#!/bin/sh
# Read replica of the primary by streaming replication (ADR-0010). On an empty data
# directory it clones the primary with pg_basebackup (-R writes the standby settings),
# then runs as a hot standby: read-only, a moment behind, the same roles and policies.
# Rebuild it from scratch by removing its volume - it holds nothing of its own.
set -eu

if [ -f /run/secrets/postgres_password ]; then
  PGPASSWORD="$(cat /run/secrets/postgres_password)"
  export PGPASSWORD
fi

if [ ! -s "$PGDATA/PG_VERSION" ]; then
  mkdir -p "$PGDATA"
  chown postgres:postgres "$PGDATA"
  chmod 700 "$PGDATA"
  until su-exec postgres pg_basebackup -h "$PRIMARY_HOST" -U "$PGUSER" -D "$PGDATA" -R -X stream; do
    echo "replica: waiting for the primary at $PRIMARY_HOST"
    rm -rf "${PGDATA:?}"/*
    sleep 3
  done
fi

exec su-exec postgres postgres -c hot_standby=on
