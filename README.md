# WyrmPDM (HackPDM)

**Open-source, local-first Product Data Management (PDM) desktop client for CAD & Odoo.**

**WyrmPDM** is the repository for **HackPDM**: a cross-platform `.NET 10` desktop PDM client (**WinUI 3** on Windows; **Uno Platform Skia Desktop** on Windows, Linux, and macOS) backed by a self-hosted **Odoo 16.0** (`hackpdm` addon) and **PostgreSQL 15** server.

---

## Why HackPDM?

- **Focused PDM, not bloated PLM:** Fast check-in, check-out, immutable versioning, and assembly dependency tracking without enterprise overhead.
- **Self-hosted on Linux + Odoo:** Runs on your own Odoo 16.0 + PostgreSQL 15 server with full control over TLS, RBAC, backups, and customization.
- **Cross-platform .NET 10 desktop client:** Native WinUI 3 on Windows and Uno Platform Skia Desktop on Windows, Linux, and macOS.
- **No per-seat licensing:** Client and tooling are licensed under [GNU GPL-3.0](LICENSE); the Odoo `hackpdm` addon is licensed under `LGPL-3`.

## Key Features

- **Vault File Manager:** Merged local + remote directory tree, grouped/flat entry table views, dockable/detachable panes, customizable Material themes, real-time local `FileSystemWatcher` updates, and status color coding.
- **SolidWorks & CAD Dependency Tracking:** Scans SolidWorks references and custom properties via the cross-platform pure-C# `SwFileReader` (with optional `SWDocMgr` COM interop on Windows), stages atomic multi-file commits (`hp.pdm.commit` / `hp.upload`), and resolves recursive dependencies on **Get Latest** and **Check Out**.
- **Interactive Dependency Graph:** Inspect **Where Used** (parents) and **Dependents** (children) with Sugiyama layered graph layout and rasterized link rendering before modifying shared parts.
- **Previews & Custom Thumbnails:** Inline image previews, detachable Picture-in-Picture (`PipWindow`) preview, and custom preview uploads (PNG/JPEG/BMP/GIF/WebP up to 4 MiB).
- **Verified Automatic Updates:** Server-enforced compatibility ranges (`client_version`), soft/recommended update prompts (`client_latest_version`), streaming SHA-256 verification before launching any installer, and on-demand checks in **Settings -> About & Updates**.
- **Production Operations & Automation:** HTTPS JSON-RPC client, OS keychain + DPAPI credential stores, Odoo API key support, 3-tier RBAC (`Viewer` / `Engineer` / `Administrator`), redacted rolling logs & crash dumps, and a local NDJSON automation bridge (`HACKPDM_AUTOMATION=1`).

---

## Prerequisites

| Component | Requirement | Notes |
| :--- | :--- | :--- |
| **Client Build / Runtime** | [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.103`, `Uno.Sdk` `6.7.30`) | Pinned in [`global.json`](global.json); self-contained releases require no preinstalled .NET runtime for end users. |
| **Server** | **Odoo 16.0** + **PostgreSQL 15** | Runs `Odoo/addons/hackpdm` (`16.0.1.2.0`) with `python-magic` / `libmagic1` behind a TLS reverse proxy (Caddy or nginx). |
| **Containers** | **Docker** & Docker Compose | Used for production Odoo deployment ([`Odoo/deploy/docker-compose.prod.yml`](Odoo/deploy/docker-compose.prod.yml)) and ephemeral E2E tests ([`tests/e2e/`](tests/e2e/README.md)). *(Root [`docker-compose.yaml`](docker-compose.yaml) is an optional local **Penpot** stack for UI design sync, not Odoo.)* |
| **SolidWorks (Optional)** | SolidWorks Document Manager (`SWDocMgr`) | Optional on Windows via `SolidWorks.Interop.swdocumentmgr.dll`; cross-platform `SwFileReader` works without SolidWorks installed. |

---

## Getting Started

### 1. Install the Client (End Users)

Download the latest release from [GitHub Releases](https://github.com/moonxbears/wyrmpdm/releases):

- **Windows (`x64`):** Run `HackPDM-<version>-win-x64-setup.exe` (installs per-user under `%LOCALAPPDATA%\Programs\HackPDM`; no local Administrator rights required).
- **Linux (`x64`):** Extract `HackPDM-<version>-linux-x64.tar.gz`, then run `./install-desktop-entry.sh` from the extracted `HackPDM/` directory to add HackPDM to your application menu.
- **macOS (`arm64` / `x64`):** Extract `HackPDM-<version>-osx-<arch>.tar.gz` and launch `HackPDM`.

See the [Engineer Quick-Start Guide](docs/ENGINEER_QUICKSTART.md) for first-time setup, Odoo API keys, and daily CAD workflows.

### 2. Deploy the Odoo 16.0 Backend (Administrators)

Mount and install **only** `Odoo/addons/hackpdm` (never `hackpdm_test`) behind TLS (Caddy or nginx):

```bash
cd Odoo/deploy
cp .env.example .env
chmod 600 .env
# Edit .env with your HACKPDM_DOMAIN, ODOO_DB, and strong POSTGRES_PASSWORD / ODOO_ADMIN_PASSWD

# 1. Start PostgreSQL and initialize the database with hackpdm (no demo data)
docker compose -f docker-compose.prod.yml up -d postgres
docker compose -f docker-compose.prod.yml run --rm odoo \
  odoo -d "$ODOO_DB" -i hackpdm --without-demo=all --stop-after-init

# 2. Start Odoo + Caddy TLS reverse proxy
docker compose -f docker-compose.prod.yml up -d --build
```

See [`Odoo/deploy/README.md`](Odoo/deploy/README.md) and the [Administrator Runbook](docs/ADMIN_RUNBOOK.md) for bare-metal setup, RBAC hardening, backups, and monitoring.

### 3. Build, Run & Test from Source (Contributors)

```bash
# Build cross-platform Uno Skia Desktop (Windows / Linux / macOS)
dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-desktop

# Build native Windows WinUI 3 (Windows only)
dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64

# Run the cross-platform desktop client from source
dotnet run --project Src/HackPDM/HackPDM.csproj -f net10.0-desktop

# Run offline unit tests (excludes live-Odoo integration tests)
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj --filter "FullyQualifiedName!~Integration"

# Run Penpot design-sync tooling tests
dotnet test tools/WyrmpdmSync.Tests/WyrmpdmSync.Tests.csproj

# Run opaque-box E2E tests (Python 3.12+ stdlib unittest + Docker; see tests/e2e/README.md)
python3 tests/e2e/run_e2e.py --suite self-check --json-out TestResults/e2e/self-check.json
python3 tests/e2e/run_e2e.py --suite all --tier all --json-out TestResults/e2e/report.json
```

To run the Odoo 16.0 server addon test suite directly against an Odoo container (`Odoo/ci`):

```bash
docker build -t hackpdm-odoo:16.0 Odoo/ci
odoo -d hackpdm_tests -i hackpdm --without-demo=all --test-enable --test-tags /hackpdm --stop-after-init
```

---

## Client Status Codes

| Icon | Code | Meaning |
| :---: | :---: | :--- |
| — | **Ok** | Local copy matches the latest server version (checksum match) |
| <img src="./Src/HackPDM/Assets/StatusIcons/cm.png" width="20" alt="cm" /> | **Cm** | Checked out to **Me** (writable; ready to edit and commit) |
| <img src="./Src/HackPDM/Assets/StatusIcons/co.png" width="20" alt="co" /> | **Co** | Checked out to **Other** (read-only until released) |
| <img src="./Src/HackPDM/Assets/StatusIcons/lm.png" width="20" alt="lm" /> | **Lm** | **Local Modification** (differs from server; check out before committing) |
| <img src="./Src/HackPDM/Assets/StatusIcons/nv.png" width="20" alt="nv" /> | **Nv** | **Newer Remote Version** available (run **Get Latest**) |
| <img src="./Src/HackPDM/Assets/StatusIcons/lo.png" width="20" alt="lo" /> | **Lo** | **Local Only** (not yet committed to the vault) |
| <img src="./Src/HackPDM/Assets/StatusIcons/ro.png" width="20" alt="ro" /> | **Ro** | **Remote Only** (exists in vault; not downloaded locally) |
| <img src="./Src/HackPDM/Assets/StatusIcons/if.png" width="20" alt="if" /> | **If** | **Ignore Filter** matched (excluded from commits) |
| <img src="./Src/HackPDM/Assets/StatusIcons/ft.png" width="20" alt="ft" /> | **Ft** | **No Remote File Type** registered on the server |
| <img src="./Src/HackPDM/Assets/StatusIcons/dt.png" width="20" alt="dt" /> | **Dt** | **Deleted** logically on the server (can be restored) |
| <img src="./Src/HackPDM/Assets/StatusIcons/ds.png" width="20" alt="ds" /> | **Ds** | **Destroyed** permanently |

---

## Automatic Releases & Update Rollouts

Pushing a version tag (`vX.Y.Z`) triggers `.github/workflows/windows-release.yml` and `.github/workflows/desktop-release.yml` to build, test, package, and generate `.sha256` checksums for Windows, Linux, and macOS on GitHub Releases. For stable tags (and when `ODOO_URL`, `ODOO_DB`, `ODOO_USER`, and `ODOO_PASSWORD` secrets are configured), the `rollout-odoo` job updates Odoo's `hp.settings` automatically so connected clients receive verified update prompts.

See the [Release & Update Rollout Guide](docs/RELEASING.md) for signing, rollout modes, and rollback details.

---

## Documentation Index

| Document | Audience | Contents |
| :--- | :--- | :--- |
| [CODEBASE_MAP.md](CODEBASE_MAP.md) | Developers | Complete file-by-file architectural reference (name, purpose, responsibilities, callers, callees) |
| [ARCHITECTURE.md](ARCHITECTURE.md) | Developers | High-level system architecture, layering, SRP breakdown, core flows, threading, and platform constraints |
| [API.md](API.md) | Developers | `HackPDM.Core` APIs, application services, and Odoo 16.0 `hackpdm` models & RPC contracts |
| [ROADMAP.md](ROADMAP.md) | Maintainers & Designers | UI/Material theming roadmap, Penpot alignment milestones, and platform rendering decisions |
| [docs/ENGINEER_QUICKSTART.md](docs/ENGINEER_QUICKSTART.md) | Engineers | Client installation, first-time setup, daily SolidWorks workflow, updates, and diagnostics |
| [docs/ADMIN_RUNBOOK.md](docs/ADMIN_RUNBOOK.md) | Administrators | Production topology, RBAC/guards, `hp.settings`, migrations, backups, healthchecks, and log analysis |
| [docs/RELEASING.md](docs/RELEASING.md) | Maintainers & Admins | Versioning, Windows/Desktop CI workflows, code signing, `publish_client_release.py`, and auto-updater |
| [docs/AUTOMATION.md](docs/AUTOMATION.md) | Integrators & QA | Local NDJSON JSON-RPC 2.0 automation bridge, discovery, command catalog, events, and plugin API |
| [Odoo/deploy/README.md](Odoo/deploy/README.md) | DevOps / Admins | Docker Compose & bare-metal Odoo 16.0 deployment, TLS reverse proxies, and security hardening |
| [tests/e2e/README.md](tests/e2e/README.md) | QA & Contributors | Opaque-box E2E harness (`run_e2e.py`), ephemeral Docker stack, security/client tiers, and strict vs. baseline mode |
| [design/README.md](design/README.md) | Designers & Developers | Bidirectional Penpot design sync via `tools/WyrmpdmSync` (`wyrmpdm-sync`) |
| [docs/analysis/PRODUCTION_AUDIT_REPORT.md](docs/analysis/PRODUCTION_AUDIT_REPORT.md) | Maintainers & Auditors | Production hardening, SRP/async UI remediation, Odoo 16.0 ORM security audit, and verification report |

---

## License

HackPDM (`Src/`, `tools/`, `tests/`) is licensed under the [GNU General Public License v3.0](LICENSE). The Odoo addon (`Odoo/addons/hackpdm/`) declares `LGPL-3` in [`__manifest__.py`](Odoo/addons/hackpdm/__manifest__.py).
