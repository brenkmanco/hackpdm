# WyrmPDM (HackPDM)

**Open-source, local-first Product Data Management (PDM) desktop client for CAD & Odoo.**

**WyrmPDM** is the repository for **HackPDM**: a `.NET 10` desktop PDM client (**WinUI 3** on `net10.0-windows10.0.26100.0` as the primary Windows target, alongside cross-platform **Uno Platform Skia Desktop** on `net10.0-desktop` for Linux, macOS, and Windows) backed by a self-hosted **Odoo 16.0** (`hackpdm` addon) and **PostgreSQL 15** server in the companion [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) repository.

---

## Why HackPDM?

- **Focused PDM, not bloated PLM:** Fast check-in, check-out, immutable versioning, and assembly dependency tracking without enterprise overhead.
- **Self-hosted on Linux + Odoo:** Runs on your own Odoo 16.0 + PostgreSQL 15 server with full control over TLS, RBAC, backups, and customization.
- **Native Windows + Cross-Platform .NET 10 Client:** Native WinUI 3 (`net10.0-windows10.0.26100.0`) on Windows, plus Uno Platform Skia Desktop (`net10.0-desktop`) for Linux, macOS, and cross-platform development.
- **No per-seat licensing:** Client and tooling are licensed under [GNU GPL-3.0](LICENSE); the companion Odoo `hackpdm` addon is licensed under `LGPL-3`.

## Key Features

- **Vault File Manager:** Shallow, on-demand merged local + remote folder tree (`GetDirectSubdirectoriesAsync` / `HasUnrealizedChildren` with full-tree load on filter), flat and grouped entry table views with theme-aware alternating row tinting, dockable/detachable panes, customizable Material themes, real-time local `FileSystemWatcher` updates, and status color coding.
- **SolidWorks & CAD Dependency Tracking:** Scans SolidWorks references, previews, and custom properties via the cross-platform pure-C# `SwFileReader` / `SwStreamStore` (supporting OLE pre-2015 and 2015+ chunked formats with on-demand file-backed streaming above 4 MiB; optional opt-in `SWDocMgr` COM interop on Windows is disabled by default), supports batched **Check Out** and atomic multi-file commits (`hp.pdm.commit` / `hp.upload`), and resolves recursive dependencies on **Get Latest** and **Check Out**.
- **Interactive Dependency Graph:** Inspect **Where Used** (parents) and **Dependents** (children) with Sugiyama layered graph layout and off-thread rasterized link rendering before modifying shared parts.
- **Previews & Custom Thumbnails:** Inline image previews, detachable Picture-in-Picture (`PipWindow`) preview, and custom preview uploads (PNG/JPEG/BMP/GIF/WebP up to 4 MiB).
- **Verified Automatic Updates:** Evaluates Schema-1 multi-platform `hp.settings.client_releases_json` (`DefaultEdition = "lite"`, per-RID packages) with legacy scalar fallbacks (`client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`) and GitHub Releases fallback, performing streaming SHA-256 verification before launching any Windows installer or opening cross-platform `.tar.gz` update archives.
- **Production Operations & Automation:** HTTPS JSON-RPC client with streaming chunk transfers, serialized `PdmOperationLock` / `OpRunner` pipelines, fail-closed OS keychains (`CrossPlatformCredentialManager`: Windows Credential Manager, macOS Security Keychain, Linux `libsecret` Secret Service) with session-only in-memory fallback (`HACKPDM_CREDENTIAL_STORE=memory`; credentials are never written to disk), Odoo API key support, 3-tier RBAC (`Viewer` / `Engineer` / `Administrator`), redacted rolling logs & crash dumps, and an 87-command local NDJSON automation bridge (`HACKPDM_AUTOMATION=1`).

---

## Prerequisites

| Component | Requirement | Notes |
| :--- | :--- | :--- |
| **Client Build / Runtime** | [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.103`, `Uno.Sdk` `6.7.30`) | Pinned in [`global.json`](global.json); single version source in [`Directory.Build.props`](Directory.Build.props) (`HackPdmVersion = 1.1.0`). Self-contained releases require no preinstalled .NET runtime. |
| **Server** | **Odoo 16.0** + **PostgreSQL 15** | Runs [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) (`addons/hackpdm`, `16.0.1.2.0`) behind a TLS reverse proxy (Caddy or nginx). |
| **Containers** | **Docker** & Docker Compose | Used for production Odoo deployment and live integration tests via [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo). |
| **SolidWorks (Optional)** | SolidWorks Document Manager (`SWDocMgr`) | Not bundled; disabled by default (`EnableSwDocMgr=false`). Cross-platform `SwFileReader` works without SolidWorks installed. Developers with a licensed PIA may opt in locally by supplying `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll` and passing `-p:EnableSwDocMgr=true`. |

---

## Getting Started

### 1. Install the Client (End Users)

Download the latest release from [GitHub Releases](https://github.com/moonxbears/wyrmpdm/releases):

- **Windows (`x64`):** Run `HackPDM-<version>-win-x64-setup.exe` (installs per-user under `%LOCALAPPDATA%\Programs\HackPDM`; no local Administrator rights required).
- **Linux (`x64`):** Extract `HackPDM-<version>-linux-x64.tar.gz`, then run `./install-desktop-entry.sh` from the extracted `HackPDM/` directory to add HackPDM to your application menu.
- **macOS (`arm64` / `x64`):** Extract `HackPDM-<version>-osx-<arch>.tar.gz` and launch `HackPDM.app`.

See the [Engineer Quick-Start Guide](docs/ENGINEER_QUICKSTART.md) for first-time setup, Odoo API keys, and daily CAD workflows.

### 2. Deploy the Odoo 16.0 Backend (Administrators)

The Odoo 16.0 `hackpdm` server addon (`LGPL-3`), Docker Compose stack, TLS proxy templates, backup/restore scripts, release publisher, and server tests live in the external companion repository [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) (not in `wyrmpdm`; CI and optional local checkouts place it under gitignored `deps/odoo/`). Mount and install **only** `addons/hackpdm` (never `hackpdm_test`) behind TLS (Caddy or nginx):

```bash
git clone https://github.com/moonxbears/wyrmpdm-odoo.git
cd wyrmpdm-odoo/deploy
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

See the [`wyrmpdm-odoo` deploy README](https://github.com/moonxbears/wyrmpdm-odoo/blob/main/deploy/README.md) and the [Administrator Runbook](docs/ADMIN_RUNBOOK.md) for bare-metal setup, RBAC hardening, backups, and monitoring.

### 3. Build, Run & Test from Source (Contributors)

Windows WinUI 3 (`net10.0-windows10.0.26100.0`) is the primary Windows development, testing, and shipping target; `net10.0-desktop` (Uno Skia Desktop) provides cross-platform support on Linux, macOS, and Windows:

```bash
# Build primary native Windows WinUI 3 target (Windows only)
dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64

# Run primary native Windows WinUI 3 client from source
dotnet run --project Src/HackPDM/HackPDM.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64

# Build cross-platform Uno Skia Desktop (Linux / macOS / Windows)
dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-desktop

# Run cross-platform Uno Skia Desktop from source
dotnet run --project Src/HackPDM/HackPDM.csproj -f net10.0-desktop

# Run offline unit tests (74 test files; excludes live-Odoo integration tests)
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release --filter "FullyQualifiedName!~Integration"
```

To run the Odoo 16.0 server addon tests or build the Odoo CI container, see [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo).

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

Pushing a version tag (`vX.Y.Z`) or dispatching [`.github/workflows/release.yml`](.github/workflows/release.yml) runs [`.github/workflows/odoo-integration.yml`](.github/workflows/odoo-integration.yml) (live Odoo 16.0 integration tests against `moonxbears/wyrmpdm-odoo` pinned to commit `6af970946ac1d92ed312c64e447762b0638c33c2`), [`.github/workflows/windows-release.yml`](.github/workflows/windows-release.yml) (`net10.0-windows10.0.26100.0` self-contained `win-x64` zip + Inno Setup 6.4.3 installer, optionally signed and enforceable via `REQUIRE_WINDOWS_SIGNING=true`), and [`.github/workflows/desktop-release.yml`](.github/workflows/desktop-release.yml) (`net10.0-desktop` self-contained `.tar.gz` archives for `linux-x64`, `osx-arm64`, and `osx-x64`, with optional macOS Developer ID signing and notarization) in parallel. Only after all three succeed does `release.yml` publish a single GitHub Release with all `.sha256` checksums; for stable tags (when `ODOO_URL`, `ODOO_DB`, `ODOO_USER`, and `ODOO_PASSWORD` secrets are configured), the `rollout-odoo` job sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` (`6af970946ac1d92ed312c64e447762b0638c33c2`) into `deps/odoo/` and updates Odoo's `hp.settings` (`win-x64` with `--update-legacy-scalars`, plus `linux-x64`, `osx-arm64`, and `osx-x64` in `client_releases_json`) automatically. Maintainers can also push or roll back any published release manually via [`.github/workflows/rollout-update.yml`](.github/workflows/rollout-update.yml).

See the [Release & Update Rollout Guide](docs/RELEASING.md) for signing, rollout modes, and rollback details.

---

## Documentation Index

| Document | Audience | Contents |
| :--- | :--- | :--- |
| [CODEBASE_MAP.md](CODEBASE_MAP.md) | Developers | Complete file-by-file architectural reference (name, purpose, responsibilities, callers, callees) |
| [ARCHITECTURE.md](ARCHITECTURE.md) | Developers | High-level system architecture, layering, SRP breakdown, core flows, threading, and platform constraints |
| [API.md](API.md) | Developers | `HackPDM.Core` APIs, client rule/service contracts, and expected `wyrmpdm-odoo` (`16.0.1.2.0`) RPC contracts |
| [AGENTS.md](AGENTS.md) | AI Agents & Contributors | Engineering contract, boundaries, style, concurrency, and test rules |
| [docs/ENGINEER_QUICKSTART.md](docs/ENGINEER_QUICKSTART.md) | Engineers | Client installation, first-time setup, daily SolidWorks workflow, updates, and diagnostics |
| [docs/ADMIN_RUNBOOK.md](docs/ADMIN_RUNBOOK.md) | Administrators | Production topology, RBAC/guards, `hp.settings`, migrations, backups, healthchecks, and log analysis |
| [docs/RELEASING.md](docs/RELEASING.md) | Maintainers & Admins | Versioning, Windows/Desktop CI workflows, code signing, `publish_client_release.py`, and auto-updater |
| [docs/AUTOMATION.md](docs/AUTOMATION.md) | Integrators & QA | Local NDJSON JSON-RPC 2.0 automation bridge, discovery, 87-command catalog, events, and plugin API |
| [Odoo Server (`wyrmpdm-odoo`)](https://github.com/moonxbears/wyrmpdm-odoo) | DevOps / Admins | External Odoo 16.0 `hackpdm` addon, Docker Compose & bare-metal deployment, TLS reverse proxies, and server security tests |
| [docs/analysis/PRODUCTION_AUDIT_REPORT.md](docs/analysis/PRODUCTION_AUDIT_REPORT.md) | Maintainers & Auditors | Production readiness audit, remediated findings, and current verification posture |
| [docs/analysis/AUDIT_REPORT.md](docs/analysis/AUDIT_REPORT.md) | Maintainers & Auditors | Current codebase audit summary and status reconciliation |

---

## License

HackPDM (`Src/`) is licensed under the [GNU General Public License v3.0](LICENSE). The companion Odoo addon in [`moonxbears/wyrmpdm-odoo`](https://github.com/moonxbears/wyrmpdm-odoo) declares `LGPL-3` in its manifest.
