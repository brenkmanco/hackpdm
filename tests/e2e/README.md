# HackPDM Opaque-Box E2E Test Suite (`tests/e2e/`)

Requirement-driven, opaque-box End-to-End (E2E) test harness and suites for:
1. **Odoo 16.0 Server ORM Security & RPC Invariants** (`tests/e2e/security/`, `E2E-M2`)
2. **HackPDM Desktop Client Functional Workflows, Automation Bridge & Async UI Non-Blocking** (`tests/e2e/client/`, `E2E-M3`)

Implemented with **Python 3.12 stdlib + `unittest` only** (no `pytest` or third-party Python dependencies required).

---

## Safety & Isolation Guarantees

- **Ephemeral Docker Stack (`e2e_*`)**:
  - Uses unique `e2e_hackpdm_pg_<tag>`, `e2e_hackpdm_odoo_<tag>`, and `e2e_hackpdm_net_<tag>` names.
  - Publishes Odoo **only** on `127.0.0.1:28069` (never port `8069`).
  - **Never** publishes PostgreSQL port `5432` to the host.
  - **Never** touches `hackpdm-dev-odoo`, `hackpdm-dev-pg`, or `hackpdm-smoke*`.
  - Bind-mounts **only** `Odoo/addons/hackpdm:/mnt/extra-addons/hackpdm:ro` with `--addons-path=/usr/lib/python3/dist-packages/odoo/addons,/mnt/extra-addons` and `--without-demo=all`.
  - Cleans up containers, networks, and temporary artifacts automatically via context manager, `atexit`, and `SIGINT`/`SIGTERM` handlers (unless `--keep-stack` is explicitly passed).
- **Desktop Client Isolation**:
  - Launches `Src/HackPDM` (`net10.0-desktop`) with isolated `HOME`, `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `HACKPDM_CONFIG_DIR`, `HACKPDM_DATA_DIR`, `HACKPDM_CREDENTIAL_STORE=file`, `HACKPDM_AUTOMATION=1`, `HACKPDM_AUTOMATION_PIPE`, and `HACKPDM_X11_RENDERER=software`.
  - Uses `xvfb-run` if installed; otherwise uses a live `$DISPLAY` verified via `xdpyinfo` (or skips cleanly only when `--headless-ok` is passed).

---

## Prerequisites

- **Docker** (`hackpdm-odoo:16.0` and `postgres:15` images; auto-built/pulled if missing)
- **.NET 10 SDK** (for `Src/HackPDM/HackPDM.csproj -f net10.0-desktop`)
- **Python 3.12+** (stdlib only)
- **Display**: `xvfb-run` or reachable X11 `$DISPLAY` (for Desktop client tests)

---

## Quick Start

Run the end-to-end infrastructure self-check (boots ephemeral Docker Odoo, seeds vault, tests 4 RBAC roles over `/jsonrpc`, builds and launches Desktop client, drives Automation Bridge `initialize` + `ping` + `commands.list` + `session.login` + `nav.go` + `ui.snapshot`, verifies clean shutdown & zero stray `e2e_*` Docker resources):

```bash
python3 tests/e2e/run_e2e.py --suite self-check --json-out TestResults/e2e/self-check.json
```

Run suites (once `E2E-M2` / `E2E-M3` tests are added):

```bash
# Run all E2E suites and all 4 tiers
python3 tests/e2e/run_e2e.py --suite all --tier all --json-out TestResults/e2e/report.json

# Run only Odoo 16.0 security tests (Tier 1 & Tier 2)
python3 tests/e2e/run_e2e.py --suite security --tier 1,2

# Run client tests against a prebuilt binary without rebuilding
python3 tests/e2e/run_e2e.py --suite client --skip-client-build

# Record pre-fix baseline failures transparently (exits 1 by default)
python3 tests/e2e/run_e2e.py --suite all --baseline-mode --json-out TestResults/e2e/baseline.json

# Record pre-fix baseline failures and exit 0 for CI baseline capture (failures stay FAILED in report)
python3 tests/e2e/run_e2e.py --suite all --baseline-mode --allow-baseline-failures --json-out TestResults/e2e/baseline.json

# Keep ephemeral containers running for manual inspection
python3 tests/e2e/run_e2e.py --suite security --keep-stack
```

### Strict vs. Baseline Modes

- **Strict mode (default)**: Enforces 100% pass rate (including `discovery_cleaned == True` in `self_check.client_clean_shutdown` and all `F1`–`F10` assertions). Exits `0` only when all executed tests pass (`ok == true`), or `1` on any failure/error. Post-fix release verification **must** run in strict mode.
- **`--baseline-mode`**: Marks the console summary (`[BASELINE MODE]`) and JSON report (`"baseline_mode": true`, `"metadata": {"mode": "baseline", ...}`), while executing the exact same strict assertions and recording every failure transparently (`"status": "failed"`, full error message, and metadata such as `"discovery_cleaned": false` preserved — never masked as `"passed"`). Still exits `1` on failure unless `--allow-baseline-failures` is also set.
- **`--baseline-mode --allow-baseline-failures`**: Preserves the same transparent failure reporting in console and JSON output, but exits `0` when failures occur so pre-fix baseline captures can record known upstream defects (such as an unpatched M2/M3 `AutomationHost.Stop()` / `Window_Closed` discovery cleanup race) without halting the run. Using `--allow-baseline-failures` without `--baseline-mode` (or `HACKPDM_E2E_BASELINE_MODE=1`) fails fast with exit code `2`.

---

## Adding Tests (`E2E-M2` & `E2E-M3`)

Place `unittest.TestCase` modules (`test_*.py`) under:
- `tests/e2e/security/` (`E2E-M2`: Odoo 16.0 RBAC, ACLs, record rules, injection/input hardening, server RPC invariants)
- `tests/e2e/client/` (`E2E-M3`: Automation Bridge, async UI responsiveness, Shell/Navigation, Auth/Themes, Dependency Graph `N-01`, File Manager, PDM workflows, Tier 3 pairwise, Tier 4 real-world scenarios)

Tag every test class or method with `@tier(1|2|3|4)` and `@feature("F2".."F10")` from `tests.e2e.harness.reporting`, and read active environment configuration via `E2EConfig.from_env_and_args()`.
