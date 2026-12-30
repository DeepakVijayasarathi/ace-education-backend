#!/usr/bin/env bash
# Daily PostgreSQL backup for the docker compose stack (docs/DEPLOY-ACE.md).
# Writes /var/backups/postgres/<db>_yyyyMMdd_HHmmss.dump, the names DatabaseBackupService lists as "nightly".
# Restore: docker compose -f docker-compose.prod.yml exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d ace --clean --if-exists' < FILE.dump
set -euo pipefail
umask 077

APP_DIR="${APP_DIR:-$(cd "$(dirname "$0")/.." && pwd)}"
BACKUP_DIR="${BACKUP_DIR:-/var/backups/postgres}"
DB_NAME="${DB_NAME:-ace}"
KEEP_DAYS="${KEEP_DAYS:-14}"
COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"

mkdir -p "$BACKUP_DIR"
target="$BACKUP_DIR/${DB_NAME}_$(date -u +%Y%m%d_%H%M%S).dump"
trap 'rm -f "$target.part"' EXIT

cd "$APP_DIR"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  sh -c 'pg_dump -Fc -U "$POSTGRES_USER" -d "$1"' sh "$DB_NAME" > "$target.part"
[ -s "$target.part" ] || { echo "Backup is empty" >&2; exit 1; }
mv "$target.part" "$target"

# Only this script's own files are rotated; hand-made dumps are left alone.
find "$BACKUP_DIR" -maxdepth 1 -type f -name "${DB_NAME}_????????_??????.dump" -mtime +"$KEEP_DAYS" -delete
echo "Saved $target"
