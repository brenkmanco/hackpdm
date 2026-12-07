# HackPDM Administrator Runbook

Production operations, security, configuration, migration, backup/DR, and troubleshooting guide for the HackPDM Odoo 16.0 (`hackpdm` `16.0.1.2.0`) + PostgreSQL 15 backend and desktop clients.

---

## 1. Production Architecture & Network Hardening

```text
[HackPDM Desktop Clients (HTTPS / JSON-RPC)]
                 │  443/tcp (TLS 1.2 / 1.3)
                 ▼
   [Caddy or nginx Reverse Proxy]
   - Blocks /web/database and /web/database/* (403)
   - Rate-limits /web/login, /web/session/authenticate, and /jsonrpc (nginx)
   - 160 MB max body, 1200s read/write/send timeouts
   - Sets X-Forwarded-Proto https, X-Forwarded-For, X-Real-IP
                 │  127.0.0.1:8069 (HTTP) / 127.0.0.1:8072 (gevent websocket)
                 ▼
        [Odoo 16.0 (hackpdm only)]
        - workers >= 5, max_cron_threads = 1
        - without_demo = all, list_db = False, dbfilter = ^<db>$
        - proxy_mode = True, http_interface = 127.0.0.1
                 │
       ┌─────────┴──────────┐
       ▼                    ▼
[PostgreSQL 15]    [Odoo Filestore]
(metadata, ACLs)   (CAD binaries, previews, hackpdm_uploads/ spools)
```

### Mandatory Production Invariants
- **TLS is required for non-loopback servers:** [`OdooEndpoint.InsecureReason`](../Src/HackPDM.Core/Odoo/OdooEndpoint.cs) refuses to send credentials over plain `http://` to any non-loopback host unless a user explicitly disables **Use HTTPS**. Always terminate TLS 1.2+/1.3 at **Caddy** ([`Odoo/deploy/caddy/Caddyfile`](../Odoo/deploy/caddy/Caddyfile)) or **nginx** ([`Odoo/deploy/nginx/hackpdm.conf`](../Odoo/deploy/nginx/hackpdm.conf)).
- **Reverse-proxy body & timeout limits:** Odoo 16 caps a single JSON-RPC request body at 128 MiB; with base64 overhead, both Caddy and nginx allow `160MB`/`160m` request bodies and `1200s` read/write/send timeouts matching `limit_time_real = 1200`. Nginx also rate-limits `/web/login` and `/web/session/authenticate` (`5r/m`, `burst=5`, `429`) and `/jsonrpc` (`30r/s`, `burst=300`, `429`).
- **Database manager & demo isolation:** Set `list_db = False`, `dbfilter = ^<db>$`, `without_demo = all`, and block `/web/database*` at the edge (`403`). Mount/install **only** `Odoo/addons/hackpdm`—never deploy `Odoo/addons/hackpdm_test`.
- **Database + Filestore consistency:** Metadata lives in PostgreSQL while binary CAD attachments, preview thumbnails, and chunked upload spools (`<data_dir>/filestore/<db>/hackpdm_uploads/`) live on disk. **Always back up and restore PostgreSQL and the filestore together.**
- **PostgreSQL least privilege:** Use a dedicated `odoo` role (`--no-superuser --no-createrole`). Once the production database is initialized, revoke database creation: `ALTER ROLE odoo NOCREATEDB;`.
- **Firewall:** Expose only `22/tcp` (SSH), `80/tcp` (ACME/HTTPS redirect), and `443/tcp` (HTTPS). Keep PostgreSQL (`5432`), Odoo (`8069`), and gevent (`8072`) bound to loopback or an internal Docker bridge network.

See [`Odoo/deploy/README.md`](../Odoo/deploy/README.md), [`Odoo/config/odoo.conf.example`](../Odoo/config/odoo.conf.example), and [`Odoo/setup.sh`](../Odoo/setup.sh) for full Docker Compose and bare-metal installation steps.

---

## 2. User Onboarding, RBAC, Record Rules & Server Guards

### Cumulative RBAC Groups (`Odoo/addons/hackpdm/security/hackpdm_groups.xml`)
Under **Settings -> Users -> HackPDM**, HackPDM defines three cumulative groups (`ir.module.category` `module_category_hackpdm`):

| Group XML ID | Display Name | Implies | Capabilities |
| :--- | :--- | :--- | :--- |
| `hackpdm.group_pdm_viewer` | **Viewer** | `base.group_user` | Read-only access to directories, entries, versions, history, properties, settings, and dependency graphs; can register own workstation (`hp.node`). Cannot check out, commit, or upload. |
| `hackpdm.group_pdm_user` | **Engineer** | `group_pdm_viewer` | Viewer + create folders (`hp.directory`), create/write entries (`hp.entry`), create/write versions (`hp.version`), stage/run commits (`hp.pdm.commit`, `hp.record.staged`), chunked uploads (`hp.upload`), check out, undo check out, logical delete/restore, and upload custom previews (for own versions or checked-out entries). |
| `hackpdm.group_pdm_admin` | **Administrator** | `group_pdm_user` | Full read/write/create/unlink across all `hp.*` models, release review approvals (`hp.release.review.reviewer_decision`), permanent deletion (`hp.entry.permanent_delete`), file-type/property/category/name-filter/settings management, and `hp.version.cleanup_filestore`. |

> [!IMPORTANT]
> - `base.group_system` (Odoo Settings Administrators) automatically implies `hackpdm.group_pdm_admin`.
> - `base.default_user` includes `hackpdm.group_pdm_user` by default so newly created internal users can check out and commit immediately. For least-privilege onboarding, demote new accounts to **Viewer** (`group_pdm_viewer`) on the user form.

### ACLs, Record Rules & ORM Guards
- **Model ACLs (`ir.model.access.csv`) & Python Guards:** Configuration/metadata models (`hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.entry.name.filter`, `hp.settings`, `hp.release`, `hp.release.version.rel`, `hp.release.review`, `hp.version.property`) are read-only for Viewers and Engineers and enforce `hp_guard.require_admin` in Python `create`/`write`/`unlink` as defense-in-depth.
- **Record Rules (`hackpdm_rules.xml`):**
  - `hp.record.staged`: Non-admins see only rows belonging to their own commits (`[('committing_id.create_uid', '=', user.id)]`, applied to `group_pdm_viewer`).
  - `hp.upload`: Non-admins see only their own uploads (`[('create_uid', '=', user.id)]`, applied to `group_pdm_user`); `hp.upload.token` is restricted to `group_pdm_admin`.
  - `hp.pdm.commit`: Non-admins see only their own commit batches (`[('create_uid', '=', user.id)]`, applied to `group_pdm_viewer`).
- **Field-Traversal, Domain & Path-Safety Guards (`hp_guard.py`, `res_users.py`):**
  - `hp.domain.guard` (inherited by `hp.*` models) and `ResUsersDomainGuard` (`res.users`) validate search domains, `order`, `read_group` arguments, `smart_read`, `fast_read`, `related_browse`, and cross-user `res.users.read()` calls, blocking traversal into sensitive auth/system fields or models.
  - `hp_guard.check_name` rejects Windows-forbidden characters (`<>:"/\|?*`, control chars), trailing dots/spaces, `.` / `..`, names > 255 characters, and Windows reserved device stems (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`).
  - Functional case-insensitive unique indexes (`hp_directory_parent_name_ci_uniq` and `hp_entry_windows_complete_name_ci_idx`) prevent case-only filename collisions on Windows clients.
  - Version immutability: Once created, `hp.version` fields (`entry_id`, `file_contents`, `attachment_id`, `node_id`, `child_ids`, `parent_ids`, `version_property_ids`, `release_id`, `node_latest_ids`) cannot be modified by non-admins.
  - Deleted-ancestor protection: `hp.entry._has_deleted_directory()` prevents checkouts, commits, restores, moves, or release approvals inside logically deleted folder chains.

### Recommended User Authentication
Have each engineer generate a per-workstation **Odoo API Key** (*Odoo Web UI -> Preferences -> Account Security -> New API Key*) instead of entering their primary Odoo password in the desktop client.

---

## 3. Managing `hp.settings`, File Types, Properties & Filters

### `hp.settings` Reference (`Odoo/addons/hackpdm/data/hp_settings_data.xml`)
All six seeded settings live inside `<data noupdate="1">` so module upgrades never overwrite administrator customizations:

| Setting (`name`) | Type | Default | Purpose |
| :--- | :--- | :--- | :--- |
| `restrict_types` | `bool` | `True` | When `True`, rejects committing files whose extension is not registered in `hp.type`. |
| `restrict_properties` | `bool` | `True` | When `True`, rejects staging/committing SolidWorks custom properties not registered in `hp.property`. |
| `client_version` | `char` | `>=1.1.0, <2.0.0` | Hard client version compatibility rule (`1.2.0`, `>=1.2.0`, `<=1.3.0`, `>=1.2.0, <2.0.0`, or `1.1.0 - 1.3.0`). Clients outside this range are denied login. |
| `client_latest_version` | `char` | *(unset)* | Recommended client version (e.g., `1.2.0`). Compatible older clients can still log in and receive a non-blocking update prompt once per session. |
| `client_download_url` | `char` | *(unset)* | `https://` URL or UNC network share (`\\server\share\...`) for the client installer. |
| `client_download_sha256` | `char` | *(unset)* | Required 64-character lowercase SHA-256 hex digest of the installer at `client_download_url`. |

### File Types, Categories, Custom Properties & Name Filters
Manage these in the Odoo Web UI as a **HackPDM Administrator** (note that the client's **Odoo File Type Manager** view is read-only):
- **Categories (`hp.category`):** Group file types and control `track_version` and `track_depends`.
- **File Types (`hp.type`):** Register allowed extensions (e.g., `sldprt`, `sldasm`, `slddrw`, `step`, `pdf`, `txt`) and map each to a category (`cat_id`).
- **Custom Properties (`hp.property`):** Register tracked SolidWorks custom property names (e.g., `PartNum`, `Description`, `Material`) with `prop_type` (`text`, `number`, `yesno`, `date`).
- **Name Filters (`hp.entry.name.filter`):** Regex patterns (`name_regex`, e.g., `^~\$` to ignore SolidWorks `~$*.SLD*` lock files) excluded from commits.

---

## 4. Publishing Releases & Rolling Out Client Updates

1. Tag and push a release (`git tag v1.2.0 && git push origin v1.2.0`)—this builds Windows, Linux, and macOS packages with `.sha256` checksums on GitHub Releases and (if `ODOO_URL`, `ODOO_DB`, `ODOO_USER`, and `ODOO_PASSWORD` secrets are set) automatically updates `hp.settings` via `rollout-odoo`.
2. For manual rollout or rollback, run **Actions -> Roll out client update to Odoo** (`.github/workflows/rollout-update.yml`) or invoke [`Odoo/deploy/publish_client_release.py`](../Odoo/deploy/publish_client_release.py):

```bash
ODOO_URL=https://pdm.example.com ODOO_DB=hackpdm_prod ODOO_USER=admin ODOO_PASSWORD=<api-key-or-pw> \
  python3 Odoo/deploy/publish_client_release.py \
  ">=1.2.0, <2.0.0" \
  "https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-1.2.0-win-x64-setup.exe" \
  "<64-char-lowercase-sha256>" \
  --latest-version "1.2.0"
```

See [Release & Update Rollout Guide](RELEASING.md) for code signing, soft vs. mandatory policies, and client auto-updater behavior.

---

## 5. Server Upgrades & Migrations

Before upgrading `Odoo/addons/hackpdm`, take a full backup (`backup.sh`) and run:

```bash
# Docker Compose
docker compose -f Odoo/deploy/docker-compose.prod.yml run --rm odoo \
  odoo -d "$ODOO_DB" -u hackpdm --without-demo=all --stop-after-init
docker compose -f Odoo/deploy/docker-compose.prod.yml up -d odoo

# Bare metal
sudo -u odoo /opt/odoo/venv/bin/python3 /opt/odoo/src/odoo-bin -c /etc/odoo/odoo.conf \
  -d hackpdm_prod -u hackpdm --without-demo=all --stop-after-init
sudo systemctl restart odoo
```

Included post-migration scripts (`Odoo/addons/hackpdm/migrations/`):
- **`16.0.1.1.0/post-migrate.py`:** Copies legacy `hp_entry` checkout columns (`checkout_user`, `checkout_date`, `checkout_node`) onto each checked-out entry's latest `hp.version` so active checkouts survive the schema shift.
- **`16.0.1.2.0/post-migrate.py`:** Grants `hackpdm.group_pdm_user` (Engineer) to all existing internal users (`share = False`) so upgrades from pre-RBAC versions do not interrupt workflows. Audit users afterward and demote read-only accounts to Viewer (`group_pdm_viewer`).

> [!NOTE]
> If Odoo logs a warning during `init()` that `hp_directory_parent_name_ci_uniq` or `hp_entry_windows_complete_name_ci_idx` was skipped due to existing case-only duplicate names in the same folder, rename the colliding records manually and restart/upgrade to create the unique index.

---

## 6. Backups, Disaster Recovery, Monitoring & Housekeeping

### Consistent Backups (`Odoo/deploy/backup.sh`)
`backup.sh` creates `<BACKUP_ROOT>/<ODOO_DB>-<UTC_TIMESTAMP>/` (`chmod 700`) containing:
- `database.dump` (`pg_dump -Fc --no-owner`)
- `filestore.tar.gz` (`<DATA_DIR>/filestore/<ODOO_DB>`)
- `SHA256SUMS` (`chmod 600`)
It also prunes backup directories older than `RETENTION_DAYS` (default `30`).

```bash
# Docker Compose
DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo ODOO_DB=hackpdm_prod \
  BACKUP_ROOT=/var/backups/hackpdm ./Odoo/deploy/backup.sh

# Bare metal
ODOO_DB=hackpdm_prod DATA_DIR=/var/lib/odoo BACKUP_ROOT=/var/backups/hackpdm \
  ./Odoo/deploy/backup.sh
```

Replicate `BACKUP_ROOT` off-host daily.

### Disaster Recovery Restore Drill (`Odoo/deploy/restore.sh`)
Regularly verify backups on an isolated staging database or host:

```bash
# Docker Compose
DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo \
  ./Odoo/deploy/restore.sh /var/backups/hackpdm/hackpdm_prod-20261118T000000Z hackpdm_restore
```

`restore.sh` verifies `SHA256SUMS`, creates `<target_db>`, restores `database.dump` with `pg_restore --no-owner`, and extracts `filestore.tar.gz` into `<DATA_DIR>/filestore/<target_db>`. Start Odoo pointing at `<target_db>` and confirm HackPDM **Get Latest** downloads files with matching SHA-1 checksums.

### Health, TLS & Disk Monitoring (`Odoo/deploy/healthcheck.sh`)
Schedule via cron or a systemd timer (exits `0` OK, `1` WARN, `2` CRIT):

```bash
HACKPDM_HOST=pdm.example.com DATA_DIR=/var/lib/odoo ./Odoo/deploy/healthcheck.sh
```

Checks:
1. `https://<host>/web/health` returns `pass`.
2. `http://<host>/web/health` redirects (`301` or `308`) to HTTPS.
3. `https://<host>/web/database/manager` returns `403` or `404`.
4. TLS certificate expiry (`CERT_MIN_DAYS=14`).
5. Data directory disk usage (`DISK_WARN_PCT=75`, `DISK_CRIT_PCT=85`).

### Log Rotation & Filestore Garbage Collection
- **Server Log Rotation:** Install [`Odoo/deploy/logrotate-odoo`](../Odoo/deploy/logrotate-odoo) to `/etc/logrotate.d/odoo` (`daily`, `rotate 30`, `compress`, `delaycompress`, `copytruncate`, `0640 odoo odoo`).
- **Scheduled Upload GC (`data/hp_upload_cron.xml`):** Requires `max_cron_threads = 1`. The daily `ir_cron_hp_upload_gc` job calls `hp.upload._gc_uploads()`, locking committed (`state = 'used'`) and > 1-day uncommitted `hp.upload` records (`FOR UPDATE SKIP LOCKED`) and removing their spool files under `<filestore>/hackpdm_uploads/` post-commit.
- **Manual Orphan Cleanup:** A HackPDM Administrator can invoke `hp.version.cleanup_filestore()` via Odoo RPC to reap orphan `ir.attachment` rows (no longer linked to any `hp.version`), stale uploads, orphan spool files older than 24 hours, and Odoo's attachment filestore (`_gc_file_store()`).

---

## 7. Client Diagnostics, Logs & Troubleshooting

### Client Log & Config Paths ([`AppDataPaths.cs`](../Src/HackPDM.Core/Configuration/AppDataPaths.cs), [`HackLogger.cs`](../Src/HackPDM.Core/Configuration/HackLogger.cs))
- **Logs Directory:** `Path.Combine(AppDataPaths.Data, "logs")`:
  - **Windows:** `%LOCALAPPDATA%\HackPDM\logs\`
  - **Linux:** `${XDG_DATA_HOME:-~/.local/share}/HackPDM/logs/`
  - **macOS:** `~/Library/Application Support/HackPDM/logs/` (or `~/.local/share/HackPDM/logs/` if `LocalApplicationData` is unset)
  - Override with `HACKPDM_DATA_DIR`; adjust verbosity with `HACKPDM_LOG_LEVEL` (`Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`).
- **Log Files & Redaction:**
  - `hackpdm-YYYYMMDD.log` (rotates at `10 MiB` to `hackpdm-YYYYMMDD.<n>.log`; retains up to 10 files).
  - `crash-YYYYMMDD-HHmmss-fff-<8hex>.log` (retains up to 10 crash dumps).
  - `LogRedactor` automatically scrubs passwords, API keys, tokens, `Basic`/`Bearer` headers, URL credentials, and base64 blobs >= 256 characters.
  - Users can click **Copy Diagnostics** or **Logs Folder** in the **Status Dialog** (or **Settings -> Status**).
- **Client Settings & Credentials:**
  - Settings file: `settings.json` in `AppDataPaths.Config` (`%APPDATA%\HackPDM` on Windows, `${XDG_CONFIG_HOME:-~/.config}/HackPDM` on Linux; override via `HACKPDM_CONFIG_DIR`).
  - Credentials: Stored in the OS keychain (`WindowsCredentialStore`, `SecretServiceStore` via `libsecret`, or `MacKeychainStore`), or `~/.hackpdm/credentials.dat` (`$HACKPDM_CONFIG_DIR/credentials.dat` when `HACKPDM_CONFIG_DIR` is set) if `HACKPDM_CREDENTIAL_STORE=file` or no keychain daemon is available.

### Common Issues & Remedies

| Symptom | Cause | Resolution |
| :--- | :--- | :--- |
| Client refuses login with `"refusing to send the password unencrypted"` | Server URL uses plain `http://` on a non-loopback host | Enable HTTPS in **Odoo Settings -> Use HTTPS** and verify Caddy/nginx TLS on port `443`. |
| Client denied login with `"Version Mismatch — Update Required"` | Client version falls outside `hp.settings.client_version` | Set `client_download_url` + `client_download_sha256` in `hp.settings`, or widen `client_version` to roll back. |
| Files show **Ft** (`No Remote File Type`) or **If** (`Ignore Filter`) | Extension missing in `hp.type` (with `restrict_types=True`) or filename matches `hp.entry.name.filter` | Register the extension in Odoo (`hp.type`), or inspect/adjust `hp.entry.name.filter` regexes as Administrator. |
| Large commits fail with HTTP `413` or `504` | Proxy body cap or timeout too low | Verify `160M` max body and `1200s` timeouts in Caddy/nginx and `limit_time_real = 1200` in `odoo.conf`. |
| Linux desktop client crashes on resize/dialog with NVIDIA GPU | GPU driver / Uno 6.7 Vulkan or GLX issue | Default renderer is `software`; verify `HACKPDM_X11_RENDERER` is not forced to `vulkan`/`opengl` (or test `opengl`). |
| Server log check (Docker vs. bare metal) | Need backend tracebacks | Run `docker logs -f hackpdm-prod-odoo` or inspect `/var/log/odoo/odoo.log`. |
