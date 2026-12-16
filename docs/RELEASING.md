# Publishing & Automatic Update Rollout Guide

HackPDM derives its version from a single source ([`Directory.Build.props`](../Directory.Build.props) or git tags), builds signed/checksummed installers and cross-platform archives via GitHub Actions, and rolls out updates to workstations through Odoo `hp.settings` (`client_releases_json` + legacy scalars) and GitHub Releases.

---

## 1. Versioning & Toolchain

- Toolchain pins in [`global.json`](../global.json): `.NET SDK 10.0.103` (`rollForward: latestFeature`, `allowPrerelease: true`) and `Uno.Sdk 6.7.30`. [`HackPDM.sln`](../HackPDM.sln) builds `Src/HackPDM`, `Src/HackPDM.Core`, and `Src/HackPDM.Tests`; [`Src/HackPDM/HackPDM.csproj`](../Src/HackPDM/HackPDM.csproj) targets `net10.0-windows10.0.26100.0;net10.0-desktop` (`PublishReadyToRun=True` in non-Debug builds, `WindowsAppSDKSelfContained=true` on Windows, conditional `Platform` defaulting to `x64`, and `WindowsPackageType=None` defaulted on Windows when unset).
- Default development version is defined in [`Directory.Build.props`](../Directory.Build.props): `<HackPdmVersion>1.1.0</HackPdmVersion>` (with `<LangVersion>14</LangVersion>`).
- This single property stamps:
  - `Version` & `InformationalVersion` (`X.Y.Z`)
  - `AssemblyVersion` & `FileVersion` (`X.Y.Z.0`)
  - `ApplicationDisplayVersion` (`X.Y.Z`)
- Release builds override it via `-p:HackPdmVersion=X.Y.Z` derived from git tags matching `vX.Y.Z` (or `vX.Y.Z-rc1` for prereleases—the `X.Y.Z` numeric prefix is stamped onto binaries and packages).
- Note: [`Src/HackPDM/Package.appxmanifest`](../Src/HackPDM/Package.appxmanifest) holds MSIX identity metadata (`Version="1.0.0.0"`), whereas [`Src/HackPDM/HackPDM.csproj`](../Src/HackPDM/HackPDM.csproj) defaults `WindowsPackageType=None` on Windows when unset and release workflows publish unpackaged self-contained builds (`-p:WindowsPackageType=None`) packaged with Inno Setup and `.tar.gz`/`.zip`.

---

## 2. Cutting a Release

```bash
git tag v1.2.0
git push origin v1.2.0
```

Pushing any `v*` tag triggers two release workflows in parallel:

### 1. Windows Release ([`.github/workflows/windows-release.yml`](../.github/workflows/windows-release.yml))
Also runs on pushes/PRs touching `Src/**`, `installer/**`, `global.json`, `Directory.Build.props`, or `.github/workflows/windows-release.yml`, and on `workflow_dispatch`:
1. **Unit tests:** Runs `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release -p:HackPdmVersion=${{ env.HACKPDM_VERSION }} --logger "trx;LogFileName=windows-tests.trx" --results-directory TestResults` (live `[OdooFact]` tests self-skip when `ODOO_*` env vars are unset; they run in `odoo-integration.yml`).
2. **Publish:** Builds self-contained `win-x64` (`net10.0-windows10.0.26100.0`, `-p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:SelfContained=true -p:WindowsPackageType=None -p:HackPdmVersion=${{ env.HACKPDM_VERSION }}`) and verifies `HackPDM.exe` `FileVersion == X.Y.Z.0`.
3. **Authenticode Signing (when `WINDOWS_CERT_PFX_BASE64` is set):** Signs `HackPDM.exe` and `HackPDM*.dll` with SHA-256 (`signtool.exe sign /fd sha256 /tr http://timestamp.digicert.com /td sha256`) and verifies via `signtool.exe verify /pa /v`.
4. **Inno Setup Installer:** Installs Inno Setup (`choco install innosetup --no-progress -y`) and compiles [`installer/HackPDM.iss`](../installer/HackPDM.iss) (`PrivilegesRequired=lowest`, installs per-user into `{localappdata}\Programs\HackPDM`, `CloseApplications=yes`, `RestartApplications=no`) to produce `HackPDM-X.Y.Z-win-x64-setup.exe`. If cert secrets are set, signs and verifies the setup executable as well.
5. **Zip & SHA-256 Checksums:** Creates `HackPDM-X.Y.Z-win-x64.zip` and writes lowercase `<sha256>  <filename>` `.sha256` files for every artifact.
6. **`release` job (`v*` tags):** Downloads artifacts and uploads `HackPDM-X.Y.Z-win-x64-setup.exe`, `HackPDM-X.Y.Z-win-x64.zip`, and both `.sha256` files to the GitHub Release via `softprops/action-gh-release@v2`.
7. **`rollout-odoo` job (stable tags only):** Runs when the tag starts with `v` and does **not** contain `-` (skipping prereleases like `v1.2.0-rc1`) and all four `ODOO_*` secrets are set. Sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` (`ref: main`) into `deps/odoo/`, downloads the `hackpdm-*-win-x64` artifact, and executes `python3 deps/odoo/deploy/publish_client_release.py` with `--edition lite --rid win-x64 --latest-version "${VERSION}" --release-notes-url ... --update-legacy-scalars` to update Odoo's `hp.settings`.

### 2. Linux & macOS Desktop Release ([`.github/workflows/desktop-release.yml`](../.github/workflows/desktop-release.yml))
Triggers on `push` (`branches: ["**"]`, `tags: ["v*"]`) and `pull_request` touching `Src/**`, `packaging/linux/**`, `global.json`, `Directory.Build.props`, or `.github/workflows/desktop-release.yml`, as well as `workflow_dispatch`:
1. **`desktop-ci` job (branch pushes & PRs):** Runs on `ubuntu-latest` for non-tag, non-`workflow_dispatch` runs, building `dotnet build Src/HackPDM/HackPDM.csproj -c Release -f net10.0-desktop` and running `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release`.
2. **`build` matrix (`v*` tags & `workflow_dispatch`):** Runs on `ubuntu-latest` (`linux-x64`, `platform: x64`), `macos-14` (`osx-arm64`, `platform: ARM64`), and `macos-15-intel` (`osx-x64`, `platform: x64`).
3. **Unit tests & Publish:** Runs `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release -p:HackPdmVersion=${{ env.HACKPDM_VERSION }}`, then publishes self-contained `net10.0-desktop` builds (`-p:Platform=${{ matrix.platform }} -r ${{ matrix.rid }} --self-contained true -p:HackPdmVersion=${{ env.HACKPDM_VERSION }}`).
4. **Linux Desktop Entry:** For `linux-x64`, copies [`packaging/linux/hackpdm.desktop`](../packaging/linux/hackpdm.desktop) and [`packaging/linux/install-desktop-entry.sh`](../packaging/linux/install-desktop-entry.sh) into `publish/HackPDM/` (`chmod +x`). Running `./install-desktop-entry.sh` installs the launcher into `${XDG_DATA_HOME:-$HOME/.local/share}/applications/hackpdm.desktop` and icon into `${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps/hackpdm.png`.
5. **Archive & SHA-256 (`release` job on `v*` tags):** Creates `HackPDM-X.Y.Z-<rid>.tar.gz` (extracting to `HackPDM/`) and `.tar.gz.sha256`, and attaches them to the same GitHub Release on `v*` tags.

### CI Integration Gate ([`.github/workflows/odoo-integration.yml`](../.github/workflows/odoo-integration.yml))
Runs on pushes/PRs touching `Src/**`, `global.json`, `Directory.Build.props`, or `.github/workflows/odoo-integration.yml`, and on `workflow_dispatch`:
1. Checks out `wyrmpdm` and checks out `moonxbears/wyrmpdm-odoo` (`ref: main`) into `deps/odoo/`.
2. Builds the CI image (`docker build -f deps/odoo/ci/Dockerfile --target ci -t "$ODOO_IMAGE" deps/odoo`) alongside a `postgres:15` service container.
3. Initializes `hackpdm_ci` (`odoo -d "$ODOO_DB" -i hackpdm --without-demo=all --stop-after-init`), starts Odoo on `http://localhost:8069`, and seeds test data (`python3 /opt/hackpdm/seed_smoke_data.py`).
4. Sets up .NET via `global.json` and runs `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj` (executing unit tests plus live `[OdooFact]` JSON-RPC integration tests).

*(Note: Legacy `HackPDM.SmokeTests`, `-p:EnableSmokeTests=true`, `HACKPDM_SMOKE_TEST`, and `Odoo/ci/run_local_smoke.sh` were removed when the Odoo server was split into `moonxbears/wyrmpdm-odoo`.)*

### Local Release Publish Commands
To reproduce the CI publish outputs locally (matching the workflows above):

```bash
# Windows (x64, primary unpackaged self-contained WinUI 3 target)
dotnet publish Src/HackPDM/HackPDM.csproj -c Release -f net10.0-windows10.0.26100.0 \
  -p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:SelfContained=true \
  -p:WindowsPackageType=None -p:HackPdmVersion=1.2.0 -o publish/HackPDM

# Linux / macOS (use -p:Platform=ARM64 for osx-arm64, -p:Platform=x64 for linux-x64 / osx-x64)
dotnet publish Src/HackPDM/HackPDM.csproj -c Release -f net10.0-desktop \
  -p:Platform=<x64|ARM64> -r <rid> --self-contained true \
  -p:HackPdmVersion=1.2.0 -o publish/HackPDM
```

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
| `client_releases_json` | **Schema-1 multi-platform manifest.** Evaluated first by [`ClientUpdate.ResolveServerUpdateInfo`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs): checks `schema == 1`, reads optional `required_version`, and selects the matching package under `editions.lite.packages.<rid>` (with fallback to `editions.full` or other editions providing that RID), falling back to legacy scalar keys if no package applies. |
| `client_version` | **Hard compatibility gate.** Supported formats in [`ClientUpdate.CheckVersion`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs): exact (`1.2.0`), comparator clauses separated by `,` or `;` (`>=1.2.0, <2.0.0`, `<=1.3.0`, `==1.2.0`), or inclusive hyphen range (`1.1.0 - 1.3.0`). Takes precedence over `client_releases_json.required_version` when set; clients outside range are denied login. |
| `client_latest_version` | **Legacy scalar soft/recommended version** (e.g., `1.2.0`). Must satisfy `client_version` (validated by [`UpdateRules.ResolveServerUpdateInfo`](../Src/HackPDM/Login/UpdateRules.cs)). Compatible older clients can log in and receive one non-blocking prompt per session. |
| `client_download_url` | Legacy scalar `https://` URL or UNC network share (`\\server\share\...`). (`ClientUpdate.DownloadInstallerAsync` also handles `http://` and `file://`, whereas `publish_client_release.py` restricts URLs to `https://` or UNC paths for production safety.) |
| `client_download_sha256` | Required 64-character lowercase SHA-256 hex digest. Downloads failing SHA-256 verification are deleted immediately and never executed. |

### Rollout Modes in CI (`windows-release.yml` & `rollout-update.yml`)
Given tag `vMAJOR.MINOR.PATCH` (`VERSION=X.Y.Z`):
- `soft` *(default)*: sets rule to `>=<MAJOR>.0.0, <<MAJOR+1>.0.0` (e.g., `>=1.0.0, <2.0.0`) and `latest_version` to `X.Y.Z`.
- `mandatory` (`min` in `CLIENT_VERSION_RULE`): sets rule to `>=X.Y.Z, <<MAJOR+1>.0.0`.
- `exact`: sets rule to `X.Y.Z`.
- `custom`: uses the exact range string supplied in `custom_version_rule` / `CLIENT_VERSION_RULE`.

> [!NOTE]
> The automated `rollout-odoo` and `rollout-update.yml` workflows publish the Windows setup artifact (`HackPDM-X.Y.Z-win-x64-setup.exe`) under `--edition lite --rid win-x64 --update-legacy-scalars`. Linux and macOS clients fall back to GitHub Releases per-platform assets via **Settings -> About & Updates** unless their RIDs (`linux-x64`, `osx-arm64`, `osx-x64`) are also published into `client_releases_json`.

---

## 5. Manual Rollout or Rollback

### Option A: GitHub Actions UI (Recommended)
Run **Actions -> Roll out client update to Odoo -> Run workflow** ([`.github/workflows/rollout-update.yml`](../.github/workflows/rollout-update.yml)):
- **`tag`**: Published 3-part release tag (`vX.Y.Z`, e.g., `v1.2.0` to roll forward, `v1.1.0` to roll back).
- **`rollout_mode`**: `soft`, `mandatory`, `exact`, or `custom`.
- **`custom_version_rule`**: Required when `rollout_mode` is `custom`.

The workflow sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` into `deps/odoo/`, downloads `HackPDM-${VERSION}-win-x64-setup.exe.sha256` from the GitHub Release, and updates Odoo's `hp.settings`.

### Option B: CLI Helper (`deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo`)
Connects via Odoo XML-RPC (`/xmlrpc/2/common` and `/xmlrpc/2/object`) to upsert `hp.settings` (`client_releases_json` and, with `--update-legacy-scalars`, the four legacy scalar keys):

```bash
ODOO_URL=https://pdm.example.com ODOO_DB=hackpdm_prod ODOO_USER=admin ODOO_PASSWORD=<api-key-or-pw> \
  python3 deps/odoo/deploy/publish_client_release.py \
  ">=1.1.0, <2.0.0" \
  "https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-1.2.0-win-x64-setup.exe" \
  "<64-char-lowercase-sha256>" \
  --edition lite \
  --rid win-x64 \
  --latest-version "1.2.0" \
  --release-notes-url "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.2.0" \
  --update-legacy-scalars
```

---

## 6. Client Auto-Updater Internals ([`HackUpdater.cs`](../Src/HackPDM/Login/HackUpdater.cs), [`UpdateRules.cs`](../Src/HackPDM/Login/UpdateRules.cs), [`ClientUpdate.cs`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs))

1. **Login Check (`ProfileManagerViewModel` -> `HackUpdater.EnsureUpdatedAsync`):**
   - Resolves the required version via `ClientUpdate.ResolveRequiredVersion` (preferring scalar `client_version`, then `client_releases_json.required_version`) and checks `ClientUpdate.Current`.
   - If outside range (mandatory), denies login and prompts to download/install if `client_releases_json` (for the active RID) or legacy `client_download_url` + `client_download_sha256` resolves a valid package.
   - If inside range and `ClientUpdate.IsOutdated(Current, latestVersion)`, logs in and shows a non-blocking update dialog once per session.
2. **On-Demand Check (`AboutUpdatesViewModel` -> `HackUpdater.CheckForUpdateAsync`):**
   - Available under **Settings -> About & Updates -> Check for Updates**.
   - Queries Odoo `hp.settings` (`client_releases_json` for `CurrentRuntimeIdentifier()`, then legacy scalar fallback) first; if no server update applies, queries `https://api.github.com/repos/moonxbears/wyrmpdm/releases/latest`, matching the platform asset (`-win-x64-setup.exe`, `-linux-x64.tar.gz`, `-osx-arm64.tar.gz`, or `-osx-x64.tar.gz`) and its `.sha256` file.
3. **Download, Verification & Install (`ClientUpdate.DownloadInstallerAsync`):**
   - Streams download into `<temp>/hackpdm-update-<guid>/<file>.download` while computing SHA-256 incrementally (`IncrementalHash`). On mismatch or error, deletes the partial file and aborts.
   - **Windows:** Launches the verified `.exe` with `/CLOSEAPPLICATIONS`, awaits `HackApp.ShutdownForUpdateAsync` (capturing window layouts, flushing `UIStorage`, stopping `AutomationHost`, disposing `LocalFileWatcher`, flushing `HackLogger`), and exits (`Environment.Exit(0)`).
   - **Linux / macOS:** Opens the folder containing the verified `.tar.gz` and prompts the user to close HackPDM and extract/install the archive manually.
