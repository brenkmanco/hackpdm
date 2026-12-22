# HackPDM Administrator Runbook

Production operations, security, configuration, migration, backup/DR, and troubleshooting guide for the HackPDM desktop clients and the companion Odoo 16.0 (`hackpdm` `16.0.1.2.0`) + PostgreSQL 15 server in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).

> [!NOTE]
> All Odoo server addon code (`addons/hackpdm/`), Docker Compose stacks, Caddy/nginx configs, backup/restore scripts, and `deploy/publish_client_release.py` live in the external [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) repository (not in `wyrmpdm`; CI and optional local checkouts place it under gitignored `deps/odoo/`).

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
- **TLS is required for non-loopback servers:** [`OdooEndpoint.InsecureReason`](../Src/HackPDM.Core/Odoo/OdooEndpoint.cs) refuses to send credentials over plain `http://` to any non-loopback host unless a user explicitly disables **Use HTTPS**. Always terminate TLS 1.2+/1.3 at **Caddy** ([`deploy/caddy/Caddyfile`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/deploy/caddy/Caddyfile)) or **nginx** ([`deploy/nginx/hackpdm.conf`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/deploy/nginx/hackpdm.conf)) in `moonxbears/wyrmpdm-odoo`.
- **Reverse-proxy body & timeout limits:** Odoo 16 caps a single JSON-RPC request body at 128 MiB; with base64 overhead, both Caddy and nginx allow `160MB`/`160m` request bodies and `1200s` read/write/send timeouts matching `limit_time_real = 1200`. Nginx also rate-limits `/web/login` and `/web/session/authenticate` (`5r/m`, `burst=5`, `429`) and `/jsonrpc` (`30r/s`, `burst=300`, `429`).
- **Database manager & demo isolation:** Set `list_db = False`, `dbfilter = ^<db>$`, `without_demo = all`, and block `/web/database*` at the edge (`403`). Mount/install **only** `addons/hackpdm`—never deploy test-only `addons/hackpdm_test`.
- **Database + Filestore consistency:** Metadata lives in PostgreSQL while binary CAD attachments, preview thumbnails, and chunked upload spools (`<data_dir>/filestore/<db>/hackpdm_uploads/`) live on disk. **Always back up and restore PostgreSQL and the filestore together.**
- **PostgreSQL least privilege:** Use a dedicated `odoo` role (`--no-superuser --no-createrole`). Once the production database is initialized, revoke database creation: `ALTER ROLE odoo NOCREATEDB;`.
- **Firewall:** Expose only `22/tcp` (SSH), `80/tcp` (ACME/HTTPS redirect), and `443/tcp` (HTTPS). Keep PostgreSQL (`5432`), Odoo (`8069`), and gevent (`8072`) bound to loopback or an internal Docker bridge network.

See [`deploy/README.md`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/deploy/README.md), [`config/odoo.conf.example`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/config/odoo.conf.example), and [`setup.sh`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/setup.sh) in `moonxbears/wyrmpdm-odoo` for full Docker Compose and bare-metal installation steps.

---

## 2. User Onboarding, RBAC, Record Rules & Server Guards

### Cumulative RBAC Groups (`addons/hackpdm/security/hackpdm_groups.xml`)
Under **Settings -> Users -> HackPDM**, the `hackpdm` addon defines three cumulative groups (`ir.module.category` `module_category_hackpdm`):

| Group XML ID | Display Name | Implies | Capabilities |
| :--- | :--- | :--- | :--- |
| `hackpdm.group_pdm_viewer` | **Viewer** | `base.group_user` | Read-only access to directories, entries, versions, history, properties, settings, and dependency graphs; can register own workstation (`hp.node`). Cannot check out, commit, or upload. |
| `hackpdm.group_pdm_user` | **Engineer** | `group_pdm_viewer` | Viewer + create folders (`hp.directory`), create/write entries (`hp.entry`), create/write versions (`hp.version`), stage/run commits (`hp.pdm.commit`, `hp.record.staged`), chunked uploads (`hp.upload`), check out, undo check out, logical delete/restore, and upload custom previews (for own versions or checked-out entries). |
| `hackpdm.group_pdm_admin` | **Administrator** | `group_pdm_user` | Full read/write/create/unlink across all `hp.*` models, release review approvals (`hp.release.review.reviewer_decision`), permanent deletion (`hp.entry.permanent_delete`), file-type/property/category/name-filter/settings management, and `hp.version.cleanup_filestore`. |

> [!IMPORTANT]
> - `base.group_system` (Odoo Settings Administrators) automatically implies `hackpdm.group_pdm_admin`.
> - `base.default_user` includes `hackpdm.group_pdm_user` by default so newly created internal users can check out and commit immediately. For least-privilege onboarding, demote new accounts to **Viewer** (`group_pdm_viewer`) on the user form.

### ACLs, Record Rules & ORM Guards
- **Model ACLs (`ir.model.access.csv`) & Python Guards:** All ten configuration/metadata models (`hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.entry.name.filter`, `hp.settings`, `hp.release`, `hp.release.version.rel`, `hp.release.review`, `hp.version.property`) are read-only for Viewers and Engineers via `ir.model.access.csv`. As defense-in-depth, the seven `hp.admin.only` models (`hp.category`, `hp.category.property`, `hp.property`, `hp.type`, `hp.release`, `hp.release.version.rel`, `hp.release.review`) enforce `hp_guard.require_admin` in Python `create`/`write`/`unlink`, and `hp.version.property` enforces `hp_guard.is_pdm_admin` in Python `create`/`write` (commits write properties via `sudo()`, with `unlink` restricted by ACL); `hp.entry.name.filter` and `hp.settings` rely on `ir.model.access.csv` ACLs.
- **Record Rules (`hackpdm_rules.xml`):**
  - `hp.record.staged`: Non-admins see only rows belonging to their own commits (`[('committing_id.create_uid', '=', user.id)]`, applied to `group_pdm_viewer`).
  - `hp.upload`: Non-admins see only their own uploads (`[('create_uid', '=', user.id)]`, applied to `group_pdm_user`); `hp.upload.token` is restricted to `group_pdm_admin`.
  - `hp.pdm.commit`: Non-admins see only their own commit batches (`[('create_uid', '=', user.id)]`, applied to `group_pdm_viewer`).
- **Field-Traversal, Domain & Path-Safety Guards (`hp_guard.py`, `res_users.py`):**
  - `hp.domain.guard` (inherited by `hp.*` models) and `ResUsersDomainGuard` (`res.users`) validate search domains, `order`, `read_group` arguments, `smart_read`, `fast_read`, `related_browse`, and cross-user `res.users.read()` calls, blocking traversal into sensitive auth/system fields or models.
  - `hp_guard.check_name` rejects Windows-forbidden characters (`<>:"/\|?*`, control chars), trailing dots/spaces, `.` / `..`, names > 255 characters, and Windows reserved device stems (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`).
  - Functional case-insensitive unique indexes (`hp_directory_parent_name_ci_uniq` on `hp_directory` and `hp_entry_dir_name_ci_uniq` on `hp_entry`) prevent case-only filename collisions on Windows clients. Additional lookup/traversal indexes include `hp_entry_windows_complete_name_ci_idx`, `hp_directory.parent_path` (`_parent_store = True`, allowing `get_children_directories_by_id` to resolve active folder subtrees in a single `child_of` query), and composite `hp_version_relationship` indexes (`hp_version_rel_parent_child_idx`, `hp_version_rel_child_parent_idx`).
  - Version immutability: Once created, `hp.version` fields (`entry_id`, `file_contents`, `attachment_id`, `node_id`, `child_ids`, `parent_ids`, `version_property_ids`, `release_id`, `node_latest_ids`) cannot be modified by non-admins.
  - Batched checkout RPC: `hp.version.checkout_entry(version_id, node)` accepts either a single version ID or a list of version IDs so multi-file checkouts complete in one round-trip while enforcing per-entry lock checks.
  - Deleted-ancestor protection: `hp.entry._has_deleted_directory()` prevents checkouts, commits, restores, moves, or release approvals inside logically deleted folder chains.

### Recommended User Authentication
Have each engineer generate a per-workstation **Odoo API Key** (*Odoo Web UI -> Preferences -> Account Security -> New API Key*) instead of entering their primary Odoo password in the desktop client.

---

## 3. Managing `hp.settings`, File Types, Properties & Filters

### `hp.settings` Reference (`addons/hackpdm/data/hp_settings_data.xml` & Client Contract)
Client lookup keys are defined in [`PdmConstants`](../Src/HackPDM.Core/Pdm/PdmEnums.cs) and loaded into [`OdooLookupCache`](../Src/HackPDM.Core/Odoo/OdooDefaults.cs) at sign-in:

| Setting (`name`) | Type | Default | Purpose |
| :--- | :--- | :--- | :--- |
| `restrict_types` | `bool` | `True` | When `True`, rejects committing files whose extension is not registered in `hp.type`. |
| `restrict_properties` | `bool` | `True` | When `True`, rejects staging/committing SolidWorks custom properties not registered in `hp.property`. |
| `enforce_sandbox_isolation` | `bool` | `True` | Controls how [`DependencyScanner`](../Src/HackPDM.Core/Pdm/DependencyScanner.cs) handles SolidWorks child references outside the local vault (read via `OdooLookupCache.EnforceSandboxIsolation` / `OdooDefaults.Instance.EnforceSandboxIsolation`, defaulting to `True` when absent). Root files being committed must always reside inside the vault (`HackResult.OutOfPWA`), and segment-level symlink/`ReparsePoint` escapes plus vault write containment (`PwaPaths.IsInside` / `ResolveVaultPath`) are never relaxed. When `True`, out-of-vault child references are blocked with `HackResult.OutOfPWA \| HackResult.SandboxedDependency` (plus `HackResult.MissingFile` if missing); when `False`, existing external library references outside the vault are skipped with a warning and excluded from the commit, while missing child references still report `HackResult.MissingFile`. |
| `client_releases_json` | `char` | *(unset)* | Schema-1 multi-platform release manifest (`schema: 1`, `required_version`, `editions.lite` / `editions.full`, per-RID `packages` with `url` and `sha256`, plus `release_notes_url`). Evaluated by [`ClientUpdate.ResolveServerUpdateInfo`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs). |
| `client_version` | `char` | `>=1.1.0, <2.0.0` | Legacy/scalar hard client version compatibility rule (`1.2.0`, `>=1.2.0`, `<=1.3.0`, `>=1.2.0, <2.0.0`, or `1.1.0 - 1.3.0`). Takes precedence over `client_releases_json.required_version` when set; clients outside range are denied login. |
| `client_latest_version` | `char` | *(unset)* | Legacy/scalar recommended client version (e.g., `1.2.0`). Used as fallback when no matching edition/RID package is present in `client_releases_json`. |
| `client_download_url` | `char` | *(unset)* | Legacy/scalar `https://` URL (or UNC network share `\\server\share\...` when `HACKPDM_ALLOW_UNC_UPDATES=1` / `true` is enabled) fallback for the client installer. |
| `client_download_sha256` | `char` | *(unset)* | Legacy/scalar required 64-character lowercase SHA-256 hex digest for `client_download_url`. |
| `protocol_version` | `char` | *(optional)* | Server protocol version string read into `OdooLookupCache.ProtocolVersion` and enforced at login by `ClientUpdate.CheckProtocolVersion` (`SupportedProtocolVersion = 1`). Allowed when unset/blank (legacy servers) or when the parsed major version matches `1` (accepting integers such as `"1"` or `"major.minor"` such as `"1.0"` / `"1.2"`); clients deny login when the major version differs or the string is invalid. |
| `swdocmgr_key` | `char` | *(unset)* | Optional SolidWorks Document Manager license key used on Windows when `SWDocMgr` COM interop is available; otherwise the cross-platform `SwFileReader` is used. |
| `max_batch_size` / `max_concurrency` | `int` | `50` / `2` | Optional transfer tuning limits read in `OdooLookupCache.FromOdoo` into `OdooLookupCache.DownloadBatchSize` and `ConcurrencySize`. |

### File Types, Categories, Custom Properties & Name Filters
Manage these in the Odoo Web UI as a **HackPDM Administrator** (note that the client's **Odoo File Type Manager** view is read-only):
- **Categories (`hp.category`):** Group file types and control `track_version` and `track_depends`.
- **File Types (`hp.type`):** Register allowed extensions (e.g., `sldprt`, `sldasm`, `slddrw`, `step`, `pdf`, `txt`) and map each to a category (`cat_id`).
- **Custom Properties (`hp.property`):** Register tracked SolidWorks custom property names (e.g., `PartNum`, `Description`, `Material`) with `prop_type` (`text`, `number`, `yesno`, `date`).
- **Name Filters (`hp.entry.name.filter`):** Regex patterns (`name_regex`, e.g., `^~\$` to ignore SolidWorks `~$*.SLD*` lock files) excluded from commits.

---

## 4. Publishing Releases & Rolling Out Client Updates

1. Tag and push a release (`git tag v1.2.0 && git push origin v1.2.0`)—[`.github/workflows/release.yml`](../.github/workflows/release.yml) runs `odoo-integration.yml`, Windows (`net10.0-windows10.0.26100.0`), and Linux/macOS (`net10.0-desktop`, packaging `HackPDM.app` on macOS) builds in parallel, verifies all 10 release artifacts and `.sha256` checksums on GitHub Releases, and (for stable tags when `ODOO_*` secrets are set, using the `production` environment) automatically updates `hp.settings` (`client_releases_json` and legacy scalars) via `rollout-odoo`.
2. For manual rollout or rollback, run **Actions -> Roll out client update to Odoo** ([`.github/workflows/rollout-update.yml`](../.github/workflows/rollout-update.yml)) or invoke [`deploy/publish_client_release.py`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/deploy/publish_client_release.py) from a `moonxbears/wyrmpdm-odoo` checkout (such as `deps/odoo/`):

```bash
ODOO_URL=https://pdm.example.com ODOO_DB=hackpdm_prod ODOO_USER=admin ODOO_PASSWORD=<api-key-or-pw> \
  python3 deps/odoo/deploy/publish_client_release.py \
  ">=1.2.0, <2.0.0" \
  "https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-1.2.0-win-x64-setup.exe" \
  "<64-char-lowercase-sha256>" \
  --edition lite \
  --rid win-x64 \
  --latest-version "1.2.0" \
  --release-notes-url "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.2.0" \
  --update-legacy-scalars
```

See [Release & Update Rollout Guide](RELEASING.md) for Schema-1 `client_releases_json`, code signing, soft vs. mandatory policies, and client auto-updater behavior.

---

## 5. Server Upgrades & Migrations

Before upgrading `addons/hackpdm` from [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo), take a full backup (`deploy/backup.sh`) and run:

```bash
# Docker Compose (from your wyrmpdm-odoo checkout or deps/odoo)
docker compose -f deploy/docker-compose.prod.yml run --rm odoo \
  odoo -d "$ODOO_DB" -u hackpdm --without-demo=all --stop-after-init
docker compose -f deploy/docker-compose.prod.yml up -d odoo

# Bare metal
sudo -u odoo /opt/odoo/venv/bin/python3 /opt/odoo/src/odoo-bin -c /etc/odoo/odoo.conf \
  -d hackpdm_prod -u hackpdm --without-demo=all --stop-after-init
sudo systemctl restart odoo
```

Included post-migration scripts (`addons/hackpdm/migrations/` in `moonxbears/wyrmpdm-odoo`):
- **`16.0.1.1.0/post-migrate.py`:** Copies legacy `hp_entry` checkout columns (`checkout_user`, `checkout_date`, `checkout_node`) onto each checked-out entry's latest `hp.version` so active checkouts survive the schema shift.
- **`16.0.1.2.0/post-migrate.py`:** Grants `hackpdm.group_pdm_user` (Engineer) to all existing internal users (`share = False`) so upgrades from pre-RBAC versions do not interrupt workflows. Audit users afterward and demote read-only accounts to Viewer (`group_pdm_viewer`).

> [!NOTE]
> Upgrading with `-u hackpdm` automatically computes `hp.directory.parent_path` (`_parent_store = True`) and ensures the composite `hp_version_relationship` indexes exist. If Odoo logs a warning during `init()` that `hp_directory_parent_name_ci_uniq` or `hp_entry_dir_name_ci_uniq` was skipped due to existing case-only duplicate names in the same folder, rename the colliding records manually and restart/upgrade to create the unique index.

---

## 6. Backups, Disaster Recovery, Monitoring & Housekeeping

All server operational scripts live under `deploy/` in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo):

### Consistent Backups (`deploy/backup.sh`)
`backup.sh` creates `<BACKUP_ROOT>/<ODOO_DB>-<UTC_TIMESTAMP>/` (`chmod 700`) containing:
- `database.dump` (`pg_dump -Fc --no-owner`)
- `filestore.tar.gz` (`<DATA_DIR>/filestore/<ODOO_DB>`)
- `SHA256SUMS` (`chmod 600`)
It also prunes backup directories older than `RETENTION_DAYS` (default `30`).

```bash
# Docker Compose (from wyrmpdm-odoo)
DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo ODOO_DB=hackpdm_prod \
  BACKUP_ROOT=/var/backups/hackpdm ./deploy/backup.sh

# Bare metal (from wyrmpdm-odoo)
ODOO_DB=hackpdm_prod DATA_DIR=/var/lib/odoo BACKUP_ROOT=/var/backups/hackpdm \
  ./deploy/backup.sh
```

Replicate `BACKUP_ROOT` off-host daily.

### Disaster Recovery Restore Drill (`deploy/restore.sh`)
Regularly verify backups on an isolated staging database or host:

```bash
# Docker Compose (from wyrmpdm-odoo)
DOCKER_PG=hackpdm-prod-pg DOCKER_ODOO=hackpdm-prod-odoo \
  ./deploy/restore.sh /var/backups/hackpdm/hackpdm_prod-20261118T000000Z hackpdm_restore
```

`restore.sh` verifies `SHA256SUMS`, creates `<target_db>`, restores `database.dump` with `pg_restore --no-owner`, and extracts `filestore.tar.gz` into `<DATA_DIR>/filestore/<target_db>`. Start Odoo pointing at `<target_db>` and confirm HackPDM **Get Latest** downloads files with matching SHA-1 checksums.

### Health, TLS & Disk Monitoring (`deploy/healthcheck.sh`)
Schedule via cron or a systemd timer (exits `0` OK, `1` WARN, `2` CRIT):

```bash
HACKPDM_HOST=pdm.example.com DATA_DIR=/var/lib/odoo ./deploy/healthcheck.sh
```

Checks:
1. `https://<host>/web/health` returns `pass`.
2. `http://<host>/web/health` redirects (`301` or `308`) to HTTPS.
3. `https://<host>/web/database/manager` returns `403` or `404`.
4. TLS certificate expiry (`CERT_MIN_DAYS=14`).
5. Data directory disk usage (`DISK_WARN_PCT=75`, `DISK_CRIT_PCT=85`).

### Log Rotation & Filestore Garbage Collection
- **Server Log Rotation:** Install [`deploy/logrotate-odoo`](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/deploy/logrotate-odoo) from `moonxbears/wyrmpdm-odoo` to `/etc/logrotate.d/odoo` (`daily`, `rotate 30`, `compress`, `delaycompress`, `copytruncate`, `0640 odoo odoo`).
- **Scheduled Upload GC (`data/hp_upload_cron.xml`):** Requires `max_cron_threads = 1`. The daily `ir_cron_hp_upload_gc` job calls `hp.upload._gc_uploads()`, locking committed (`state = 'used'`) and > 1-day uncommitted `hp.upload` records (`FOR UPDATE SKIP LOCKED`) and removing their spool files under `<filestore>/hackpdm_uploads/` post-commit.
- **Manual Orphan Cleanup:** A HackPDM Administrator can invoke `hp.version.cleanup_filestore()` via Odoo RPC to reap orphan `ir.attachment` rows (no longer linked to any `hp.version`), stale uploads, orphan spool files older than 24 hours, and Odoo's attachment filestore (`_gc_file_store()`).

---

## 7. Client Diagnostics, Logs & Troubleshooting

### Client Log, Config & Credential Paths ([`HackDefaults.cs`](../Src/HackPDM.Core/Configuration/HackDefaults.cs), [`HackLogger.cs`](../Src/HackPDM.Core/Configuration/HackLogger.cs), [`CrossPlatformCredentialManager.cs`](../Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs))
- **Logs Directory:** `Path.Combine(AppDataPaths.Data, "logs")`:
  - **Windows:** `%LOCALAPPDATA%\HackPDM\logs\`
  - **Linux:** `${XDG_DATA_HOME:-~/.local/share}/HackPDM/logs/`
  - **macOS:** `~/Library/Application Support/HackPDM/logs/` (or `~/.local/share/HackPDM/logs/` if `LocalApplicationData` is unset)
  - Override with `HACKPDM_DATA_DIR`; adjust verbosity with `HACKPDM_LOG_LEVEL` (`Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`).
- **Log Files & Redaction:**
  - `hackpdm-YYYYMMDD.log` (rotates at `10 MiB` to `hackpdm-YYYYMMDD.<n>.log`; retains up to 10 files).
  - `crash-YYYYMMDD-HHmmss-fff-<8hex>.log` (retains up to 10 crash dumps).
  - `LogRedactor` automatically scrubs passwords (`password`, `passwd`, `pass`, `pwd`, `odoo_pass`, `admin_passwd`), API keys, secrets, tokens, `authorization`, `cookie`, `session_id`, `Basic`/`Bearer` headers, URL credentials, `swdocmgr_key`, `sw_license_key`, and base64 blobs >= 256 characters.
  - Users can click **Copy Diagnostics** or **Logs Folder** in the **Status Dialog**, or **Open Logs Folder** under **Settings (`Ctrl+5`) -> About & Updates**.
- **Client Settings & Credentials:**
  - Settings file: `settings.json` in `AppDataPaths.Config` (`%APPDATA%\HackPDM` on Windows, `${XDG_CONFIG_HOME:-~/.config}/HackPDM` on Linux, `~/Library/Application Support/HackPDM` on macOS; override via `HACKPDM_CONFIG_DIR`).
  - Credentials: Stored exclusively in the OS keychain (`WindowsCredentialStore`, `SecretServiceStore` via `libsecret`, or `MacKeychainStore`). When no OS keychain is available or `HACKPDM_CREDENTIAL_STORE=memory` is set, HackPDM fails closed to an in-memory session-only store (`IsDegraded` / `DegradedWarning`), migrating entries back to the keychain if it becomes available. **Credentials are never written to disk.**

### Common Issues & Remedies

| Symptom | Cause | Resolution |
| :--- | :--- | :--- |
| Client refuses login with `"refusing to send the password unencrypted"` | Server URL uses plain `http://` on a non-loopback host | Enable HTTPS in **Configs (`Ctrl+4`) -> Odoo Connection -> Use HTTPS (recommended)** and verify Caddy/nginx TLS on port `443`. |
| Client denied login with `"Version Mismatch — Update Required"` | Client version falls outside `client_version` / `client_releases_json.required_version` | Publish a compatible package in `client_releases_json` (or legacy `client_download_url` + `client_download_sha256`), or widen `client_version` to roll back. |
| Profile banner warns `"Session-only credentials (system keyring unavailable)"` | No running OS keyring daemon (e.g. headless Linux without Secret Service) or `HACKPDM_CREDENTIAL_STORE=memory` | Start/unlock GNOME Keyring, KWallet, or KeePassXC Secret Service on Linux (or unset `HACKPDM_CREDENTIAL_STORE`), then sign in again so credentials migrate to the keychain. |
| Files show **Ft** (`No Remote File Type`) or **If** (`Ignore Filter`) | Extension missing in `hp.type` (with `restrict_types=True`) or filename matches `hp.entry.name.filter` | Register the extension in Odoo (`hp.type`), or inspect/adjust `hp.entry.name.filter` regexes as Administrator. |
| Large commits fail with HTTP `413` or `504` | Proxy body cap or timeout too low | Verify `160M` max body and `1200s` timeouts in Caddy/nginx and `limit_time_real = 1200` in `odoo.conf`. |
| Linux desktop client crashes on resize/dialog with NVIDIA GPU | GPU driver / Uno 6.7 Vulkan or GLX issue | Default renderer is `software`; verify `HACKPDM_X11_RENDERER` is not forced to `vulkan`/`opengl` (or test `opengl`). |
| Server log check (Docker vs. bare metal) | Need backend tracebacks | Run `docker logs -f hackpdm-prod-odoo` or inspect `/var/log/odoo/odoo.log`. |
