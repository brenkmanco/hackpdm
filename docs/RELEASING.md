# Publishing & Automatic Update Rollout Guide

HackPDM derives its version from a single source ([`Directory.Build.props`](../Directory.Build.props) or git tags), builds signed/checksummed installers and cross-platform archives via GitHub Actions, and rolls out updates to workstations through Odoo `hp.settings` (`client_releases_json` + legacy scalars) and GitHub Releases.

---

## 1. Versioning & Toolchain

- Toolchain pins in [`global.json`](../global.json): `.NET SDK 10.0.103` (`rollForward: latestFeature`, `allowPrerelease: true`) and `Uno.Sdk 6.7.30`. [`HackPDM.sln`](../HackPDM.sln) builds `Src/HackPDM`, `Src/HackPDM.Core`, and `Src/HackPDM.Tests`; [`Src/HackPDM/HackPDM.csproj`](../Src/HackPDM/HackPDM.csproj) targets `net10.0-windows10.0.26100.0;net10.0-desktop` (`PublishReadyToRun=True` in non-Debug builds, `WindowsAppSDKSelfContained=true` on Windows, conditional `Platform` defaulting to `x64`, `WindowsPackageType=None` defaulted on Windows when unset, and single-file self-contained publish defaults when `RuntimeIdentifier` is set: `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, `IncludeAllContentForSelfExtract=true`, `IncludeNativeLibrariesForSelfExtract=true` on non-`osx` targets, `CopyOutputSymbolsToPublishDirectory=false`, and `ExcludePdbsFromSingleFilePublish`).
- Default development version is defined in [`Directory.Build.props`](../Directory.Build.props): `<HackPdmVersion>1.1.0</HackPdmVersion>` (with `<LangVersion>14</LangVersion>` and `<HackPdmNumericVersion>` automatically stripping any `-prerelease` / `+build` suffix).
- These two properties stamp:
  - `Version`, `PackageVersion` & `InformationalVersion` (`X.Y.Z` or `X.Y.Z-rc1`)
  - `AssemblyVersion` & `FileVersion` (`X.Y.Z.0`, from `HackPdmNumericVersion`)
  - `ApplicationDisplayVersion` (`X.Y.Z`, from `HackPdmNumericVersion`)
- Release builds override them via `-p:HackPdmVersion=X.Y.Z[-prerelease]` and `-p:HackPdmNumericVersion=X.Y.Z` derived from git tags matching `vX.Y.Z` (or `vX.Y.Z-rc1` for prereleases).
- Note: [`Src/HackPDM/Package.appxmanifest`](../Src/HackPDM/Package.appxmanifest) holds MSIX identity metadata (`Version="1.0.0.0"`), whereas [`Src/HackPDM/HackPDM.csproj`](../Src/HackPDM/HackPDM.csproj) defaults `WindowsPackageType=None` on Windows when unset and release workflows publish unpackaged self-contained builds (`-p:WindowsPackageType=None`) packaged with Inno Setup and `.tar.gz`/`.zip`.

---

## 2. Cutting a Release

```bash
git tag v1.2.0
git push origin v1.2.0
```

Pushing any `v*` tag (or dispatching [`.github/workflows/release.yml`](../.github/workflows/release.yml) manually with an optional `tag` input) triggers the unified release orchestrator, which runs the Odoo integration gate, Windows build, and Desktop builds in parallel before publishing a single GitHub Release and rolling out to Odoo:

### 1. Release Orchestrator ([`.github/workflows/release.yml`](../.github/workflows/release.yml))
1. **Parallel reusable workflows (`workflow_call`, `secrets: inherit`):** Calls `odoo-integration.yml`, `windows-release.yml`, and `desktop-release.yml`.
2. **`release` job (`needs: [odoo-integration, windows, desktop]`):** Gated on green Odoo integration tests and all platform builds. Downloads all `hackpdm-*` artifacts (`merge-multiple: true`), verifies all 12 expected artifacts and `.sha256` files exist (`HackPDM-<ver>-win-x64-setup.exe`, `HackPDM-<ver>-win-x64.exe`, `HackPDM-<ver>-win-x64.zip`, `HackPDM-<ver>-linux-x64.tar.gz`, `HackPDM-<ver>-osx-arm64.tar.gz`, `HackPDM-<ver>-osx-x64.tar.gz`, plus each `.sha256` — matching [`.github/workflows/release.yml`](../.github/workflows/release.yml) lines 96–108, with the standalone `HackPDM-<ver>-win-x64.exe` and its `.sha256` added in `97d7a5f`), and creates a single GitHub Release via SHA-pinned `softprops/action-gh-release` (`# v2.6.2`, `generate_release_notes: true`, marking tags containing `-` as prereleases).
3. **`rollout-odoo` job (`needs: release`, `environment: production`, stable tags only):** Runs when the tag does **not** contain `-` (skipping prereleases like `v1.2.0-rc1`) and all four `ODOO_*` secrets are set. Sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` (pinned to `6af970946ac1d92ed312c64e447762b0638c33c2`, `main` as of 2026-12-15) into `deps/odoo/`, downloads all `hackpdm-*` artifacts, validates `CLIENT_VERSION_RULE` format (`^[0-9<>=][0-9.<>=,; -]*$`), publishes `win-x64` via `python3 deps/odoo/deploy/publish_client_release.py` with `--edition lite --rid win-x64 --latest-version "${SEMVER}" --release-notes-url ... --update-legacy-scalars --`, and also publishes each available desktop `.tar.gz` RID (`linux-x64`, `osx-arm64`, `osx-x64`) into `client_releases_json` without `--update-legacy-scalars`.

### 2. Windows Build & Installer ([`.github/workflows/windows-release.yml`](../.github/workflows/windows-release.yml))
Called by `release.yml` via `workflow_call` (inputs: `tag`, `is_release`), and also runs independently on branch pushes/PRs touching `Src/**`, `installer/**`, `global.json`, `Directory.Build.props`, or `.github/workflows/windows-release.yml`, and on `workflow_dispatch`:
1. **`windows-ci` job (branch pushes, PRs, non-release dispatch):** Runs unit tests (`-p:HackPdmVersion`, `-p:HackPdmNumericVersion`, logging `TestResults/windows-tests.trx` with a `Report failed tests` `pwsh` step emitting GitHub Actions `::error::` annotations on failure), publishes self-contained single-file `win-x64` (`-p:PublishSingleFile=true -p:WindowsPackageType=None`, defaulting to `-p:EnableSwDocMgr=false`), verifies `publish/HackPDM/` contains only `HackPDM.exe` with `FileVersion == X.Y.Z.0` and `ProductVersion == $HACKPDM_VERSION`, and runs an unsigned Inno Setup installer check (`ISCC.exe` with `/DAppVersion` and `/DAppNumericVersion`, pinned `6.4.3` fallback).
2. **`windows` job (tag/release builds):** Runs `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release -p:HackPdmVersion=${{ env.HACKPDM_VERSION }} -p:HackPdmNumericVersion=${{ env.HACKPDM_NUMERIC_VERSION }} --logger "trx;LogFileName=windows-tests.trx" --results-directory TestResults` (live `[OdooFact]` tests self-skip when `ODOO_*` env vars are unset; they run in `odoo-integration.yml`). On failure, `Report failed tests` parses `TestResults/windows-tests.trx` and emits `::error::` annotations per failed test (warning and exiting `0` if the TRX file is missing).
3. **Publish:** Builds self-contained single-file `win-x64` (`net10.0-windows10.0.26100.0`, `-p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:SelfContained=true -p:PublishSingleFile=true -p:WindowsPackageType=None -p:HackPdmVersion=${{ env.HACKPDM_VERSION }} -p:HackPdmNumericVersion=${{ env.HACKPDM_NUMERIC_VERSION }}`) with `-p:EnableSwDocMgr=false` as the default (managed pure-C# `SwFileReader` only; `SolidWorks.Interop.swdocumentmgr.dll` is stripped from the repo and not bundled unless a developer opts in with a locally supplied DLL and `-p:EnableSwDocMgr=true`), and verifies `publish/HackPDM/` contains only `HackPDM.exe` with `FileVersion == X.Y.Z.0` and `ProductVersion == $HACKPDM_VERSION`.
4. **Signing check & Authenticode signing:** On tag/release (`workflow_call` / `v*` tag) builds when `WINDOWS_CERT_PFX_BASE64` is unset, emits a `::warning::` (or fails hard if repository variable `REQUIRE_WINDOWS_SIGNING=true`). When `WINDOWS_CERT_PFX_BASE64` is set, signs `HackPDM.exe` and `HackPDM*.dll` with SHA-256 (`signtool.exe sign /fd sha256 /tr http://timestamp.digicert.com /td sha256`) and verifies via `signtool.exe verify /pa /v`.
5. **Inno Setup Installer:** Uses `${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe` if present, otherwise installs pinned Inno Setup `6.4.3` (`choco install innosetup --version=6.4.3 --no-progress -y`), and compiles [`installer/HackPDM.iss`](../installer/HackPDM.iss) (default `AppVersion "1.1.0"`, stripping `+build` and `-prerelease` suffixes for `AppNumericVersion`; `PrivilegesRequired=lowest`, installs per-user into `{localappdata}\Programs\HackPDM`, `CloseApplications=yes`, `RestartApplications=no`, `/DAppVersion`, `/DAppNumericVersion`) to produce `HackPDM-X.Y.Z-win-x64-setup.exe`. If cert secrets are set, signs and verifies the setup executable as well.
6. **Standalone Exe, Zip & SHA-256 Checksums:** Copies `publish/HackPDM/HackPDM.exe` to `artifacts/HackPDM-X.Y.Z-win-x64.exe`, creates `HackPDM-X.Y.Z-win-x64.zip`, writes lowercase `<sha256>  <filename>` `.sha256` files for every artifact (6 Windows files total), and uploads the `hackpdm-X.Y.Z-win-x64` artifact.

### 3. Linux & macOS Desktop Build ([`.github/workflows/desktop-release.yml`](../.github/workflows/desktop-release.yml))
Called by `release.yml` via `workflow_call` (inputs: `tag`, `is_release`), and also runs independently on branch pushes (`branches: ["**"]`) and `pull_request` touching `Src/**`, `packaging/linux/**`, `global.json`, `Directory.Build.props`, or `.github/workflows/desktop-release.yml`, as well as `workflow_dispatch`:
1. **`desktop-ci` job (branch pushes & PRs):** Runs on `ubuntu-latest` for non-tag, non-`workflow_dispatch`, non-release-caller runs, building `dotnet build Src/HackPDM/HackPDM.csproj -c Release -f net10.0-desktop` and running `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release`.
2. **`build` matrix (`workflow_call` from `release.yml`, `v*` tag refs, & `workflow_dispatch`):** Preceded by `resolve-macos-runner`, which checks `MACOS_CERT_P12_BASE64` and `MACOS_CERT_PASSWORD`: when unset, unsigned `osx-arm64` (`platform: ARM64`) and `osx-x64` (`platform: x64`) cross-publish on `ubuntu-latest` with `-p:PublishReadyToRun=false` (avoiding macOS hosted-runner capacity outages); when both secrets are set, both legs switch automatically to `macos-15` with `-p:PublishReadyToRun=true` for Developer ID signing and notarization. `linux-x64` (`platform: x64`) always builds on `ubuntu-latest` with `-p:PublishReadyToRun=true`.
3. **Unit tests & Publish:** `Unit tests` runs on `linux-x64` and on native `osx-arm64` (`runner.os == 'macOS'`), skipping `osx-x64` and cross-published macOS legs (`dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release -p:HackPdmVersion="$HACKPDM_VERSION" -p:HackPdmNumericVersion="$HACKPDM_NUMERIC_VERSION" --logger "console;verbosity=normal" --logger "trx;LogFileName=desktop-build-tests.trx" --results-directory TestResults`, with TRX `::error::` failure annotations and `desktop-build-test-results-<rid>` artifact upload). Each leg then publishes self-contained single-file `net10.0-desktop` builds (`-p:Platform="$MATRIX_PLATFORM" -r "$MATRIX_RID" --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun="${{ matrix.r2r }}" -p:HackPdmVersion="$HACKPDM_VERSION" -p:HackPdmNumericVersion="$HACKPDM_NUMERIC_VERSION"`), defaulting to `-p:EnableSwDocMgr=false` (`SwFileReader` only; `SolidWorks.Interop.swdocumentmgr.dll` is not bundled). On `linux-x64`, verifies `publish/HackPDM/` contains only the single `publish/HackPDM/HackPDM` executable before adding the desktop entry files.
4. **Linux Desktop Entry:** For `linux-x64`, copies [`packaging/linux/hackpdm.desktop`](../packaging/linux/hackpdm.desktop) and [`packaging/linux/install-desktop-entry.sh`](../packaging/linux/install-desktop-entry.sh) into `publish/HackPDM/` (`chmod +x`). Running `./install-desktop-entry.sh` installs the launcher into `${XDG_DATA_HOME:-$HOME/.local/share}/applications/hackpdm.desktop` and icon into `${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps/hackpdm.png`.
5. **macOS `.app` Bundle, Developer ID Signing & Notarization (Optional):** For `osx-*` legs, packages `publish/HackPDM.app` (`Contents/MacOS/HackPDM` + `Contents/Info.plist`: `CFBundleIdentifier=com.hackpdm.client`, `LSMinimumSystemVersion=12.0`, `CFBundleVersion`/`CFBundleShortVersionString`). Emits a `::warning::` when `MACOS_CERT_P12_BASE64` / `MACOS_CERT_PASSWORD` are unset. When both are set, imports the `.p12` into a temporary keychain, signs `.dylib`/`.so` with timestamp, other Mach-O executables with `--options runtime --timestamp`, and `Contents/MacOS/HackPDM` + `HackPDM.app` with Hardened Runtime + `.NET` JIT entitlements, verifying each Mach-O and `--deep` on `HackPDM.app`. When `APPLE_ID`, `APPLE_TEAM_ID`, and `APPLE_APP_PASSWORD` are also set, submits a `ditto` `.zip` via `xcrun notarytool submit --wait --output-format json`, verifies `status == "Accepted"` (dumping `notarytool log` on failure), and runs `xcrun stapler staple` + `xcrun stapler validate` (emitting a `::warning::` if unnotarized).
6. **Archive & SHA-256:** Creates `HackPDM-X.Y.Z-<rid>.tar.gz` (extracting to `HackPDM/` on Linux and `HackPDM.app/` on macOS) and `.tar.gz.sha256`, and uploads the `hackpdm-X.Y.Z-<rid>` artifact for `release.yml`.

### 4. CI Integration Gate ([`.github/workflows/odoo-integration.yml`](../.github/workflows/odoo-integration.yml))
Called by `release.yml` via `workflow_call`, and also runs on branch pushes/PRs touching `Src/**`, `global.json`, `Directory.Build.props`, or `.github/workflows/odoo-integration.yml`, and on `workflow_dispatch`:
1. Checks out `wyrmpdm` and checks out `moonxbears/wyrmpdm-odoo` (pinned to `6af970946ac1d92ed312c64e447762b0638c33c2`, `main` as of 2026-12-15) into `deps/odoo/`.
2. Builds the CI image (`docker build -f deps/odoo/ci/Dockerfile --target ci -t "$ODOO_IMAGE" deps/odoo`) alongside a `postgres:15` service container.
3. Initializes `hackpdm_ci` (`odoo -d "$ODOO_DB" -i hackpdm --without-demo=all --stop-after-init`), starts Odoo on `http://localhost:8069`, and seeds test data (`python3 /opt/hackpdm/seed_smoke_data.py`).
4. Sets up .NET via `global.json` and runs two test passes: offline unit tests (`--filter "FullyQualifiedName!~Integration"`, `unit-tests.trx`) followed by live Odoo integration tests (`--no-build --filter "FullyQualifiedName~Integration"`, `integration-tests.trx`).

*(Note: Legacy `HackPDM.SmokeTests`, `-p:EnableSmokeTests=true`, `HACKPDM_SMOKE_TEST`, and `Odoo/ci/run_local_smoke.sh` were removed when the Odoo server was split into `moonxbears/wyrmpdm-odoo`.)*

### Local Release Publish Commands
To reproduce the CI publish outputs locally (matching the workflows above):

```bash
# Windows (x64, primary unpackaged self-contained single-file WinUI 3 target; EnableSwDocMgr=false is the default)
dotnet publish Src/HackPDM/HackPDM.csproj -c Release -f net10.0-windows10.0.26100.0 \
  -p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:SelfContained=true \
  -p:PublishSingleFile=true -p:WindowsPackageType=None -p:EnableSwDocMgr=false \
  -p:HackPdmVersion=1.2.0 -o publish/HackPDM

# Linux / macOS (use -p:Platform=ARM64 for osx-arm64, -p:Platform=x64 for linux-x64 / osx-x64)
dotnet publish Src/HackPDM/HackPDM.csproj -c Release -f net10.0-desktop \
  -p:Platform=<x64|ARM64> -r <rid> --self-contained true \
  -p:PublishSingleFile=true -p:EnableSwDocMgr=false \
  -p:HackPdmVersion=1.2.0 -o publish/HackPDM
```

---

## 3. Repository Secrets & Variables

Configure signing secrets/variables at **repository scope** (**GitHub Repository -> Settings -> Secrets and variables -> Actions**, **Secrets** and **Variables** tabs). Configure Odoo rollout secrets under the **`production` environment** (**Settings -> Environments -> `production`**) so production credentials are scoped to the `rollout-odoo` (`release.yml`) and `rollout` (`rollout-update.yml`) jobs, both of which declare `environment: production`.

### Windows Code Signing (Optional, Recommended for Windows)
| Name | Kind & Scope | Purpose |
| :--- | :--- | :--- |
| `WINDOWS_CERT_PFX_BASE64` | Repo Secret | Base64-encoded Authenticode `.pfx` certificate |
| `WINDOWS_CERT_PASSWORD` | Repo Secret | Password for the `.pfx` certificate (optional if unprotected) |
| `REQUIRE_WINDOWS_SIGNING` | Repo Variable | Set to `true` to fail unsigned tag/release (`workflow_call` / `v*` tag) builds instead of emitting a `::warning::` |

### macOS Code Signing & Notarization (Optional, Recommended for macOS)
| Name | Kind & Scope | Purpose |
| :--- | :--- | :--- |
| `MACOS_CERT_P12_BASE64` | Repo Secret | Base64-encoded Developer ID Application `.p12` certificate |
| `MACOS_CERT_PASSWORD` | Repo Secret | Password for the `.p12` certificate |
| `APPLE_ID` | Repo Secret | Apple ID email used by `xcrun notarytool` |
| `APPLE_TEAM_ID` | Repo Secret | Apple Developer Team ID |
| `APPLE_APP_PASSWORD` | Repo Secret | App-specific password for `xcrun notarytool` |

### Automatic Odoo Update Rollout (Optional)
| Name | Kind & Scope | Purpose |
| :--- | :--- | :--- |
| `ODOO_URL` | `production` Env Secret | Production Odoo URL (e.g., `https://pdm.example.com`) |
| `ODOO_DB` | `production` Env Secret | Odoo database name |
| `ODOO_USER` | `production` Env Secret | Odoo administrator login |
| `ODOO_PASSWORD` | `production` Env Secret | Odoo administrator password or API key |
| `CLIENT_VERSION_RULE` | `production` Env Variable *(or Repo Variable fallback)* | Read from `vars.CLIENT_VERSION_RULE` inside `release.yml`'s `rollout-odoo` job (`environment: production`); environment scope overrides repo scope. Values: `soft` (default), `min`, `exact`, or a custom range (e.g., `>=1.2.0, <2.0.0`). Not read by `rollout-update.yml`, which uses manual `workflow_dispatch` inputs. |

If any of the four `ODOO_*` secrets is unset, `rollout-odoo` skips cleanly and the GitHub Release still succeeds.

### Operator Setup Guide (Copy-Paste)

#### 1. Encode Signing Certificates as Single-Line Base64

**PowerShell (Windows):**
```powershell
# Copy .pfx base64 (no line wraps) to the clipboard for pasting into the GitHub Web UI
[Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\path\to\codesign.pfx")) | Set-Clipboard

# Or write to a temporary file (delete immediately after uploading)
[Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\path\to\codesign.pfx")) | Set-Content -NoNewline -Encoding ascii pfx.b64
# Remove-Item pfx.b64
```
*(Use the same command with `codesign.p12` if encoding a macOS certificate on Windows.)*

**Bash (Linux / macOS):**
```bash
# Linux (GNU coreutils) — disable line wrapping
base64 -w 0 /path/to/codesign.pfx

# macOS (BSD base64) — disable line wrapping
base64 -b 0 -i /path/to/codesign.p12

# Portable (Linux or macOS) — single-line output without trailing newline
base64 < /path/to/codesign.p12 | tr -d '\n'
```

#### 2. Web UI Path
- **Repository Secrets & Variables** (`WINDOWS_CERT_*`, `REQUIRE_WINDOWS_SIGNING`, `MACOS_CERT_*`, `APPLE_*`):
  Open **GitHub Repository -> Settings -> Secrets and variables -> Actions** -> **Secrets** / **Variables** tab.
- **`production` Environment** (`ODOO_URL`, `ODOO_DB`, `ODOO_USER`, `ODOO_PASSWORD`, and optionally `CLIENT_VERSION_RULE`):
  Open **GitHub Repository -> Settings -> Environments -> `production`** (create the `production` environment first if it does not exist; optionally require reviewers or restrict deployment branches).

#### 3. GitHub CLI (`gh`) Commands
Authenticate first with `gh auth login` (needs repository admin access). Omitting `--body` prompts interactively so secrets are not recorded in shell history.

**PowerShell (Windows signing):**
```powershell
[Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\path\to\codesign.pfx")) | gh secret set WINDOWS_CERT_PFX_BASE64 --repo moonxbears/wyrmpdm
gh secret set WINDOWS_CERT_PASSWORD --repo moonxbears/wyrmpdm
gh variable set REQUIRE_WINDOWS_SIGNING --repo moonxbears/wyrmpdm --body "true"
```

**Bash (Windows signing, macOS signing/notarization, and Odoo `production` rollout):**
```bash
# Ensure the 'production' environment exists before setting env-scoped secrets/variables
gh api -X PUT repos/moonxbears/wyrmpdm/environments/production >/dev/null

# Windows code signing (repository scope)
base64 < /path/to/codesign.pfx | tr -d '\n' | gh secret set WINDOWS_CERT_PFX_BASE64 --repo moonxbears/wyrmpdm
gh secret set WINDOWS_CERT_PASSWORD --repo moonxbears/wyrmpdm
gh variable set REQUIRE_WINDOWS_SIGNING --repo moonxbears/wyrmpdm --body "true"

# macOS code signing & notarization (repository scope)
base64 < /path/to/codesign.p12 | tr -d '\n' | gh secret set MACOS_CERT_P12_BASE64 --repo moonxbears/wyrmpdm
gh secret set MACOS_CERT_PASSWORD --repo moonxbears/wyrmpdm
gh secret set APPLE_ID --repo moonxbears/wyrmpdm
gh secret set APPLE_TEAM_ID --repo moonxbears/wyrmpdm
gh secret set APPLE_APP_PASSWORD --repo moonxbears/wyrmpdm

# Odoo automatic rollout ('production' environment scope)
gh secret set ODOO_URL --env production --repo moonxbears/wyrmpdm
gh secret set ODOO_DB --env production --repo moonxbears/wyrmpdm
gh secret set ODOO_USER --env production --repo moonxbears/wyrmpdm
gh secret set ODOO_PASSWORD --env production --repo moonxbears/wyrmpdm

# Optional CLIENT_VERSION_RULE: --env production overrides any repo-level value in release.yml
# (omit --env production to set it as a repository-level fallback)
gh variable set CLIENT_VERSION_RULE --env production --repo moonxbears/wyrmpdm --body "soft"
```

---

## 4. Rollout Policies & `publish_client_release.py`

Odoo's `hp.settings` records control how connected desktop clients react to a release:

| `hp.settings` Key | Behavior |
| :--- | :--- |
| `protocol_version` | **Protocol compatibility gate.** Enforced at login by [`ClientUpdate.CheckProtocolVersion`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs) against `ClientUpdate.SupportedProtocolVersion` (`1`). Unset/blank values are allowed (for legacy servers); integer (`1`) or `major.minor` (`1.2`) strings are accepted when the major version equals `1`. A different major version or malformed value logs a warning, notifies the user, and denies login. |
| `client_releases_json` | **Schema-1 multi-platform manifest.** Evaluated first by [`ClientUpdate.ResolveServerUpdateInfo`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs): checks `schema == 1`, reads optional `required_version`, and selects the matching package under `editions.lite.packages.<rid>` (with fallback to `editions.full` or other editions providing that RID), falling back to legacy scalar keys if no package applies. |
| `client_version` | **Hard compatibility gate.** Supported formats in [`ClientUpdate.CheckVersion`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs): exact (`1.2.0`), comparator clauses separated by `,` or `;` (`>=1.2.0, <2.0.0`, `<=1.3.0`, `==1.2.0`), or inclusive hyphen range (`1.1.0 - 1.3.0`). Takes precedence over `client_releases_json.required_version` when set; clients outside range are denied login. |
| `client_latest_version` | **Legacy scalar soft/recommended version** (e.g., `1.2.0`). Must satisfy `client_version` (validated by [`UpdateRules.ResolveServerUpdateInfo`](../Src/HackPDM/Login/UpdateRules.cs)). Compatible older clients can log in and receive one non-blocking prompt per session. |
| `client_download_url` | Legacy scalar `https://` URL (or UNC network share `\\server\share\...` when `HACKPDM_ALLOW_UNC_UPDATES=1` / `true` is enabled). `ClientUpdate.DownloadInstallerAsync` requires `https://` (no embedded credentials), refuses ALL `http://` (including loopback), `file://`, and local paths, and allows UNC shares only when `HACKPDM_ALLOW_UNC_UPDATES=1`/`true` (or `allowUncUpdates: true`). |
| `client_download_sha256` | Required 64-character lowercase SHA-256 hex digest. Downloads failing SHA-256 verification are deleted immediately and never executed. |

### Rollout Modes in CI (`release.yml` & `rollout-update.yml`)
Given tag `vMAJOR.MINOR.PATCH` (`VERSION=X.Y.Z`):
- `soft` *(default)*: sets rule to `>=<MAJOR>.0.0, <<MAJOR+1>.0.0` (e.g., `>=1.0.0, <2.0.0`) and `latest_version` to `X.Y.Z`.
- `mandatory` (`min` in `CLIENT_VERSION_RULE`): sets rule to `>=X.Y.Z, <<MAJOR+1>.0.0`.
- `exact`: sets rule to `X.Y.Z`.
- `custom`: uses the exact range string supplied in `custom_version_rule` / `CLIENT_VERSION_RULE`.

> [!NOTE]
> Both `rollout-odoo` (`release.yml`) and `rollout-update.yml` publish `win-x64` (`HackPDM-X.Y.Z-win-x64-setup.exe`) under `--edition lite --rid win-x64 --update-legacy-scalars`, and also publish every available desktop `.tar.gz` RID (`linux-x64`, `osx-arm64`, `osx-x64`) into `client_releases_json` without `--update-legacy-scalars`. Any RID not present in `client_releases_json` falls back to GitHub Releases per-platform assets via **Settings -> About & Updates**.

---

## 5. Manual Rollout or Rollback

### Option A: GitHub Actions UI (Recommended)
Run **Actions -> Roll out client update to Odoo -> Run workflow** ([`.github/workflows/rollout-update.yml`](../.github/workflows/rollout-update.yml), `environment: production`):
- **`tag`**: Published strict 3-part release tag (`vX.Y.Z`, e.g., `v1.2.0` to roll forward, `v1.1.0` to roll back; prerelease tags are rejected).
- **`rollout_mode`**: `soft`, `mandatory`, `exact`, or `custom`.
- **`custom_version_rule`**: Required when `rollout_mode` is `custom` (validated against `^[0-9<>=][0-9.<>=,; -]*$`).
- **`allow_partial`**: Optional boolean (default `false`). When `false`, the rollout fails if any non-Windows platform checksum (`linux-x64`, `osx-arm64`, `osx-x64`) is missing from the release.

The workflow sparse-checks out `deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo` (pinned to `6af970946ac1d92ed312c64e447762b0638c33c2`) into `deps/odoo/`, downloads all `.sha256` checksum assets from the GitHub Release, publishes `win-x64` with `--update-legacy-scalars --`, and publishes each available desktop `.tar.gz` RID (`linux-x64`, `osx-arm64`, `osx-x64`) into `client_releases_json` without `--update-legacy-scalars`.

### Option B: CLI Helper (`deploy/publish_client_release.py` from `moonxbears/wyrmpdm-odoo`)
Connects via Odoo XML-RPC (`/xmlrpc/2/common` and `/xmlrpc/2/object`) to upsert `hp.settings` (`client_releases_json` and, with `--update-legacy-scalars`, the four legacy scalar keys):

```bash
# Publish Windows (also updates legacy scalar hp.settings keys)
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

# Publish additional desktop RIDs (linux-x64, osx-arm64, osx-x64) into client_releases_json only
ODOO_URL=https://pdm.example.com ODOO_DB=hackpdm_prod ODOO_USER=admin ODOO_PASSWORD=<api-key-or-pw> \
  python3 deps/odoo/deploy/publish_client_release.py \
  ">=1.1.0, <2.0.0" \
  "https://github.com/moonxbears/wyrmpdm/releases/download/v1.2.0/HackPDM-1.2.0-linux-x64.tar.gz" \
  "<64-char-lowercase-sha256>" \
  --edition lite \
  --rid linux-x64 \
  --latest-version "1.2.0" \
  --release-notes-url "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.2.0"
```

---

## 6. Client Auto-Updater Internals ([`HackUpdater.cs`](../Src/HackPDM/Login/HackUpdater.cs), [`UpdateRules.cs`](../Src/HackPDM/Login/UpdateRules.cs), [`ClientUpdate.cs`](../Src/HackPDM.Core/Pdm/ClientUpdate.cs))

1. **Login Check (`ProfileManagerViewModel` -> `HackUpdater.EnsureUpdatedAsync`):**
   - First enforces `ClientUpdate.CheckProtocolVersion( OdooDefaults.Instance?.ProtocolVersion )` against `ClientUpdate.SupportedProtocolVersion` (`1`). Legacy servers with unset/blank `protocol_version` are allowed; `1` or `1.x` passes, while any other major version or invalid value logs a warning, notifies the user, and denies login.
   - Resolves the required version via `ClientUpdate.ResolveRequiredVersion` (preferring scalar `client_version`, then `client_releases_json.required_version`) and checks `ClientUpdate.Current`.
   - If outside range (mandatory), denies login and prompts to download/install if `client_releases_json` (for the active RID) or legacy `client_download_url` + `client_download_sha256` resolves a valid package.
   - If inside range and `ClientUpdate.IsOutdated(Current, latestVersion)`, logs in and shows a non-blocking update dialog once per session.
2. **On-Demand Check (`AboutUpdatesViewModel` -> `HackUpdater.CheckForUpdateAsync`):**
   - Available under **Settings -> About & Updates -> Check for Updates**.
   - Queries Odoo `hp.settings` (`client_releases_json` for `ClientUpdate.CurrentRuntimeIdentifier()`, then legacy scalar fallback via `UpdateRules.ResolveServerUpdateInfo` forwarding to the full-semver `UpdateHandoffPolicy.ResolveServerUpdateInfo` overload) first; if no server update applies, queries `https://api.github.com/repos/moonxbears/wyrmpdm/releases/latest`, matching the platform asset (`-win-x64-setup.exe`, `-linux-x64.tar.gz`, `-osx-arm64.tar.gz`, or `-osx-x64.tar.gz`) and its `.sha256` file.
3. **Download, Verification & Install (`ClientUpdate.DownloadInstallerAsync`):**
   - Requires `https://` (no embedded credentials), refuses ALL `http://` (including loopback), `file://`, and local paths, and allows UNC shares (`\\server\share\...`) only when `HACKPDM_ALLOW_UNC_UPDATES=1`/`true` (or `allowUncUpdates: true`).
   - Prunes stale `<temp>/hackpdm-update-*` directories older than 1 hour best-effort (`ClientUpdate.CleanupStaleUpdateDirectories`), then streams the download into `<temp>/hackpdm-update-<guid>/<file>.download` while computing SHA-256 incrementally (`IncrementalHash`). On mismatch or error, deletes the partial file and aborts.
   - **Windows:** Allows only `.exe` and `.msi` installers, awaits `HackApp.PrepareForUpdateExitAsync`, opens the file exclusively with `FileShare.Read`, re-verifies SHA-256 with `CryptographicOperations.FixedTimeEquals`, checks Authenticode trust via `VerifyAuthenticode` (blocking unsigned installers in Release builds and allowing them only in `DEBUG`), launches `.exe` with `/CLOSEAPPLICATIONS` or `.msi` via `msiexec.exe /i` (calling `HackApp.AbortUpdateExit()` and returning `false` on launch failure without shell fallback), awaits `HackApp.CompleteUpdateExitAsync`, and exits (`Environment.Exit(0)`).
   - **Linux / macOS:** Opens the folder containing the verified `.tar.gz` (`HackPDM/` on Linux, `HackPDM.app/` on macOS) and prompts the user to close HackPDM and extract/replace the installation manually.
