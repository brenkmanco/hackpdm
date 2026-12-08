# HackPDM Engineer Quick-Start Guide

## 1. Installation & Updates

### Installing HackPDM
- **Windows (`x64`):** Download `HackPDM-<version>-win-x64-setup.exe` from your administrator's release link or GitHub Releases and run it. It installs per-user under `%LOCALAPPDATA%\Programs\HackPDM` (no local Administrator rights required) and preserves existing settings and credentials across upgrades. (A portable `HackPDM-<version>-win-x64.zip` archive is also published.)
- **Linux (`x64`):** Extract `HackPDM-<version>-linux-x64.tar.gz` and run `./install-desktop-entry.sh` from the extracted folder to register the desktop launcher (`~/.local/share/applications/hackpdm.desktop`) and icon, then launch **HackPDM**.
  - Software Skia rendering is used by default for X11 stability; if needed, override with `HACKPDM_X11_RENDERER=software|opengl|vulkan` (or `HACKPDM_X11_OPENGL=1`).
- **macOS (`arm64` / `x64`):** Extract `HackPDM-<version>-osx-arm64.tar.gz` or `HackPDM-<version>-osx-x64.tar.gz` and run `HackPDM`.

### Staying Up to Date
- On **Odoo Login**, HackPDM checks your server's configured client version policy (`client_version` / `client_latest_version`) with GitHub Releases fallback and verifies the package's SHA-256 checksum.
- **Windows:** Clicking **Download & Install** verifies the installer checksum, launches the setup executable with `/CLOSEAPPLICATIONS`, and exits HackPDM automatically.
- **Linux & macOS:** HackPDM downloads and SHA-256 verifies the release archive, opens the download folder, and prompts you to close HackPDM and extract/install manually.
- You can check for updates anytime under **Settings (`Ctrl+5`) -> About & Updates -> Check for Updates**.

---

## 2. First-Time Setup & Login

Use the left navigation rail to move between top-level views: **Files** (`Ctrl+1`), **Graph** (`Ctrl+2`), **Profiles** (`Ctrl+3`), **Configs** (`Ctrl+4`), **Search** (`Ctrl+F`), **Status** (`Alt+S`), and **Settings** (`Ctrl+5`).

1. **Create an Odoo API Key (Recommended):**
   - Sign in to the Odoo web portal -> open your user profile menu -> **Preferences -> Account Security -> New API Key**.
   - Copy the generated key and store it securely.
2. **Configure Odoo Connection & Local Folders (`Configs`, `Ctrl+4`):**
   - Open **Configs** (`Ctrl+4`) from the left rail (or click **Configurations…** from the **Profiles** page).
   - Under **Odoo Connection**, enter **Odoo Address** (server hostname or URL), **Port** (`443`), keep **Use HTTPS (recommended)** enabled, **Database**, **User**, and **Password or API key**. Click **Save**.
   - Under **Local Folders**, set your **Local Vault Folder (PWA)** and **Temporary Folder** (these two folders cannot match or be nested inside each other). Click **Save**.
3. **Test Connection & Sign In (`Profiles`, `Ctrl+3`):**
   - Switch to **Profiles** (`Ctrl+3`).
   - Click **Test Connection** to verify DNS resolution, TCP reachability, and Odoo `common/version` health (details appear in **Status Messages**).
   - Click **Odoo Login** to sign in and open the **Files** workspace.
   - Use the **`...`** menu next to **Odoo Login** to import/export JSON profile backups (**Load JSON Profile…**, **Save Profile to JSON -> With Password… / Without Password…**, or **Create Template JSON…**). Use **Sign Out** on the Active Profile card before switching accounts or servers.

---

## 3. Daily CAD & PDM Workflow (`Files`, `Ctrl+1`)

### SolidWorks vs. Cross-Platform / Non-SolidWorks Usage
- On **Windows** when your administrator has configured the SolidWorks Document Manager license key (`swdocmgr_key`) on the Odoo server, HackPDM uses the native SolidWorks Document Manager (`SwDocMgr`) to extract assembly references, configurations, and custom properties.
- On **Linux**, **macOS**, or Windows machines without SolidWorks/a server-configured Document Manager key, HackPDM automatically uses its built-in managed SolidWorks reader (`SwFileReader`), allowing full file browsing, dependency inspection, checkouts, and commits without SolidWorks installed.

### Core File & Folder Operations
1. **Get Latest (Download):**
   - Right-click a folder (**Download Latest (All)** or **Download Options -> All / Top Directory**) or selected file(s) (**Download**). Downloaded files are marked read-only until checked out.
   - If a large download is interrupted and **Download Persistence & Resume** is enabled, click **Resume Download** in the top banner (or in **Status**) to continue from where it stopped.
2. **Check Out:**
   - Right-click file(s) or a folder -> **Checkout**. This locks the entries to your account on Odoo and removes the local read-only flag so CAD tools or editors can save changes.
3. **Edit & Live Watcher Feedback:**
   - Edit and save files normally in your local PWA folder. The local file watcher updates file statuses automatically and flashes brief `( + )` created, `( . )` updated, or `( - )` deleted badges on background folders in the tree.
4. **Commit:**
   - Right-click the modified file(s) or folder -> **Commit** (or open the **Changes** tab -> **Commit Folder**) and enter a commit message.
   - HackPDM scans CAD references, uploads modified files, links assembly dependencies, extracts properties and thumbnails, releases your checkout, and marks committed local copies read-only again.
5. **Undo Checkout:**
   - Releases your checkout lock on Odoo.
   - If local files have uncommitted changes, HackPDM prompts whether to revert them: choose **Yes** to overwrite with the latest server version (marked read-only), or **No** to release the server lock while keeping your local edits **writable** on disk so work is never silently lost. Unmodified files are marked read-only.
6. **Open & Version History:**
   - Double-click an entry (or right-click -> **Open / Open Options -> Preview Latest Remote / Latest Local / File Directory**).
   - Inspect the **Details Inspector** tabs (**History**, **Where Used**, **Dependents**, **Properties**, **Info**). Right-click rows in **History** to download, open, or move specific historical versions to your Temporary or working folder; double-click rows in **Where Used** or **Dependents** to locate those files.
7. **Delete & Restore:**
   - Right-click file(s) for **Delete Local** (removes local disk copy only) or **Delete Options -> Local / Logical / Permanent**; right-click folders for **Delete -> Local / Logical** or **Restore All / Restore Options -> All / Top Directory**.
   - Toggle the **Inactive** chip above the file list to inspect or restore logically deleted (`Dt`) files.
8. **Preview & Picture-in-Picture (PiP):**
   - Click any file or version row to view its thumbnail in the **Preview** pane.
   - Click the **Pop preview into Picture-in-Picture window** button (`PiP`) to float an always-on-top preview (`CompactOverlay` on Windows) over SolidWorks or other tools.
   - Click the **Upload custom preview image** button for a committed file (available to PDM Admins, the current checkout holder, or the version creator; PNG/JPEG/BMP/GIF/WebP up to 4 MiB).
9. **Workspace Layout & File Type Rules:**
   - Use **Layout** in the top toolbar (`Balanced`, `Widescreen`, `Sidebar Right`, `Focus Files`) or drag pane title grips (`Folders`, `Details`, `Preview`) to dock panes left, right, or bottom.
   - Toggle **Grouped**, **Inactive**, or **Pin** (always on top) chips, press `F5` to refresh, or open **`...` -> Manage File Types** to inspect server-configured file types (`hp.type`) and exclusion filters (`hp.entry.name.filter`).

---

## 4. Search & Dependency Graph

### Vault Search (`Ctrl+F`)
- Opens the **Search** drawer docked left or right (collapsible to a compact search bar or detachable into its own window).
- Filter by filename (with match operator such as `ILike`), **Max Results**, scope checkboxes (**Checked Out to Me**, **Local Only**, **Deleted on Server**), and multi-rule **Property Filter Builder** conditions.
- Double-click a result—or right-click—to **Show in File Manager**, **Checkout**, **Checkout and Open**, **Undo Checkout**, or **Open**.

### Dependency Graph (`Ctrl+2`)
- Open **Graph** (`Ctrl+2`) from the rail, or right-click files in **Files** -> **Show in Dependency Graph**.
- Choose folders/files from the collapsible left drawers, switch relationship direction (**Children**, **Parents**, **Both**), set traversal **Limits** (`Depth`, `Breadth`, `Branches`), and pan/zoom (`0.1x–4.0x`, **Fit**).
- Right-click any node to **Focus dependencies**, **Show only paths to this node**, **Copy filename**, or **Open details**, and use the bottom **Details** panel for **Graph around it** and **Show in file manager**.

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
- **Theme:** Switch color presets (**Light**, **Dark**, **NavyBlue**, or **System**), corner/density styles (**Compact**, **Default**, **Fancy**), tree branch guide lines, or customize individual Material color roles with live component previews.
- **Status:** Configure **Log History Limit** (`10`–`1,000,000`), **Auto-close after success**, **Download Persistence & Resume**, or clear saved download/status history.
- **Accessibility:** Adjust **Text size** (`Small`, `Medium (default)`, `Large`, `Extra large` — scales UI fonts and row spacing on Linux/macOS, and scales row spacing on Windows to complement Windows Settings -> Accessibility -> Text size), **High-contrast text**, and **Comfortable row spacing**.
- **About & Updates:** View client/runtime version, check for updates, view release notes, or open logs and project documentation.

---

## 7. Reporting Issues & Exporting Diagnostics
If you encounter an error:
1. Open the **Status** drawer (`Alt+S`), or hover/click the **Processing**, **Info**, **Warnings**, or **Errors** pills in the compact bottom strip to pin live log cards.
2. Click **Copy Diagnostics** to copy a redacted summary (client version, OS, runtime, server URL/DB, log tail, and error counts) to your clipboard. Passwords, API keys, URL credentials, and large base64 payloads are automatically redacted.
3. Click **Logs Folder** (also available under **Settings -> About & Updates -> Open Logs Folder**) to attach the latest `hackpdm-YYYYMMDD.log` or `crash-*.log` from:
   - **Windows:** `%LOCALAPPDATA%\HackPDM\logs`
   - **Linux:** `${XDG_DATA_HOME:-~/.local/share}/HackPDM/logs`
   - **macOS:** `~/Library/Application Support/HackPDM/logs` (falling back to `~/.local/share/HackPDM/logs`; all platforms honor `$HACKPDM_DATA_DIR/logs` if set).
