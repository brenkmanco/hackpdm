# HackPDM Engineer Quick-Start Guide

## 1. Installation & Updates

### Installing HackPDM
- **Windows (`x64`, primary target):** Download `HackPDM-<version>-win-x64-setup.exe` from your administrator's release link or [GitHub Releases](https://github.com/moonxbears/wyrmpdm/releases) and run it. It installs per-user under `%LOCALAPPDATA%\Programs\HackPDM` (no local Administrator rights required) and preserves existing settings and OS keychain credentials across upgrades. (A portable `HackPDM-<version>-win-x64.zip` archive is also published.)
- **Linux (`x64`):** Extract `HackPDM-<version>-linux-x64.tar.gz` and run `./install-desktop-entry.sh` from the extracted `HackPDM/` folder to register the desktop launcher (`${XDG_DATA_HOME:-~/.local/share}/applications/hackpdm.desktop`) and icon (`${XDG_DATA_HOME:-~/.local/share}/icons/hicolor/256x256/apps/hackpdm.png`), then launch **HackPDM**.
  - Software Skia rendering is used by default for X11 stability; if needed, override with `HACKPDM_X11_RENDERER=software|opengl|vulkan` (or legacy `HACKPDM_X11_OPENGL=1`).
- **macOS (`arm64` / `x64`):** Extract `HackPDM-<version>-osx-arm64.tar.gz` or `HackPDM-<version>-osx-x64.tar.gz` (yielding the `HackPDM.app` bundle, `com.hackpdm.client`, macOS `12.0+`, Developer ID signed and notarized when Apple secrets are configured) and launch **HackPDM**.

### Staying Up to Date
- On **Odoo Login**, HackPDM evaluates the server's configured update policy: Schema-1 multi-platform `hp.settings.client_releases_json` (selecting your platform's package under `editions.lite` with fallback to `full`, and fallback to legacy scalar `client_version` / `client_latest_version` / `client_download_url` / `client_download_sha256`).
- Every update download is verified with a streaming SHA-256 checksum (`IncrementalHash`) before handoff; mismatched or failed downloads are deleted immediately.
- **Windows:** Clicking **Download & Install** verifies the `.exe` (or `.msi`) installer checksum, locks and re-verifies SHA-256 and Authenticode signature before launch (unsigned installers are blocked in Release builds and permitted only in `DEBUG`), prepares graceful shutdown, launches the installer (`.exe` with `/CLOSEAPPLICATIONS` or `.msi` via `msiexec.exe /i`), finishes teardown, and exits automatically.
- **Linux & macOS:** HackPDM downloads and SHA-256 verifies the `.tar.gz` archive (`HackPDM/` on Linux, `HackPDM.app/` on macOS), opens the download folder, and prompts you to close HackPDM and extract/replace your existing installation manually.
- You can check for updates anytime under **Settings (`Ctrl+5`) -> About & Updates -> Check for Updates** (checks Odoo `hp.settings` first, then falls back to GitHub Releases).

---

## 2. First-Time Setup & Login

Use the left navigation rail to move between top-level views: **Files** (`Ctrl+1`), **Graph** (`Ctrl+2`), **Profiles** (`Ctrl+3`), **Configs** (`Ctrl+4`), **Search** (`Ctrl+F`), **Status** (`Alt+S`), and **Settings** (`Ctrl+5`), or press `Alt+Left` to go back. The **Search** and **Status** rail icons show an active selection indicator while their drawers are open.

1. **Create an Odoo API Key (Recommended):**
   - Sign in to the Odoo web portal -> open your user profile menu -> **Preferences -> Account Security -> New API Key**.
   - Copy the generated key and store it securely.
2. **Configure Odoo Connection & Local Folders (`Configs`, `Ctrl+4`):**
   - Open **Configs** (`Ctrl+4`) from the left rail (or click **Configurations…** from **Profiles**).
   - Under **Odoo Connection**, enter **Odoo Address** (server hostname or URL), **Port** (`443`), keep **Use HTTPS (recommended)** enabled, **Database**, **User**, and **Password or API key**. Click **Save** (or press `Enter` in **Password or API key**). Changing connection settings clears cached session/lookup state so you re-authenticate cleanly.
   - Under **Local Folders**, set your **PWA folder** and **Temporary folder** (or pick them via **Browse…**). Missing directories are created automatically on save, the two paths cannot match or overlap/nest (including through symlinks), and changing **PWA folder** re-arms the local file watcher. Click **Save**.
3. **Credential Storage (Fail-Closed OS Keychain):**
   - Passwords and API keys are stored exclusively in your operating system's keychain via [`CrossPlatformCredentialManager`](../Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs): **Windows Credential Manager** on Windows, **Secret Service (`libsecret`)** on Linux (GNOME Keyring / KWallet), and **macOS Keychain** (`Security.framework`) on macOS.
   - HackPDM **never writes credentials to disk**. If no OS keychain daemon is available (or `HACKPDM_CREDENTIAL_STORE=memory` is set), HackPDM fails closed to a session-only in-memory store and displays a **Session-only credentials (system keyring unavailable)** warning banner in **Profiles**. If the keychain later becomes available, credentials held in session memory are migrated automatically into the keychain on read.
4. **Test Connection & Sign In (`Profiles`, `Ctrl+3`):**
   - Switch to **Profiles** (`Ctrl+3`).
   - Click **Test Connection** to verify DNS resolution, TCP reachability, and Odoo `common/version` health, or click **Odoo Login** to sign in and open the **Files** workspace. While either check is running, a progress card shows live status with a **Cancel** button.
   - Filter diagnostics in **Status Messages** by **Area** or **Level**, and click any row to inspect the full text in the selectable detail box underneath.
   - Use the **`...`** menu next to **Odoo Login** to import/export JSON profile backups (**Load JSON Profile…**, **Save Profile to JSON -> With Password… / Without Password…**, or **Create Template JSON…**). Use **Sign Out** on the Active Profile card before switching accounts or servers.

---

## 3. Daily CAD & PDM Workflow (`Files`, `Ctrl+1`)

### SolidWorks vs. Cross-Platform / Non-SolidWorks Usage
- On **Windows** when your administrator has configured the SolidWorks Document Manager license key (`swdocmgr_key`) on the Odoo server, HackPDM uses the native SolidWorks Document Manager (`SwDocMgr`) to extract assembly references, configurations, and custom properties.
- On **Linux**, **macOS**, or Windows machines without SolidWorks/a server-configured Document Manager key, HackPDM automatically uses its built-in managed SolidWorks reader (`SwFileReader`), allowing full file browsing, dependency inspection, checkouts, and commits without SolidWorks installed.

### Core File & Folder Operations
1. **Shallow, On-Demand Folder Tree:**
   - The folder tree loads only the root and top-level folders initially (`LoadRootLayerAsync`) so large vaults open quickly. Expanding a folder fetches its direct server and local subfolders on demand (`LoadChildrenLayerAsync`).
   - Typing in **Filter folders…** (press `Escape` to clear) automatically loads the full directory tree when needed to match nested folders across the vault.
2. **Get Latest (Download):**
   - Right-click a folder (**Download Latest (All)** or **Download Options -> All / Top Directory**) or selected file(s) (**Download**). Downloaded files are marked read-only until checked out.
   - If a large download is interrupted and **Download Persistence & Resume** is enabled, click **Resume Download** in the top banner (or **Resume Saved** in minimal **Status**) to continue from where it stopped.
3. **Check Out:**
   - Right-click file(s) or a folder -> **Checkout**. This locks the entries to your account and workstation on Odoo and removes the local read-only flag so CAD tools or editors can save changes.
4. **Edit & Live Watcher Feedback:**
   - Edit and save files normally in your local PWA folder. The local file watcher updates file statuses automatically and flashes brief `( + )` created, `( . )` updated, or `( - )` deleted badges on background folders in the tree.
5. **Commit:**
   - Right-click the modified file(s) or folder -> **Commit** (or open the **Changes** tab -> **Commit Folder**) and enter a commit message.
   - HackPDM scans CAD references (enforcing vault containment), uploads modified files via chunked `hp.upload`, links assembly dependencies, extracts properties and thumbnails, releases your checkout, and marks committed local copies read-only again.
6. **Undo Checkout:**
   - Releases your checkout lock on Odoo.
   - If local files have uncommitted changes, HackPDM prompts whether to revert them: choose **Yes** to overwrite with the latest server version (marked read-only), or **No** to release the server lock while keeping your local edits **writable** on disk so work is never silently lost. Unmodified files are marked read-only.
7. **Open & Version History:**
   - Double-click an entry (or right-click -> **Open / Open Options -> Preview Latest Remote / Latest Local / File Directory**).
   - Inspect the **Details** inspector tabs (**History**, **Where Used**, **Dependents**, **Properties**, **Info**). Right-click rows in **History** to download, open, or move specific historical versions to your Temporary or working folder; double-click rows in **Where Used** or **Dependents** to locate those files.
8. **Delete & Restore:**
   - Right-click file(s) for **Delete Local** (removes local disk copy only) or **Delete Options -> Local / Logical / Permanent**; right-click folders for **Delete -> Local / Logical** or **Restore All / Restore Options -> All / Top Directory**.
   - Toggle the **Inactive** chip above the file list to inspect or restore logically deleted (`Dt`) files.
9. **Preview & Picture-in-Picture (PiP):**
   - Click any file or version row to view its thumbnail in the **Preview** pane.
   - Click **Pop preview into Picture-in-Picture window** (`PiP`) to float an always-on-top preview ([`PipWindow`](../Src/HackPDM/Windowing/PipWindow.xaml.cs), using `CompactOverlay` on Windows) over SolidWorks or other tools. Previews continue updating for an open PiP window even when the docked **Preview** pane is hidden; hiding **Details** or **Preview** (without PiP) skips unnecessary fetches.
   - Click **Upload custom preview image** (or right-click -> **Upload Preview Image**) for a committed file (available to PDM Admins, the current checkout holder, or the version creator; PNG/JPEG/BMP/GIF/WebP up to 4 MiB).
10. **Navigation, Path Copying, Workspace Layout & File Types:**
    - Navigate via the top breadcrumb bar (including the **Copy path** menu -> **Relative Path** / **Absolute Path**, subfolder jump menu, and local/remote origin pill), or press `Alt+Up` to go up one folder and `F5` to refresh. Right-click selected file(s) -> **Copy Path -> Relative Path / Absolute Path** to copy single or multi-line paths ([`PathCopyRules`](../Src/HackPDM/FileManager/PathCopyRules.cs)).
    - Use **Layout** in the top toolbar (`Balanced`, `Widescreen`, `Sidebar Right`, `Focus Files`) or drag pane title grips (`Folders`, `Details`, `Preview`) past the 6 px drag threshold to dock panes left, right, or bottom without triggering accidental drags on clicks.
    - Toggle **Grouped**, **Inactive**, or **Pin** (always on top) chips. Both the flat table (`UseAlternatingRowColors`) and **Grouped** views display subtle theme-aware alternating row tinting and active `▲`/`▼` column sort indicators. Open **`...` -> Manage File Types** to inspect server-configured file types (`hp.type`) and exclusion filters (`hp.entry.name.filter`).

---

## 4. Search & Dependency Graph

### Vault Search (`Ctrl+F`)
- Opens the **Search** drawer docked left or right (collapsible to a compact search bar with **Options** popover and **Results** quick-jump dropdown, or detachable into its own window). Opening **Search** or switching between compact and full modes automatically focuses and selects the **Filename** input; press `Escape` to close.
- Filter by **Match** operator (default `ILike`), **Filename**, **Max** results (default `100`), scope checkboxes (**Checked Out to Me**, **Local Only**, **Deleted on Server**), and multi-rule **Property Filter Builder** conditions (**Add Rule**, **Remove Selected Rule**, **Clear Rules**; press `Enter` in **Value** to add a rule).
- Press `Enter` to run a search—starting a new search automatically cancels and supersedes any in-flight query. Double-click a result—or right-click—to **Show in File Manager**, **Checkout**, **Checkout and Open**, **Undo Checkout**, or **Open**.

### Dependency Graph (`Ctrl+2`)
- Open **Graph** (`Ctrl+2`) from the rail, or right-click files in **Files** -> **Show in Dependency Graph**.
- Browse the collapsible **Folders** (also lazy-loaded per layer on expand) and **Files** drawers on the left, switch relationship direction (**Children**, **Parents**, **Both**), configure traversal **Limits** (`Depth`, `Breadth`, `Branches`, where `0` means no limit; clearing a box resets it to `0`, and **Clear limits** resets all three at once), and pan by dragging or zoom with the mouse wheel or `-`/`+` controls (`0.1x–4.0x`, **Fit**).
- Click a node to open the bottom **Details** panel (press `Escape` to close it; use **Graph around it** or **Show in file manager**), or double-click a node to rebuild the graph around it. Right-click any node to **Show only paths to `<file>`** (or the selected files), **Show the whole graph** (when path-focused), or **Show the graph around this file**.

---

## 5. File Status & Folder Icon Legend

### Entry Status Codes
| Code | Meaning |
| :--- | :--- |
| **Ok** | Local copy matches the latest server version (read-only). |
| **Cm** | Checked out to **Me** (writable; ready to edit and commit). |
| **Co** | Checked out to **Someone Else** (read-only until released). |
| **Lm** | **Locally Modified** (differs from server; check out before committing). |
| **Nv** | **Newer Version** exists on the server (run **Download / Get Latest**). |
| **Lo** | **Local Only** (not yet committed to the vault). |
| **Ro** | **Remote Only** (exists in vault; not downloaded locally yet). |
| **Dt** | **Deleted** logically on the server (visible with **Inactive** enabled; restorable). |
| **Ft** | **Unregistered Type** (extension/type not configured on Odoo `hp.type`). |
| **If** | **Ignored by Filter** (excluded by server `hp.entry.name.filter` rules). |
| **Ds** | **Destroyed** (marked permanently destroyed). |

### Folder Tree Icons & Badges
- **Amber folder:** Exists on both server and local disk (synced).
- **Green `+` badge:** Local-only folder not yet committed to the server.
- **Blue dot badge:** Server-only folder not downloaded locally yet.
- **Transient `( + )`, `( . )`, `( - )` badges:** Live watcher indicators for recent creations, edits, or deletions in background folders.

---

## 6. Themes, Status & Accessibility (`Settings`, `Ctrl+5`)

- **Theme:** Switch **Colors** presets (**System (light or dark)**, **Dark**, **Light**, **Navy blue**), corner/density **Style** presets (**Compact**, **Default**, **Modern**, **Fancy**), and **Show branching guide lines in folder trees**. Customize individual Material color roles live using the color picker or `#AARRGGBB`/`#RRGGBB` hex input alongside live component previews, then **Save theme**, **Undo unsaved**, **Reset color**, or **Reset all colors**.
- **Status:** Configure **Log History Limit** (`10`–`1,000,000`), **Close the status window when an operation completes**, **Download Persistence & Resume**, or clear saved download/status history.
- **Accessibility ([`AccessibilitySettingsView`](../Src/HackPDM/Settings/AccessibilitySettingsView.xaml)):**
  - **Primary typeface:** Choose between `Inter` (default), `Barlow`, `Open Sans`, `Segoe UI`, and `IBM Plex Sans`.
  - **Size preset & fine-tune sliders:** Pick `Extra small`, `Small`, `Medium`, `Large`, or `Extra large`, or fine-tune individual sliders (`List font` `9–18 px`, `Chrome` `10–18 px`, `Row height` `18–50 px`, `Tree row` `18–45 px`, `Cell pad X` `2–12 px`, `Tracking` `-0.02–0.05 em`). Changes apply live across every open window.
  - **High-contrast text:** Draws primary and secondary text, icons, and dividers in full-strength colors without changing sizes.
  - **Comfortable row spacing:** Adds `8 px` vertical breathing room to rows in folder trees, entry lists, and tables.
- **About & Updates:** View client/runtime version, check for updates, open release notes, open logs, export a redacted diagnostics `.zip` bundle (**Export Diagnostics Bundle**), or open project documentation.

---

## 7. Reporting Issues & Exporting Diagnostics

If you encounter an error:
1. **Export a Diagnostics Bundle (Recommended for Administrator Support):** Open **Settings (`Ctrl+5`) -> About & Updates -> Export Diagnostics Bundle** and choose where to save `hackpdm-diagnostics-YYYYMMDD-HHmmss.zip`. This packages a sanitized `summary.json` (client version, OS/runtime, server address/DB, credential store status, and feature flags), `logs/` (`.log` and `.txt` files including recent crash dumps), and `config/` (`.json` settings) with passwords, API keys, URL credentials, and `swdocmgr_key` automatically redacted (and symlinks skipped) so the archive can be shared safely with your administrator.
2. **Copy a Quick Status Summary (`Alt+S`):** Open the **Status** drawer (`Alt+S`), which can run in either **Full Log** (3-pane **Operations**, **Info**, and **Warnings & Errors**, docked or detached) or compact **Minimal** mode. In **Minimal** mode, hovering **Info**, **Warnings**, or **Errors** displays a live hover preview card (up to 8 recent entries); clicking any pill (including **Processing**), a hover card, or **Full Log** switches to the full Status view. Click **Copy Diagnostics** to copy a redacted text summary (client version, OS, runtime, server URL/DB, log tail, and error counts) to your clipboard.
3. **Open Logs Directly:** Click **Logs Folder** in **Status** (or **Settings (`Ctrl+5`) -> About & Updates -> Open Logs Folder**) to inspect or attach `hackpdm-YYYYMMDD.log` or `crash-*.log` from:
   - **Windows:** `%LOCALAPPDATA%\HackPDM\logs`
   - **Linux:** `${XDG_DATA_HOME:-~/.local/share}/HackPDM/logs`
   - **macOS:** `~/Library/Application Support/HackPDM/logs` (falling back to `~/.local/share/HackPDM/logs`; all platforms honor `$HACKPDM_DATA_DIR/logs` if set)

See [README.md](../README.md), [Administrator Runbook](ADMIN_RUNBOOK.md), [Release & Update Rollout Guide](RELEASING.md), and [Automation Surface](AUTOMATION.md) for administrator, CI/release, and MCP automation documentation.
