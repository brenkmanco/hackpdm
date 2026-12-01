# HackPDM Functional Audit Report

**Date:** 2026-12-01 · **Commit audited:** `53d9042` (main) · **Scope:** desktop client (Src/HackPDM), core library (Src/HackPDM.Core), Odoo 16 addon (Odoo/addons/hackpdm) and deployment config.

**Status:** audited as a test-and-report pass, then the Critical and High findings were fixed on branch `fix/audit-critical-high` (see "Fix status" below). Medium and Low findings are still open.

## Fix status (Critical and High)

| ID | Fix | Commit | Verified by |
|---|---|---|---|
| S7-01 / S1-02 | `_compute_latest_release` picks the newest `hp.release` from `release_ids`, so `get_entries` no longer crashes and a folder with a released file lists normally. | `6a92542` | New addon test fails before the fix (AttributeError) and passes after; addon tests 97/97. |
| S1-04 (+ S6-07, S7-14) | New admin-only `hp.entry.permanent_delete(ids)` deletes properties, versions (with their stored files and links) and entries in one transaction; the client makes that single call. | `af22c8f` | Addon tests 99/99, including a PDM-only admin delete and a refused engineer; live permanent-delete and attack tests 9/9. |
| S6-01 | Payload-sized timeouts: `OdooRpc.BulkTimeout` (120 s) for bulk create/stage, checkout-release writes, `clear_commit` and inline file reads; `LongTimeout` for `checkout_entry` and `last_available_directory`. | `bf326d8` | Unit tests; large SolidWorks assemblies and slow links still untested. |
| S6-02 / S1-03 | After a failed `start_commit`, the client reads the commit's committed/errored state and, while it is undecided, retries `start_commit` (the server skips decided commits), then reports the server's real outcome. | `bf326d8` | Two new mock-server tests; live re-run with the delaying proxy now ends "Completed!" with the commit on the server (was "Commit failed"). |
| S3-01 / S2-09 | `OperationViewModel` runs operations through a guard that logs a cancel and reports any other failure (no "Completed!" after a failure); every File Manager command outside `RunOperationAsync` and the Logout / Load Profile / Save Profile commands use a guard too. | `f890a1d` | Clean build. The test project can't reach UI view models, so this is not covered by a test. |
| S4-01 (+ S4-04, S6-19; S4-02 / S6-20 for local modes) | "Local only" and "Deleted remotely" scan the working folder first, then look up exactly those names on the server (`=ilike`, escaped, 100 per call). A failed lookup shows "Search failed". The comparer is no longer reset when Local only is ticked. | `35ecb92` | Two new tests fail on the old code and pass now. |
| S1-01 | Root cause is in Uno 6.7.30: on every window resize `VulkanContext.InvalidateCachedSurface` drops the cached SKSurface without disposing it, the GPU image behind it is freed, and the GC finalizer later disposes the surface against freed memory. The X11 build now renders in software by default; `HACKPDM_X11_RENDERER=software|opengl|vulkan` selects another renderer. | `6665cb4` | Smoke driver: Vulkan crashed 2/2 at "pdm write ops"; software passed that step 2/2 with comparable UI stalls (max 196–206 ms). |

After the fixes:
- **Unit tests:** 434 passed, 2 failed, 54 skipped. The 2 failures are the existing S1-08 and S1-09.
- **Live integration tests:** 61/62 passed, 1 skipped, on a dev database restored from the pre-audit backup.
- **Addon tests:** 99/99 passed.

### New findings from the fix pass (not fixed)

- **[N-01] Medium: the smoke dependency-graph step fails on every renderer** with `InvalidOperationException: NavyBlue + Fancy: graph box size` (`Src/HackPDM.SmokeTests/SmokeTestRunner.cs`, step "dependency graph (children, parents, both, zoom)"). The audit never reached this step because of S1-01.
- **[N-02] Low: each live integration run leaves a `new-<guid>` folder on the server.** A second run against the same database then fails `DirectoryNavigationTests.DirectoryTree_ContainsSeededHierarchy`. Crashed smoke runs leave `smoke-op-*` files in `Parts`, which fails `DirectoryEntries_ListSeededFiles`.
- **[N-03] Note: Vulkan stays opt-in only.** It is unsafe on Uno 6.7.30 until Uno disposes the dropped surface, so check `HACKPDM_X11_RENDERER=vulkan` again after any Uno upgrade.

## How this was tested

- **Runtime (section 1):**
  - Built the app and ran the unit tests, the live integration tests against the dev Odoo server (`localhost:8069`, db `odoopdm`), and the Odoo addon tests on a throwaway database.
  - Ran the app's own smoke-test driver against the dev server.
  - Ran a throwaway test program that calls the core library directly against the live server, and checked each result in PostgreSQL.
  - Asked to confirm specific findings from sections 2–7 at runtime.
- **Code tracing (sections 2–7):** every view, view model, command, button, context-menu item, keyboard shortcut, event handler and binding was traced from the screen through the core services down to the server methods. Each section covers one area of the app.

| Check | Result |
|---|---|
| Build (Linux desktop target) | 0 errors, 2 warnings |
| Unit tests (offline) | 430 passed / **2 failed** / 54 skipped (need live Odoo) of 486 |
| Live integration tests | 61 / 62 passed (very-large-file test skipped) |
| Odoo addon tests | 97 / 97 passed |
| Desktop app smoke run | **Crashed (segfault) in 3 of 3 runs** |
| Core library run against the live server | 22 / 23 checks passed (the 1 miss was a wrong expectation in the test program) |

## Findings summary

| Section | Critical | High | Medium | Low | Total |
|---|---|---|---|---|---|
| 1. Build, tests & live runtime | 1 | 3 | 6 | 6 | 16 |
| 2. Shell, Login, Common controls & Theming | 0 | 0 | 5 | 10 | 15 |
| 3. File Manager & Status | 0 | 1 | 5 | 15 | 21 |
| 4. Dependency Graph & Search | 0 | 1 | 2 | 5 | 8 |
| 5. Settings & Configuration | 0 | 0 | 6 | 11 | 17 |
| 6. Core services (Pdm, Odoo RPC, Services, Credentials, SolidWorks) | 0 | 1 | 9 | 11 | 21 |
| 7. Odoo server addon & deployment | 0 | 1 | 12 | 8 | 21 |
| **Total** | **1** | **7** | **45** | **66** | **119** |

Some findings appear in more than one section: one section found the problem in the code, and section 1 confirmed it at runtime. They are counted in each section, and the cross-reference table below links them.

## Critical and High findings

| ID | Severity | Finding | Confirmed at runtime? |
|---|---|---|---|
| S1-01 | Critical | Desktop app segfaults during PDM write operations. The commit reaches the server, then the process dies; the crash is in the garbage collector's cleanup of a SkiaSharp drawing surface (likely MessageBox's own top-level window). | Yes, 3/3 runs |
| S1-02 / S7-01 | High | A folder lists as **empty** once any file in it has an approved release. `_compute_latest_release` calls `first_helper` on `hp.version`, which only exists on `hp.entry`, so it raises AttributeError, and `get_entries` swallows it and returns `{}`. | Yes |
| S1-03 / S6-02 | High | When `start_commit` takes longer than the client timeout, the client reports "Commit failed" while the server finishes the commit; a retry then fails. | Yes (delaying proxy) |
| S1-04 | High | Permanent delete by a PDM admin who is not an Odoo system admin fails at the attachment-delete step **after** the relationships were already deleted, leaving a partial delete. | Yes |
| S3-01 (+ S2-09) | High | An exception or cancel inside a PDM command closes the whole app: `RunOperationAsync` has no try/catch, and `AsyncRelayCommand` passes the exception up to the app's global handler. Simple trigger: pressing Cancel while Logical Delete or Restore is loading records. | Code traced |
| S4-01 (+ S6-19) | High | Search's "Local only" mode with a file name lists server files as local-only (the server lookup matches the exact name, the local scan matches *name*). With an empty name it downloads every file record on the server. | Code traced |
| S6-01 | High | The default RPC timeout is 5 s, and heavy calls (bulk create/write, `clear_commit`, checkout of large selections, 4 MiB inline reads) don't override it. Writes get only one attempt. | Not reproduced at local latency with 400 files; untested with large SolidWorks assemblies or a slow network |

## Problems found in several places

| Problem | IDs |
|---|---|
| Exceptions escaping async commands close the app | S3-01, S2-09, S5-12 |
| A server timeout is shown as a failure even though the server finishes the commit | S6-02, S1-03 |
| Committed files stay writable | S6-04, S1-05 |
| Checkout and undo checkout silently include every dependency; undo keeps local edits but makes them read-only | S6-05, S3-04, S1-06, S1-15 |
| Folder-name case differences on Linux create duplicate folders | S6-08, S1-07, S1-13, S3-17, S5-13 |
| The server read helpers swallow exceptions, so the client shows empty results | S7-02, S7-01, S1-02, S4-02, S6-20 |
| Permanent delete is not atomic | S6-07, S7-14, S1-04 |
| Fresh install has no root folder, so nothing can be committed | S7-10, S1-10 |
| Settings are reset on module upgrade | S7-16, S1-12 |
| N+1 queries during checkout | S7-09, S1-11 |
| Search's "Local only" and error handling | S4-01, S4-02, S4-04, S6-19, S6-20, S6-21, S6-22 |
| Settings/UI config save races and the deferred save before exit | S5-04, S5-05, S2-12, S2-15 |
| Credentials saved from Settings are not persisted | S5-06, S5-07 |
| Search for both parents and children: some parent links can be missing | S4 handoff, S7-18 |

## Not tested

- **Windows-only:** the WinUI 3 target, SolidWorks Document Manager (references in real assemblies, COM thread-safety during commit staging), and the Windows updater install path.
- **OS keyring:** behaviour when the keyring is locked, or its prompt is cancelled, was not tried, to avoid touching the real keyring (S6-16 is from code reading only).
- **Smoke test steps after the crash:** the dependency-graph and theme-matrix steps never ran because of S1-01. The smoke runs opened windows on the real display, because Xvfb isn't installed.
- **Very large files and slow networks:** files over 2 GiB (size fields are 32-bit) and a slow-network latency sweep for S6-01.
- **Physical interaction:** sections 2–7 are code tracing, not clicking. Findings marked as runtime-dependent need checking in the running app.

## Changes made to the test environment

- **Fix pass:** after the fixes, `odoopdm` was restored from the pre-audit backup and upgraded with `-u hackpdm`. The audit's test data is gone. One live integration run and two smoke runs have been made since, and they left a `new-*` folder and some logically deleted `smoke-op-*` entries.

- **`odoopdm` (dev database):**
  - Backed up first to `/tmp/claude-1000/-home-moony-Documents-dev-wyrmpdm/efd71060-8f01-4fdf-86d5-e8e90de56d76/scratchpad/logs/odoopdm-before-audit.dump` (`pg_dump -Fc`).
  - Upgraded with `-u hackpdm`, because the installed module (Nov 17) was older than the addon source (Nov 18–19).
  - Test data left in place:
    - Folders and files named WF\*, BULK\* (400 files), RO\*, PADM\*, SLOW\* and AUDIT\*.
    - `smoke-op-*.txt` and `cc*.txt` files in `root\Projects\Parts`.
    - Many integration-test users, plus `audit-pdmadmin` (uid 37).
    - An approved release on `f000.txt` in folder 49, so that folder now lists as empty because of S1-02.
- **New database `audit_addon_tests`** in hackpdm-dev-pg.
- **Repo:** no source changes. `bin/` and `obj/` were rebuilt, and the last desktop build has the smoke tests compiled in (`-p:EnableSmokeTests=true`).

---

## 1. Build, Tests & Live Runtime

### What was tested
- **Build.** `dotnet build HackPDM.sln -c Debug -p:Platform=x64 --no-incremental` built with 0 errors and 2 warnings. The app was also built with `-p:EnableSmokeTests=true` and still had 0 errors. The Windows TFM cannot be built on Linux (`UNOB0014`, by design), so it was not pursued.
- **Unit tests, offline** (`Src/HackPDM.Tests`, no `ODOO_URL`): 486 total, **430 passed, 2 failed, 54 skipped**. All 54 skips are live-Odoo tests that skip because `ODOO_URL` is unset.
- **Live integration tests** against the dev server (`ODOO_URL=http://localhost:8069 ODOO_DB=odoopdm`, filter `Integration`): 62 total, **61 passed, 1 skipped**. The skipped test is `VeryLargeFile_CommitAndGetLatest`, which needs `HACKPDM_BIG_FILE_MB`.
- **Odoo addon tests.** Ran `odoo -d audit_addon_tests -i hackpdm --test-enable --test-tags /hackpdm` on a throwaway DB: **97/97 passed**. The ERROR lines in the log come from negative tests and are expected.
- **App smoke driver** (`HACKPDM_SMOKE_TEST=1`, DISPLAY=:0, because xvfb-run/Xvfb is not installed): **3 runs, 3 crashes (SIGSEGV)** in the step "pdm write ops". The 8 steps before it pass. The "dependency graph" and "capture visuals" steps never ran.
- **Scratch Core harness** (`scratchpad/harness`, `scratchpad/harness2`) run against the live server, with every result checked against psql:
  - **Passed:** login, wrong-password refusal, types/properties/settings vs DB, directory tree count vs DB, entry list vs DB, search (name, max results, checked-out-to-me, deleted-remotely), dependency graph children/parents, where-used/children, version info, commit new file (sha1 matches the attachment), checkout, commit v2, history (2 rows with user), undo checkout, get latest, logical delete/restore, permanent delete (admin). That is 22 of 23 checks; the one miss was a mistake in my own expectation, not a product bug.
  - **Also run:** 400-file bulk commit/checkout/undo, a slow start_commit through a delaying proxy, assembly checkout, a case-mismatched folder, and permanent delete as a PDM-admin who is not a system admin.
- **Also run:** the sibling-requested runtime checks for S6-01/02/04/05/08 and S7-01/09/10/16/(5)/(6). Their verdicts are in the table at the end.

### Findings

### [S1-01] Desktop app segfaults (SKSurface finalizer) during the PDM write-ops smoke step
- **Severity:** Critical
- **Location:** native crash inside Uno/Skia rendering. The suspected trigger is the secondary top-level window opened by `Src/HackPDM/Common/MessageBox.xaml.cs:135` (`WindowHelper.CreateWindow`) and closed at `:124`. The smoke step is `Src/HackPDM.SmokeTests/SmokeTestRunner.cs:349-414`.
- **Expected:** commit → checkout → undo checkout → get latest → logical delete completes, and the process exits 0.
- **Actual:** the process dies with SIGSEGV (exit 139) after the commit reaches the server and before the checkout. This happened in 3 of 3 runs. No managed exception is logged and no smoke report is written, because the process dies before it can write one.
- **Evidence:**
  - `DISPLAY=:0 HACKPDM_SMOKE_TEST=1 ... dotnet Src/HackPDM/bin/x64/Debug/net10.0-desktop/HackPDM.dll` printed `Segmentation fault`, `EXIT=139`. The last line was `PASS live file changes`.
  - Crash reports (`DOTNET_EnableCrashReport=1`) were written to `scratchpad/logs/crash2.dmp.crashreport.json` and `crash3...`. The crashed thread is the GC finalizer: `SkiaSharp.SKNativeObject.Finalize() → SKSurface.Dispose(Boolean) → SKObject.Dispose(Boolean)` → native. An undisposed `SKSurface` is being finalized off the render thread.
  - The server state shows the commit landed but nothing after it: entries 65/66/67 `smoke-op-*.txt` exist with 1 version each and no checkout.
  - The checked-in `smoke-report.json` (Nov 17, all passed) predates the write-ops step.
  - Any user flow that opens and closes a MessageBox window (e.g. the commit "Completed" notice) is a likely crash path on Linux.

### [S1-02] Folder listing breaks once any file in it has an approved release (confirms S7-01)
- **Severity:** High
- **Location:**
  - `Odoo/addons/hackpdm/models/hp_entry.py:303`: `first_helper` is called on an `hp.version` recordset, but it is only defined on `hp.entry` at `:215`.
  - The error is swallowed by `hp_directory.py:313-338` (`get_entries`).
- **Expected:** `get_entries([dir, False])` still lists the folder after a release review is approved.
- **Actual:** before approval it returns 400 entries. After `hp.release.review.reviewer_decision(id, True)` on one file it returns `{}`, so the whole folder appears empty in the client. The Odoo log shows `ERROR get_entries failed for directory 49 ... AttributeError: 'hp.version' object has no attribute 'first_helper'`.
- **Evidence:** `scratchpad/odoo/s7_01.py 70` printed `get_entries before: 400 entries`, `review 1 {'accepted': True, 'release_id': 1}`, `get_entries after approve: 0 entries {}`.

### [S1-03] Client reports a commit as failed while the server commits it anyway (confirms S6-02)
- **Severity:** High
- **Location:** `Src/HackPDM.Core/Odoo/Models/HpPDMCommit.cs:55-71` (`ServerCommit`): after a timeout it reads `committed` once and returns failure. The default `CommitTimeoutMs` is 15 min (`:13`).
- **Expected:** when `start_commit` outlives the client timeout, the client does not report a definitive failure for a commit the server goes on to apply. It should wait or poll, or report the result as "unknown".
- **Actual:** the client logs `ERROR: Commit failed on the server: The operation was canceled` and returns after 3.1 s. Twelve seconds later the server has finished the commit: hp.pdm.commit 49 changed from `committed=false` to `true` and the entry exists. The local file was left writable, so it looks like it was never committed.
- **Evidence:**
  - Setup: a proxy (`scratchpad/proxy/slowproxy.py 8070 6`) delays forwarding `start_commit` by 6 s, and the harness sets `HpPDMCommit.CommitTimeoutMs=3000`.
  - Run: `harness2 slow`.
  - Output: `db right after client returned: entry=0 commits=49:false/false` → `db 12 s later: entry=1 commits=49:true/false`.

### [S1-04] Permanent delete fails for a PDM administrator who is not an Odoo system admin, after already removing data (confirms S7 item 5)
- **Severity:** High
- **Location:**
  - `Src/HackPDM.Core/Pdm/DeleteOperations.cs:84-94`: properties and relationships are deleted first, then the `ir.attachment` unlink at `:86-88` fails.
  - Server side: Odoo attachment ACLs.
- **Expected:** a user in `hackpdm.group_pdm_admin` (to whom `IsCurrentUserPdmAdminAsync()` returns True) can permanently delete. Failing that, nothing is changed.
- **Actual:** `PermanentDeleteAsync` returns False with `ERROR: Unable to delete IR attachments: odoo.exceptions.AccessError: Sorry, you are not allowed to access this document`. Before that error it had already logged `SUCCESS: Deleted version relationships of: 470`, so the operation is partial and not atomic. The entry, version and attachment all remain.
- **Evidence:** test user `audit-pdmadmin` (uid 37; groups HackPDM Administrator plus Internal User, no Settings) ran `harness2 padmin`, which printed `PermanentDeleteAsync returned False; db entry=1 versions=1 attachments=1`.

### [S1-05] Locally committed files stay writable after check-in (confirms S6-04)
- **Severity:** Medium
- **Location:**
  - `Src/HackPDM.Core/Services/PdmWorkflowService.cs:889` (`CommitAsync`): there is no read-only step after the commit.
  - Compare `Pdm/CheckoutOperations.cs:117`/`:171-187`, which do set read-only on undo checkout.
- **Expected:** the file is "writable only while checked out" (the integration test `Checkout_LocalCopyIsWritableOnlyWhileCheckedOut` states this rule). After commit releases the checkout, the local copy should become read-only.
- **Actual:**
  - After the first commit of a new file, `IsReadOnly=False` (mode `rw-rw-r--`).
  - After checkout → edit → commit, the checkout is released on the server but the file is still `IsReadOnly=False`.
  - The user can then edit freely, and the next commit is refused (`entry found remotely but is not checked out to current user`).
- **Evidence:** `harness2 ro` printed `after first commit (not checked out): IsReadOnly=False ... checkout=none`, `after commit of change: IsReadOnly=False versions=2 checkout=none`.

### [S1-06] Checking out an assembly checks out all of its children; undo releases them all too (confirms S6-05)
- **Severity:** Medium
- **Location:** `Src/HackPDM.Core/Services/PdmWorkflowService.cs:757-766` (`CheckoutLatestAsync`, the UI "Check out" command at `HackFileManagerViewModel.cs:1597`) and `:754-755`/`ChangeCheckoutAsync`.
- **Expected:** only the selected file is locked, or at least the user is asked before the referenced parts are locked as well.
- **Actual:**
  - `CheckoutLatestAsync([frame.sldasm])` locks bolt.sldprt, plate.sldprt, arm.sldasm and frame.sldasm. `CheckoutAsync([7])` does the same.
  - `UnCheckoutAsync([7])` releases all four. This would also release child locks the user had taken separately.
- **Evidence:** `harness2 asm` printed `after CheckoutLatestAsync([7]): bolt.sldprt=2, plate.sldprt=2, arm.sldasm=2, frame.sldasm=2, frame.slddrw=-` and `after UnCheckoutAsync([7]): all '-'`.

### [S1-07] Folder-name case mismatch on Linux splits one server folder into two local folders (confirms S6-08)
- **Severity:** Medium
- **Location:**
  - `Src/HackPDM.Core/Services/DirectoryTreeService.cs` (local merge is case-sensitive).
  - Get Latest writes the server's casing via `Pdm/LocalFileWriter.cs`.
  - The server matches case-insensitively (`hp_entry_dir_name_ci_uniq`, `last_available_directory`).
- **Expected:** a local `projects/parts` is treated as the server's `Projects/Parts`, consistently for commit, Get Latest, and the tree.
- **Actual:**
  - Commit from `projects/parts/x.txt` lands in server `root\Projects\Parts` (dir 3).
  - Get Latest of Parts creates a second local `Projects/Parts` beside `projects/parts`, so the files are split across both.
  - The tree shows both: `projects id=0`, `projects/parts id=0`, `Projects id=2`, `Projects/Parts id=3`.
- **Evidence:** `harness2 case` and `harness2 casecommit` printed `dir projects/parts: local-only.txt`, `dir Projects/Parts: readme.txt, plate.txt, ...` and the tree lines quoted above.

### [S1-08] LocalFileWatcher reports a file written into a just-created folder as Updated, not Created (unit test fails every time)
- **Severity:** Medium
- **Location:** `Src/HackPDM.Core/Services/LocalFileWatcher.cs:45-53` (`Merge`: `(Updated, Created) → Updated`) and `:246-252`, where the new-folder scan runs async via `Task.Run(AddContentsOfNewFolder)`.
- **Expected:** `Watcher_CreatesAMissingFolder_AndReportsFilesWrittenRightAfterTheirFolderIsMade` passes, with the new file reported as `Created`.
- **Actual:** the test fails 6 of 6 runs with `no Created for .../Projects/Parts/bracket.txt; saw: Created Projects, Updated bracket.txt, Created Parts`. On Linux/inotify, the `Changed` event for the file arrives before the async folder scan adds `Created`, and the merge rule then keeps `Updated`. New files in new folders reach the file manager as updates of rows that do not exist.
- **Evidence:** `dotnet test --filter FullyQualifiedName~Watcher_CreatesAMissingFolder` failed in 5 consecutive reruns, and also in the full run.

### [S1-09] Flaky unit test: download-resume checkpoint depends on batch order
- **Severity:** Low
- **Location:** `Src/HackPDM.Tests/Operations/PauseAndDownloadResumeTests.cs:723`; the product side is `Src/HackPDM.Core/Pdm/DownloadResumeStore.cs` / `PdmWorkflowService.GetLatestAsync`.
- **Expected:** the first content batch is versions 101/102, so the saved remaining set is `[103,104]`.
- **Actual:** the test fails in 3 of 6 runs with `Expected: [103, 104] Actual: [102, 103]`, which means 101 and 104 were the first batch even with `MaxConcurrency=1`. The batch order is nondeterministic. Resume itself still works, but the test is unreliable.
- **Evidence:** the full run plus 5 filtered reruns: FAIL, FAIL, FAIL, pass, pass, and the full-run FAIL.

### [S1-10] `last_available_directory` raises IndexError when the root folder (id 1) does not exist (confirms S7-10)
- **Severity:** Medium
- **Location:** `Odoo/addons/hackpdm/models/hp_directory.py:491-492` (`search([("id","=",1)])[0]`).
- **Expected:** on a fresh `-i hackpdm` DB, the first commit creates or finds root, or a clear UserError is raised.
- **Actual:** the call fails with `IndexError tuple index out of range`. A fresh install has 0 `hp.directory` rows: the addon does not seed root (only `Odoo/ci/seed_smoke_data.py` creates it). The first client commit on a new install therefore fails.
- **Evidence:** in `odoo shell -d audit_addon_tests`, `hp.directory id1 exists: False count 0`, then `last_available_directory(["root","X"])` raised `IndexError`.

### [S1-11] `checkout_entries` runs about 8 queries per file, including 2 `MAX(id) ... GROUP BY` (confirms S7-09)
- **Severity:** Low
- **Location:** `Odoo/addons/hackpdm/models/hp_version.py:706` (per-file loop into `checkout_entry`) and `hp_entry.py:284` (latest-version compute per record).
- **Expected:** a set-based checkout of N files with a roughly constant number of queries.
- **Actual:** N=10 ran 82 queries (20 of them `SELECT entry_id, MAX(id) FROM hp_version WHERE entry_id = ANY(ARRAY[75]) GROUP BY entry_id`). N=50 ran 402 queries (100 MAX/GROUP BY). This is linear, about 8 queries per file. It was not slow on a local DB: checking out 400 files took 2.4 s end to end.
- **Evidence:** `scratchpad/odoo/shell_odoopdm.py` measured `env.cr.sql_log_count` and captured `odoo.sql_db` DEBUG output (rolled back afterwards).

### [S1-12] Admin changes to `hp.settings` are reverted on every module upgrade (confirms S7-16)
- **Severity:** Medium
- **Location:** `Odoo/addons/hackpdm/data/hp_settings_data.xml:3` (`<data>` without `noupdate="1"`), with `:10-14` setting `restrict_types` to `bool_value=True`.
- **Expected:** a site's `restrict_types=False` survives `-u hackpdm`.
- **Actual:** I set it to False and committed, ran `odoo -d audit_addon_tests -u hackpdm --stop-after-init`, and it read back `bool_value: True`. The same applies to every record in that file, e.g. `client_version` and `restrict_properties`.
- **Evidence:** `shell_tests.py`/`shell_tests2.py` printed `S7-16 set to: False` → `S7-16 RESULT after -u hackpdm: [{'bool_value': True}]`.

### [S1-13] Search in local files is case-sensitive on Linux; server search is not
- **Severity:** Low
- **Location:** `Src/HackPDM.Core/Services/EntrySearchService.cs:199` (`EnumerateFiles($"*{fileName}*", LocalSearchOptions)` with the default `MatchCasing`) and `:29-35`.
- **Expected:** the "local only" and "deleted remotely" searches match names the same way as the server's `ilike`.
- **Actual:** a local-only search for `LOCAL-ONLY` finds 0 hits, while `local-only` finds 1.
- **Evidence:** `harness2 case` printed `local-only search 'LOCAL-ONLY' -> 0 hit(s); 'local-only' -> 1 hit(s)`.

### [S1-14] UI-thread stalls over 250 ms in the smoke run
- **Severity:** Low
- **Location:** login, navigation to the file manager, directory open, and leave/return. The steps are in `SmokeTestRunner.cs:182-310`; the code is in the corresponding views.
- **Expected:** max UI stall of about 250 ms or less.
- **Actual:** max UI stall per step, across 3 runs:

  | Step | Max UI stall |
  |---|---|
  | login | 296 ms |
  | navigate to file manager | 480 ms |
  | open directory (entries) | 247 / 70 / 386 ms |
  | leave and come back | 461 / 556 / 498 ms (restore took 821–954 ms) |
  | live file changes | 175–243 ms |

  The checked-in Nov 17 report had lower numbers: navigate 282 ms, leave/return 254 ms.
- **Evidence:** `scratchpad/logs/smoke*.log` PASS lines.

### [S1-15] Undo checkout keeps the local edit but makes the file read-only
- **Severity:** Low
- **Location:** `Src/HackPDM.Core/Pdm/CheckoutOperations.cs:117` (`SetLocalReadOnly(entry, true)`), with no revert to the vault version.
- **Expected:** "undo checkout" either restores the vault version or warns that the local changes stay. It should not quietly lock a modified file.
- **Actual:** the file still contains `edit to discard` and is now `IsReadOnly=True`. No message mentions the kept edit (the reporter only logs `Unchecking out 1 entry(ies)...`).
- **Evidence:** `harness2 ro` printed `after undo checkout: content='edit to discard' IsReadOnly=True`.

### [S1-16] Build warnings
- **Severity:** Low
- **Location:**
  - `Src/HackPDM/Themes/ThemeService.cs:172`: CS0618, `BaseTheme.ColorOverrideDictionary` is obsolete.
  - `Src/HackPDM/Styles/HackControls.xaml:171`: Uno0001, `ContentPresenter.LineHeight` is not implemented in Uno, so it has no effect on desktop.
- **Expected:** a clean build.
- **Actual:** these 2 warnings. There are no nullable or unused-variable warnings.
- **Evidence:** `scratchpad/logs/build-rebuild.log`.

### Sibling verification requests
| ID | Verdict | Notes |
|---|---|---|
| S6-01 (5 s RPC timeout) | **Not reproduced at LAN latency**; partly untestable | 400 files: commit 5.6 s, checkout-latest 2.4 s, undo checkout 1.3 s, with no RPC timeouts and DB counts correct (400/400/0). The assembly with hundreds of references could not be tested: there are no SolidWorks sample files, and the SW Document Manager needs Windows. Behaviour on a slow server was not tested. |
| S6-02 (client reports failure, server commits) | **Confirmed** | S1-03 |
| S6-04 (files stay writable after commit) | **Confirmed** | S1-05 |
| S6-05 (assembly checkout locks children) | **Confirmed** | S1-06 |
| S6-08 (case-differing folder on Linux) | **Confirmed** | S1-07 (duplicate folders and tree nodes, files split between them) |
| S7-01 (get_entries returns {} after a release) | **Confirmed** | S1-02 |
| S7-09 (per-file MAX/GROUP BY in checkout_entries) | **Confirmed** | S1-11 |
| S7-10 (IndexError with no root dir) | **Confirmed** | S1-10 |
| S7-16 (settings reset on -u) | **Confirmed** | S1-12 |
| S7 item 5 (pdm_admin without group_system cannot permanent delete) | **Confirmed** | S1-04 |
| S7 item 6 (libmagic in the image) | **Refuted** | The `hackpdm-odoo:16.0` image built from `Odoo/ci/Dockerfile` (`FROM odoo:16.0`) has `libmagic1`, `libmagic-mgc` and `python3-magic`. `magic.from_buffer(b'%PDF-1.4', mime=True)` returns `application/pdf` inside the dev container. `Odoo/deploy/docker-compose.prod.yml` was not checked. |

### Not tested / limits
- **Headless display:** xvfb-run/Xvfb is not installed, so the smoke tests ran on the user's real X display `:0`. Windows were briefly visible there.
- **Smoke steps not reached:** "dependency graph" and "capture visuals" never ran because of the crash in S1-01. The theme-matrix runs were also skipped.
- **Windows-only items:** the `net10.0-windows` TFM, the SolidWorks Document Manager paths and the Windows credential store need Windows. The OS keyring was not touched (`HACKPDM_CREDENTIAL_STORE=file`).
- **Large files:** files over 2 GiB were not tested (`hp.version.file_size` and `ir.attachment.file_size` are 32-bit Integer fields). The `HACKPDM_BIG_FILE_MB` test was skipped.
- **Stale dev DB:** the hackpdm module installed in `odoopdm` was from Nov 17, while the addon source has schema and ACL changes from Nov 18–19. I backed it up and ran `-u hackpdm` before the live tests, so the results reflect the current source.


---

## 2. Shell, Login, Common Controls & Theming

Scope: `Src/HackPDM/App.xaml(.cs)`, `MainWindow`, `AppComposition.cs`, `Shell/*`, `Login/*`, `Common/*`, `Styles/HackControls.xaml`, `Themes/*`, `Src/HackPDM.Core/Theming/*`. Static reading only; nothing was built or run.

Cross-cutting fact used by several findings: `HackApp.UnhandledException` (App.xaml.cs:54-67) writes a crash dump and calls `Environment.Exit(1)`. CommunityToolkit `AsyncRelayCommand.Execute` (no `FlowExceptionsToTaskScheduler`) re-throws a faulted command task on the UI context. So **any exception that escapes a `[RelayCommand]` Task or an `async void` handler closes the app**.

### Shell: HomeView (navigation rail, shortcuts, docked drawers)

#### [S2-01] Back navigation doesn't cancel a pending rail navigation, so the frame and rail can disagree
- **Severity:** Low
- **Location:** Shell/HomeView.xaml.cs:127-151 (`Navigate`), 201-233 (`GoBack`)
- **Expected:** The last navigation the user asked for wins, and the rail highlights the page that is shown.
- **Actual:** `Navigate` is `async void` and waits up to 250 ms for the window resize. It then checks only `request != _navigationRequest`. `GoBack()` never increments `_navigationRequest`, so a rail click followed by Alt+Left (or the Back button) within that window works like this: GoBack runs and sets the rail to the back target, then the pending `Navigate` resumes and navigates forward anyway. The frame ends on the clicked page while the rail shows the back target.
- **Evidence:** `int request = ++_navigationRequest; … await WhenSizeChangedAsync(…); if( request != _navigationRequest || … ) return;`. GoBack has no `_navigationRequest++`.
- **Confidence:** High from the code. It only shows up when the window size is changing, so the timing window is small.

#### [S2-02] "Toggle" Search/Status shortcuts and rail items don't toggle in two cases
- **Severity:** Low
- **Location:** Shell/HomeView.xaml:68-80 (tooltips "Toggle … (Ctrl+F)", "(Alt+S)"); Common/DialogService.cs:151-162 (`Toggle`); Shell/HomeView.xaml.cs:252-256
- **Expected:** Ctrl+F, Alt+S and the Search/Status rail items open the panel, or close it if it is open, as the tooltips say.
- **Actual:**
  - (a) When the panel is detached into its own window, `Toggle` only calls `open.Activate()`, so it never closes.
  - (b) On the File Manager page, Ctrl+F is consumed first by `HackFileManagerView`'s KeyDown (`Search_Click → ShowSearchWindow`, HackFileManagerView.xaml.cs:1804-1807), so the shell's toggle never runs there and Ctrl+F can't close the drawer.
- **Evidence:** `if( _window is { } open ) { open.Activate(); return; }` at the top of `Toggle`. The child handler sets `e.Handled = true` before the event bubbles to the shell Grid's `HomeView_KeyDown`.

#### [S2-03] Version-mismatch lock shows a misleading page, blocks Settings, and leaves an already-open Search drawer open
- **Severity:** Low
- **Location:** Shell/HomeView.xaml.cs:101-105; Shell/NotLoggedInView.xaml:16-29; Common/DialogService.cs:81, Shell/HomeView.xaml.cs:327-328
- **Expected:** When the server refuses this client version, the user is told an update is required and can still reach app Settings (theme and status settings). Search, which `canOpen` blocks during a mismatch, is closed if it was open.
- **Actual:**
  - Every page other than Profile Manager and Configurations, Settings included, goes to `NotLoggedInView`. That page says "Not Logged In … sign in through Profile Manager" and says nothing about the version or the update.
  - `canOpen`/`ShowSearchPanel` only stop the drawer from *opening*. Nothing closes a docked or detached Search panel when `VersionMismatchMessage` is set during login.
- **Evidence:** `if( AppComposition.Session.IsVersionMismatch && page is not ProfileManager and not Configuration ) Navigate( typeof( NotLoggedInView ) … )`. There is no handler that reacts to the mismatch being set.

Checked, no issues: rail selection sync for clicks, Ctrl+1–5, `Select` from `NavigationService`; slide-direction logic (pattern precedence is correct); `PruneStaleBackStack`; drawer arrange, minimal and swap-side logic; splitter drag math and sign for left/right dock; splitter persistence (`SearchDrawerWidth`/`StatusDrawerHeight` written during drag, `SaveSafe` on DragCompleted); overlay canvas subscribe and unsubscribe; `NavigationService` weak attach.

### App lifecycle (App.xaml.cs, MainWindow, AppComposition)
Checked, no issues: the close path. `Closing` is cancelled and goes through confirm-commit, `PrepareForShutdown`, layout capture, then `UIStorage.Flush` and `HackLogger.FlushAsync`, then `Window.Close()`; the re-entrancy guards are correct. The `Closed` fallback flushes on a foreground thread before `Exit`. Startup theme resources are applied before any page loads. The handler order puts `Window_Closed` before the tracker's `Closed` handler, which is harmless because state is already flushed.

### DialogService / MessageBox

#### [S2-04] `ConfirmAsync` auto-confirms whenever the XAML message box can't be shown (always on non-Windows)
- **Severity:** Medium (the failure is rare, but the default is unsafe)
- **Location:** Common/DialogService.cs:94-95; Common/MessageBox.xaml.cs:159-166, 170-178
- **Expected:** If the dialog can't be shown, a confirmation should fail closed (No/Cancel).
- **Actual:** When `UiDispatcher.Current.RunAsync` throws (for example "UI dispatcher rejected the work item", or window creation fails), `ShowAsync` falls back to `ShowNative`. On non-Windows builds `ShowNative` only logs and returns `DialogResult.OK`. `ConfirmAsync` maps `OK` to `true`, so destructive confirmations are approved without the user seeing anything. On Windows the native box gets `YesNoCancel` flags and works. The same fallback also turns every `YesNo` prompt into `OK`, which callers comparing with `DialogResult.Yes` read as "no".
- **Evidence:** `ConfirmAsync => … is DialogResult.Yes or DialogResult.OK`; `#else … return DialogResult.OK;`.

#### [S2-05] Failure partway through building the message box leaves an empty window behind
- **Severity:** Low
- **Location:** Common/MessageBox.xaml.cs:132-166
- **Expected:** If building the dialog fails, nothing is left on screen.
- **Actual:** The window is created and activated by `WindowHelper.CreateWindow` before `Populate`. If `Populate` (or `ResizeWindow`) throws, the catch shows the native fallback, but the empty, button-less window stays open. Its `Closed → TrySetResult(Cancel)` hook was never attached, so it is orphaned. The `icon` argument is also ignored on the XAML path, so Error, Warning and Question dialogs all look the same.

Checked, no issues: `DockablePanelController` dock/detach/close/minimal transitions (Closed is unsubscribed on Dock, `CurrentPage` and `_window` are reset on close, popups are closed before reparenting); Enter/Esc handling and default-button focus in MessageBox.

### PipWindow

#### [S2-06] On the fallback (non-CompactOverlay) path, PiP loses always-on-top and the no-maximize/no-minimize flags right after they are set
- **Severity:** Medium (needs a runtime check)
- **Location:** Common/PipWindow.xaml.cs:37-65; Common/WindowHelper.cs:317-320, 806-816
- **Expected:** On Linux/Uno Skia, and on Windows when CompactOverlay isn't available, the PiP window stays on top and can't be maximized or minimized.
- **Actual:** `ConfigureWindow` calls `SetWindowType(Overlapped)` and sets `IsAlwaysOnTop`/`IsMaximizable`/`IsMinimizable` on that presenter. It then calls `WindowHelper.ApplyPreset(...)`, whose first step is `window.SetWindowType( preset.Kind )`, which is `AppWindow.SetPresenter(kind)`. In WinAppSDK and Uno, `SetPresenter(AppWindowPresenterKind)` installs a new presenter with default settings, so the flags just set are lost and PiP becomes a normal window.
- **Evidence:** `this.SetWindowType( Overlapped ); presenter.IsAlwaysOnTop = true; … WindowHelper.ApplyPreset( this, preset with { Kind = … Overlapped } )` → `window.SetWindowType( preset.Kind );`
- **Confidence:** Medium. It depends on `SetPresenter` creating a new presenter instance even when the kind is unchanged, which I believe is the platform behavior but did not verify at runtime. The Windows CompactOverlay path is not affected.

PiP lifecycle (Return button → `ReturnRequested`, Closed unsubscribe) is otherwise correct; the owner logic lives in FileManager.

### WindowHelper

#### [S2-07] Switching pages saves the window's current size, including drawer-driven growth, as the page's size
- **Severity:** Low
- **Location:** Common/WindowHelper.cs:430-463 (doc comment at 419-424), 480-491, 700-714
- **Expected:** The doc comment says: "Opening a drawer can still grow the window to the given minimums; that growth is not remembered as the page's size."
- **Actual:** `SwitchMainWindowPage` → `RetargetTrackedWindow` → `CaptureNow(save:false)`. For a non-`MainWindow` key (main-window trackers always use per-page keys), this writes `cfg.PositionAndSize = (pos, dipW, dipH)` unconditionally. Only `HasSavedSize` is protected by `MatchesProgrammaticSize`. If the user ever sized that page before (`HasSavedSize == true`), the drawer-grown or clamped size is written over their saved size on every page switch, so the window "remembers" sizes the user never chose. The same happens after `FitToWorkArea` clamping.
- **Confidence:** Medium.

Checked, no issues: debounced tracker save, programmatic-change suppression, min-size table, `EnsureMinimumSize`, `CreateWindow*` theme attach, `PageWindows` registration and unregistration.

### Login: ProfileManagerView / ProfileManagerViewModel

#### [S2-08] Leaving Profile Manager during sign-in or Test Connection silently aborts it
- **Severity:** Medium
- **Location:** Login/ProfileManagerView.xaml.cs:41-46; Login/ProfileManagerViewModel.cs:160-169, 323-327, 259-261
- **Expected:** Sign-in keeps running (or at least is reported as cancelled) when the user clicks another rail item or presses Ctrl+1–5. Those stay enabled during sign-in because only the page's own buttons bind `IsEnabled` to `IsIdle`.
- **Actual:** `OnUnloaded` calls `ViewModel.Detach()`, which does `CtsHelper.CancelAndDispose( ref _operationCts )`. `LoginAsync` catches `OperationCanceledException`, sets `IsLoggedIn = false` and logs nothing. The VM belongs to the page and is thrown away, so when the user comes back a new VM shows "Not Signed In" with no message explaining what happened. Test Connection is cancelled the same way. Only the `WaitAsync` is cancelled; `OdooDefaults.InitializeAsync` keeps running in the background (see handoff notes).
- **Evidence:** `catch( OperationCanceledException ) when( token.IsCancellationRequested ) { signedIn = false; IsLoggedIn = false; }`. There is no `LogSession`.

#### [S2-09] Exceptions in profile and logout commands can terminate the app
- **Severity:** Medium
- **Location:** Login/ProfileManagerViewModel.cs:273-285 (`LogoutAsync`), 352-428 (`LoadProfileAsync`), 434-450 (`SaveAsync`)
- **Expected:** Failures are logged to the status list and banner, as the other commands do.
- **Actual:** These paths have no catch, or a narrow one:
  - `LogoutAsync` has no try/catch around `Task.Run(FormatConnectionTarget)`, `_accountChanged()` (`OnVaultPathChangedAsync` → `FileManagerState.Reset`, `LocalFiles.Watch`) or `_search.ResetForSessionChange()`.
  - `LoadProfileAsync`: the picker call (line 355) is outside any try. The `Task.Run(() => ProfileStore.Apply(...))` block (384-408) only catches `OperationCanceledException`, so for example `ArgumentException`/`NotSupportedException` from a bad `PWAPathAbsolute`, or a settings write failure, escapes. `_accountChanged`/`RefreshConnectionSummaryAsync` afterwards are also unguarded.
  - `SaveAsync` catches only IO, UnauthorizedAccess and Json errors. `ArgumentException`/`NotSupportedException` from `Path.GetFullPath`, or a keyring/credential exception in `ProfileStore.Current`, escapes. The picker call (436) is also unguarded.

  Through `AsyncRelayCommand` re-throw → `HackApp.UnhandledException` → `Environment.Exit(1)`, any of these closes the app.

#### [S2-10] Logged-out state isn't fully reset on Load Profile or when post-login setup fails
- **Severity:** Low
- **Location:** Login/ProfileManagerViewModel.cs:410-421 vs 276-283; 300-311 with 328-334
- **Expected:** Every path that ends "not signed in" resets the same state as `LogoutAsync`: `OdooId = 0`, `_onAuthStateChanged()`, and the account and cache reset.
- **Actual:**
  - `LoadProfileAsync` sets `IsLoggedIn = false` and clears `Lookups`, but leaves `OdooDefaults.Instance.OdooId` set and skips `_onAuthStateChanged` (the resumable-download state refresh). When the target didn't change, it also calls `_search.LoadLookups()` while the session reports logged out, so a stale uid is still used.
  - `LoginAsync` sets `IsLoggedIn = true` and `_session.LoggedInAs(account)` before the account-switch, keyring and lookup steps. If one of those throws, the catch sets `IsLoggedIn = false` but `OdooId` and the remembered `_account` stay as if signed in.

#### [S2-11] The status list grows without limit while the session log is capped at 200
- **Severity:** Low
- **Location:** Login/ProfileManagerViewModel.cs:736-750; Core/Services/LoginSession.cs:82-84
- **Expected:** The Profile Manager list and counts match the session log, which is capped at 200.
- **Actual:** `OnSessionMessageLogged` appends to `OStatus`/`FilteredStatus` and increments the counters, but never trims. After 200 messages the visible list and "N errors · M warnings" keep growing while the session has dropped the oldest entries. The list snaps back on the next `SyncFromSession`, for example after a forced check or re-navigation.

Checked, no issues:
- x:Bind paths in ProfileManagerView.xaml all exist on the VM with the right modes, and every command name exists (`LogoutCommand`, `OpenSettingsCommand`, `CheckStatusCommand`, `ClearStatusCommand`, `TestConnectionCommand`, `LoginCommand`, `LoadProfileCommand`, `SaveProfileCommand`, `SaveProfileWithoutPasswordCommand`, `CreateTemplateCommand`).
- Banner style and theme refresh; VM and Theme subscriptions are balanced across Loaded and Unloaded; Attach/Detach is idempotent.
- Filter index logic; `EntryTableView` selection-batch sync to `SelectedStatusMessage`.
- The login flow's success navigation happens after `finally`, so the `Detach` it triggers doesn't cancel anything.

- **Note (step 5, S5-06):** confirmed. The only place credentials are written to the keyring is `ProfileManagerViewModel.cs:313` (`odoo.SaveCredentials()`), inside the successful-login branch. Configuration → Save only updates in-memory `OdooDefaults`. Step 5 reports this; it is not repeated here.

### Login: HackUpdater

#### [S2-12] Installing an update on Windows exits without saving UI config or shutting down cleanly
- **Severity:** Medium
- **Location:** Login/HackUpdater.cs:161-167; Common/AppSettingsStore.cs:115-134
- **Expected:** Exit the same way as the normal close: capture window and layout state, run workflow `PrepareForShutdown`, flush UI config synchronously, flush logs.
- **Actual:** `await Task.Run( UIStorage.SaveSafe ); … Environment.Exit( 0 );`. `SaveSafe` → `QueueSaveUiConfig` only schedules a background task that waits 50 ms (`Task.Delay(50)`) before writing, so the process exits before the write happens. Window and pane layout state since the last debounced save, the log tail, and any workflow shutdown work are lost. This runs during sign-in (`EnsureUpdatedAsync(showOutdatedUpdater:true)`).
- **Cross-check (step 5):** confirmed independently. `UIStorage.SaveSafe` is the deferred, queued save, and the process exits right after it.
- **Fix direction (not applied):** use `UIStorage.Flush()`, `HomePage?.CaptureLayoutState()`, `WindowHelper.CaptureAllTrackedWindows()` and `HackLogger.FlushAsync()`, mirroring `MainWindow_Closing`.

#### [S2-13] Required-update prompt can offer a build that still doesn't meet the requirement
- **Severity:** Low
- **Location:** Login/HackUpdater.cs:49-60, 108-129
- **Expected:** When access is denied, only offer an installer whose version satisfies `client_version`, or say the published build isn't compatible.
- **Actual:** `GetServerUpdateInfo(isMandatory: true)` skips every version check and offers `client_download_url` whenever a URL and SHA exist. It labels the offer with `client_latest_version`, or the raw requirement string if that is empty. If `client_latest_version` itself fails `CheckVersion`, the user installs, restarts, and is locked out again. The SHA-256 verification (in Core `ClientUpdate.DownloadInstallerAsync`) is correct: it hashes the downloaded bytes, compares in lowercase, and deletes the file on mismatch.

### Theming: ThemeService / ThemeEditor

#### [S2-14] Switching between light and dark palettes at runtime mixes the two themes' colors until restart
- **Severity:** Low (needs a runtime check)
- **Location:** Themes/ThemeService.cs:154-168, 225-241, 309-314, 476-479
- **Expected:** The "previewing, restart to finish" state either shows a usable preview or doesn't change the base theme yet.
- **Actual:** `SetPalette` to a preset of the other base theme skips `ApplyScheme` (`PresetApplies` is false) but still runs `ApplyMode`, which sets `root.RequestedTheme` to the new theme. `ApplySchemeResources` filled *both* the Light and Dark color-override dictionaries with the startup scheme at launch. Material roles therefore keep startup colors, while Fluent/WinUI resources that aren't overridden (text and control fills from the platform's own theme dictionaries) switch. The likely result is low-contrast text, such as dark-theme light text on light Material surfaces, in every window until restart.
- **Confidence:** Medium. It depends on which brushes the controls pull from Material and which from Fluent.

#### [S2-15] A synchronous UI-config save can discard a newer queued save (affects Theme Save)
- **Severity:** Low (cross-reference: step 5, S5-04)
- **Location:** Common/AppSettingsStore.cs:102-113 (`SaveUiConfig`), 115-128; Themes/ThemeService.cs:381-397 (`SaveAsync` → `Task.Run( UIStorage.Save )`)
- **Expected:** A direct save never overwrites newer UI state that is already queued.
- **Actual:** `SaveUiConfig` serializes `GlobalData` *before* it takes `SaveGate`, and then sets `_pendingUiConfig = null`. Example sequence:
  1. Thread A (`ThemeService.SaveAsync` on a pool thread) serializes `GlobalData` as version N.
  2. The UI thread calls `SaveSafe`, which queues N+1 (`_pendingUiConfig = N+1`).
  3. Thread A takes the lock, increments the sequence, drops the pending N+1, and writes N.

  The newer queued state is lost until the next save. In addition, `SerializeToElement( GlobalData )` runs on the pool thread while the UI thread can change `GlobalData` dictionaries (for example `Win.PresetWindowConfig` from the window tracker). That can throw "Collection was modified", which `SaveAsync` reports as "Save failed".

Checked, no issues:
- Coalesced `ThemeChanged` timer; Save, Revert, Reset and per-color override logic; `HasUnsavedChanges` and CanExecute notifications (`NotifyCanExecuteChangedFor` on `HasUnsavedChanges`, `IsSaving`, `IsEditable`, `SelectedColor`).
- Editor picker sync guard (`_syncingPicker`), hex-input round-trip, subscribe and unsubscribe on Loaded/Unloaded.
- Core `ThemeSettings`, `ThemePresets` and `MaterialRoles` parse and fallback logic.

### Other Common components
Checked, no issues:
- `UiDispatcher` (`RunOrPost`, `DispatcherQueueUiDispatcher.RunAsync` cancellation, `UiThreadProgress` coalescing and dispose); `NavRailItem` (visual states exist in HackNavRailItemStyle); `PaneSplitter`.
- `EntryTableView` (Single, Extended and Multiple selection, reconcile on release, highlight host attach and detach, theme subscription balanced).
- `TreeBranchGuides` (subscriptions balanced on Loaded/Unloaded/NodeData change); `NavigationTransitions`; `Converters`/`StatusBrushes`; `RangeObservableCollection`; `CtsHelper`.
- `AppSettingsStore` (queued and flush sequence ordering is race-safe); `FilePickerService`; `PreviewImageLoader`; `OperationViewModel`.
- `TreeData`: minor caveat. The `Name` setter clears only the node's own cached `FullPath`, not its descendants', but the tree is rebuilt or `SetBranchState` re-runs on changes, so I found no live path where this goes wrong.

### Handoff notes (outside this area)
- **Core/Odoo (OdooDefaults.InitializeAsync):** login cancellation only cancels `WaitAsync` (ProfileManagerViewModel.cs:465). `InitializeAsync` keeps running and can set `OdooId`, `Lookups` and so on after the UI has reported "not signed in", including after a profile was loaded in the meantime.
- **FileManager:** the Ctrl+F handler calls `ShowSearchWindow` instead of `ToggleSearchWindow` (HackFileManagerView.xaml.cs:1804), which overrides the shell's toggle (S2-02).
- **Core/Services ProfileStore.Apply:** it is run on a thread-pool thread (ProfileManagerViewModel.cs:384). Check whether OdooDefaults or HackDefaults raise property-change or settings events that UI-bound consumers handle off the UI thread.
- **NavigationService.NavigateTo:** it doesn't marshal to the UI thread. Callers such as `AppComposition.LocateInFileManagerAsync` (from Search) must already be on it.
- **Core/Pdm ClientUpdate:** `http://` download URLs are accepted. Integrity relies entirely on the SHA from `hp.settings`, so it is only as trustworthy as the Odoo channel.


---

## 3. File Manager & Status

Scope: `Src/HackPDM/FileManager/*` (HackFileManagerView.xaml/.cs, HackFileManagerViewModel.cs) and `Src/HackPDM/Status/*` (StatusDialogView/VM, StatusWindowReporter), traced into `PdmWorkflowService`, `CheckoutOperations`, `EntryFileService`, `LocalFileWatcher`, `FileManagerState`, `OdooRpc`. Static reading only; nothing was built or run.

Summary answers to the coordinator's spot checks:
- **Check Out on a multi-selection with dependencies**: yes, all of them get checked out. `CheckoutSelected` → `CheckoutLatestAsync` → `GetLatestCoreAsync` expands dependencies, downloads, then `ChangeCheckoutAsync(entryIds, preExpandedIds: expanded)` checks out the expanded set. Caveats: rows already checked out (by me or by others) are filtered out client-side and their dependencies are not expanded. If the download phase reports failure, `expanded` is null and **nothing** is checked out. See handoff notes.
- **Undo checkout restoring local files**: no. It only clears the server lock and sets the local file read-only. Local edits remain, now read-only. It also releases the locks on every dependency (S3-04).
- **Status progress completing and closing**: completes reliably through token matching. Cancel works for operations started with `BeginOperation`, but cancelling during the fetch phase of logical delete or restore crashes the app (S3-01). Cancelling also stacks two dialogs (S3-07), and auto-close misfires (S3-08).

---

### Command / async plumbing

#### [S3-01] Exceptions and cancellation escaping PDM commands terminate the whole application
- **Severity:** High
- **Location:** `Src/HackPDM/Common/OperationViewModel.cs:71-77` (`RunOperationAsync`, used by every FM command); `HackFileManagerViewModel.cs:1494-1509, 1528-1534, 1588-1594`; trigger examples in `Src/HackPDM.Core/Services/PdmWorkflowService.cs:1194-1203` (LogicalDeleteAsync) and `:1208-1246` (RestoreDeletedInDirectoryAsync); `App.xaml.cs:54-67`.
- **Expected:** Cancelling or failing an operation logs the error or shows a dialog, and the app keeps running.
- **Actual:** `RunOperationAsync` has no try/catch, and the commands are CommunityToolkit 8.4.2 `[RelayCommand]` async methods without `FlowExceptionsToTaskScheduler`. In that configuration `AsyncRelayCommand.Execute` rethrows a faulted task through an `async void` onto the UI SynchronizationContext. That reaches `App.UnhandledException`, which calls `TerminateIfNotSmokeTest()`.
- **Evidence:** In `LogicalDeleteAsync`, `HpEntry.GetRecordsByIdsAsync(..., token: cancellation.Token)` runs **outside** `AsyncHelper.AsyncRunner`. `OdooRpc.CallAsync:91` rethrows `OperationCanceledException` when the token is cancelled. So clicking **Cancel** in the status window while the entries are being fetched → OCE → `finally reporter.Complete()` → propagates out of `RunOnSelectedIdsAsync`/`RunOnDirectoryAsync` → app terminates. `RestoreDeletedInDirectoryAsync` has the same shape: `GetDirectoryEntryIDsAsync` / `GetRecordsByIdsAsync` with the token, outside AsyncRunner. `AsyncRunner` itself only catches OCE, so any non-Result exception from a workflow (for example IO in commit staging) has the same effect. A second vector: after `Dispose()`, several commands read `_pageCancellation.Token` on a disposed CTS, which throws `ObjectDisposedException` (`OpenSelectedAsync:1655`, `WithHistoryVersionAsync:1767`, `MoveHistoryAsync:1803/1820`, `DownloadHistory*`). This only happens if the page is left while the command is awaiting.
- **Confidence:** High for the mechanism. The cancel window is the duration of one RPC.

#### [S3-02] Logical delete (selection and whole folder recursively) runs without confirmation; "Completed!" shows regardless of outcome
- **Severity:** Medium
- **Location:** `HackFileManagerViewModel.cs:1516` (`LogicalDeleteDirectoryAsync`), `:1599` (`LogicalDeleteSelectedAsync`), `:1518-1535` (Restore), `:1698-1706` (Permanent)
- **Expected:** A destructive server-side delete asks for confirmation (Local Delete and Permanent Delete both do). A completion dialog reflects the real result.
- **Actual:** Tree ▸ Delete ▸ Logical deletes **every entry in the folder and its subfolders** (`withSubdirectories: true`) with no prompt. Entry ▸ Delete ▸ Logical has no prompt either. `completedMessage: "Completed!"` is always shown after `RunOperationAsync` returns, including when the user cancelled (AsyncRunner returns false, and the reporter has already shown "Cancelled Operation"), when `SetDeletedAsync` logged errors, and, for Restore, when nothing was restored or listing failed (`Log(ERROR…); return;`). For Permanent Delete, a cancel shows "Was unable to delete entries." with `OKCancel` buttons.
- **Evidence:** `RunOnDirectoryAsync(..., _workflow.LogicalDeleteAsync, "Completed!")`; `OperationViewModel.RunOperationAsync` shows `completedMessage` unconditionally.

---

### Context menus

| Menu | Item | Command / handler | Verdict |
|---|---|---|---|
| Tree | Download ▸ All | `GetLatestDirectoryCommand` (recursive, `withDeleted: ShowInactive`) | OK (S3-16) |
| Tree | Download ▸ Top Directory | `GetLatestDirectoryTopCommand` | OK (S3-16) |
| Tree | Download (double-tap header) | `GetLatestDirectoryCommand` | S3-11 |
| Tree | Checkout | `CheckoutDirectoryCommand` → `CheckoutLatestAsync` | OK (S3-05: refresh is `All` here, fine) |
| Tree | Undo Checkout | `UndoCheckoutDirectoryCommand` | S3-04 |
| Tree | Commit | `CommitDirectoryCommand` (top-level files only, matches Changes list) | OK |
| Tree | Delete ▸ Local | `LocalDeleteDirectoryCommand` (confirm) | S3-13 |
| Tree | Delete ▸ Logical | `LogicalDeleteDirectoryCommand` | S3-02, S3-01 |
| Tree | Restore ▸ All | `RestoreDirectoryRecursiveCommand` | S3-02, S3-01 |
| Tree | Restore ▸ Top Directory | `RestoreDirectoryCommand` | S3-02, S3-01 |
| Tree | Restore (double-tap header) | `RestoreDirectoryCommand` | S3-11 |
| Tree | Open Directory | `OpenDirectoryCommand` | S3-10 (silent no-op for remote-only folder) |
| Entry | Open (double-tap header / row double-tap) | `OpenSelectedCommand` | S3-11 (header only); row double-tap OK |
| Entry | Open ▸ Preview Latest Remote | `OpenSelectedLatestRemoteCommand` | OK |
| Entry | Open ▸ Latest Local | `OpenSelectedLatestLocalCommand` | OK |
| Entry | Open ▸ File Directory | `OpenSelectedFoldersCommand` | OK |
| Entry | Download | `GetLatestSelectedCommand` (refresh All) | OK |
| Entry | Checkout | `CheckoutSelectedCommand` | S3-05, S3-10 |
| Entry | Undo Checkout | `UndoCheckoutSelectedCommand` | S3-04 |
| Entry | Group By ▸ (each `EntryRowKeys.Names`) | `GroupByCommand` | OK |
| Entry | Commit | `CommitSelectedCommand` | S3-05 |
| Entry | Upload Preview Image | `UploadPreviewImageCommand` | OK |
| Entry | Delete ▸ Local | `LocalDeleteSelectedCommand` (confirm) | S3-13 (silent partial failure) |
| Entry | Delete (double-tap header) | `LocalDeleteSelectedCommand` | S3-11 |
| Entry | Delete ▸ Logical | `LogicalDeleteSelectedCommand` | S3-02, S3-01 |
| Entry | Delete ▸ Permanent | `PermanentDeleteSelectedCommand` (admin check + confirm) | OK (minor, S3-02) |
| Entry (grouped list, non-Windows) | same flyout via `GroupedEntryList_RightTapped` | selects row under cursor first | OK |
| History | Download ▸ Temporary | `DownloadHistoryToTempCommand` | OK |
| History | Download ▸ Overwrite | `DownloadHistoryOverwriteCommand` | S3-06 |
| History | Download (double-tap header) | `DownloadHistoryCommand` (conflict check) | S3-11 |
| History | Open ▸ Temporary | `OpenHistoryFromTempCommand` | OK |
| History | Open ▸ Overwrite | `OpenHistoryOverwriteCommand` | S3-06 |
| History | Move ▸ Temporary | `MoveHistoryToTempCommand` (confirm) | OK |
| History | Move ▸ Overwrite | `MoveHistoryToWorkingCommand` (confirm) | OK |
| History | Move (double-tap header) | `MoveHistoryToTempCommand` | S3-11 |
| History | row double-tap | `DownloadHistoryWithDependenciesCommand` (confirm) | OK |
| Parents / Children | row double-tap | `FindSearchSelectionAsync` → locate | S3-12 |

#### [S3-04] "Undo Checkout" does not restore local files, and it releases the locks on all dependencies
- **Severity:** Medium (intent should be confirmed)
- **Location:** `HackFileManagerViewModel.cs:1515, 1598`; `PdmWorkflowService.cs:819-826` (`preExpandedIds ?? ExpandWithDependenciesAsync`); `CheckoutOperations.cs:74-129`
- **Expected:** One of two things. Either "undo checkout" discards local edits and reverts the working copy to the server's latest (classic PDM semantics), or it releases only the selected files with a clear warning that edits are kept.
- **Actual:** `UnCheckOutEntriesAsync` only writes `ClearCheckoutValues` to the server and calls `SetLocalReadOnly(entry, true)`. A modified file (Cm) stays modified, becomes read-only, and turns into Lm with no lock held. It is not restored. The id set is also expanded with **all dependencies** before filtering by `checkout_user == me`. So undoing the checkout of one assembly silently releases the locks on every part it references that the user has checked out, even parts they are still editing. There is no confirmation.
- **Evidence:** `ChangeCheckoutAsync(entryIds, checkout:false, preExpandedIds:null)` → `ExpandWithDependenciesAsync(entryIds…)` → `SearchEntriesByIdChunksAsync(ids, checkout_user == me)` → `UnCheckOutEntriesAsync`.

#### [S3-05] Post-operation refresh is too narrow for Checkout and Commit on a selection, so the tree goes stale
- **Severity:** Medium
- **Location:** `HackFileManagerViewModel.cs:1597` (`CheckoutSelected` → `FileManagerRefresh.Entries`), `:1614-1615` (`CommitSelected` → `Entries`)
- **Expected:** These operations can create or upload folders outside the current one, so after them the tree should reload (`All`), as `GetLatestSelected`, the directory commands and `CommitDirectory` already do.
- **Actual:** `CheckoutLatestAsync` downloads latest versions of all dependencies, possibly into folders that did not exist locally. `CommitAsync` can commit dependencies located in local-only folders, which creates the remote directories. The watcher is suspended for the whole operation (`_localFiles.Suspend()` in both the VM and the workflow), so those changes are never observed. Only the entry list reloads. The tree keeps showing those folders as RemoteOnly/LocalOnly, and a just-created remote folder keeps `DirectoryId = 0`. Directory commands on it then say "Current directory doesn't exist remotely." until F5.

#### [S3-06] History "Download ▸ Overwrite" and "Open ▸ Overwrite" overwrite the working copy without any conflict check
- **Severity:** Medium
- **Location:** `HackFileManagerViewModel.cs:1787-1790, 1794-1799`; `EntryFileService.cs:252-258`
- **Expected:** Overwriting a working file with an older version should at least do the `HasConflictingLocalCopyAsync` check and confirmation that the default `DownloadHistory` action (`:1772-1785`) and `MoveHistory*` do, especially when the file is checked out to me and modified (Cm) or locally modified (Lm).
- **Actual:** Both commands call `_files.DownloadVersionAsync(v, toTemp:false)` directly. That writes into `version.WinPathway` (the vault folder) with no prompt, no `RunOperationAsync`/status, and no `Suspend`. Uncommitted local edits are lost. The label says "Overwrite", but none of the sibling destructive actions skip confirmation.

#### [S3-10] No state-based enablement for menu items; several actions are silent no-ops
- **Severity:** Low
- **Location:** XAML `HackFileManagerView.xaml:628-657, 912-933`; VM `:1559-1563, 1596-1599`
- **Expected:** Items are disabled, or the user gets feedback, when they cannot apply to the current selection or folder state (local-only, checked out by others, remote-only folder, no selection).
- **Actual:** None of the entry or tree commands have `CanExecute`, so everything is always enabled while idle. For example, Checkout on a selection where every file is checked out by someone else (or is local-only) gives `ids.Count == 0` → `Task.CompletedTask`, with no message. In contrast, Undo Checkout on others' files logs an error. Open Directory on a remote-only folder returns `false` from `OpenFolder` silently. Commit Folder with nothing to commit opens the status window, which then sits empty.

#### [S3-11] Default actions are reachable only by double-tapping a submenu header
- **Severity:** Low
- **Location:** `HackFileManagerView.xaml.cs:296-302`
- **Expected:** "Open" (plain), the conflict-checking "Download" for history, and the other defaults are normal, keyboard-reachable menu items.
- **Actual:** `EntryOpen.DoubleTapped → OpenSelectedCommand`, `EntryDelete.DoubleTapped → LocalDeleteSelectedCommand`, `HistoryDownload.DoubleTapped → DownloadHistoryCommand`, and so on. A MenuFlyoutSubItem opens its submenu on the first tap or hover, so a double-tap is unreliable and impossible from the keyboard. The safest history download (the one with the conflict dialog) is the hidden one, while "Overwrite" (S3-06) is a plain item. A stray double-tap on "Delete" starts a local delete (it is still confirmed).

#### [S3-13] Local delete failures are swallowed; folder delete marks the tree as deleted even when it failed
- **Severity:** Low
- **Location:** `HackFileManagerViewModel.cs:1575-1577, 1673-1676`; `EntryFileService.cs:149-163, 183-194`
- **Expected:** The user is told when files or folders could not be deleted (locked by SolidWorks, permissions), and the tree is not updated for a failed delete.
- **Actual:** `DeleteFiles`/`DeleteDirectory` catch IO and UnauthorizedAccess exceptions and only log them. `LocalDeleteDirectoryAsync` then unconditionally calls `ApplyLocalChangesAsync(Deleted, IsDirectory:true)`, which calls `MarkLocalDeleted` on the tree node even if `Directory.Delete` threw partway through.

---

### Toolbar, buttons & keyboard

| Control | Handler | Verdict |
|---|---|---|
| Folder pane toggle | `ToggleFolderPane_Click` | OK |
| Navigate Up / Alt+Up | `NavigateUp_Click` / KeyDown | OK |
| Breadcrumb items | `OdooDirectoryBreadcrumb_ItemClicked` | OK |
| Copy path | `CopyPath_Click` (copies the server tree path) | OK |
| Subfolders menu | `SubfolderMenuButton_Click` | OK |
| Layout ▸ presets / pane toggles / reset | `Preset*_Click`, `MenuTogglePane_Click` | OK |
| Resume Download / Clear (banner) | `ResumeSavedDownloadCommand` / `ClearSavedDownloadCommand` (CanExecute = HasResumableDownload) | OK |
| Branch lines toggle | `BranchLinesToggle_Click` | OK |
| Expand / Collapse all folders | `ExpandAllFolders_Click` / `CollapseAllFolders_Click` | OK |
| Folder pane Refresh, entries Refresh, F5, More ▸ Refresh | `Refresh_Click` → `RefreshFromServer` | OK |
| Folder dock menu (Left/Right/Hide) | `DockFolders*_Click`, `HideFoldersPane_Click` | OK |
| Folder filter box / clear | `FolderFilterBox_TextChanged`, `ClearFilterButton_Click` | OK (S3-12 interaction, S3-14) |
| Grouped chip | TwoWay `IsGroupingEnabled` | OK |
| Inactive chip | TwoWay `ShowInactive` → reload | OK (S3-16) |
| Pin chip | `Anchor_Checked` (Checked + Unchecked) | OK |
| Search / Ctrl+F / More ▸ Search | `Search_Click` | OK (buttons); Ctrl+F S3-21 |
| More ▸ Manage File Types | `ManageTypes_Click` | OK |
| More ▸ Status Log | `StatusWindow_Click` | OK |
| Expand / Collapse all groups (non-Windows) | `ExpandAllGroups_Click` / `CollapseAllGroups_Click` | OK |
| Grouped sort header buttons | `GroupedSortColumn_Click` | OK |
| TableView header sort | `OdooEntryList_Sorting` → `SortEntriesAsync` | OK |
| Changes ▸ Commit Folder | `CommitDirectoryCommand` | OK |
| Changes ▸ Download Folder | `GetLatestDirectoryTopCommand` | OK (S3-16) |
| Changes list row double-tap | `FocusEntryFromChanges` | OK |
| Inspector dock toggle / dock menu / hide | `ToggleInspectorDock_Click`, `DockInspector*`, `HideDetailsPane_Click` | OK |
| Detail tabs | `VersionTabs_SelectionChanged` | S3-19 |
| Preview ▸ Upload image | `UploadPreviewImageCommand` | OK |
| Preview ▸ PiP | `OnTogglePipClicked` (closed on Leave) | OK |
| Preview ▸ Swap / Hide | `SwapPreviewPlacement_Click`, `HidePreviewPane_Click` | OK |
| Pane drag grips (Folders/Details/Preview) | `*Grip_PointerPressed`, `PaneGrip_*` | OK |
| Splitters | `*Splitter_DragDelta`, `OnSplitterDragCompleted` | OK |

Keyboard: F5 and Alt+Up work. Ctrl+F only opens Search and cannot close it (S3-21). There is no Delete-key or Enter-key binding. That is a gap, not a defect.

#### [S3-21] On the File Manager page, Ctrl+F only opens Search; it cannot toggle it closed (confirms the step 2 delta)
- **Severity:** Low
- **Location:** `HackFileManagerView.xaml.cs:1804-1808` → `Search_Click` (`:1819-1820`) → `AppComposition.Dialogs.ShowSearchWindow()`
- **Expected:** Ctrl+F behaves the same everywhere: the global handler `Shell/HomeView.xaml.cs:252-256` calls `ToggleSearchWindow()`.
- **Actual:** The page's own `KeyDown` handler runs first, because HomeView handles the bubbling `KeyDown` on its root Grid (`HomeView.xaml:11`), not `PreviewKeyDown`. It sets `e.Handled = true` and calls `ShowSearchWindow`, so the HomeView toggle never runs while the File Manager has focus. Pressing Ctrl+F a second time leaves the Search panel open. The toolbar Search buttons call `ShowSearchWindow` too, which is acceptable for a button.

NavigationService thread check (step 2 delta): no file in `FileManager/*` or `Status/*` calls `NavigationService.NavigateTo` (grep finds no `NavigateTo` or `Navigation.` usages). The only related path is `AppComposition.LocateInFileManagerAsync` (`AppComposition.cs:~135`), which is invoked from the Search area, not from the File Manager. Locate requests that reach the File Manager arrive through `FileManagerState.LocateRequested` → `ForwardLocateAsync`/`OnLocateRequestedAsync`, which touch UI controls. That is safe only if `RequestLocateAsync` is called on the UI thread, which is the Search owner's call path to verify.

#### [S3-16] "Download" commands also fetch logically deleted entries when the Inactive chip is on
- **Severity:** Low (intent should be confirmed)
- **Location:** `HackFileManagerViewModel.cs:1512-1513`
- **Expected:** "Download/Get Latest" restores the working set. Deleted entries are not re-materialised locally.
- **Actual:** `withDeleted: ShowInactive` is passed to `GetDirectoryEntryIdsAsync`. With the view filter "Inactive" switched on, Tree ▸ Download and Changes ▸ Download Folder also download every logically deleted file, so a display toggle changes what an operation does.

---

### Tree navigation & locate

#### [S3-12] Locate (search hit, or Parents/Children double-tap) fails while a folder filter is active
- **Severity:** Low (runtime-dependent, medium confidence)
- **Location:** `HackFileManagerView.xaml.cs:1711-1729, 1759-1770`
- **Expected:** Clearing the filter rebuilds the full tree before the path walk.
- **Actual:** `FolderFilterBox.Text = string.Empty` relies on `TextChanged` to start the rebuild. In WinUI, `TextChanged` is raised asynchronously, so `_treeFilterTask` checked on the next line is still the previous (completed) task. The walk over `RootNodes[0]` then runs against the **filtered** tree. If the target folder is not in it, `ArgumentException("directory … not found")` is thrown and only logged. If the folder is found, the rebuild that follows replaces the nodes, and line 1759 (`!ReferenceEquals(LastSelectedNode, node)`) returns without selecting the file. In every failure path the user gets no feedback.

#### [S3-14] The tree is mutated on a worker thread while the UI thread enumerates it without the lock
- **Severity:** Low (race; medium-low confidence)
- **Location:** VM `:951-971` (`EnsureLocalPath`/`MarkLocalDeleted` under `_treeLock` in `Task.Run`), VM `:362` (`FilterTreeAsync` returns `root` itself when there is no filter), View `:572-576` (`DirectoryTreeBuilder.Build` walks `DirectoryNode.Children` on the UI thread without `_treeLock`)
- **Expected:** All readers of `_state.Tree` hold `_treeLock`, or the builder works on a snapshot.
- **Actual:** A filter-box rebuild or a server reload can run `Build` while a watcher batch classifies on the thread pool and adds or removes children of the same `DirectoryNode`. The result can be "Collection was modified" (caught and logged, leaving a half-built tree) or a torn list.

---

### File list, grouping & selection

#### [S3-17] Live watcher updates match rows case-insensitively, while paths are case-sensitive on Linux
- **Severity:** Low (Linux only)
- **Location:** `HackFileManagerViewModel.cs:1047-1049` (`PwaPaths.PathComparer`), `:1107` (`StringComparer.OrdinalIgnoreCase`)
- **Actual:** `uniquePathsByName` can hold both `a.SLDPRT` and `A.sldprt`, but `indexByName` maps both to the first row. One row gets replaced with the other file's state, and the second file is never added.

#### [S3-18] Load failures show an empty list or tree with no error state
- **Severity:** Low
- **Location:** `HackFileManagerViewModel.cs:554-558, 661-664`
- **Actual:** In `LoadEntriesAsync`, `Entries.ClearIfNonEmpty()` runs first. On any exception it only calls `HackLogger.Error`, and `IsEmptyDirectory` stays false. The user sees a blank list with no "empty" or "error" message and no retry hint. Tree load failures behave the same way: `IsTreeLoaded = true` over the old or empty tree.

#### [S3-19] The kept detail tab may be overwritten before it is restored
- **Severity:** Low (low confidence, runtime-dependent)
- **Location:** XAML `:1255` (`SelectionChanged="VersionTabs_SelectionChanged"` wired at InitializeComponent), View `:214-217`
- **Actual:** If TabView raises its initial `SelectionChanged` while its template is applied, before `OnLoaded → LoadHackMan`, the handler writes the default tab name into `FileManagerState.SelectedDetailTab`. `LoadHackMan` then "restores" that default instead of the tab the user last had open.

---

### File watcher

The watcher path (`OnLocalFilesChanged` → coalesce under `_watcherQueueGate` → cooldown timer → `DrainWatcherQueueAsync` on the UI thread → `ApplyLocalChangesAsync` gated by `_localChangesGate`) works as intended for the following:
- Merges per path through `LocalChangeBatcher.Merge`.
- Switches to a full refresh above 200 changes or on overflow, rate-limited to 500 ms.
- Replays changes that arrive during an entries load through `_pendingChangesDuringLoad`.
- Guards against generation and folder changes before applying a live batch.
- Treats a rename as Deleted plus Created.
- Avoids racing with its own writes: every mutating command and workflow wraps the work in `Suspend()` and refreshes explicitly afterwards.

Subscriptions are added once in `Activate` (guarded by `_active`) and removed in `Dispose`, so they are not doubled after re-navigation. Remaining issues are S3-05 (events dropped while suspended, with only a partial refresh afterwards), S3-14 and S3-17.

---

### Preview & PiP

#### [S3-03] Selecting another entry while a History/Parents/Children row is selected cancels the new entry's preview; the spinner can stay stuck on "Loading preview…"
- **Severity:** Medium (medium-high confidence)
- **Location:** `HackFileManagerViewModel.cs:1209-1248` (`ShowEntryDetailsAsync`), `:1364-1388` (`PreviewVersionAsync`); `HackFileManagerView.xaml.cs:281, 288, 291, 1640-1672`
- **Expected:** Clicking a new file shows that file's preview.
- **Actual:** `ShowEntryDetailsAsync` creates `nextPreview`/`linkedPreview` and then calls `ClearDetails()`, which empties `OHistories`/`OParents`/`OChildren`. If one of those tables had a selected row, the reset raises `SelectionChanged`. `EntryTableView` has no `IsUpdatingSelection` guard for item resets; its flag is set only in its own batch APIs. That runs `SyncHistorySelection` → `PreviewVersionAsync(null)` → `CtsHelper.Replace(ref _previewCancellation)`, which cancels the token just created for the entry preview and bumps `_previewVersionGeneration`. Two outcomes are possible:
  - If the event fires synchronously: `ShowEntryDetailsAsync` then sets `IsPreviewLoading = true`, and `LoadEntryPreviewAsync` throws OCE right away. Its `finally` skips `IsPreviewLoading = false` because the token is cancelled, so "Loading preview…" spins until the next selection.
  - If the event is posted: the entry preview is cancelled and `Preview` is forced to null, so the pane shows "No preview".
- **Trigger:** A common flow: click a history version to preview it, then click another file.

PiP: open and close are symmetric (`ReturnRequested` and `Closed` are unhooked, and the window is closed on `Leave`). Content follows `Preview` and `IsPreviewBusy`. No defects found.

---

### Status dialog & reporter

| Control | Binding / handler | Verdict |
|---|---|---|
| Cancel (full + minimal) | `CancelCommand` (CanExecute = IsInProcess, re-notified on change) | S3-01, S3-07 |
| Pause / Resume | `TogglePauseCommand` | OK |
| Close | `CmdCloseClick` → `ConfirmCloseAsync` (cancels silently when confirmed) | OK |
| Window close (X) | `AppWindow_Closing` (cancel, then confirm) | OK |
| Minimal / Full / Dock | `SwitchToMinimalStatus_Click`, `OpenFullStatus_Click`, `DockStatusBtn_Click` | OK |
| Open logs folder | `OpenLogsFolderCommand` (exceptions caught) | OK |
| Copy diagnostics | `CopyDiagnosticsBtn_Click` | OK |
| Settings | `StatusSettings_Click` (single instance) | OK |
| Auto-close checkbox | TwoWay `AutoClose` | S3-08 |
| Resume saved download (banner + minimal) | `ResumeSavedDownloadCommand` → `AppComposition.ResumeSavedDownloadFromStatusAsync` | S3-15 |
| Category pills hover/click | `*Pill_PointerEntered/Exited/Pressed` | OK |
| Splitters | `Status*Splitter_DragDelta` | OK |

#### [S3-07] Cancelling shows two modal dialogs; a successful Checkout also shows two "Completed" dialogs
- **Severity:** Low
- **Location:** `StatusWindowReporter.cs:194-227` (`OnOperationCancelled` → `dialogs.ShowMessageAsync("Cancelled Operation")`); the workflow then also calls `NotifyAsync("Cancelled Download" | "Cancelled Checkout" | "Cancelled Commit")` (`PdmWorkflowService.cs:399, 874/878, 924/928`).
- **Actual:** User cancel → "Cancelled Operation" and "Cancelled X", stacked. For logical delete or restore, "Completed!" is added as well (S3-02). On success, `CheckoutLatestAsync` shows "Completed! N downloaded…" from the Get Latest phase and then "Completed!" from the checkout phase.

#### [S3-08] Auto-close fires between phases of a multi-phase operation and is permanently blocked by old warnings
- **Severity:** Low
- **Location:** `StatusDialogView.xaml.cs:553-557`; `StatusDialogViewModel.cs:879-893`; `StatusWindowReporter.cs:258-299`
- **Actual:**
  - Phases: `CheckoutLatestAsync` runs two separate `BeginOperation`/`Complete` pairs. When Get Latest completes, `_activeOps` is empty → `CompleteProgress(token)` → `OperationCompleted` → with AutoClose on, the window closes. The checkout phase then runs with no visible status, because `ShowWindow` was only called once, in `RunOperationAsync`.
  - Old warnings: the gate `ErrorCount == 0 && WarningCount == 0` uses **cumulative** ring-buffer counts. After any earlier warning (every cancel logs "Operation cancelled" as WARNING), auto-close never fires again until the logs are cleared.

#### [S3-09] Progress reads 100% after a cancel or failure, and a new operation starts with the previous operation's numbers
- **Severity:** Low
- **Location:** `StatusDialogViewModel.cs:850-863` (`CompleteProgressCore` sets `_totalProcessed = _maxCount`), `:587-620` (`SetInProcessCore` does not reset counters)
- **Actual:**
  - After a cancel or failure: `Complete()` always runs (from the workflows' `finally`), so a cancelled or failed run shows a full bar, "N / N (100%)".
  - On a new operation: `BeginOperation` → `SetInProcess(true)` keeps the previous run's `_maxCount`/`_totalProcessed`. Operations that never call `SetTotal` (for example logical delete or restore, depending on `DeleteOperations`) show the old full bar as "in process" instead of an indeterminate one.

#### [S3-20] Concurrent operations share one progress model and nothing serialises them
- **Severity:** Low
- **Location:** `StatusWindowReporter.cs:90-125`; `StatusDialogViewModel.ResetProgress`; FM commands (each `AsyncRelayCommand` blocks only itself)
- **Actual:** The user can start a folder Get Latest and then a Commit, or Delete, while it runs. The second operation's `SetTotal` resets the shared counters and byte totals of the first. Progress is completed only when both finish. Pause and Cancel act on all active operations. Two workflows can also touch the same files at once.

#### [S3-15] Resuming a saved download from the Status dialog does not refresh a visible File Manager
- **Severity:** Low (location is outside my files: `AppComposition.cs:150-155`)
- **Actual:** `ResumeSavedDownloadFromStatusAsync` only calls `FileManagerState.MarkStale(All)`. It does not raise `RefreshRequested`, and the watcher is suspended during the download. An open File Manager keeps showing stale rows and tree until F5 or re-navigation. The same action from the FM banner does refresh (`ResumeSavedDownloadAsync` → `Refresh(All)`).


---

## 4. Dependency Graph & Search

Scope: `Src/HackPDM/Graph/*`, `Src/HackPDM/Search/*`, `Src/HackPDM.Core/Graph/*`, traced into `EntrySearchService`, `DependencyGraphLoader`, `AppComposition.LocateInFileManagerAsync`, `DialogService` dock/detach, and the server's `hp_dependency_graph.py`. Static reading only; nothing was built or run.

### 4.1 Search (SearchOdooView / SearchOdooViewModel → EntrySearchService)

#### [S4-01] "Local only" search with a file name lists server files as local-only
- **Severity:** High
- **Location:** `Src/HackPDM/Search/SearchOdooViewModel.cs:65-72`, `:159-166`; `Src/HackPDM.Core/Services/EntrySearchService.cs:43-47`, `:89-90`, `:199-208`
- **Expected:** With "Local only" ticked, the results are local files that match the typed name and are **not** on the server.
- **Actual:** Ticking "Local only" sets `SelectedComparer` to `OperatorList.FirstOrDefault()`, which is `Operators.Equal` (`"="`). `BuildDomainWithStatusAsync` still adds `name = <FileName>` to the remote domain before it returns early for LocalOnly. The remote lookup therefore matches only entries whose name is **exactly** the typed text. The local scan, though, uses `*{fileName}*` (contains). Every local file whose name contains the text but is not exactly equal to it is missing from `remotePathsByName`, gets `isRemote == false`, and is listed as local-only even when it exists on the server. With an empty name the remote query is unfiltered and unlimited (`rpcLimit` is null), so it reads every hp.entry. If that read fails, every local file is reported as local-only (see S4-02).
- **Evidence:** `OnLocalOnlyChanged` → `SelectedComparer = OperatorList.FirstOrDefault()`; the `Operators` enum starts with `Equal`; `FindLocalFiles(... matchRemote: !query.LocalOnly ...)` compares against the exact-name remote set.

#### [S4-02] Server search errors are swallowed and shown as "No matching files found."
- **Severity:** Medium
- **Location:** `Src/HackPDM.Core/Services/EntrySearchService.cs:46-50`, `:144`; surfaced by `SearchOdooViewModel.cs:168-177`
- **Expected:** A failed RPC (timeout, access error, session expired) shows "Search failed: …".
- **Actual:** `found.Ok == false` is only logged. `results = found.ValueOr([])` and the VM shows "No matching files found." Property sub-queries do the same: a failed query yields an empty candidate set, `impossible == true`, and the search returns `[]`. In Local-only and Deleted-remotely modes, a failed remote read sorts every local file into the wrong group (all of them local-only, or none of them deleted).
- **Evidence:** The VM's `catch(Exception)` "Search failed" path cannot trigger for RPC failures because the service never throws on them.

#### [S4-03] Docking or detaching the search panel cancels a running search or checkout
- **Severity:** Medium (confidence: medium, depends on Unloaded firing when the page is reparented, which is normal WinUI/Uno behaviour)
- **Location:** `Src/HackPDM/Search/SearchOdooView.xaml.cs:99-108`; `Src/HackPDM/Common/DialogService.cs:175-236` (Detach/Dock move the same page instance)
- **Expected:** Moving the panel between the drawer and its own window keeps the singleton `AppComposition.SearchOdoo` VM's work going.
- **Actual:** `OnUnloaded` calls `ViewModel.CancelPendingOperations()` (it cancels `_searchCts` and `_actionCts`) and clears the selections. `TakeSearchPageForDetach` sets `DockedSearchHost.Content = null`, which raises Unloaded. A search in progress is then dropped silently: its status goes back to empty and no results appear. The wait in Checkout / Checkout-and-Open is cancelled too: `SetCheckoutAsync` returns false, so the Open step never runs, while the checkout itself keeps going untracked.

#### [S4-04] Unticking "Local only" leaves the name comparer on exact match
- **Severity:** Low
- **Location:** `Src/HackPDM/Search/SearchOdooViewModel.cs:65-72`
- **Expected:** The comparer goes back to the default `ilike`, as Reset and LoadLookups set it.
- **Actual:** `OnLocalOnlyChanged` returns early when `value == false`, so the comparer stays at `"="`. The next remote search matches exact names only, which changes behaviour quietly. The combo does show "=", but the user did not choose it.

#### [S4-05] Property filter values that fail to parse silently query the wrong column
- **Severity:** Low
- **Location:** `Src/HackPDM.Core/Services/EntrySearchService.cs:114-125`; `SearchOdooViewModel.cs:222-248`
- **Expected:** An invalid value for a number or yes/no property is rejected, or matched sensibly.
- **Actual:** A "number" value that fails `double.TryParse`, or a "yesno" value that is not exactly `true`/`false` (for example "Yes" or "1"), falls through to `text_value`, so the rule never matches and the search returns nothing. No message tells the user why. `AddProperty` also accepts an empty value without validation.

**Checked, no issues:** the Search, Reset, AddProperty, DeleteProperties and ResetProperties commands and their bindings; the Enter key in the name, max-results and value boxes; Max Results validation; the context-menu items (Show in File Manager, Checkout, Checkout and Open, Undo Checkout, Open; right-click selects the row first in `EntryTableView`); local-only rows are filtered out of checkout (`RemoteIds`); Open for remote and local rows; Locate segments (`directory_complete_name` split on " / ", root skipped; local rows via `PwaPaths`); the mini combo's quick-jump and Locate button; double-tap to locate; Escape and close in docked, windowed and framed hosts; the SearchCompleted subscription (unsubscribed before resubscribe, no doubling); column sorting via `SortMemberPath`; the responsive layout handlers; the async void handlers (all wrapped in try/catch).

### 4.2 Dependency Graph page (DependencyGraphView / DependencyGraphViewModel)

#### [S4-06] A failed graph load leaves the previous selection's graph on screen
- **Severity:** Low
- **Location:** `Src/HackPDM/Graph/DependencyGraphViewModel.cs:375-379` (and the `catch(Exception)` at `:399-404`)
- **Expected:** After selecting new files whose graph cannot be loaded, the canvas is cleared (or clearly marked stale) and the hint and details reflect the new selection.
- **Actual:** Only `StatusText` changes. `_graph`, the indices, the canvas, any open details card, and "Graph around it" all still refer to the old roots while the file list shows the new selection. The next node click calls `UpdateStatus`, which overwrites the error with the old graph's counts.

#### [S4-07] Double-clicking a node that is in the file list clears the graph and closes the details panel
- **Severity:** Low
- **Location:** `Src/HackPDM/Graph/DependencyGraphView.xaml.cs:302-307`; `DependencyGraphViewModel.cs:323-335`, `:341-352`
- **Expected:** Double-click (or "Graph around it") redraws the graph around that file. The details stay open, as they do when the file is not in the list.
- **Actual:** `OnSelectEntryInListRequested` calls `EntryList.SelectedItems.Clear()` without `_quietSelection`. That raises SelectionChanged → `SetRoots([])`, and the empty-roots path synchronously clears the graph, calls `CloseDetails()` and runs `Graph.Show(Empty)`. The graph flickers to empty, then reloads 150 ms later with the details closed. The not-in-list path keeps them open, so the two paths behave differently.

#### [S4-08] A theme change during a graph load leaves the graph laid out for the old theme form
- **Severity:** Low (confidence: medium, timing-dependent)
- **Location:** `Src/HackPDM/Graph/DependencyGraphViewModel.cs:361`, `:384`, `:441-442`; `DependencyGraphView.xaml.cs:379-383`
- **Expected:** After a theme or form change, the visible graph uses the new form's `LayoutOptions`.
- **Actual:** `LoadGraphAsync` captures `formLayout` before its awaits. If the theme changes mid-load, `ArrangeForThemeAsync` re-lays out the old `_graph`, and that result is discarded because the snapshot no longer matches. The load then finishes with the old form's spacing and box sizes, which are drawn with the new form until the next reload.

**Checked, no issues:** the direction chips (radio-like re-sync, reload on change, no reload when the chosen chip is clicked again); the Where Used tab → `GetParentsAsync` and the Dependents tab → `GetChildrenAsync`; "Uses" = childrenByParent and "Used by" = parentsByChild, with the correct "not shown in this view" direction; the Children, Parents and Both status wording; the folder tree, breadcrumb and entry list flow (the graph clears when switching folder); Select all (Uno workaround, guarded by `_quietSelection`); stale-load cancellation (`BeginOperation`, ReferenceEquals guards, debounce); continuations stay on the UI thread; the detail tab reload and preview generation guard; Esc closes details; the Close, Zoom in, Zoom out, Fit, "Graph around it" and "Show in file manager" commands (CanExecute bound to `CanLocateDetail`; path segments `parts[1..^1]` match `windows_complete_name`); unsubscribing from theme and events on Leave (the page is recreated per navigation, so disposing the VM on Unloaded is safe); `OnThemeChanged` async void is wrapped in try/catch; every `x:Bind` target exists on the VM with a matching type.

### 4.3 NodeGraphView (custom canvas control)

No defects found. Checked: fitting an empty graph or a page not yet measured (falls back to 1:1); single node; zoom clamp 0.1–4 and zoom around the pointer (`ZoomAt` keeps the point fixed); the 4 px dead zone between pan and click, with pointer capture and release and `PointerCaptureLost`; middle-button pan; background tap clears the selection while box taps are handled (no bubbling); double-tap → `NodeInvoked`; selection highlighting and restore in O(degree); links and ports are not hit-testable; the grid geometry cache; the brush cache bound; `Show()` resets selection state; `EnsureVisible` honours the details-panel inset.

### 4.4 Core graph model, loader and layout (`HackPDM.Core/Graph`)

No defects found. Checked: `Parse` drops malformed nodes and edges safely; empty ids short-circuit; the edge direction (Parent uses Child) is consistent from the server through the layout (parents to the left, children to the right, `reversed` only for back-edges); cycle safety: self-loops are filtered, iterative DFS breaks back-edges, Kahn layering terminates, block-graph topological sort has a fallback, and the server's walk uses `seen`; empty graph → `GraphLayoutResult.Empty`; singletons are stacked without overlap; per-component Y offsets are cumulative; the Brandes–Köpf median combination keeps the separation between neighbours (order statistics are monotone) and hub centering is clamped to its neighbours; edges to unknown nodes are ignored; the dummy-node budget fallback routes through a corridor; `GraphLayoutResult.Find` is built lazily on the UI thread only.

### Handoff notes (other areas)
- **Core/Services (EntrySearchService):** S4-01 and S4-02 are rooted in the service. Also, `name ilike` input is not escaped, so `_` and `%` act as wildcards (minor), and property filters match **any** version's property rows (`hp.version.property` has no latest-version constraint), so files whose old versions had the value also match. Confirm whether that is intended.
- **Odoo server (`hp_dependency_graph.py`):** in "both" mode the children walk and the parents walk share one `seen` set, so nodes reached by the children walk are never expanded upward (and the reverse). If a file is both a descendant and an ancestor, or sits next to one, some parent edges may be missing. Worth checking with the server owner.


---

## 5. Settings & Configuration

Scope: `Src/HackPDM/Settings/*`, `Src/HackPDM.Core/Configuration/*`, `Src/HackPDM/Common/AppSettingsStore.cs`. I only read and traced the code. Nothing was built or run.

Two scope notes:
- `OdooFileTypeManagerView` is **read-only**. It has no add, edit or delete and never writes to Odoo, so there is no write round-trip to check.
- No settings page in scope edits colors. `ColorSettingsData` (`UiConfig.OdooEntryColors`) only loads and saves, and only `Common/Converters.cs:169` reads it.

### 5.1 Settings store (JsonFileSettingsProvider / AppSettingsStore / UIStorage)

#### [S5-01] An unreadable (not corrupt) settings.json is replaced by a near-empty file on the next save
- **Severity:** Medium. Confidence: medium, because it needs a transient lock or ACL problem at startup.
- **Location:** `Src/HackPDM.Core/Configuration/AppSettings.cs:463-487`, `:213-228`
- **Expected:** If the file exists but cannot be read, the store should not overwrite it, or should at least keep a guaranteed backup.
- **Actual:** `Load` catches `IOException` and `UnauthorizedAccessException`, then starts from an empty dictionary. The first `Set` (for example a queued window-geometry save a few ms after launch) snapshots that dictionary and atomically renames it over `settings.json`. Every Odoo endpoint, PWA, temp, status and UI setting is lost. The safety net is `TryBackUp` (`File.Copy`), which fails the same way when the cause is a sharing violation or ACL, and that failure is swallowed (`:499-501`).
- **Evidence:** `Load` returns `new( StringComparer.Ordinal )` on any IO error. `SnapshotLocked` serializes only `_values`.

#### [S5-02] Two app instances silently revert each other's settings
- **Severity:** Medium. Confidence: runtime-dependent.
- **Location:** `AppSettings.cs:504-523`. There is no single-instance guard anywhere in `Src/HackPDM` (grep for `Mutex`, `SingleInstance` and `FindOrRegister` finds nothing).
- **Expected:** Either a single instance, or a merge or re-read before each write.
- **Actual:** Each process loads `settings.json` once. Every `Set` rewrites the whole file from that process's in-memory map. So whichever instance writes last (every window move calls `UIStorage.SaveSafe`) reverts keys the other instance saved, including Odoo or PWA changes made seconds earlier.

#### [S5-03] One bad field resets the whole UiConfig to defaults with no backup
- **Severity:** Low
- **Location:** `Src/HackPDM/Common/AppSettingsStore.cs:46-62, 64-97`
- **Expected:** Keep the valid parts, or back up the section before overwriting it.
- **Actual:** Any `JsonException` while deserializing `UiConfig` throws away the whole object, for example `"RowHeight": "abc"` or a wrong-typed nested object. Enums, colors and Vector4 are tolerant; other fields are not. The code then falls back to legacy `AppConfig.json` or `new AppUiConfig()`. The next `SaveSafe` overwrites the user's section: theme, columns, layout and all window presets. The whole-file backup (`TryBackUp`) only runs when the entire file fails to parse.

#### [S5-04] UI config is serialized off the UI thread and outside the save gate (race, lost or older snapshot)
- **Severity:** Low. Confidence: low to medium (timing-dependent).
- **Location:** `AppSettingsStore.cs:102-113`, `:253-265`. Callers: `ThemeService.cs:389` (`Task.Run(UIStorage.Save)`) and `App.xaml.cs:201` (`Task.Run(UIStorage.Flush)`).
- **Expected:** Snapshot on the thread that owns `GlobalData`, and assign the sequence number atomically with the snapshot.
- **Actual:**
  - `SaveUiConfig` serializes the live `GlobalData` dictionaries (`Win.PresetWindowConfig`, `ColumnsSettings.Columns`) on a pool thread while the UI thread may be mutating them. That can throw `InvalidOperationException: Collection was modified`. `Flush` swallows it, so the close-time save is lost; `Save` from `ThemeService.SaveAsync` throws it out.
  - Serialization also happens before `lock(SaveGate)`. A `QueueSaveUiConfig` from the UI thread can take seq N with newer state, and then the background `Save` takes N+1 and writes its older snapshot. The queued worker sees `pending == null` and never writes the newer state.

#### [S5-05] `UIStorage.SaveSafe` is deferred (about 50 ms, `Task.Run`), yet it is used right before `Environment.Exit`
- **Severity:** Low
- **Location:** `AppSettingsStore.cs:255-259` (semantics). The caller is `Src/HackPDM/Login/HackUpdater.cs:164-166` (handoff).
- **Expected:** Use `UIStorage.Flush()` (synchronous) before exiting the process.
- **Actual:** `await Task.Run(UIStorage.SaveSafe)` only queues a worker that first does `Task.Delay(50)`. `Environment.Exit(0)` runs immediately after, so window and layout changes since the last save are dropped when the Windows installer is launched.

### 5.2 Configuration → Odoo Connection (OdooSettingsView / OdooSettingsViewModel)

#### [S5-06] Saving Odoo settings does not persist the user or password; clearing the user field has no effect
- **Severity:** Medium
- **Location:** `Src/HackPDM/Settings/OdooSettingsViewModel.cs:182-183`. Affected setters: `Src/HackPDM.Core/Odoo/OdooDefaults.cs:47-69`.
- **Expected:** "Odoo settings saved." means the credentials survive a restart. An emptied User field means no user.
- **Actual:**
  - The `OdooUser` and `OdooPass` setters only assign in-memory `_user` and `_pass`. `SaveCredentials()` is never called from this page; the only call site is a successful login in `ProfileManagerViewModel.cs:313`. If the user saves new credentials and restarts (or the login fails), the keyring still holds the old ones.
  - The `OdooUser` getter treats an empty `_user` as "not set" and re-reads the keyring (`:51-54`). So saving an empty User silently brings back the old keyring user.

#### [S5-07] A credential-load failure leads Save to blank the user and password and log the session out
- **Severity:** Medium. Confidence: medium; keyring or Secret Service failures on Linux are realistic.
- **Location:** `OdooSettingsViewModel.cs:83-111`, `:152-197`
- **Expected:** If the stored credentials could not be loaded and the user did not edit them, keep the existing credentials.
- **Actual:** If `LoadCredentialsCoreAsync` throws (keyring read failure), it is only logged, and `OdooUser` and `OdooPass` stay `""`. Say the user then changes, for example, only the port and clicks Save. `user = ""` and `pass = ""` are compared against the keyring values, so `isChanged` becomes true. The code then sets `OdooId = 0`, clears Lookups, sets `IsLoggedIn = false`, and stores empty credentials in memory. The next login uses blank credentials.

#### [S5-08] A scheme in the address silently ignores the Port field and the "Use HTTPS" box, and skips the plain-HTTP warning
- **Severity:** Low
- **Location:** `OdooSettingsViewModel.cs:138-150`. Root cause: `OdooEndpoint.cs:15-16`.
- **Expected:** Validate the address, or reject or normalize an address that contains a scheme. The port and HTTPS settings should either apply or be flagged.
- **Actual:** `BuildUrl` returns any address containing `://` unchanged. `http://host` with "Use HTTPS" checked saves without the unencrypted-password confirmation, because the check is gated on `!useHttps`; the login later refuses with the InsecureReason message. `https://host` plus Port `8443` drops the port. The address gets no other validation (spaces or an invalid host are accepted).

#### [S5-09] SolidWorks key and Area factor are saved and reloaded but never used
- **Severity:** Low
- **Location:** `OdooSettingsViewModel.cs:131-136, 180-181`; `OdooDefaults.cs:158-168`
- **Expected:** The settings take effect somewhere, or they are removed from the form.
- **Actual:** A grep for `OdooSwKey`, `SwLicenseKey`, `OdooAreaFactor` and `AreaFactor` finds no readers outside the settings VM and `OdooDefaults`. Area factor also accepts 0 or negative numbers.

#### [S5-10] A connection change logs out only through `LoginSession.IsLoggedIn`; the auth-state callbacks do not run
- **Severity:** Low. Confidence: medium.
- **Location:** `OdooSettingsViewModel.cs:188-198`
- **Expected:** The same side effects as `ProfileManagerViewModel.LogoutAsync` (`ProfileManagerViewModel.cs:274-285`): `_accountChanged()`, `_onAuthStateChanged?.Invoke()`, and resetting the session account.
- **Actual:** The code sets only the `IsLoggedIn` flag, which has no change event, and resets FileManagerState and Search. The nav rail and shell auth state keep showing "signed in" until something re-reads the flag. `HomeView` does re-check it on navigation (`HomeView.xaml.cs:106`).

### 5.3 Configuration → Local Folders (HackSettingsView / HackSettingsViewModel)

#### [S5-11] The temp folder may equal, or sit inside or around, the PWA vault
- **Severity:** Medium. Confidence: medium (needs a user misconfiguration).
- **Location:** `Src/HackPDM/Settings/HackSettingsViewModel.cs:59-69`; consumer `Src/HackPDM.Core/Services/EntryFileService.cs:246-249`
- **Expected:** Reject a TemporaryPath that equals the PWA path, or is a parent or child of it.
- **Actual:** Validation only checks that each path is fully qualified. Temp downloads (`DownloadVersionAsync(toTemp: true)`) mirror the vault-relative layout under `TemporaryPath`. With temp equal to PWA, downloading an older version "to temp" writes over the working copy in the vault.

#### [S5-12] Exceptions from the Browse… folder picker are unhandled and can terminate the app
- **Severity:** Low. Confidence: medium (platform-dependent: Uno Skia on Linux without a portal).
- **Location:** `HackSettingsViewModel.cs:45-57`; `Common/FilePickerService.cs:45-52`
- **Expected:** Catch the error and show it in a dialog.
- **Actual:** Neither layer has a try/catch. An `AsyncRelayCommand` started from a button re-throws on the UI context. `App.UnhandledException` then writes a crash dump and calls `TerminateIfNotSmokeTest()`. `SubmitAsync` likewise has no try/catch around `_onVaultPathChanged` or the dialogs.

#### [S5-13] Vault-change detection ignores case, so a case-only path change on Linux does not re-point the watcher or state
- **Severity:** Low
- **Location:** `HackSettingsViewModel.cs:100`
- **Expected:** Use `PwaPaths.PathComparison`, which `LocalFileWatcher` already uses.
- **Actual:** `StringComparison.OrdinalIgnoreCase`. Changing `/data/Vault` to `/data/vault` (a different directory on Linux) persists the new path, but `_onVaultPathChanged` is skipped. The file watcher, icon cache and FileManagerState stay on the old folder until restart.

### 5.4 Settings hub → Status (StatusSettingsView / StatusSettingsViewModel)

#### [S5-14] The "Clear saved download" button stays disabled after an operation ends
- **Severity:** Low
- **Location:** `Src/HackPDM/Settings/StatusSettingsViewModel.cs:80-82`
- **Expected:** CanExecute is re-evaluated when `_statusLog.IsInProcess` changes.
- **Actual:** `CanClearSavedDownload` reads `_statusLog.IsInProcess`, but only `HasSavedDownload` raises `NotifyCanExecuteChangedFor`. If the page opens during an operation, the button stays disabled until the page is reopened.

### 5.5 Settings hub → About & Updates (AboutUpdatesView / AboutUpdatesViewModel)

#### [S5-15] Switching settings tabs silently cancels an update download in progress
- **Severity:** Low
- **Location:** `Src/HackPDM/Settings/AboutUpdatesView.xaml.cs:180-181`; `ApplicationSettingsView.xaml.cs:135` (each tab navigates to a new page)
- **Expected:** The download continues, or the user is warned before leaving.
- **Actual:** `Unloaded` → `CancelPendingUpdates()` cancels the `InstallUpdateAsync` token. Returning to the tab creates a fresh VM: no status, `AvailableUpdate` reset, and no message saying the download was aborted. `ServerPolicyText` is also refreshed only on `Loaded`, not after "Check for Updates".

### 5.6 Logging (HackLogger)

#### [S5-16] A failed rotation (log file locked) drops all further log lines until the lock clears
- **Severity:** Low. Confidence: medium (Windows with AV, an indexer or a second instance holding the file).
- **Location:** `Src/HackPDM.Core/Configuration/HackLogger.cs:418-437, 441-452`
- **Expected:** If rotation fails, keep appending to the current file.
- **Actual:** A failed `File.Move` in `RotateLogFile` lands in the catch-all. It resets the cache, and the payload is discarded. The next batch re-reads the size (still over the limit), tries to rotate again, fails again, and drops that batch too. There is no fallback append and no signal anywhere.

### 5.7 File Types & Filters (OdooFileTypeManagerView / OdooFileTypeManagerViewModel)

#### [S5-17] "Refresh" overwrites the app-wide lookup cache with unchecked partial data, even after logout or an account switch
- **Severity:** Medium
- **Location:** `Src/HackPDM/Settings/OdooFileTypeManagerViewModel.cs:113-128`; compare `Src/HackPDM.Core/Odoo/OdooDefaults.cs:556-571`
- **Expected:** Apply the same check as `OdooDefaults.InitializeAsync`, which rejects the load when `HpSettings` is null. Only commit the result if the session (OdooId or account) is unchanged since the refresh started.
- **Actual:**
  - `concrete.Lookups = loaded` runs unconditionally. Each `LoadAsync` sub-query swallows its own failure, so a partial result can replace the live cache: `HpSettings` null makes `RestrictTypes` and `RestrictProperties` null; a failed `hp.type` read makes `ExtToType` empty. This is the cache that check-in and type restriction read app-wide.
  - If the user logs out (`Lookups = Empty`, `OdooId = 0`) or Configuration → Save resets the connection during the refresh, the old account's lookups are written back afterwards. The token is cancelled only on page Unloaded.

### Checked, no issues
- **Paths and storage:** `AppDataPaths` env overrides and HOME fallback. Atomic writes via temp file + `File.Move(overwrite)` with fsync on the sync path. Versioned write ordering (`_writtenVersion`) is correct. Corrupt JSON gets a timestamped backup and a status-log error (`CreateSession` replays `Settings.Errors`). Packaged-LocalSettings import and legacy `AppConfig.json` migration both work.
- **Persistence and reload:** Typed `Get<T>` coercions are correct. Enum, `Vector4`, `ArgbColor` and window-preset sanitizing are tolerant. PWA and TemporaryPath persist and reload (`AppComposition.InitializeDefaults`). Status history length and auto-close persist, reload, clamp and resize the log collections on the UI thread. `PersistDownloadResume` persists and is read by `PdmWorkflowService`.
- **Odoo page behavior:** Port and area-factor validation, the plain-HTTP confirm, `isChanged` triggering a reset of OdooId and Lookups, and `AreaFactor` stored as a JSON number (culture-safe) all work.
- **Commands and bindings:** `AsyncRelayCommand` blocks double-submit, including Enter in the PasswordBox. Every x:Bind path exists on its VM with the right type, and TwoWay is set on all editable fields including `PasswordBox.Password`. `NotifyCanExecuteChangedFor` is wired for Refresh, CheckUpdates and Install.
- **Navigation and pages:** `ApplicationSettingsView.SelectSection` works before Loaded. `ConfigurationView` hosts both forms. The file-type filter debounce cancels correctly. The version string is clean (`IncludeSourceRevisionInInformationalVersion=false`). Log redaction and pruning work.
- **Leaks:** No subscriptions are leaked or doubled. VMs are per-page, pages are not cached, and Loaded/Unloaded handlers are attached once in the constructor.

### Handoff notes (other areas)
- **Login/updater:** `HackUpdater.cs:164` should call `UIStorage.Flush` instead of `SaveSafe` before `Environment.Exit` (S5-05).
- **Login:** `ProfileManagerViewModel` is the only place that calls `SaveCredentials`. Decide whether Configuration → Save should also save credentials, or the page should say "applied, saved on next sign-in" (S5-06).
- **Odoo/Pdm:** `OdooLookupCache.LoadAsync` also has a side effect: it creates an `hp.node` when none exists. The file-type "Refresh" button therefore triggers it too.
- **Shell:** `Themes/ThemeService.SaveAsync` runs `UIStorage.Save` on a pool thread (S5-04).
- **Services:** creating `StatusSettingsViewModel` evaluates `AppComposition.Workflow`, which eagerly builds `PdmWorkflowService` and the `LocalFileWatcher` just from opening Settings → Status. This is harmless, but worth knowing.


---

## 6. Core Services (Pdm, Odoo RPC, Services, Credentials, SolidWorks)

Scope: Src/HackPDM.Core/{Pdm,Odoo,Services,Credentials,SolidWorks}. This was static reading only. RPC calls were checked against Odoo/addons/hackpdm/models/*.py. Paths below are relative to Src/HackPDM.Core.

Severity counts: High 1, Medium 9, Low 11 (21 findings; S6-03 is only a pointer to 6.5).

### 6.1 Odoo JSON-RPC client (OdooRpc / OdooTransport / models)

#### [S6-01] A 5-second default timeout applies to heavy calls that are never retried
- Severity: High (depends on runtime; confidence medium-high)
- Location: Odoo/OdooRpc.cs:17 and :83 (`timeoutMs ?? ObjectTimeout`, which is 5000 ms). Callers that pass no timeout:
  - Odoo/Models/HpRecord.cs:241-254: MultiCreateAsync/MultiStageAsync stage every relationship or property of a version in one `create` call.
  - Odoo/Models/HpPDMCommit.cs:495: `clear_commit`.
  - Pdm/CheckoutOperations.cs:279: `write` on up to 500 ids.
  - Pdm/CheckoutOperations.cs:331: `checkout_entry`.
  - Odoo/Models/HpDirectory.cs:161: `last_available_directory`.
  - Pdm/VersionFileService.cs:25: an inline `read` of `file_contents` of up to 4 MiB, base64-encoded.
  - Odoo/Models/HpPDMCommit.cs:476: a fallback `read`.
- Expected: these calls get a timeout sized to their payload, like ContentTransfer and Repository do (LongTimeout/90 s).
- Actual: they get 5 s. `create`, `write` and `clear_commit` are not on the idempotent list, so they get one attempt.
  - Staging a large assembly's references or properties fails, and the whole commit is cleared.
  - Releasing 500 checkouts times out. The server may still apply it, but the client logs a failure and does not set the files read-only.
  - A 4 MiB inline download over a slow link always fails.
  - If `clear_commit` times out, it silently returns false.
- Evidence: CallAsync line 83, and the call sites above.

#### [S6-02] A commit whose RPC times out is reported as failed while the server finishes it
- Severity: Medium (depends on runtime)
- Location: Odoo/Models/HpPDMCommit.cs:466-483. Caller: Services/PdmWorkflowService.cs:1089-1096.
- Expected: when `start_commit` fails on the transport, the client should tell "still running" apart from "failed". For example, it could poll `committed`/`errored`/`commit_finished_at` until `commit_finished_at` is set.
- Actual: the client reads `committed` once, right away. Odoo keeps running the request after the client disconnects, so this read usually returns false while the transaction is still in progress. The user sees "Commit failed", the server then commits, and a retry hits "already exists" or "not checked out to you".
- Evidence: there is a single `ReadAsync(... committed)` with no wait or retry.

#### [S6-03] Odoo search for the commit collision lookup and the search UI (see 6.5)
Covered by S6-19 to S6-22.

### 6.2 PDM workflows (check-out / check-in / get latest / delete / versions)

#### [S6-04] Committed files stay writable after the server checks them in
- Severity: Medium
- Location: Services/PdmWorkflowService.cs:1089-1103. Compare Pdm/CheckoutOperations.cs:290.
- Expected: after a successful `start_commit`, every committed file is checked in, so it is made read-only locally, the same way undo-checkout and get-latest do it for files the user does not own.
- Actual: only the files in the "unchanged" list go through UnCheckOutEntriesAsync, which calls SetLocalReadOnly(true). New and changed committed files keep their writable attribute even though the server cleared the checkout (`_post_create_version`). Users can then edit files they do not hold.
- Evidence: grep shows SetLocalReadOnly and ApplyNonOwnerReadOnly are called only from the checkout and download paths.

#### [S6-05] Check out and undo check-out silently expand to every recursive dependency
- Severity: Medium (verify intent)
- Location: Services/PdmWorkflowService.cs:830 (`ChangeCheckoutAsync` calls `ExpandWithDependenciesAsync`).
- Expected: only the selected entries, unless the user explicitly asks to include dependencies.
- Actual:
  - Checking out an assembly checks out every part it references, recursively, which locks them for every other user.
  - Undo check-out on an assembly releases every child part the user holds, including parts they modified. Those parts become read-only with changes that cannot be committed (Lm).
- Evidence: both the `checkout` and `!checkout` branches use the expanded `ids`.

#### [S6-06] A lost update is possible: check out does not get latest, and commit does not check the base version
- Severity: Medium (design gap; verify intent)
- Location:
  - Pdm/CheckoutOperations.cs:307-342.
  - Services/PdmWorkflowService.cs:754 (plain CheckoutAsync).
  - Resume path: Services/PdmWorkflowService.cs:592-600 and :700-701.
- Expected: either check out refuses, or warns, when the local copy is not the latest version (Nv), or commit verifies the base version.
- Actual:
  - Plain Checkout works on whatever is on disk. The server only checks who holds the checkout (`_validate_version_payload`), so an edit of an outdated copy overwrites newer work as the new latest version.
  - Resuming a "Checkout & Get Latest" downloads the version ids that were saved earlier, which may now be stale, and then checks the files out.
- Evidence: there is no checksum or latest comparison before `checkout_entry`. The resume code reads `state.RemainingVersionIds` as-is.

#### [S6-07] Permanent delete is a non-atomic chain of RPC calls
- Severity: Medium
- Location: Pdm/DeleteOperations.cs:67-101.
- Expected: one server-side transactional call, or at least all-or-nothing behaviour.
- Actual: the client runs 5 or more separate RPC calls in order: unlink properties, clear relationships, unlink attachments, unlink versions, unlink entries. A failure part-way leaves versions whose attachments are already gone, which makes their content unrecoverable, or entries without versions. There is no rollback.
- Evidence: each step is an independent `ExecuteAsync`, and the return values only short-circuit later steps.

#### [S6-08] Server and local paths are matched case-sensitively on Linux, while the server is case-insensitive
- Severity: Medium (confidence medium; needs a Linux runtime check)
- Location:
  - Pdm/PwaPaths.cs:15-21 (PathComparer is Ordinal on non-Windows) and :176 (ToAbsolute keeps the server's case).
  - Services/EntryListService.cs:96 (match by exact path).
  - Pdm/LocalFileWriter.cs:225-241.
- Expected: server folder and file names are case-insensitive (`_recurse_directories_finding` uses casefold, and there is a unique lower(name) index). The client should resolve a server path to an existing local folder or file of any case.
- Actual: when a local folder is `Parts/` and the server has `parts`:
  - The file list shows two rows, one Ro (remote only) and one Lo (local only).
  - Get Latest creates a second sibling folder, `parts/`.
  - SetLocalReadOnly and checksum classification miss the user's file.
- Evidence: ToAbsolute uses Path.Combine with the server segments, and `localFilesByPath` is keyed Ordinal.

#### [S6-09] Dependency expansion drops failed chunks without a warning
- Severity: Low
- Location: Services/PdmWorkflowService.cs:126-128 (direct path, chunks after the first) and :169-170 (fallback `read`).
- Expected: a warning is logged and the operation is marked incomplete.
- Actual: `if( direct.Ok ) ...` with no else, and the fallback silently `return`s. With more than 10,000 entries, dependencies are silently left out of Get Latest or Checkout. The server also returns `[]` on an exception (see the handoff notes).

#### [S6-10] Inline (small-file) downloads are not checksum-verified
- Severity: Low
- Location: Pdm/DownloadOperations.cs:70-79 and :616-649. Compare ContentTransfer.cs:303-313.
- Expected: the downloaded bytes are compared with the version's checksum, as large downloads already are.
- Actual: ContentFields leave out `checksum`, and the bytes are written straight to the vault.

#### [S6-11] Placing a large file moves it across file systems, so the placement is not atomic
- Severity: Low
- Location: Pdm/ContentTransfer.cs:285 (temp file under Path.GetTempPath) and Pdm/LocalFileWriter.cs:167-187 (`File.Move(..., overwrite:true)`).
- Expected: the temp file is in the target directory, so the final rename is atomic.
- Actual: on Linux /tmp is often tmpfs or another file system, so .NET copies over the target. If the disk fills or the copy fails, the working file is left truncated. The file also needs RAM or disk space twice.

#### [S6-12] Downloading a historical version marks the file read-only even when the user holds the checkout
- Severity: Low
- Location: Pdm/VersionFileService.cs:95 and :273. The checkout is stored only on the latest version (server checkout_entry).
- Actual: for an older version, `checkout_user` is empty, so `Owner` is null and ApplyNonOwnerReadOnly sets the read-only attribute on a file the user has checked out.

#### [S6-13] A commit never sends the file's modified date
- Severity: Low
- Location: Pdm/CommitStaging.cs:191-203 (NewVersion does not set `file_modify_stamp`). The server defaults it to now().
- Effect: on download, the local mtime is set to the commit time rather than the file's real modification time. The Nv/Lm date heuristics use this wrong date.

#### [S6-14] Versions with no checksum are counted as "up to date"
- Severity: Low
- Location: Pdm/DownloadOperations.cs:341-346.
- Actual: these versions are logged as errors but go through `AddSkipped()`. The final message says "N already up to date", and they are not added to `Failed` or to the resume state.

#### [S6-15] Commit continues without references when SolidWorks metadata cannot be read
- Severity: Low (documented warning, but it loses data)
- Location: Pdm/CommitOperations.cs:361-372 and :517-535.
- Actual: the version is committed with no dependency links and no properties. A later Get Latest of that assembly will not fetch its children. Only a WARNING line is logged; the commit is not blocked and the user is not asked.

### 6.3 Credentials

#### [S6-16] A transient keyring failure silently stores the password in a file that is effectively plaintext
- Severity: Medium
- Location: Credentials/CrossPlatformCredentialManager.cs:110-123 and :398-426. Also SecretServiceStore.cs:772-777.
- Expected: when the keychain is present but temporarily unavailable (locked, prompt cancelled, timed out), the user is asked or the save fails visibly. Fallback to a file happens only when there is no keychain or when `HACKPDM_CREDENTIAL_STORE=file` is set.
- Actual: any failed `store.Write` falls back to `~/.hackpdm/credentials.dat`. On Linux and macOS, that file is AES-encrypted with a key derived from a constant (the code's own comment says "anyone with the program can read it"). Only a log warning is written. Cancelling one unlock prompt is enough to put the password on disk.

#### [S6-17] The profile export briefly writes the password to a world-readable temp file
- Severity: Low
- Location: Services/ProfileStore.cs:126-137.
- Actual: the temp file is created with default permissions (0644 under umask 022), the plaintext password is written, and only then is it chmod-ed to 0600. On Windows no ACL is set at all. `UnixCreateMode` should be used at creation instead.

### 6.4 SolidWorks parsing

#### [S6-18] Malformed files can trigger unbounded memory use or a stack overflow
- Severity: Low
- Location:
  - SolidWorks/Format/SwStreamStore.cs:380-390 (InflateZlb copies the zlib output with no size cap).
  - SolidWorks/Format/SwStreamStore.cs:328-341 (the OLE directory Walk is recursive; `visited` stops cycles but not depth).
- Actual: a crafted or corrupt pre-2015 file can cause an out-of-memory error (zip bomb in a `__ZLB` stream). A degenerate red-black tree with tens of thousands of entries can cause a StackOverflow, which no catch can handle and which ends the process. The modern container (`InflateChecked`) is bounded correctly.

### 6.5 Services: EntrySearchService (replies to the sibling step 4 delta; UI-side items are S4-01/S4-02)

#### [S6-19] "Local only" search compares results from two different name filters (confirms step-4 item 1)
- Severity: Medium
- Location: Services/EntrySearchService.cs:89-90, :45 and :199.
- Actual:
  - The remote domain uses the user's comparer, for example `=` (exact match), while the local scan uses the glob `*name*`. Local files whose names only contain the term are not found in the remote set, so they are listed as "local only" even though they are on the server.
  - With an empty name and LocalOnly set, `rpcLimit` is null and the domain is All. That does an unlimited `search_read` of every hp.entry.
- Confirmed. Reference S4-01 for the UI side.

#### [S6-20] RPC failures in search show up as "no matches" (confirms step-4 item 2)
- Severity: Medium
- Location: Services/EntrySearchService.cs:48-50 and :144.
- Actual: a failed entry search is only logged, and the results become empty.
  - In LocalOnly or DeletedRemotely mode this is worse than "no results": with an empty remote set, every local file is reported as local-only.
  - A failed property query becomes an empty set, so the search returns "impossible", which shows as no results.
- Confirmed. Reference S4-02.

#### [S6-21] Search ilike input is not escaped (confirms step-4 item 3)
- Severity: Low
- Location: Services/EntrySearchService.cs:90.
- Actual: `_` and `%` in the user's text act as wildcards. CommitOperations.EscapeLikeLiteral exists but is not used here. This matters only when the comparer is (=)ilike/like.

#### [S6-22] Property filters match properties of any version (confirms step-4 item 4; verify intent)
- Severity: Low
- Location: Services/EntrySearchService.cs:135-137.
- Actual: the filter runs against hp.version.property with `prop_id` and a value, then collects `entry_id`. An entry matches if any historical version ever had the value, and different properties may match on different versions. Most likely the intent is the latest version only (`version_id = entry.latest_version_id`).

### Checked, no issues
- JSON-RPC serialization and error mapping, and parsing of the Odoo error (data.name/message).
- Retry policy is limited to idempotent methods. `upload_chunk` is safe to retry because the server accepts a chunk only at the offset received so far.
- Retries stop on caller cancellation. A per-request CTS links timeout and cancellation correctly.
- HttpClient pooling with the HTTP/1.0 close fallback.
- The HTTPS policy refuses to send the password in plain text unless the user opts in.
- Chunked upload and download protocols match the server: upload_begin, upload_chunk and upload_finish signatures and returns, and read_contents {data,size,checksum}. Large downloads verify SHA-1. upload_finish==False triggers one resend.
- RPC names and argument order match the server for:
  - hp.version: checkout_entry, get_recursive_dependency_*, read_contents.
  - hp.pdm.commit: start_commit, clear_commit.
  - hp.directory: last_available_directory, get_entries([id,flag]), get_all_entry_ids(value, withDeleted, withSubEntries), get_children_directories_by_id.
  - related_browse, and res.users.has_group.
- Undo checkout writing `is_checked_out=False` matches the server's write guard.
- Commit staging/rollback in parallel: one failing worker cancels the batch, all workers are awaited, then clear_commit runs. A user cancel also clears the commit.
- Commit segmentation matches remote entries with escaped `=ilike`. Deleted entries (Dt) are refused.
- Recursive dependency handling: the client walk has cycle and visited guards, case follows PathComparer, and missing or out-of-vault references are reported as broken. The server's recursive CTE uses UNION, so cycles terminate.
- SHA-1 checksum code is correct. The empty-file SHA is handled.
- Path traversal guards hold: ToAbsolute/ResolveInsideRoot, IsSingleSafeFileName, ".." rejection, and LocalTargetPath stays inside the vault root.
- Local-change protection on Get Latest and historical download: a file whose checksum is unknown to the vault is never overwritten.
- OperationPauseController has no wait inside a work scope, so there is no pause deadlock. DownloadResumeStore checkpoints are atomic and sequence-guarded.
- No sync-over-async (.Result/.Wait) in these areas.
- Credential stores:
  - Secret Service: the GError message offset is correct for 64-bit, the secret buffer is wiped after use, and "unavailable" is cached only for hard failures.
  - macOS Keychain: memory is freed correctly.
  - Windows: Credential Manager is used; the fallback file is protected with DPAPI and a user-only ACL.
- No password appears in logs: the request body is never logged, and Describe() uses only exception messages.
- SolidWorks parsing:
  - Modern container: CRC and size checks, plus an inflate-ratio cap.
  - OLE: FAT, DIFAT and mini-FAT cycle and bounds checks.
  - OlePropertySet and ConfigHeaderReader: bounds checks, with exceptions caught.
  - GetReferences: virtual components and self-references are excluded.
- ClientUpdate verifies SHA-256 before it returns the installer. Version range parsing is correct.
- Session handling: Odoo `execute` is stateless (uid and password on every call), so there is no session expiry to handle.


---

## 7. Odoo Server Addon & Deployment

Scope: `Odoo/addons/hackpdm/**`, `Odoo/addons/hackpdm_test/**` and `Odoo/deploy/**`, checked against the RPC surface the client calls in `Src/HackPDM.Core/{Odoo,Pdm}`. This was a static review only: no tests were run and the dev server was not touched. Paths are relative to `Odoo/addons/hackpdm/` unless they say otherwise.

### 7.1 Releases and entry listing

#### [S7-01] A folder looks empty to the client once any file in it has an approved release
- **Severity:** High
- **Location:** `models/hp_entry.py:299-306` (`_compute_latest_release`); `models/hp_release_review.py:107-118`; `models/hp_directory.py:210, 334-341`
- **Expected:** After an admin approves a release review, `get_entries` keeps listing the folder, and `release` shows the approved hp.release.
- **Actual:** `reviewer_decision` creates an `hp.release`. That makes `entry.release_ids` non-empty, because the one2many searches the related field `hp.release.entry_id`. `_compute_latest_release` then calls `latest_versions.first_helper(...)` on an **hp.version** recordset. `first_helper` exists only on `hp.entry`, so this raises AttributeError. The compute runs in a batch, so the error covers every entry in the prefetch set. `get_entries` catches every exception, logs it and returns `{}`. The client then sees the whole folder as empty (`HpDirectory.GetEntriesAsync` → `RemoteEntryDto.ListFrom`). Two more problems are hidden behind this one:
  - `reviewer_decision` never writes `hp.version.release_id`.
  - `x.release_id != False` is always True for a recordset.

  So even with `first_helper` fixed, `latest_release_id` would always be empty.
- **Evidence:** `grep first_helper` finds it defined only at `hp_entry.py:215`. `hp.version` inherits only `hp.common.model`. The release tests (`test_functions.py:402-441`) never call `get_entries` after approving a release.

#### [S7-02] Read helpers return an empty result on any error, and the client treats that as success
- **Severity:** Medium
- **Location:** `models/hp_version.py:386-388, 410-412, 471-473, 514-516`; `models/hp_directory.py:339-341, 425-427`
- **Expected:** Errors (SQL failures, AccessError, bugs like S7-01) reach the client as RPC faults.
- **Actual:**
  - `get_recursive_dependency*` and `get_all_entry_ids` catch `Exception` and return `[]`.
  - `get_entries` catches `Exception` and returns `{}`.
  - The effect is that Get Latest or checkout quietly skips dependencies, and folders show as empty (step 6 delta (1): confirmed).
- **Evidence:** the bare `except Exception` blocks listed under Location.

### 7.2 RBAC, guards and sudo

#### [S7-03] Engineers can change committed versions' dependency links through `create`
- **Severity:** Medium
- **Location:** `models/hp_version.py:192-233` (create), `:235-262` (write)
- **Expected:** Only admins can change `child_ids`, `parent_ids` or `entry_id` on a committed version (`_IMMUTABLE_VERSION_FIELDS`).
- **Actual:** The guard runs only in `write`. Through `create`, an engineer can:
  - pass `parent_ids: [(4, X)]` and so add to the `child_ids` of any existing committed version X;
  - leave out `entry_id` entirely, because `_check_entry_accepts_version` returns early when `entry_id` is empty. This creates orphan versions linked into other people's graphs.
  - send a `preview_image` with no size or format check (`_check_preview_image_write` runs only in write).

  A direct `create` also skips the commit's check-in (`_post_create_version`), so stale checkout fields stay on the previous version.
- **Evidence:** ACL `access_hp_version_user` is 1,1,1,0. `test_dependency_links_of_committed_versions_are_fixed` tests only `write`.

#### [S7-04] Engineers can set `release_id` and `node_latest_ids` on any version
- **Severity:** Medium
- **Location:** `models/hp_version.py:19-20` (immutable set), `:135-137, 166-168`
- **Expected:** Release status is set only through the admin `reviewer_decision`. Each node's "latest versions" list is admin-write (the hp.node ACL).
- **Actual:**
  - `release_id` is not in `_IMMUTABLE_VERSION_FIELDS`, so any engineer can tag any version with any existing release. `latest_release_id` reads this value.
  - `hp.version.node_latest_ids` uses the same relation table as `hp.node.node_latest_ids` (default `hp_node_hp_version_rel`). Writing it from the version side gets around the guard that `test_dependency_walk_cannot_rewrite_another_nodes_list` checks.
- **Evidence:** No write guard covers these fields.

#### [S7-05] Engineers can edit vault-wide configuration and forge release reviews
- **Severity:** Low
- **Location:** `security/ir.model.access.csv:36, 27` (hp.type and hp.property user 1,1,1,0), `:42` (hp.release.review create); `models/hp_release_review.py`
- **Expected:** File types and properties are admin configuration. A review request cannot already be decided.
- **Actual:**
  - Any engineer can change `hp.type.file_ext` or `cat_id`. This changes the extension and category of every file of that type.
  - An engineer can create an `hp.release.review` that is already `reviewed=True, accepted=True`, with any `review_user_id` or `release_id`. `reviewer_decision` then refuses it ("already reviewed"). The forged row stays in the table, though the client does not read reviews today.
- **Evidence:** No create guard on hp.release.review.

#### [S7-06] Client version compatibility is enforced only by the client
- **Severity:** Medium
- **Location:** `data/hp_settings_data.xml:186-191`; no server code reads `client_version`
- **Expected:** Per the setting's description, "clients outside this range are denied access until updated".
- **Actual:** The server only stores the string. An outdated client, one released before the check existed, or a direct RPC caller is never refused. Enforcement lives only in `Src/HackPDM.Core/Pdm/ClientUpdate.cs`. `restrict_properties` and `restrict_types` are likewise client-side only.
- **Evidence:** `grep client_version` finds no hit under `models/`.

### 7.3 Checkout lock and commit pipeline

#### [S7-07] `start_commit` swallows concurrency errors instead of letting Odoo retry
- **Severity:** Low
- **Location:** `models/hp_pdm_commit.py:174-187`
- **Expected:** A serialization failure, such as a concurrent checkout change on the version row, makes Odoo retry the request.
- **Actual:** `except Exception` inside the savepoint marks the commit errored with the psycopg message. The user has to commit again by hand.
- **Evidence:** A broad `except` around `run_commit_job`.
- **Note:** The checkout race itself is covered. Concurrent `checkout_entry` calls and commit check-ins all UPDATE the same latest hp_version row. Under REPEATABLE READ the loser gets a serialization error, Odoo retries the request, and the retry sees the holder.

#### [S7-08] Dependency links: an unresolved reference is silently dropped, and the name-only fallback can link the wrong file
- **Severity:** Medium
- **Location:** `models/hp_pdm_commit.py:392-415`
- **Expected:** Each reference resolves to exactly the referenced file, or the commit reports it.
- **Actual:**
  - When `windows_complete_name` is missing or does not match, the fallback `name =ilike <basename>` takes the first file with that name **in any folder** (`limit=1`, no order).
  - When the parent's staged id, the child entry or its latest version cannot be resolved, the row is still marked `complete` with no warning and no summary entry (step 6 delta (2): confirmed).
- **Evidence:** Lines 405-415.
- **Perf:** Each reference runs ILIKE searches on `windows_complete_name` and `name`, which are not indexed. With many references in one commit, that means many sequential scans over `hp_entry`.

#### [S7-09] Every checkout write triggers a full-table aggregate over `hp_version`
- **Severity:** Medium (performance)
- **Location:** `models/hp_entry.py:251-273` (`_search_latest_version`); `models/hp_version.py:690-708`
- **Expected:** Checkout cost stays roughly constant per file.
- **Actual:**
  - The docstring says Odoo calls `_search_latest_version` whenever a version's checkout fields change.
  - Each call runs `SELECT entry_id, MAX(id) FROM hp_version GROUP BY entry_id` over the whole table and builds an `id in [...]` domain.
  - `checkout_entries` loops file by file, so checking out an N-file assembly costs N full scans plus N large id lists.
- **Evidence:** The `_search_latest_version` docstring at `hp_entry.py:254-255`.

### 7.4 Directories

#### [S7-10] A fresh install has no root folder (hp.directory id 1, named "root")
- **Severity:** Medium
- **Location:** `models/hp_directory.py:491-492, 517-518`; no data file creates it
- **Expected:** Installing `hackpdm` gives a usable vault root.
- **Actual:** `last_available_directory` runs `search([("id","=",1)])[0]`. On a new production database this raises IndexError, so the client cannot create folders or commit. Only `Odoo/ci/seed_smoke_data.py:37-39` creates the root.
- **Evidence:** No `hp.directory` record in `data/`. The deploy README does not mention creating it.

#### [S7-11] Folder lookup walks into deleted folders, which then block commits permanently
- **Severity:** Medium
- **Location:** `models/hp_directory.py:430-440`; `models/hp_pdm_commit.py:294-295`; `security/ir.model.access.csv:5-6`
- **Expected:** Committing into a path whose folder was deleted either reuses the folder (restoring it) or creates a new one.
- **Actual:**
  - `_recurse_directories_finding` matches children regardless of `deleted`, so the client gets back the deleted folder's id (step 6 delta (3): confirmed).
  - `_validate_entry_payload` then refuses: "Directory ... has been deleted".
  - Engineers have no write ACL on `hp.directory`, so they cannot restore the folder. Only an admin can fix it.
  - `get_children_directories_by_id` neither filters nor returns `deleted`, so the client cannot hide such folders either.
- **Evidence:** Lines as listed.

#### [S7-12] Folders are created outside the commit transaction
- **Severity:** Low
- **Location:** `models/hp_pdm_commit.py:261-275, 279-295` (no staged-id resolution for `dir_id` / `parent_id`); client `HpDirectory.CreateNew`
- **Expected:** A failed commit leaves nothing behind.
- **Actual:** The commit pipeline lists `hp.directory` in `model_order`, but it cannot resolve a staged directory id for an entry's `dir_id` or a child folder's `parent_id`. So the client creates folders with plain `create` calls before committing. A failed commit leaves empty folders, which engineers cannot remove (no unlink ACL) (step 6 delta (4): confirmed).
- **Evidence:** `_validate_entry_payload` uses `payload["dir_id"]` as a real id.

#### [S7-13] `windows_complete_path` raises for entries without a folder
- **Severity:** Low
- **Location:** `models/hp_entry.py:231-239`; `views/hp_entry_views.xml:70`
- **Expected:** The compute assigns a value for every record.
- **Actual:** When `dir_id` is empty nothing is assigned. Reading the non-stored `windows_complete_path` then raises "Compute method failed to assign", which breaks the entry form view and `smart_read`. Entries lose their folder when an admin deletes the folder (see S7-14). The stored `windows_complete_name` also keeps its old path in that case.

### 7.5 File storage, deletion and integrity

#### [S7-14] Deletes do not cascade, and there is no server-side atomic permanent delete
- **Severity:** Medium
- **Location:** `models/hp_version.py:111-115` (`entry_id`), `:894-897` (`version_id`); `models/hp_entry.py:91-95` (`dir_id`); no `unlink` overrides
- **Expected:** Deleting a file or folder removes, or refuses to orphan, its dependent records, in a single transaction.
- **Actual:**
  - Every many2one uses the default `ondelete='set null'`. An admin `unlink` of an entry leaves orphaned versions (`entry_id` NULL) whose attachments stay in the filestore. Deleting a folder leaves entries with no folder (see S7-13).
  - Permanent delete is a chain of 5+ separate client RPCs (`Pdm/DeleteOperations.cs`), so it can stop half-done. The server has no method the client could call instead (step 6 delta (5): confirmed).
  - Odoo's `hp.version.unlink` already removes the version's attachments and its `hp_version_relationship` rows. A single admin-only `hp.entry.permanent_delete(ids)` doing properties → versions → entries in one transaction would replace the chain.
- **Evidence:** No `ondelete=` anywhere in `models/`.

#### [S7-15] Uploads have no per-user quota
- **Severity:** Low
- **Location:** `models/hp_upload.py:147-171, 309-318`
- **Expected:** Spool disk use is bounded.
- **Actual:**
  - Any engineer can open any number of uploads, each declaring up to 2 GiB, and fill the filestore volume.
  - Spool files are removed only by the daily GC, one day later.
  - The spool directory sits inside `filestore/<db>`, so `backup.sh` also archives half-finished uploads.

### 7.6 Data, migrations and manifest

#### [S7-16] Module upgrades reset `restrict_properties` and `restrict_types` to True
- **Severity:** Medium
- **Location:** `data/hp_settings_data.xml:3-15`
- **Expected:** Administrator-set values survive `-u hackpdm`, as the `client_*` settings do.
- **Actual:** These two records are in a `<data>` block without `noupdate="1"`. Every upgrade rewrites `bool_value=True` and silently undoes an admin's choice.

#### [S7-17] Python dependencies are not declared in the manifest
- **Severity:** Low
- **Location:** `__manifest__.py`; `models/hp_node.py:2`; `models/hp_version.py:9`; `models/hp_common_model.py:15`
- **Expected:** `external_dependencies: {'python': ['magic']}`, and no unused imports.
- **Actual:** `magic` is imported at module level and `numpy` is imported but unused in `hp_node`. On a server without them the module fails to load with a bare ImportError instead of Odoo's clear dependency message.

### 7.7 Dependency graph

#### [S7-18] "both" mode can miss parent edges because the two walks share one `seen` set
- **Severity:** Low
- **Location:** `models/hp_dependency_graph.py:182-188, 198-214`
- **Expected:** "both" returns the union of the full children graph and the full parents graph.
- **Actual (step 4 delta: confirmed, with narrower scope):**
  - The parents walk adds a neighbour to its frontier only if it is not already in `seen`. A node the children walk already found therefore gets its edge recorded, but its own parents are never expanded.
  - This happens only when a node is both a descendant and an ancestor of the roots: a dependency cycle, or multiple roots where one root's descendant uses another root.
  - The children walk can also use up `max_nodes` before the parents walk starts. That case is at least reported as `truncated`.
  - Single-root graphs without cycles are not affected.
- **Evidence:** `found |= neighbour` only inside `if neighbour.id not in seen`.

### 7.8 Deployment

#### [S7-19] nginx drops Host and X-Forwarded-* headers on `/jsonrpc`, `/` and `/websocket`
- **Severity:** Medium
- **Location:** `Odoo/deploy/nginx/hackpdm.conf:62-66` vs `:82-100`
- **Expected:** Odoo (with `proxy_mode`) sees the public host, the https scheme and the client IP.
- **Actual:** nginx inherits `proxy_set_header` from the server block only when a location defines none. These three locations each set `Connection` or `Upgrade`, so they lose `Host`, `X-Forwarded-Host/-For/-Proto` and `X-Real-IP`. Odoo then sees `Host: hackpdm_odoo` over http:
  - web UI redirects point to `http://hackpdm_odoo/...`;
  - an admin login can rewrite `web.base.url` to that address;
  - every request logs as 127.0.0.1.

  Only `/web/login`, which sets no headers, inherits them. JSON-RPC from the client still works.
- **Evidence:** The nginx docs on `proxy_set_header` inheritance.

#### [S7-20] nginx JSON-RPC rate limit is too low for bulk transfers
- **Severity:** Medium
- **Location:** `Odoo/deploy/nginx/hackpdm.conf:5, 81`
- **Expected:** Get Latest or a commit of a large assembly (one `read_contents` or `upload_chunk` call per chunk or file) is not throttled.
- **Actual:** 120 requests per minute (2/s) per IP, burst 200. Larger operations get 503s:
  - the client retries 503 only for idempotent methods;
  - `start_commit`, `checkout_entry` and creates fail;
  - users behind one NAT share a single bucket.

  Caddy has no such limit, so the two proxies behave differently.

#### [S7-21] Smaller deployment gaps
- **Severity:** Low
- **Location:** `Odoo/deploy/docker-compose.prod.yml:54-73`; `Odoo/deploy/reconcile_legacy_migration.py:124-130, 162`
- **Actual:**
  - The compose stack sets no `admin_passwd`, so it stays Odoo's default "admin". This is mitigated: `--no-database-list` blocks the db service methods, and both proxies block `/web/database`.
  - `--db_password=${POSTGRES_PASSWORD}` puts the DB password on the process command line, visible in `ps` and `docker inspect`.
  - `reconcile_legacy_migration.py` calls `search_count` on `hp.version.relationship`, which is not a model. The XML-RPC Fault is not caught, so the script aborts before the checksum sampling and the cleanup checklist.

### 7.9 Checked, no issues
- **Viewer role:** read-only ACLs. Cannot check out, commit, upload or create entries (tested). Can only create `hp.node`.
- **Engineer guards:** cannot take over or release another user's checkout, on `hp.entry` or `hp.version`. Cannot check out in someone else's name or check out deleted files. Cannot change a committed version's file, node, links or properties via `write`. Cannot unlink anything.
- **Settings protection:** `hp.settings`, including the installer URL and SHA-256, is writable only by admins. `base.group_system` implies the PDM admin group.
- **Record rules:** rules on `hp.record.staged` and `hp.upload` are OR'ed correctly for admins. The staged-model whitelist is enforced, and own-commit checks are in place on staging, start and clear.
- **sudo uses** are all preceded by ownership or provenance checks: staged rollback, property creation for versions created in the same commit, link writes on the version just created, upload state writes, and attachment reads in `read_contents`.
- **Concurrent checkout** is protected by row-level UPDATE conflicts (REPEATABLE READ plus request retry). New entries with the same name are protected by the case-insensitive unique index (`hp_guard.create_case_insensitive_unique_index`; skipped with a warning when duplicates already exist).
- **Upload integrity:** the per-upload `FOR UPDATE` lock, offset and size checks, SHA-1 verified before `done`, and single use (state `used`). The filestore hard link is named by the verified SHA-1 and marked for GC when the commit rolls back. The spool is removed only after commit.
- **Version numbering:** "latest" is `MAX(id)`, computed consistently in SQL.
- **`read_contents`:** bounds and access checks.
- **Migrations:** 16.0.1.1.0 and 16.0.1.2.0 are both ≤ the manifest's 16.0.1.2.0, the column existence checks are idempotent, and `post-` prefixed files are picked up.
- **Load order:** groups → ACL → rules → views → data → cron.
- **Views:** every field referenced in the views exists. The empty `hp_release_views.xml` is not loaded.
- **`hackpdm_test`:** isolated, admin-only ACL, and not mounted by the production compose stack.
- **Caddy:** TLS, HSTS and security headers, a 160 MB body limit, and `/web/database` blocked.
- **Exposure:** Postgres and Odoo ports are not published.
- **Backups:** `backup.sh` dumps the DB before the filestore (the right order for append-only files). `restore.sh` verifies SHA256SUMS.
- **Release review:** `reviewer_decision` has an admin gate and an already-decided check.


---

