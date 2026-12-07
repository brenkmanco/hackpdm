# HackPDM Production Server Deployment & Operations

This directory provides production deployment, reverse-proxy TLS, backup/DR, log rotation, health monitoring, and client-release rollout assets for the HackPDM **Odoo 16.0 + PostgreSQL 15** backend.

## Architecture Requirements

- **TLS is mandatory:** [`Src/HackPDM.Core/Odoo/OdooEndpoint.cs`](../../Src/HackPDM.Core/Odoo/OdooEndpoint.cs) blocks plain HTTP to any non-loopback host unless explicitly disabled (`OdooUseHttps = false`). Always terminate TLS 1.2+/1.3 at **Caddy** (`caddy/Caddyfile`) or **nginx** (`nginx/hackpdm.conf`) in front of Odoo (`8069` HTTP / `8072` gevent).
- **Production addon isolation:** Mount/install **only** `Odoo/addons/hackpdm` with `--without-demo=all`. Never mount or install `Odoo/addons/hackpdm_test` in production.
- **Database + Filestore consistency:** PDM metadata lives in PostgreSQL while CAD binaries, preview images, and upload spools live in `data_dir/filestore/<db>`. Always back up and restore both atomically using `backup.sh` / `restore.sh`.
- **Upload / body size limits:** Odoo's HTTP layer enforces a ~128 MB default request cap (`Odoo/config/odoo.conf.example`); the HackPDM server caps individual upload/download chunks at `8 MiB`, and the desktop client defaults to `4 MiB` chunks. Reverse proxies set `160 MB` (`Caddyfile`) / `160m` (`nginx/hackpdm.conf`) with `1200s` timeouts so reverse-proxy limits align with Odoo's 128 MiB cap and `limit_time_real = 1200`.

---

## Option A: Production Docker Compose (`docker-compose.prod.yml`)

`docker-compose.prod.yml` builds the Odoo image from `../ci/Dockerfile` (`hackpdm-odoo-prod:16.0`) and runs three services on an internal bridge network (`internal`):
- `postgres` (`postgres:15-alpine`, container `hackpdm-prod-pg`, SCRAM-SHA-256 auth, tuned via `PG_*` env vars, healthchecked with `pg_isready`)
- `odoo` (container `hackpdm-prod-odoo`, generates `/var/lib/odoo/.odoo-prod.conf` at startup from `ODOO_ADMIN_PASSWD`, mounts `../addons/hackpdm` read-only at `/mnt/extra-addons/hackpdm` and persistent `odoo_data` volume at `/var/lib/odoo`; does **not** publish `8069`/`8072` to the host)
- `caddy` (`caddy:2-alpine`, container `hackpdm-prod-caddy`, publishes `80` and `443`, auto-provisions ACME TLS via `caddy/Caddyfile` and proxies to `odoo:8069` / `odoo:8072`)

### Quick Start
```bash
cd Odoo/deploy
cp .env.example .env
chmod 600 .env
# Edit .env: set HACKPDM_DOMAIN, ODOO_DB, POSTGRES_PASSWORD, and ODOO_ADMIN_PASSWD

# Load .env into your current shell so $ODOO_DB expands in step 1
set -a; source .env; set +a

# 1. Start PostgreSQL, build Odoo, and initialize the database with hackpdm
docker compose -f docker-compose.prod.yml up -d postgres
docker compose -f docker-compose.prod.yml build odoo
docker compose -f docker-compose.prod.yml run --rm odoo \
  odoo --database="$ODOO_DB" -i hackpdm --without-demo=all --stop-after-init

# 2. Start Odoo + Caddy TLS reverse proxy
docker compose -f docker-compose.prod.yml up -d
```

### Environment Variables (`.env.example`)

| Variable | Default / Example | Used By |
|---|---|---|
| `HACKPDM_DOMAIN` | `pdm.example.com` | `caddy` (`Caddyfile` site address & ACME TLS) |
| `ODOO_DB` | `hackpdm_prod` | `postgres` (`POSTGRES_DB`), `odoo` (`--database` / `--db-filter`) |
| `POSTGRES_USER` | `odoo` | `postgres` (`POSTGRES_USER`), `odoo` (`USER`) |
| `POSTGRES_PASSWORD` | `CHANGE_ME_...` | `postgres` (`POSTGRES_PASSWORD`), `odoo` (`PASSWORD`) |
| `ODOO_ADMIN_PASSWD` | `CHANGE_ME_...` | `odoo` (written to `/var/lib/odoo/.odoo-prod.conf` as `admin_passwd`) |
| `ODOO_WORKERS` | `5` | `odoo` (`--workers=${ODOO_WORKERS:-5}`) |
| `PG_SHARED_BUFFERS` | `512MB` | `postgres` `-c shared_buffers=...` |
| `PG_EFFECTIVE_CACHE_SIZE` | `1536MB` | `postgres` `-c effective_cache_size=...` |
| `PG_WORK_MEM` | `16MB` | `postgres` `-c work_mem=...` |
| `PG_MAX_CONNECTIONS` | `200` | `postgres` `-c max_connections=...` |

---

## Option B: Bare-Metal Ubuntu/Debian (`Odoo/setup.sh` + nginx)

```bash
cd Odoo
ODOO_DB=hackpdm_prod ./setup.sh
sudo cp deploy/nginx/hackpdm.conf /etc/nginx/sites-available/hackpdm.conf
# Edit server_name, ssl_certificate, and ssl_certificate_key paths
sudo ln -sf /etc/nginx/sites-available/hackpdm.conf /etc/nginx/sites-enabled/hackpdm.conf
sudo nginx -t && sudo systemctl reload nginx

# Optional: install logrotate policy for /var/log/odoo/odoo.log
sudo cp deploy/logrotate-odoo /etc/logrotate.d/odoo
```

Reference bare-metal Odoo configuration: [`Odoo/config/odoo.conf.example`](../config/odoo.conf.example) (`http_interface = 127.0.0.1`, `proxy_mode = True`, `list_db = False`, `without_demo = all`, `workers = 5`, `max_cron_threads = 1`, `gevent_port = 8072`, `limit_time_real = 1200`, `addons_path` pointing only to production `hackpdm`, NOT `hackpdm_test`).

---

## Reverse Proxy Details (Caddy vs. nginx)

| Feature | Caddy (`caddy/Caddyfile`) | nginx (`nginx/hackpdm.conf`) |
|---|---|---|
| Upstream HTTP / Gevent | `odoo:8069` / `odoo:8072` (Docker) | `127.0.0.1:8069` (`keepalive 32`) / `127.0.0.1:8072` (`keepalive 8`) |
| Max request body size | `160MB` | `160m` (`proxy_request_buffering on`) |
| Proxy read/write timeouts | `1200s` (`dial_timeout 60s`) | `1200s` (`proxy_connect_timeout 60s`) |
| Blocked endpoints | `/web/database`, `/web/database/*` -> `403` | `~* ^/web/database` -> `403` |
| TLS policy | Automatic ACME (`TLS 1.2+` / `1.3`) + HSTS | Explicit `TLSv1.2 TLSv1.3` + `ssl_session_tickets off` + HSTS |
| Rate limiting | *(rely on edge/firewall if needed)* | `hackpdm_login` (`5r/m`, burst 5) on `/web/login` & `/web/session/authenticate`; `hackpdm_rpc` (`30r/s`, burst 300) on `/jsonrpc` |

---

## Backups, Restore Drill & Monitoring

### Consistent Backup (`backup.sh`)
Backs up both PostgreSQL (`pg_dump -Fc --no-owner`) and `<DATA_DIR>/filestore/<ODOO_DB>` (`tar -czf`), writes `SHA256SUMS` (`chmod 600`), and prunes backups older than `RETENTION_DAYS` (default `30`). Note: `DOCKER_PG` and `DOCKER_ODOO` default to empty strings (bare-metal mode), so set them explicitly when using `docker-compose.prod.yml`:

- **Docker Compose mode:**
  ```bash
  cd Odoo/deploy
  DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo \
    ODOO_DB=hackpdm_prod BACKUP_ROOT=/var/backups/hackpdm ./backup.sh
  ```
- **Bare-metal mode:**
  ```bash
  ODOO_DB=hackpdm_prod DATA_DIR=/var/lib/odoo BACKUP_ROOT=/var/backups/hackpdm ./backup.sh
  ```

Relevant env vars: `ODOO_DB` (required), `PG_USER` (`odoo`), `DATA_DIR` (`/var/lib/odoo`), `BACKUP_ROOT` (`/var/backups/hackpdm`), `RETENTION_DAYS` (`30`), `DOCKER_PG` (`""`), `DOCKER_ODOO` (`""`).

### Disaster Recovery Restore (`restore.sh`)
Verifies `SHA256SUMS`, creates `target_db`, restores `database.dump` (`pg_restore --no-owner --role="$PG_USER"`), and extracts `filestore.tar.gz` into `<DATA_DIR>/filestore/<target_db>`:

```bash
# Usage (bare-metal): ./restore.sh <backup_dir> <target_db>
./restore.sh /var/backups/hackpdm/hackpdm_prod-20261118T000000Z hackpdm_restore

# Usage (Docker Compose):
DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo \
  ./restore.sh /var/backups/hackpdm/hackpdm_prod-20261118T000000Z hackpdm_restore
```
> After starting Odoo with `--database=<target_db>`, verify HackPDM `Get Latest` downloads files with matching SHA-1 checksums.

### Health & TLS Monitoring (`healthcheck.sh`)
Checks HTTPS `/web/health` (`pass`), HTTP -> HTTPS redirect (`301`/`308`), `/web/database/manager` blocking (`403`/`404`), TLS certificate remaining validity, and `DATA_DIR` disk utilization:

```bash
HACKPDM_HOST=pdm.example.com DATA_DIR=/var/lib/odoo ./healthcheck.sh
```
Env vars: `HACKPDM_HOST` (required), `DATA_DIR` (`/var/lib/odoo`), `CERT_MIN_DAYS` (`14`), `DISK_WARN_PCT` (`75`), `DISK_CRIT_PCT` (`85`). Exit codes: `0` healthy, `1` warning, `2` critical.

### Log Rotation (`logrotate-odoo`)
Rotates `/var/log/odoo/odoo.log` (`daily`, `rotate 30`, `compress`, `delaycompress`, `missingok`, `notifempty`, `copytruncate`, `create 0640 odoo odoo`).

---

## Publishing Client Updates (`publish_client_release.py`)

Updates `hp.settings` (`client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`) on the running Odoo server over XML-RPC (`/xmlrpc/2/common` and `/xmlrpc/2/object`):

```bash
ODOO_URL=https://pdm.example.com ODOO_DB=hackpdm_prod ODOO_USER=admin ODOO_PASSWORD=... \
  ./publish_client_release.py ">=1.2.0, <2.0.0" \
    https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-1.2.0-win-x64-setup.exe \
    <64-char-sha256> --latest-version 1.2.0
```

Also invoked automatically by `.github/workflows/rollout-update.yml` (and the `rollout-odoo` job of `.github/workflows/windows-release.yml`).
