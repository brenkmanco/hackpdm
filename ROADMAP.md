# Roadmap: every HackPDM page designed in Figma and matched in the app

**Goal:** Every HackPDM page and shared control has a Figma design (light and dark) and the app matches it, with all color coming from one Material color system that the theme presets and Theme Editor control.
**Status:** M5 done (committed by you, 16b8d43); 5.5–5.9's Penpot frames are owed. M6 in progress: 6.1 checked every page in Light, Dark and Navy blue in the app (findings below); the comparison against Penpot frames is owed because the Penpot connector couldn't reach the file. 6.1's findings 1 and 3 are fixed, with the resize glitches found along the way (uncommitted; see handoff notes). Next: 6.2 scorecard. Updated 2026-12-01.

## Plan
- **Design file:** Penpot (local, http://localhost:9001) from here on; colors as a "HackPDM colors" token set per preset, components on a Components page, frames per page. The Figma file "HackPDM — Uno Material Design" (https://www.figma.com/design/qeptbte8bdjojuGv6mc6FN) keeps the Colors page and File Manager frames built so far.
- **Theme system:** each preset (Light, Dark, Navy blue) becomes a Material color scheme with light and dark; shape styles keep working; the Theme Editor edits Material colors.
- **Figma scope:** a component library page plus a frame for every page and dialog, in light and dark.
- **Checking:** launch the dev build, the user signs in, compare each page with its Figma frame. Both targets (`net10.0-desktop`, `net10.0-windows10.0.26100.0`) must build.
- **Git:** one commit to `main` per milestone; nothing pushed unless asked.
- **Design sync:** `tools/WyrmpdmSync` keeps Penpot and the code in step both ways (`design/README.md`); run `status` before and after design work.
- **Per page:** Penpot frames (light + dark) → XAML restyle on shared styles → mark the view (`pp:Id`) and link it under `frames` in `design/penpot-sync.json` → `wyrmpdm-sync init` and `status` (all in sync) → both builds → on-screen check.

## Milestones
- [x] M1: Color and shape foundations — HackPDM color set in Figma (Light, Dark, Navy blue); presets, shape styles and the Theme Editor on Material colors; tests pass; File Manager work committed
- [x] M2: Component library — Penpot Components page plus matching shared app styles; File Manager frames rebuilt in Penpot
- [x] M3: Shell and shared pieces restyled (app; Figma frames in the backlog)
- [x] M4: Main work pages restyled
- [x] M5: Settings and account pages restyled
- [ ] M6: Final pass in every preset, light and dark; scorecard

## Phase 1: Foundations (reaches M1)
| Step | Size | Skill or action | Needs | Produces | Status |
|---|---|---|---|---|---|
| 1.1 | simple | write roadmap | approved plan | `ROADMAP.md` | done |
| 1.2 | standard | Figma (use_figma) | Blue LT/DT values, Navy preset colors | "HackPDM colors" collection (one group per preset) and a Colors page | done |
| 1.3 | complex | code | ThemeService, ThemePresets, ThemeSettings | presets as Material schemes; Material colors drive the remaining Windows-style brushes | done |
| 1.4 | standard | code | 1.3 | shape styles on the Material panels | done |
| 1.5 | standard | code | 1.3 | Theme Editor color list on Material keys; old overrides reset | done |
| 1.6 | standard | build, tests, on-screen check | 1.3–1.5 | both targets build, `ThemePresetsTests` pass, presets checked in the app | done |
| 1.7 | simple | git commit to main | 1.6 | milestone 1 commit (includes the File Manager restyle) | done |

## Phase 2: Component library (reaches M2)
| Step | Size | Skill or action | Needs | Produces | Status |
|---|---|---|---|---|---|
| 2.1 | complex | Penpot (MCP) | M1 colors | Components page: pane card, toolbar, icon buttons, chips, tabs, file table, tree row, text field, dialog, log row, navigation bar item, settings row, banner | done (Penpot) |
| 2.2 | standard | code | 2.1 | `Styles/HackControls.xaml` with the matching styles, merged in `App.xaml` | done |
| 2.3 | simple | code | 2.2 | File Manager moved onto the shared styles | done |
| 2.3b | simple | Penpot (MCP) | 2.1 | File Manager frames (light + dark) rebuilt in Penpot on "HackPDM colors" | done |
| 2.4 | simple | git commit | 2.2–2.3 | commit of the app half | done |
| 2.5 | simple | git commit | 2.1, 2.3b | milestone 2 commit (roadmap, Penpot setup) | done |

## Phase 3: Shell and shared pieces (reaches M3)
| Step | Size | Page | Status |
|---|---|---|---|
| 3.1 | standard | Shell/HomeView (navigation bar, search and status panels) || done |
| 3.2 | simple | Shell/NotLoggedInView || done |
| 3.3 | simple | Common/MessageBox || done |
| 3.4 | simple | Common/PipWindow || done |
| 3.5 | simple | Common/FolderIcon colors || done |
| 3.6 | simple | git commit || done |

## Phase 4: Main work pages (reaches M4)
| Step | Size | Page | Status |
|---|---|---|---|
| 4.1 | complex | Graph/DependencyGraphView | done |
| 4.2 | standard | Search/SearchOdooView | done |
| 4.3 | standard | Status/StatusDialogView | done |
| 4.4 | simple | git commit (4.2–4.3; 4.1 already committed) | done |

## Phase 5: Settings and account pages (reaches M5)
| Step | Size | Page | Status |
|---|---|---|---|
| 5.1 | standard | Login/ProfileManagerView | done |
| 5.2 | simple | Settings/ConfigurationView | done |
| 5.3 | simple | Settings/OdooSettingsView | done |
| 5.4 | simple | Settings/HackSettingsView | done |
| 5.5 | simple | Settings/ApplicationSettingsView | done (app; Penpot frames in the backlog) |
| 5.6 | standard | Settings/OdooFileTypeManagerView | done (app; Penpot frames in the backlog) |
| 5.7 | standard | Settings/StatusSettingsView | done (app; Penpot frames in the backlog) |
| 5.8 | simple | Settings/AboutUpdatesView | done (app; Penpot frames in the backlog) |
| 5.9 | complex | Themes/ThemeEditorView | done (app; Penpot frames in the backlog) |
| 5.10 | simple | git commit | done (16b8d43, by you) |

## Phase 6: Final pass (reaches M6)
| Step | Size | Action | Status |
|---|---|---|---|
| 6.1 | standard | every page in Light, Dark and Navy blue, compared with Figma | done in the app; Penpot comparison owed |
| 6.2 | simple | scorecard against the plan | |
| 6.3 | simple | git commit | |

## Decisions
- 2026-12-01: Uno.Sdk goes from 6.6.42 to 6.7.30 (`global.json`; runtime 6.7.135). On 6.6 the default Vulkan renderer lost the NVIDIA GPU ("Failed vulkan call. Error: -4, QueueSubmit") on a page switch or resize and the app exited; on 6.7 the same steps and a longer stress run (15 page switches, 12 resizes, on the NVIDIA GPU) ran clean. Intel's Mesa Vulkan driver didn't crash on 6.6 either, so it was 6.6 with the NVIDIA driver. The Windows target hasn't been built on 6.7 yet.
- 2026-12-01: On Linux the app keeps Uno's render window the size of the window (`X11WindowSize.SyncRenderChild`, run 120 ms and 400 ms after each size change; `KeepRenderChildInSync` is attached to the main window and every `CreateWindow` window). Uno 6.7 draws into a child of the top-level X11 window and resizes it on ConfigureNotify, but about one resize in four the child kept the old size, so every frame was stretched into it (the UI looked squished, and the area the window gained showed what was behind it) until the next resize, with Vulkan and OpenGL, on NVIDIA and Intel. The Vulkan swapchain and the GL drawable follow the child, which is why rebuilding the swapchain didn't help. Worth reporting to Uno; drop the workaround once Uno fixes it.
- 2026-12-01: A page switch waits for the new window size to reach the app (Window.SizeChanged, at most 250 ms) before showing the page (`HomeView.Navigate`, `WindowHelper.SwitchMainWindowPage` now says whether the size changes). Shown at once, the page laid out at the old size and was stretched or left a strip unpainted when the size arrived 5–15 ms later.
- 2026-12-01: Saved window sizes are client sizes read from X11 (`X11WindowSize.ClientSize`, XGetGeometry). `AppWindow.Size` on X11 includes the window manager's frame, so every save added the frame and the window grew 26px per launch.
- 2026-12-01: The Search property rule goes to two rows (Property across, then Comparer | Value | Add Rule) whenever its section is under 600px wide, judged by the section's own width: it is about 450px both in the docked drawer and in the right half of a mid-size window.
- 2026-12-01: The Theme Editor's preview shows the controls the app uses now, from the shared styles (Material text styles; filled / tonal / outlined / text buttons; assist and filter chips; the pane toolbar; outlined fields, password box and dropdown; Material tabs; the shared banners), in place of the old Windows set (AccentButtonStyle, CommandBar, SelectorBar, InfoBars). The editor's restart notice is the shared warning banner.
- 2026-12-01: The About card's logo was the project template's placeholder (`Square150x150Logo.scale-200.png`, a grey crossed box). It is now a Material icon on a Primary Container tile; the app icon (`hackpdm-icon.ico`) wasn't used there because it carries the SolidWorks logo. A real HackPDM logo is an open question.
- 2026-12-01: The Penpot file now has the "fdata/objects-map" feature, so `get-file` sends each page shape as its own Transit string; `wyrmpdm-sync` decodes those when it reads the file (`PenpotFile.ReadObjects`). Before that fix `status` reported every component and frame as missing in Penpot although nothing was gone.
- 2026-12-01: Step 5.5 went ahead app-only because the Penpot MCP plugin wouldn't register with the connector (user choice); "Settings — Light/Dark" joins the design backlog. The view already carries `pp:Id` markers (settings.title, settings.subtitle, settings.tabs) for linking once the frames exist.
- 2026-12-01: The Linux desktop build renders in software by default (audit S1-01). Vulkan segfaulted after the first message box: in Uno 6.7 `VulkanContext.InvalidateCachedSurface` (run on every window resize) drops the cached SKSurface without disposing it, the render image behind it is freed, and the GC finalizer later disposes the surface against freed GPU memory. OpenGL still risks "GLXBadContext" on NVIDIA. `HACKPDM_X11_RENDERER=software|opengl|vulkan` picks one (`HACKPDM_X11_OPENGL=1` still means OpenGL). Smoke: write ops pass on software (max UI stall 196-206 ms, Vulkan 191-206 ms before it crashed); the dependency-graph step still fails ("NavyBlue + Fancy: graph box size") on every renderer.
- 2026-12-01: The Linux desktop build renders with Vulkan instead of OpenGL (GLX), which crashed at random with "GLXBadContext" on NVIDIA; Uno falls back to software rendering without Vulkan, and `HACKPDM_X11_OPENGL=1` brings OpenGL back (`Platforms/Desktop/Program.cs`). The theme defaults to following the system light/dark setting, and choosing a preset in the Theme Editor saves at once.
- 2026-12-01: The main window remembers its size per page. Defaults: Configuration 1000×900, Profile Manager 1000×600, File Manager and Dependency Graph maximized (`UiSettings.DefaultPresets`). Leaving a page or closing the app saves that page's size and maximized state; a page the user hasn't sized or maximized starts at its default (`WindowHelper.Preset`, `SwitchMainWindowPage`). The window keeps its position when switching pages. Drawer-driven growth isn't saved as a page size.
- 2026-12-01: Steps 5.2–5.4 were done together: OdooSettingsView and HackSettingsView only appear inside ConfigurationView, so one Penpot frame pair ("Configuration — Light/Dark") covers all three, with one manifest entry per view. Fields are outlined text fields with the label inside (Header); Save is a right-aligned filled button; Browse… is outlined.
- 2026-12-01: The Login page banner is the shared banner style instead of a WinUI InfoBar: info and success Secondary Container, warnings Tertiary Container, errors Error Container, chosen with its icon and text colors in ProfileManagerView.xaml.cs and repainted on theme changes. The Windows target can't be built on Linux (Uno UNOB0014); it is built on Windows before the milestone commit.
- 2026-12-01: The dependency graph draws its links into an image in the background (`LinkRaster`, shapes from `LinkPath`), and builds full boxes only near the view. When more than `NodeGraphView.MaxDetailedNodes` boxes are on screen (60 on desktop, 150 on Windows), it shows an overview: every box drawn as a plain rectangle into an image. One element per link froze the app at a few thousand links. One combined vector shape for all links took minutes per frame in Uno's Skia renderer. Each full box is about ten elements at about 0.3 ms each per frame. On a 20×100 fully connected test graph (2000 files, 190,000 links), select-all takes 2.5 s with a longest UI stall of 70 ms, and panning the overview takes about 45 ms per step. The Windows path (`XamlBindingHelper.ConvertValue` for the overview's selection shape) hasn't been built yet. The background grid (Modern and Fancy forms) is drawn into the same image: as one shape of about 900 long lines it stopped Uno drawing frames at all.
- 2026-11-25: Status log colors follow the banners: info Primary, warnings Tertiary (active pill Tertiary Container), errors Error (active pill Error Container); idle pills are outlined like chips. Set in StatusDialogView.xaml.cs from theme brushes, repainted on theme changes.
- 2026-11-25: Uno Material has no outlined dropdown and its ComboBox style ignores Header, so `HackControls.xaml` has its own `HackOutlinedComboBoxStyle` (56px outlined box, Header as the label inside, Primary border when focused or open), linked to the "Text field" (Kind=Select) component; every dropdown uses it from now on.
- 2026-11-25: Step 4.1 was committed early, together with sync tool phase 4, because the graph view carries both the restyle and the sync markers (user choice); milestone 4's own commit (4.4) covers 4.2–4.3.
- 2026-11-25: Design and code are kept in step by `tools/WyrmpdmSync` (Penpot API + access token, both ways): preset colors and shape values ↔ tokens, components ↔ `HackControls.xaml` styles, views ↔ frames through `pp:Id` markers. New pages should be linked the same way (see `design/README.md`).
- 2026-11-25: The dependency graph's colors come from the active Material scheme, Theme Editor changes included (`GraphThemes.FromScheme`): canvas Surface, boxes Surface Container with an Outline Variant border, links Outline, highlight / ports / clicked box Primary, chosen files' border Tertiary. The file-kind header colors and shadows stay fixed per preset because they carry meaning.
- 2026-11-25: Graph direction (Children / Parents / Both) is a set of filter chips that act like radio buttons (`DirectionChip_Click` re-checks the chosen one).
- 2026-11-25: On-screen checks use the `net10.0-desktop` build (`Src/HackPDM/bin/x64/Debug/net10.0-desktop/HackPDM.exe`); the WinUI exe started directly, outside Visual Studio, crashes at startup (XAML 0xc000027b) before any page loads. On Linux: `dotnet Src/HackPDM/bin/x64/Debug/net10.0-desktop/HackPDM.dll` (the `HackPDM` launcher needs `DOTNET_ROOT` because .NET is the snap install).
- 2026-11-25: Design work moves from Figma (Starter plan's MCP limit) to Penpot. The design file lives on Penpot cloud and is driven through a custom MCP connector; `docker-compose.yaml` runs a local Penpot 2.18 with its MCP server, which is kept but not used for the file. `.mcp.json` holds a personal access token, so it is git-ignored. Colors are Penpot tokens and library colors, values copied from `ThemePresets`.
- 2026-11-25: Penpot tokens are named per preset (`Light.Primary`, `Dark.Primary`, `NavyBlue.Primary`) in three always-active sets ("HackPDM colors/Light", "/Dark", "/Navy blue"), not one name switched by themes: a token set applies to the whole file, so light and dark frames could not sit side by side otherwise. A frame for another preset rebinds to that preset's tokens, as in Figma.
- 2026-11-25: Every component is one variant set with a `Theme` property (Light, Dark) plus its own properties; each set sits on a section board with the Light background behind the light row and the Dark background behind the dark row.
- 2026-11-25: Dialogs use the Default shape style's 8px overlay corners and Surface Container High (matching `Common/MessageBox`), not Material's 28px. Tree-row folders keep the synced amber (#C69749), unbound, per the folder-icon decision.
- 2026-11-25: Folder icons keep their origin colors (amber synced, blue server, tan local) because they carry meaning; only the badge outline follows the surface.
- 2026-11-25: The navigation rail sits on Background with a Secondary Container pill for the selected page; Uno Material's NavigationView reads `NavigationViewPaneBackground` / `NavigationViewBackground`, so those are in `MaterialRoles.AppBrushes` too.
- 2026-11-25: Continue app-only until the Figma limit resets or the plan is upgraded (user choice). Pages are restyled from the shared styles and the File Manager design; Figma frames follow later.
- 2026-11-25: Shared control colors that must follow the preset live (tabs, table headers, tree selection) are recolored by ThemeService from `MaterialRoles.AppBrushes`; styles in `HackControls.xaml` can't carry the shape style's corner radius or border thickness (set after the file loads), so pages set those on the element.
- 2026-11-25: Presets rebuilt on Material rather than dropped (user choice).
- 2026-11-25: Figma has light and dark frames for every page (user choice).
- 2026-11-25: Checks are done on screen with the user signing in (user choice).
- 2026-11-25: Commits go to `main`, one per milestone (user choice).
- 2026-11-25: Light and Dark use the Material 3 Design Kit's "Blue LT" / "Blue DT" schemes; Navy blue is a custom scheme from the preset's navy and amber colors (assumption).
- 2026-11-25: Saved Theme Editor overrides that use the old Windows-style color names are reset, not converted (assumption).
- 2026-11-25: The Figma account is on the free plan (one mode per variable collection), so "HackPDM colors" holds one variable group per preset ("Light/Primary", "Dark/Primary", "Navy blue/Primary") instead of modes. A frame for another preset rebinds to that preset's group.
- 2026-11-25: The color presets live in code (`ThemePresets` + `MaterialRoles`, values identical to the Figma variables); `Styles/ColorPaletteOverride.xaml` was removed. At startup `ThemeService` hands the scheme to Uno Material as its color override and sets the `HackSurfaceContainer*` colors; while running it recolors the role brushes and the Windows-style brushes derived from the scheme (`MaterialRoles.FluentBrushes`).
- 2026-11-25: Shape styles redefined around the Figma look: Default = 16px panel corners, 1px border (was 10px / 3px). Panels read `HackPanelCornerRadius`, `HackPanelBorderThickness`, `HackPanelStrokeBrush`.

## Open questions and assumptions
- Figma work is paused: the Starter plan's MCP tool-call limit was reached on 2026-11-25 while building the Components page (that call made no changes). Every page step below now means "restyle in the app"; its Figma frames (light + dark) are owed and listed under "Figma backlog".
- Preview summary fields from the File Manager Figma frame (File, Version, Checked out by, Path) need new view-model properties; not in scope unless asked.

## Design backlog (Penpot)
- Light + dark frames for every page restyled app-only: Shell (rail + Search / Status drawers), Not Logged In, Message box, PiP window, Settings → Theme ("Settings / Theme — Light/Dark"; markers theme.*), Settings → About & Updates ("Settings / About — Light/Dark"; markers about.*), Settings → Status ("Settings / Status — Light/Dark"; markers statusSettings.*), File Types & Filters ("File Types — Light/Dark"; markers fileTypes.title / .filterRow / .lists), Settings hub ("Settings — Light/Dark": header, Theme / Status / About & Updates tabs; then link `ApplicationSettingsView.xaml` under `frames`).

## Handoff notes
- After fixing 6.1's findings (uncommitted): Search's property rule checked on screen in the docked drawer (Property on its own row, "Comparer" fits). Window size steady at 1617×1006 across launches and page switches. Vulkan: no crash on Uno 6.7 (see Decisions). Resizing on page switches: pages no longer show squished or with an unpainted strip; 0 stalls in 104 Configuration ↔ Profile Manager switches on Vulkan and OpenGL (it was about 1 in 4 before), the grown area painted within 20 ms. Also seen, not changed: while a page builds (Configuration about 300 ms) the old page shows re-laid at the new size, and Settings shows an empty page for about 0.6 s before it fades in. Finding 2 (heavier text in dark presets) is untouched; Search's property rule wasn't checked at a mid-size window width. App tests: 431 pass, 1 fails (`PauseAndDownloadResumeTests`, known flaky); sync tool 91 pass. The Windows target hasn't been built on Uno 6.7. Your window sizes were restored from the backup after the test runs.
- After 6.1: every page captured in Light, Dark and Navy blue (desktop build, `HACKPDM_X11_OPENGL=1`, signed in with the saved profile): Not Logged In, Profile Manager, File Manager, Dependency Graph, Configuration, Search drawer, Status log, Settings (Theme, Status, About). Colors follow each preset everywhere; nothing kept a hard-coded color. Findings, not fixed:
  1. Search drawer → Property Filter Builder: the property, compare and value boxes are too narrow, so their text breaks mid-word ("Choo / se a / pro…"), in every preset.
  2. Body text renders noticeably heavier in Dark and Navy blue than the same text in Light (the earlier "Material text heavier" note; it looks dark-only).
  3. The Vulkan freeze on resize and the window growing 26px per launch (see 5.5 and 5.7).
  Not covered by the tour: File Types & Filters in Light and Navy blue (Dark checked in 5.6), the message box, the PiP window, the Status pills while active, and the Theme preview's lists and banners. The tour script lives in the session scratchpad, not the repo. Your theme setting is back to following the system (Palette empty).
- After 5.9: Theme Editor checked on screen in Dark (desktop build, `HACKPDM_X11_OPENGL=1`), not signed in: editor column (outlined dropdowns, padded color list with Primary group names, outlined hex field, filled Save) and the preview's Text, Buttons, Inputs and Navigation sections. The Trees/lists/tables and Status (banner) sections were below the visible area and weren't seen. The color picker's preview strip is clipped at the 300px column's right edge, as it was before. The NumberBox keeps its filled look (Uno Material has no outlined NumberBox). The Settings window's saved height went from 866 to 965 after a temporary resize for screenshots. App tests: 430 pass, the same 2 unrelated failures.
- After 5.8: About & Updates checked on screen in Dark (desktop build, `HACKPDM_X11_OPENGL=1`): section title, tinted identity card, outlined Updates and Diagnostics cards; Check for Updates is a full-size filled button (the old AccentButtonStyle had no Material height), Release Notes and the diagnostics buttons are outlined. Check for Updates wasn't clicked (it queries GitHub). Penpot: the connector was replaced mid-session; the new one answers but refuses with "No userToken found in session context. Multi-user mode requires authentication."
- After 5.7: Settings → Status checked on screen in Dark (desktop build, `HACKPDM_X11_OPENGL=1`), not signed in. Same card pattern as Configuration (outlined panes, pane title + caption, outlined text field, outlined Clear buttons, filled Save), section title TitleLarge, column left-aligned with the hub header (MaxWidth 820) instead of centered; checkbox notes indented under the checkbox label. Seen, not fixed: the main window comes back 26px wider and taller on every launch (1409×952 → 1435 → 1461 → 1487 → 1513×1232 over five launches today), likely the saved size including the window frame.
- After 5.6: File Types & Filters (File Manager → ⋯ → Manage File Types) checked on screen signed in, in Dark on the desktop build with `HACKPDM_X11_OPENGL=1`: both tabs, the filter narrowing the lists and counts, Close. Layout: HeadlineSmall title with the policy summary, an outlined Filter field (capped at 480, left) with an outlined Refresh, the two tables as icon tabs in an outlined pane, the count caption and a filled Close. App tests: 430 pass, 2 fail in code this step didn't touch (`LocalFileWatcherTests.Watcher_CreatesAMissingFolder…` on most runs, and the known `PauseAndDownloadResumeTests`); the test project only references HackPDM.Core.
- After 5.5: Settings hub (header, primary tabs with icons, Outline Variant divider) checked on screen in Dark on the desktop build, all three tabs switching; not signed in. Seen there, not fixed: on the default Vulkan renderer the app lost the GPU device ("Failed vulkan call. Error: -4, QueueSubmit") when the window resized to the Settings size and stopped repainting; with `HACKPDM_X11_OPENGL=1` it ran fine. The About tab's "Check for Updates" button is squashed and the Status tab's content is centered in a narrow column (5.8, 5.7). Sync tool tests 91 pass.
- After M4: Penpot pages "Status" ("Status — Light/Dark", "Status bar — Light/Dark") and "Search" join Graph and File Manager; all four views are linked and `status` shows everything in sync (90 colors, 16 shape values, 31 component setters, 29 view properties). Status checked on screen (docked full log, minimal strip idle); an active warning/error pill and the hover card were not seen on screen. App tests 431 pass, sync tool tests 60 pass.
- After 4.2: Penpot page "Search" has "Search — Light/Dark" (full view) and "Search bar — Light/Dark" (minimal bar); the view is linked to both (8 elements, 9 properties, in sync). Checked on screen in Dark on the desktop build: full view, docked panel, minimal bar, and an open dropdown list. The Assist chip's Penpot height is now 32 (re-laid out through the plugin).
- After the sync tool (phases 1–5): `status` shows 106 tokens, 27 component setters and both linked views in sync, except `AssistChipButtonStyle.Height` (Penpot 34, code 32) until the Assist chip is re-laid out in the Penpot editor. The "Graph around it" labels' glyph layout was cleared by a test push and is redrawn by Penpot on the next edit. 60 tool tests pass.
- After 4.1: Penpot page "Dependency Graph" holds "— Light" and "— Dark"; File Manager frames' rail now lists the app's six pages. App: `DependencyGraphView.xaml` on the shared styles, `GraphTheme.cs` derives graph colors from the scheme (2 new tests), `ThemeService.GraphTheme` passes the applied scheme. Both targets build; 430 tests pass, 55 skipped; `PauseAndDownloadResumeTests` still fails intermittently on main too (fix on branch `claude/cool-newton-5c3635`). Checked on screen in Dark (desktop build). Seen there, not fixed: on the desktop build the Material text styles (BodyMedium, BodySmall) render noticeably heavier than the default font, app-wide.
- After M2: Penpot page "File Manager" holds "File Manager — Light" and "— Dark" (1440×900, the Balanced layout: rail, toolbar, Folders pane, Entries list with the app's 8 columns, Details inspector, Preview), built from Components-page instances and preset tokens; sample data is made up. Frames on other Penpot pages should be built the same way: instances from the Components page, preset-prefixed tokens. Keep the Penpot tab in the foreground while the plugin works; the browser suspends background tabs.
- After 2.1 (Penpot): the connected file "HackPDM -- Uno Materials Design" is on Penpot cloud (the exporter reports design.penpot.app), not the local Docker instance; the MCP connector that works is the custom one, not the `.mcp.json` entry. Pages: Colors (swatch boards for Light, Dark, Navy blue) and Components (16 variant sets, 74 variants: Button, Icon button, Chip, Tab, Text field/Select, Checkbox, Switch, Pane card, Toolbar, Banner, Dialog, Log row, Navigation item, Settings row, File table row, Tree row). Library: 90 colors under "HackPDM colors/<preset>", 10 Roboto text styles under "HackPDM type" (Material type scale), 90 tokens. Icons are Material icon paths drawn in 24px boards. Not reviewed by you yet.
- After M3: shell, Not Logged In, message box, PiP and folder badges restyled; checked signed in (rail, both drawers, File Manager with live data). Drawer contents (Search, Status Log) are M4. A pre-existing flaky test (`PauseAndDownloadResumeTests`) is fixed on branch `claude/cool-newton-5c3635` (commit b712b0e), not merged here.
- After 2.2–2.3: `Styles/HackControls.xaml` holds HackPaneTintedStyle, HackPaneOutlinedStyle, HackToolbarStyle, HackPaneTitleStyle, HackCaptionStyle, HackBanner{Info,Warning,Error}Style, PaneIconButtonStyle, PaneIconToggleButtonStyle, AssistChipButtonStyle, GroupedBarTextButtonStyle, GroupedSortHeaderButtonStyle, and the TabView / TableView header / TreeView selection brushes. Secondary tab strips alias `HackSecondaryTabForegroundSelectedBrush`. Tests pass, both targets build; not yet checked on screen.
- After M1: Figma has a Colors page (frames 14:612 Light, 14:742 Dark, 14:872 Navy blue) and the "HackPDM colors" collection. App: presets are Material schemes; Theme Editor lists the 30 roles in 7 groups; Dark → Navy blue switches live (checked on screen, not saved). Unit tests 427 passed / 55 skipped; both targets and the smoke-test build compile. The File Manager Figma frames still bind to the Material 3 kit's variables, not "HackPDM colors" — rebind them in 2.3.
- Before M1: File Manager restyle (Figma frame "File Manager — Light" 7:3455 and "— Dark" 13:266), `Styles/ColorPaletteOverride.xaml` (Blue LT/DT), `HackSurfaceContainer*` brushes in `App.xaml`, Material + Toolkit Uno features. Built on both targets and checked on screen; uncommitted.
