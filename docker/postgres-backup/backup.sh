#!/bin/sh
# Development safety net for the Postgres volume (see docker-compose.yml, postgres-backup).
#
# Docker Desktop can lose its whole disk - every named volume with it. That happened once
# and took the device registry along: the Edge, still enrolled locally, was a stranger to
# the cloud. The dumps below live on the host (./.backups/postgres), outside Docker's disk.
#
#   on start  : if the database has no tables at all and a dump exists, restore the newest
#   every N s : pg_dump -Fc; keep the last BACKUP_KEEP dumps and one per day for BACKUP_DAYS
#
# Restore by hand, into an empty database: docker compose exec postgres-backup sh /backup.sh restore <file under ./.backups/postgres>
set -eu

DIR=/backups
DAILY="$DIR/daily"
INTERVAL="${BACKUP_INTERVAL_SECONDS:-600}"
KEEP="${BACKUP_KEEP:-24}"
DAYS="${BACKUP_DAYS:-14}"
mkdir -p "$DAILY"

log() { echo "[postgres-backup] $(date -u +%Y-%m-%dT%H:%M:%SZ) $*"; }

restore() {
    log "restoring $1"
    pg_restore --no-owner --exit-on-error -d "$PGDATABASE" "$1"
    log "restored $1"
}

if [ "${1:-}" = "restore" ]; then
    restore "$DIR/$2"
    exit 0
fi

# Healthy in compose is not always ready from here: the name may not resolve yet, or the
# server may still be starting. Asking too early used to kill the script under set -e.
until pg_isready -q; do sleep 2; done

tables=$(psql -tAc "select count(*) from information_schema.tables where table_schema not in ('pg_catalog', 'information_schema')")
newest=$(ls -1 "$DIR"/retailflow-*.dump 2>/dev/null | sort | tail -n 1 || true)
if [ "$tables" = "0" ] && [ -n "$newest" ]; then
    log "the database is empty (Docker lost its volume?) and a dump exists"
    restore "$newest"
elif [ "$tables" = "0" ]; then
    log "the database is empty and there is no dump yet: nothing to restore"
fi

while true; do
    stamp=$(date -u +%Y%m%dT%H%M%SZ)
    if pg_dump -Fc -f "$DIR/.partial.dump" "$PGDATABASE"; then
        mv "$DIR/.partial.dump" "$DIR/retailflow-$stamp.dump"
        day="$DAILY/retailflow-$(date -u +%Y%m%d).dump"
        [ -f "$day" ] || cp "$DIR/retailflow-$stamp.dump" "$day"
        ls -1 "$DIR"/retailflow-*.dump | sort -r | tail -n +"$((KEEP + 1))" | xargs -r rm -f
        ls -1 "$DAILY"/retailflow-*.dump | sort -r | tail -n +"$((DAYS + 1))" | xargs -r rm -f
        log "dumped retailflow-$stamp.dump"
    else
        log "pg_dump failed; retrying in ${INTERVAL}s"
    fi
    sleep "$INTERVAL"
done
