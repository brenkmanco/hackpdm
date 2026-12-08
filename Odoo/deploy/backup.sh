#!/usr/bin/env bash
# Consistent HackPDM backup: PostgreSQL (pg_dump -Fc) + Odoo filestore + SHA256SUMS + retention pruning.
# Bare-metal: ODOO_DB=hackpdm_prod DATA_DIR=/var/lib/odoo BACKUP_ROOT=/var/backups/hackpdm ./backup.sh
# Docker:     DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo ODOO_DB=hackpdm_prod ./backup.sh
set -euo pipefail

ODOO_DB="${ODOO_DB:?Set ODOO_DB to the target Odoo database name}"
PG_USER="${PG_USER:-odoo}"
DATA_DIR="${DATA_DIR:-/var/lib/odoo}"
BACKUP_ROOT="${BACKUP_ROOT:-/var/backups/hackpdm}"
RETENTION_DAYS="${RETENTION_DAYS:-30}"
DOCKER_PG="${DOCKER_PG:-}"
DOCKER_ODOO="${DOCKER_ODOO:-}"

run_in() {
    local ctr="$1"; shift
    if [[ -n "$ctr" ]]; then docker exec "$ctr" "$@"; else "$@"; fi
}

DEST="${BACKUP_ROOT}/${ODOO_DB}-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "$DEST"
chmod 700 "$DEST"
echo "[backup] Starting consistent backup for '${ODOO_DB}' -> ${DEST}"

run_in "$DOCKER_PG" pg_dump -U "$PG_USER" -Fc --no-owner "$ODOO_DB" > "${DEST}/database.dump"

if [[ -n "$DOCKER_ODOO" ]]; then
    docker exec "$DOCKER_ODOO" tar -C "${DATA_DIR}/filestore" -czf - "$ODOO_DB" > "${DEST}/filestore.tar.gz"
else
    [[ -d "${DATA_DIR}/filestore/${ODOO_DB}" ]] || { echo "[backup] ERROR: filestore directory not found: ${DATA_DIR}/filestore/${ODOO_DB}" >&2; exit 1; }
    tar -C "${DATA_DIR}/filestore" -czf "${DEST}/filestore.tar.gz" "$ODOO_DB"
fi

(cd "$DEST" && sha256sum database.dump filestore.tar.gz > SHA256SUMS)
chmod 600 "${DEST}/database.dump" "${DEST}/filestore.tar.gz" "${DEST}/SHA256SUMS"

if [[ "$RETENTION_DAYS" =~ ^[0-9]+$ ]] && (( RETENTION_DAYS > 0 )); then
    find "$BACKUP_ROOT" -maxdepth 1 -mindepth 1 -type d -name "${ODOO_DB}-*" -mtime +"$RETENTION_DAYS" -exec rm -rf {} +
fi

echo "[backup] Completed successfully: ${DEST}"
cat "${DEST}/SHA256SUMS"
