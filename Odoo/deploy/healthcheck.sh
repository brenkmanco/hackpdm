#!/usr/bin/env bash
# HackPDM production health, TLS, edge-hardening, and disk-space monitor.
# Usage: HACKPDM_HOST=pdm.example.com DATA_DIR=/var/lib/odoo ./healthcheck.sh
set -euo pipefail

HOST="${HACKPDM_HOST:?Set HACKPDM_HOST (e.g. pdm.example.com)}"
DATA_DIR="${DATA_DIR:-/var/lib/odoo}"
CERT_MIN_DAYS="${CERT_MIN_DAYS:-14}"
DISK_WARN_PCT="${DISK_WARN_PCT:-75}"
DISK_CRIT_PCT="${DISK_CRIT_PCT:-85}"
STATUS=0

ok() {
    echo "[OK] $*"
}

warn() {
    echo "[WARN] $*" >&2
    if (( STATUS < 1 )); then
        STATUS=1
    fi
}

crit() {
    echo "[CRIT] $*" >&2
    STATUS=2
}

http_code() {
    curl -s -o /dev/null -w '%{http_code}' --max-time 10 "$1" || echo "000"
}

HEALTH="$(curl -fsS --max-time 10 "https://${HOST}/web/health" || true)"
if [[ "$HEALTH" == *"pass"* ]]; then
    ok "https://${HOST}/web/health -> ${HEALTH}"
else
    crit "https://${HOST}/web/health failed (got: ${HEALTH:-empty})"
fi

HTTP_CODE="$(http_code "http://${HOST}/web/health")"
if [[ "$HTTP_CODE" == "301" || "$HTTP_CODE" == "308" ]]; then
    ok "http://${HOST} redirects to HTTPS (${HTTP_CODE})"
else
    warn "http://${HOST} returned ${HTTP_CODE} (expected 301/308 redirect)"
fi

DB_CODE="$(http_code "https://${HOST}/web/database/manager")"
if [[ "$DB_CODE" == "403" || "$DB_CODE" == "404" ]]; then
    ok "/web/database/manager blocked (${DB_CODE})"
else
    crit "/web/database/manager returned ${DB_CODE} (expected 403 or 404)"
fi

if command -v openssl >/dev/null 2>&1; then
    END_DATE="$(echo | openssl s_client -servername "$HOST" -connect "${HOST}:443" 2>/dev/null \
        | openssl x509 -noout -enddate 2>/dev/null | cut -d= -f2 || true)"
    if [[ -n "$END_DATE" ]]; then
        DAYS_LEFT="$(( ($(date -d "$END_DATE" +%s) - $(date +%s)) / 86400 ))"
        if (( DAYS_LEFT < CERT_MIN_DAYS )); then
            crit "TLS certificate for ${HOST} expires in ${DAYS_LEFT} days (${END_DATE})"
        else
            ok "TLS certificate valid for ${DAYS_LEFT} days (expires ${END_DATE})"
        fi
    fi
fi

if [[ -d "$DATA_DIR" ]]; then
    PCT="$(df -P "$DATA_DIR" | awk 'NR==2 {gsub(/%/,"",$5); print $5}')"
    if (( PCT >= DISK_CRIT_PCT )); then
        crit "Disk usage on ${DATA_DIR} is ${PCT}% (>= ${DISK_CRIT_PCT}%)"
    elif (( PCT >= DISK_WARN_PCT )); then
        warn "Disk usage on ${DATA_DIR} is ${PCT}% (>= ${DISK_WARN_PCT}%)"
    else
        ok "Disk usage on ${DATA_DIR} is ${PCT}%"
    fi
fi

exit "$STATUS"
