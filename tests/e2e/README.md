# HackPDM End-to-End (E2E) Test Harness

Automated black-box and white-box E2E tests for **HackPDM**, exercising the full stack:

```text
PostgreSQL 15  <->  Odoo 16.0 (hackpdm)  <->  HackPDM Desktop Client (.NET 10 / Uno)
    [Docker]             [Docker]                [Subprocess + AutomationBridge UDS/Named Pipe]
```

## Quick Start

**Prerequisites:**
- Docker Engine / Docker Desktop (for isolated PostgreSQL 15 + Odoo 16.0 containers)
- .NET 10 SDK (`global.json` pins `10.0.103`; needed unless `--skip-client-build` / `--client-bin` is passed)
- Python 3.10+ (standard library only; no third-party pip packages required)
- Linux headless environments: `xvfb-run` is checked when `DISPLAY` is unset; pass `--headless-ok` / `HACKPDM_E2E_HEADLESS_OK=1` to cleanly skip UI tests if neither X11 `DISPLAY` nor `xvfb-run` is available

**Run the full suite:**
```bash
python3 tests/e2e/run_e2e.py
```

**Run specific suites or tiers:**
```bash
# Built-in harness unit/self-check tests (no Docker required)
python3 tests/e2e/run_e2e.py --suite self-check

# Security / server RPC suite (E2E-M2)
python3 tests/e2e/run_e2e.py --suite security

# Desktop client & UI automation suite (E2E-M3)
python3 tests/e2e/run_e2e.py --suite client

# Filter by tier (1, 2, 3, 4, comma-separated like 1,2, or all) and substring pattern
python3 tests/e2e/run_e2e.py --suite client --tier 1,2 --filter smoke
```

---

## CLI Options (`tests/e2e/run_e2e.py`)

| Option | Default | Description |
|---|---|---|
| `--suite {all,security,client,self-check}` | `all` | Which suite(s) to execute (`all` runs `security` + `client`). |
| `--tier TIER` | `all` | Tier filter: `1`, `2`, `3`, `4`, comma-separated (e.g. `1,2`), or `all`. |
| `--odoo-url URL` | *(Docker stack)* | External Odoo base URL (skips ephemeral Docker lifecycle when set). |
| `--odoo-port PORT` | `28069` | Host port for the isolated E2E Odoo container (**ports `8069` and `5432` are forbidden**). |
| `--db NAME` | `e2e_hackpdm` | Target Odoo database name. |
| `--skip-client-build` | `False` | Skip `dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-desktop`. |
| `--client-bin PATH` | *(auto-discovered)* | Path to prebuilt `HackPDM.dll`. |
| `--keep-stack` | `False` | Keep ephemeral `e2e_*` Docker containers running after exit. |
| `--baseline-mode` | `False` | Mark report as pre-fix baseline mode (records failures transparently; still exits `1` unless `--allow-baseline-failures` is set). |
| `--allow-baseline-failures` | `False` | Exit `0` when tests fail under `--baseline-mode` (requires `--baseline-mode`). |
| `--headless-ok` | `False` | Cleanly skip desktop UI tests if neither `xvfb-run` nor a live X11 `DISPLAY` exists. |
| `--artifacts-dir DIR` | `TestResults/e2e/<UTC_STAMP>` | Directory for logs and isolated client workspaces. |
| `--json-out PATH` | *(None)* | Optional output path for structured JSON summary report. |
| `--filter SUBSTRING` | *(None)* | Substring filter for test names / IDs. |

---

## Environment Variables (`tests/e2e/harness/config.py`)

All `HACKPDM_E2E_*` settings can override defaults (CLI flags take precedence where both exist):

| Variable | Default | Purpose |
|---|---|---|
| `HACKPDM_E2E_REPO_ROOT` | Auto-detected repo root | Override repository root path. |
| `HACKPDM_E2E_ODOO_PORT` | `28069` | Host port mapped to Odoo `8069` (must not be `8069` or `5432`). |
| `HACKPDM_E2E_ODOO_URL` | `""` | Existing Odoo URL (skips managed Docker stack startup when set). |
| `HACKPDM_E2E_DB` | `e2e_hackpdm` | Odoo database name. |
| `HACKPDM_E2E_ADMIN_LOGIN` | `admin` | Odoo administrator login used by harness seeding/setup. |
| `HACKPDM_E2E_ADMIN_PASSWORD` | `admin` | Odoo administrator password for E2E DB. |
| `HACKPDM_E2E_CONTAINER_PREFIX` | `e2e_hackpdm` | Docker container/network prefix (must start with `e2e_`). |
| `HACKPDM_E2E_ARTIFACTS_DIR` | `TestResults/e2e/<UTC_STAMP>` | Output folder for test runs and logs. |
| `HACKPDM_E2E_CLIENT_BIN` | `""` | Prebuilt `HackPDM.dll` path. |
| `HACKPDM_E2E_HEADLESS_OK` | `0` | `1`/`true` cleanly skips UI tests without X11 `DISPLAY` / `xvfb-run`. |
| `HACKPDM_E2E_SKIP_CLIENT_BUILD` | `0` | `1`/`true` skips `dotnet build`. |
| `HACKPDM_E2E_KEEP_STACK` | `0` | `1`/`true` keeps Docker containers alive after exit. |
| `HACKPDM_E2E_BASELINE_MODE` | `0` | `1`/`true` enables baseline reporting mode. |
| `HACKPDM_E2E_ODOO_IMAGE` | `hackpdm-odoo:16.0` | Docker image tag for Odoo E2E container (built from `Odoo/ci/Dockerfile`). |
| `HACKPDM_E2E_PG_IMAGE` | `postgres:15` | PostgreSQL Docker image for E2E stack. |
| `HACKPDM_E2E_BUILD_ODOO_IMAGE` | `0` | `1`/`true` forces rebuild of `HACKPDM_E2E_ODOO_IMAGE`. |
| `HACKPDM_E2E_PREFER_XVFB` | `0` | `1`/`true` prefers `xvfb-run` when launching headless Linux UI tests. |

---

## Suite Architecture

### Harness (`tests/e2e/harness/`)
- `config.py` — `E2EConfig` loader, path discovery, and container/port safety assertions (`validate_safety()`).
- `docker_stack.py` — Isolated ephemeral Docker network, PostgreSQL 15, Odoo 16.0 container lifecycle, `hackpdm` DB bootstrap, and container log capture.
- `odoo_rpc.py` — Lightweight stdlib JSON-RPC 2.0 client (`OdooJsonRpcClient`) for seeding, white-box RPC assertions, and negative security probes.
- `seed_e2e.py` — Idempotent fixture seeding (admin, engineer, viewer users, nodes, categories, properties, types, initial directories/entries/versions, and release reviews).
- `client_driver.py` — Builds/launches the desktop client with `HACKPDM_AUTOMATION=1` + isolated `HOME`/`LOCALAPPDATA`, connects to `AutomationBridgeServer` (NDJSON Unix Domain Socket `AF_UNIX`), and provides high-level UI/workflow helpers + cleanup.
- `reporting.py` — Console, Markdown, and JSON test result reporter.

### Security Suite (`tests/e2e/security/`, E2E-M2)
- `test_rbac_acls.py` — Verifies viewer vs. engineer vs. admin CRUD permissions across all 17 `hp.*` models and `res.users`.
- `test_record_rules_and_guards.py` — Tests `ir.rule` ownership isolation (`hp.upload`, `hp.pdm.commit`, `hp.record.staged`), `hp_guard` domain/orderby/read_group traversal blocking (`_FORBIDDEN_TRAVERSAL_MODELS`, safe `res.users`/`ir.attachment` field allowlists), and cross-user protections.
- `test_rpc_injection_and_input.py` — Fuzzes domains, dotted field paths, Windows reserved/illegal filenames (`check_name`), SQL/JSON-RPC malformed payloads, and negative upload offsets/checksums.
- `test_server_rpcs_and_invariants.py` — Verifies server RPC invariants (`smart_read`, `fast_read`, `related_browse`, `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, `last_available_directory`, `dependency_graph`, `checkout_entry`, `hp.upload` chunk lifecycle, `hp.pdm.commit.start_commit`, `hp.release.review.reviewer_decision`, `hp.entry.permanent_delete`, `hp.version.cleanup_filestore`, immutability, and MVCC concurrency).

### Client & UI Automation Suite (`tests/e2e/client/`, E2E-M3)
- `test_automation_bridge.py` — Automation bridge handshake, protocol error handling, command discovery, and event streams.
- `test_startup_settings_shell.py` — App startup, profile settings persistence, navigation shell, and window/tab switching.
- `test_auth_updater_themes.py` — Login/logout flows, credential persistence, update policy prompts (`hp.settings`), and theme switching.
- `test_graph_and_filemanager_async.py` — Dependency graph loading/rendering and asynchronous directory/entry loading + status computation.
- `test_pdm_workflows.py` — End-to-end client commit, checkout, undo checkout, get latest, logical/permanent delete, and version history download.
- `test_pairwise_tier3.py` — Pairwise combinations of user roles, file types/sizes, offline/online modes, and vault states.
- `test_scenarios_tier4.py` — Multi-user collaboration, assembly dependency propagation, conflict prevention, and large-file chunked transfers.

---

## Safety Isolation Rules

- Managed `container_prefix` values must start with `e2e_` and cannot contain forbidden substrings (`hackpdm-dev`, `hackpdm-smoke`, `hub-postgres`, `algotrader`).
- Managed Docker Odoo stacks refuse host ports `8069` and `5432` (`FORBIDDEN_MANAGED_PORTS`) and require loopback hostnames (`127.0.0.1` / `localhost`).
- All desktop client tests run with isolated `HOME`, `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `LOCALAPPDATA`, and temporary vault directories under the run's artifact workspace (`TestResults/e2e/<UTC_STAMP>` by default) so developer profiles and local vaults are never modified.
