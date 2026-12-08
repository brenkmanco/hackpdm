# Publishing & Automatic Update Rollout Guide

HackPDM derives its version from a single source ([`Directory.Build.props`](../Directory.Build.props) or git tags), builds signed/checksummed installers and cross-platform archives via GitHub Actions, and rolls out updates to workstations through Odoo `hp.settings` and GitHub Releases.

---

## 1. Versioning

- Default development version is defined in [`Directory.Build.props`](../Directory.Build.props): `<HackPdmVersion>1.1.0</HackPdmVersion>`.
- This single property stamps:
  - `Version` & `InformationalVersion` (`X.Y.Z`)
  - `AssemblyVersion` & `FileVersion` (`X.Y.Z.0`)
  - `ApplicationDisplayVersion` (`X.Y.Z`)
- Release builds override it via `-p:HackPdmVersion=X.Y.Z` derived from git tags matching `vX.Y.Z` (or `vX.Y.Z-rc1` for prereleases—the `X.Y.Z` numeric prefix is stamped onto binaries and packages).
- Note: [`Src/HackPDM/Package.appxmanifest`](../Src/HackPDM/Package.appxmanifest) holds MSIX identity metadata (`Version="1.0.0.0"`), whereas release workflows publish unpackaged self-contained builds (`-p:WindowsPackageType=None`) packaged with Inno Setup and `.tar.gz`/`.zip`.

---

## 2. Cutting a Release

```bash
git tag v1.2.0
git push origin v1.2.0
```

Pushing any `v*` tag triggers two release workflows in parallel:

### 1. Windows Release ([`.github/workflows/windows-release.yml`](../.github/workflows/windows-release.yml))
1. **Unit tests:** Runs `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release` (live `[OdooFact]` tests self-skip when `ODOO_*` env vars are unset).
2. **Publish:** Builds self-contained `win-x64` (`net10.0-windows10.0.26100.0`, `-p:WindowsPackageType=None`, `-p:HackPdmVersion=X.Y.Z`) and verifies `HackPDM.exe` `FileVersion == X.Y.Z.0`.
3. **Authenticode Signing (when cert secrets are set):** Signs `HackPDM.exe` and `HackPDM*.dll` with SHA-256 (`signtool.exe sign /fd sha256 /tr http://timestamp.digicert.com /td sha256`) and verifies via `signtool.exe verify /pa /v`.
4. **Inno Setup Installer:** Installs Inno Setup and compiles [`installer/HackPDM.iss`](../installer/HackPDM.iss) (`PrivilegesRequired=lowest`, installs per-user into `{localappdata}\Programs\HackPDM`, `CloseApplications=yes`, `RestartApplications=no`) to produce `HackPDM-X.Y.Z-win-x64-setup.exe`. If cert secrets are set, signs and verifies the setup executable as well.
5. **Zip & SHA-256 Checksums:** Creates `HackPDM-X.Y.Z-win-x64.zip` and writes lowercase `<sha256>  <filename>` `.sha256` files for every artifact.
6. **`release` job:** Uploads `HackPDM-X.Y.Z-win-x64-setup.exe`, `HackPDM-X.Y.Z-win-x64.zip`, and both `.sha256` files to the GitHub Release via `softprops/action-gh-release@v2`.
7. **`rollout-odoo` job (stable tags only):** Runs when the tag does **not** contain `-` (i.e. skips prereleases like `v1.2.0-rc1`) and all four `ODOO_*` secrets are set. Downloads the Windows artifact checksum and runs `Odoo/deploy/publish_client_release.py` to update Odoo's `hp.settings`.

### 2. Linux & macOS Desktop Release ([`.github/workflows/desktop-release.yml`](../.github/workflows/desktop-release.yml))
1. **Matrix:** Runs on `ubuntu-latest` (`linux-x64`), `macos-14` (`osx-arm64`), and `macos-13` (`osx-x64`).
2. **Unit tests & Publish:** Runs `HackPDM.Tests` in `Release`, then publishes self-contained `net10.0-desktop` builds (`-p:HackPdmVersion=X.Y.Z`).
3. **Linux Desktop Entry:** For `linux-x64`, copies [`packaging/linux/hackpdm.desktop`](../packaging/linux/hackpdm.desktop) and [`packaging/linux/install-desktop-entry.sh`](../packaging/linux/install-desktop-entry.sh) into `publish/HackPDM/`. Running `./install-desktop-entry.sh` installs the launcher into `${XDG_DATA_HOME:-$HOME/.local/share}/applications/hackpdm.desktop` and icon into `${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps/hackpdm.png`.
4. **Archive & SHA-256:** Creates `HackPDM-X.Y.Z-<rid>.tar.gz` (extracting to `HackPDM/`) and `.tar.gz.sha256`, and attaches them to the same GitHub Release on `v*` tags.

### CI Integration Gate ([`.github/workflows/odoo-integration.yml`](../.github/workflows/odoo-integration.yml))
Runs on pushes/PRs touching `Odoo/**`, `Src/**`, `global.json`, or `Directory.Build.props`. Spins up `postgres:15` + `Odoo/ci` (`hackpdm-odoo:16.0`), runs Odoo addon tests (`TestSafeguards`, `TestServerFunctions`), seeds smoke data (`Odoo/ci/seed_smoke_data.py`), executes live `HackPDM.Tests`, and runs `HackPDM` (`-p:EnableSmokeTests=true`, `HACKPDM_SMOKE_TEST=1`) under `xvfb-run`.

---

## 3. Repository Secrets & Variables

Configure these under **GitHub Repository -> Settings -> Secrets and variables -> Actions**:

### Code Signing (Optional, Recommended for Windows)
| Secret | Purpose |
| :--- | :--- |
| `WINDOWS_CERT_PFX_BASE64` | Base64-encoded Authenticode `.pfx` certificate |
| `WINDOWS_CERT_PASSWORD` | Password for the `.pfx` certificate |

### Automatic Odoo Update Rollout (Optional)
| Name | Kind | Purpose |
| :--- | :--- | :--- |
| `ODOO_URL` | Secret | Production Odoo URL (e.g., `https://pdm.example.com`) |
| `ODOO_DB` | Secret | Odoo database name |
| `ODOO_USER` | Secret | Odoo administrator login |
| `ODOO_PASSWORD` | Secret | Odoo administrator password or API key |
| `CLIENT_VERSION_RULE` | Variable | Rollout policy on stable tag push: `soft` (default), `min`, `exact`, or a custom range (e.g., `>=1.2.0, <2.0.0`) |

If any of the four `ODOO_*` secrets is unset, `rollout-odoo` skips cleanly and the GitHub Release still succeeds.

---

## 4. Rollout Policies & `publish_client_release.py`

Odoo's `hp.settings` records control how connected desktop clients react to a release:

| `hp.settings` Key | Behavior |
| :--- | :--- |
| `client_version` | **Hard compatibility gate.** Supported formats in [`ClientUpdate.CheckVersion`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs): exact (`1.2.0`), comparator clauses separated by `,` or `;` (`>=1.2.0, <2.0.0`, `<=1.3.0`, `==1.2.0`), or inclusive hyphen range (`1.1.0 - 1.3.0`). Clients outside this range are denied login. |
| `client_latest_version` | **Soft/recommended version** (e.g., `1.2.0`). Must itself satisfy `client_version` (validated by [`UpdatePolicyLogic.ResolveServerUpdateInfo`](../Src/HackPDM/Login/UpdatePolicyLogic.cs)). Compatible older clients can log in and receive one non-blocking prompt per session. |
| `client_download_url` | `https://` URL or UNC network share (`\\server\share\...`). Note: `ClientUpdate.DownloadInstallerAsync` also supports `http://` and `file://`, whereas `publish_client_release.py` restricts URLs to `https://` or UNC paths for production safety. |
| `client_download_sha256` | Required 64-character lowercase SHA-256 hex digest. Downloads failing SHA-256 verification are deleted immediately and never executed. |

### Rollout Modes in CI (`windows-release.yml` & `rollout-update.yml`)
Given tag `vMAJOR.MINOR.PATCH` (`VERSION=X.Y.Z`):
- `soft` *(default)*: sets `client_version` to `>=<MAJOR>.0.0, <<MAJOR+1>.0.0` (e.g., `>=1.0.0, <2.0.0`) and `client_latest_version` to `X.Y.Z`.
- `mandatory` (`min` in `CLIENT_VERSION_RULE`): sets `client_version` to `>=X.Y.Z, <<MAJOR+1>.0.0`.
- `exact`: sets `client_version` to `X.Y.Z`.
- `custom`: uses the exact range string supplied in `custom_version_rule` / `CLIENT_VERSION_RULE`.

> [!NOTE]
> The automated `rollout-odoo` and `rollout-update.yml` workflows set `client_download_url` and `client_download_sha256` to the Windows setup artifact (`HackPDM-X.Y.Z-win-x64-setup.exe`). In mixed Windows + Linux/macOS environments, keep `client_version` permissive and instruct Linux/macOS users to check **Settings -> About & Updates** (or GitHub Releases) when an `.exe` URL is configured on Odoo, or leave `client_download_url` unset so the client falls back to GitHub Releases per-platform assets.

---

## 5. Manual Rollout or Rollback

### Option A: GitHub Actions UI (Recommended)
Run **Actions -> Roll out client update to Odoo -> Run workflow** ([`.github/workflows/rollout-update.yml`](../.github/workflows/rollout-update.yml)):
- **`tag`**: Published 3-part release tag (e.g., `v1.2.0` to roll forward, `v1.1.0` to roll back).
- **`rollout_mode`**: `soft`, `mandatory`, `exact`, or `custom`.
- **`custom_version_rule`**: Required when `rollout_mode` is `custom`.

### Option B: CLI Helper ([`Odoo/deploy/publish_client_release.py`](../Odoo/deploy/publish_client_release.py))
Connects via Odoo XML-RPC (`/xmlrpc/2/common` and `/xmlrpc/2/object`) to upsert `hp.settings`:

```bash
ODOO_URL=https://pdm.example.com ODOO_DB=hackpdm_prod ODOO_USER=admin ODOO_PASSWORD=<api-key-or-pw> \
  python3 Odoo/deploy/publish_client_release.py \
  ">=1.1.0, <2.0.0" \
  "https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-1.2.0-win-x64-setup.exe" \
  "<64-char-lowercase-sha256>" \
  --latest-version "1.2.0"
```

---

## 6. Client Auto-Updater Internals ([`HackUpdater.cs`](../Src/HackPDM/Login/HackUpdater.cs), [`ClientUpdate.cs`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs))

1. **Login Check (`ProfileManagerViewModel` -> `HackUpdater.EnsureUpdatedAsync`):**
   - Evaluates `ClientUpdate.Current` against Odoo's `hp.settings.client_version`.
   - If outside range (mandatory), denies login and prompts to download/install if `client_download_url` and `client_download_sha256` are valid.
   - If inside range and `ClientUpdate.IsOutdated(Current, client_latest_version)`, logs in and shows a non-blocking update dialog once per session.
2. **On-Demand Check (`AboutUpdatesViewModel` -> `HackUpdater.CheckForUpdateAsync`):**
   - Available under **Settings -> About & Updates -> Check for Updates**.
   - Queries Odoo `hp.settings` first; if no server update applies, queries `https://api.github.com/repos/moonxbears/wyrmpdm/releases/latest`, matching the platform asset (`-win-x64-setup.exe`, `-linux-x64.tar.gz`, `-osx-arm64.tar.gz`, or `-osx-x64.tar.gz`) and its `.sha256` file.
3. **Download, Verification & Install (`ClientUpdate.DownloadInstallerAsync`):**
   - Streams download into `<temp>/hackpdm-update-<guid>/<file>.download` while computing SHA-256 incrementally (`IncrementalHash`). On mismatch or error, deletes the partial file and aborts.
   - **Windows:** Launches the verified `.exe` with `/CLOSEAPPLICATIONS`, awaits `HackApp.ShutdownForUpdateAsync` (capturing window layouts, flushing `UIStorage`, stopping `AutomationHost`, disposing `LocalFileWatcher`, flushing `HackLogger`), and exits (`Environment.Exit(0)`).
   - **Linux / macOS:** Opens the folder containing the verified `.tar.gz` and prompts the user to close HackPDM and extract/install the archive manually.
