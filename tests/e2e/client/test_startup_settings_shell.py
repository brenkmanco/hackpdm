"""E2E tests for Features F5 (Async Startup, Settings I/O & Shutdown) and F6 (Shell, Nav, Dialogs & Windows)."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import json
import time

from tests.e2e.client._helpers import (
    ClientE2ETestCase,
    SharedClientTestCase,
    assert_clean_shutdown,
    assert_command_error,
    attempt_login,
    find_x11_window,
    get_x11_window_props,
    login_bridge,
    nav_wait_vm,
    parse_vector4,
    read_log_tail,
    read_settings_json,
    spawn_client,
    temporary_hp_settings,
    unique_name,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestStartupSettingsF5(ClientE2ETestCase):
    """Tier 1 & Tier 2 tests for F5 Client Async Startup, Settings I/O & Shutdown."""

    def _seeded_isolated_home(self, prefix: str, filename: str, content: str):
        isolated = self.ctx.config.artifacts_dir / unique_name(prefix)
        cfg_dir = isolated / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)
        (cfg_dir / filename).write_text(content, encoding="utf-8")
        return isolated

    @tier(1)
    @feature("F5")
    def test_startup_non_blocking_and_discovery_ready(self) -> None:
        with spawn_client(self.ctx) as (_, bridge):
            t0 = time.perf_counter()
            pong = bridge.ping(timeout=5.0)
            ping_ms = (time.perf_counter() - t0) * 1000.0
            self.assertIs(pong.get("pong"), True)
            self.assertLess(ping_ms, 250.0, f"Initial ping too slow: {ping_ms:.1f} ms")

            t1 = time.perf_counter()
            nav = bridge.call("nav.current", timeout=5.0)
            nav_ms = (time.perf_counter() - t1) * 1000.0
            self.assertTrue(nav.get("windows"))
            self.assertLess(nav_ms, 250.0, f"Initial nav.current too slow: {nav_ms:.1f} ms")

    @tier(1)
    @feature("F5")
    def test_settings_get_set_persists_to_settings_json(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            key = unique_name("e2e_setting")
            payload = {"enabled": True, "count": 42, "label": "smoke"}
            self.assertIs(bridge.call("settings.set", {"key": key, "value": payload}).get("written"), True)

            got = bridge.call("settings.get", {"key": key})
            self.assertIs(got.get("exists"), True)
            self.assertEqual(got.get("value"), payload)

            settings_file = proc.config_dir / "settings.json"
            self.assertTrue(settings_file.is_file(), f"Missing settings.json at {settings_file}")
            self.assertEqual(read_settings_json(proc).get(key), payload)

    @tier(1)
    @feature("F5")
    def test_ui_config_persists_across_restart(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f5_persist_home")
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            nav_wait_vm(bridge, "Settings", "ThemeEditorViewModel")
            bridge.vm_set("ThemeEditorViewModel", "ShowTreeBranchLines", False)
            bridge.vm_invoke("ThemeEditorViewModel", "Save", wait=True)
            raw = read_settings_json(proc)
            self.assertIn("UiConfig", raw)
            self.assertIs(raw["UiConfig"]["Theme"]["ShowTreeBranchLines"], False)

        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge2):
            nav_wait_vm(bridge2, "Settings", "ThemeEditorViewModel")
            self.assertIs(bridge2.vm_get("ThemeEditorViewModel", "ShowTreeBranchLines"), False)

    @tier(1)
    @feature("F5")
    def test_concurrent_settings_saves_thread_safe(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            def _write_key(idx: int) -> dict:
                return bridge.call(
                    "settings.set", {"key": f"e2e_conc_{idx}", "value": {"idx": idx, "ok": True}}, timeout=15.0
                )

            with ThreadPoolExecutor(max_workers=4) as pool:
                results = list(pool.map(_write_key, range(20)))
            self.assertTrue(all(r.get("written") is True for r in results))

            parsed = read_settings_json(proc)
            for i in range(20):
                self.assertEqual(parsed.get(f"e2e_conc_{i}"), {"idx": i, "ok": True})

            joined = read_log_tail(bridge, lines=200)
            self.assertNotIn("IOException", joined)
            self.assertNotIn("JsonException", joined)

    @tier(1)
    @feature("F5")
    def test_clean_window_closed_shutdown_and_discovery_cleanup(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            bridge.call("nav.go", {"page": "Settings", "timeout_ms": 25000}, timeout=30.0)
            assert_clean_shutdown(self, proc.stop(timeout=10.0, prefer_wm_close=True))

    @tier(2)
    @feature("F5")
    def test_corrupt_settings_json_recovers_on_startup(self) -> None:
        isolated = self._seeded_isolated_home("f5_corrupt_home", "settings.json", "{broken json!!!")
        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge):
            self.assertIs(bridge.ping().get("pong"), True)
            self.assertTrue(bridge.call("nav.current").get("windows"))

    @tier(2)
    @feature("F5")
    def test_legacy_appconfig_migration_on_first_run(self) -> None:
        legacy_json = json.dumps({"Theme": {"Palette": "NavyBlue", "Form": "Fancy", "ShowTreeBranchLines": False}})
        isolated = self._seeded_isolated_home("f5_legacy_home", "AppConfig.json", legacy_json)
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            nav_wait_vm(bridge, "Settings", "ThemeEditorViewModel")
            self.assertIs(bridge.vm_get("ThemeEditorViewModel", "ShowTreeBranchLines"), False)
            self.assertTrue((proc.config_dir / "settings.json").is_file())
            self.assertIn("UiConfig", read_settings_json(proc))

    @tier(2)
    @feature("F5")
    def test_shutdown_with_populated_temp_path_does_not_hang(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            custom_tmp = proc.isolated_home / "custom_temp"
            custom_tmp.mkdir(parents=True, exist_ok=True)
            (custom_tmp / "leftover.bin").write_bytes(b"temporary-data" * 100)
            bridge.call("settings.set", {"key": "TemporaryPath", "value": str(custom_tmp)})
            assert_clean_shutdown(self, proc.stop(timeout=10.0, prefer_wm_close=True), max_ms=None)

    @tier(2)
    @feature("F5")
    def test_settings_get_missing_key_returns_exists_false(self) -> None:
        with spawn_client(self.ctx) as (_, bridge):
            got = bridge.call("settings.get", {"key": "nonexistent_e2e_key_xyz"})
            self.assertEqual(got.get("key"), "nonexistent_e2e_key_xyz")
            self.assertIs(got.get("exists"), False)

    @tier(2)
    @feature("F5")
    def test_rapid_close_after_launch_cleans_discovery(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            self.assertTrue(bridge.call("nav.current").get("windows"))
            assert_clean_shutdown(self, proc.stop(timeout=10.0, prefer_wm_close=True))


class TestShellNavigationDialogsF6(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F6 Client Shell, Navigation, Dialogs & Windows."""

    LOGIN_ROLE = "engineer"
    RESET_PANELS = True

    @tier(1)
    @feature("F6")
    def test_nav_go_and_nav_back_roundtrip(self) -> None:
        self.bridge.call("nav.go", {"page": "ProfileManager"})
        nav_cfg = self.bridge.call("nav.go", {"page": "Configuration"})
        self.assertIs(nav_cfg.get("shown"), True)
        self.assertEqual(nav_cfg["state"]["page"], "ConfigurationView")

        nav_set = self.bridge.call("nav.go", {"page": "Settings"})
        self.assertIs(nav_set.get("shown"), True)
        self.assertEqual(nav_set["state"]["page"], "ApplicationSettingsView")
        self.assertIs(nav_set["state"]["canGoBack"], True)

        self.assertEqual(self.bridge.call("nav.back")["page"], "ConfigurationView")
        self.assertEqual(self.bridge.call("nav.back")["page"], "ProfileManagerView")

    @tier(1)
    @feature("F6")
    def test_panels_status_and_search_dock_detach_minimal_close(self) -> None:
        for panel, drawer_key, action, expected_drawer, expected_min_wins, exact_wins in (
            ("panels.status", "statusDrawerOpen", "show", True, None, None),
            ("panels.status", "statusDrawerOpen", "detach", False, 2, None),
            ("panels.status", "statusDrawerOpen", "minimal", None, 2, None),
            ("panels.status", "statusDrawerOpen", "full", None, 2, None),
            ("panels.status", "statusDrawerOpen", "dock", True, None, 1),
            ("panels.status", "statusDrawerOpen", "close", False, None, None),
            ("panels.search", "searchDrawerOpen", "show", True, None, None),
            ("panels.search", "searchDrawerOpen", "detach", None, 2, None),
            ("panels.search", "searchDrawerOpen", "dock", True, None, None),
            ("panels.search", "searchDrawerOpen", "close", False, None, None),
        ):
            res = self.bridge.call(panel, {"action": action})
            if expected_drawer is not None:
                self.assertIs(res[drawer_key], expected_drawer)
            if expected_min_wins is not None:
                self.assertGreaterEqual(len(res["windows"]), expected_min_wins)
            if exact_wins is not None:
                self.assertEqual(len(res["windows"]), exact_wins)

    @tier(1)
    @feature("F6")
    def test_search_and_status_toggle_drawers(self) -> None:
        self.bridge.call("nav.go", {"page": "HackFileManager"})
        for expected in (True, False):
            self.assertIs(self.bridge.call("panels.search", {"action": "toggle"})["searchDrawerOpen"], expected)

        # Exercise the HackFileManager Search button (Ctrl+F equivalent toggle) via UI automation
        search_btns = self.bridge.call("ui.find", {"type": "Button", "text": "Search"})
        ctrl_f_btn = next(
            (b for b in search_btns if "ctrl+f" in (b.get("label") or "").lower() or b.get("label") == "Search"),
            search_btns[0],
        )
        for expected, desc in (
            (True, "Search drawer opened via Ctrl+F Search button"),
            (False, "Search drawer closed via Ctrl+F Search button"),
        ):
            self.bridge.call("ui.act", {"id": ctrl_f_btn["id"], "action": "invoke"})
            wait_until(
                lambda e=expected: self.bridge.call("nav.current").get("searchDrawerOpen") is e,
                timeout=5.0,
                desc=desc,
            )

        for expected in (True, False):
            self.assertIs(self.bridge.call("panels.status", {"action": "toggle"})["statusDrawerOpen"], expected)

    @tier(1)
    @feature("F6")
    def test_dialogs_list_and_respond_confirm_yes_no_cancel(self) -> None:
        nav_wait_vm(self.bridge, "Configuration", "OdooSettingsViewModel")
        orig_addr = self.bridge.call("config.get")["odoo"].get("OdooAddress")

        for prop, val in (
            ("OdooAddress", "unencrypted.e2e.invalid"),
            ("OdooPort", "8080"),
            ("OdooUseHttps", False),
        ):
            self.bridge.vm_set("OdooSettingsViewModel", prop, val)
        self.bridge.vm_invoke("OdooSettingsViewModel", "Submit", wait=False, dialogs="show")

        dlgs = wait_until(
            lambda: self.bridge.call("dialogs.list") or None, timeout=10.0, desc="Unencrypted HTTP dialog"
        )
        self.assertEqual(dlgs[0]["buttons"], "YesNoCancel")
        self.assertTrue({"No", "Cancel"}.issubset(dlgs[0]["results"]))

        ans = self.bridge.call("dialogs.respond", {"id": dlgs[0]["id"], "result": "No"})
        self.assertEqual(ans["result"], "No")
        wait_until(lambda: len(self.bridge.call("dialogs.list")) == 0, timeout=5.0, desc="Dialog closed")
        self.assertEqual(self.bridge.call("config.get")["odoo"].get("OdooAddress"), orig_addr)

    @tier(1)
    @feature("F6")
    def test_window_presets_and_saved_size_persisted(self) -> None:
        self.bridge.call("nav.go", {"page": "ProfileManager"})
        self.assertTrue(self.bridge.call("nav.current")["windows"])
        self.bridge.call("nav.go", {"page": "HackFileManager"})
        nav_fm = self.bridge.call("nav.current")
        self.assertEqual(nav_fm["page"], "HackFileManagerView")
        main_win = next(w for w in nav_fm["windows"] if w.get("isMain"))
        self.assertGreater(main_win["size"]["width"], 500)
        self.assertGreater(main_win["size"]["height"], 400)

        # Launch PipWindow via Picture-in-Picture preview button and verify X11 flags & preset
        pip_btns = self.bridge.call("ui.find", {"type": "Button", "text": "Picture-in-Picture"})
        self.assertTrue(pip_btns, "Missing Picture-in-Picture button in HackFileManagerView")
        self.bridge.call("ui.act", {"id": pip_btns[0]["id"], "action": "invoke"})
        try:
            pip_xid = wait_until(
                lambda: find_x11_window(self.client_proc, "Preview"), timeout=8.0, desc="PipWindow mapped"
            )
            props = get_x11_window_props(self.client_proc, pip_xid, "_NET_WM_STATE", "_NET_WM_ALLOWED_ACTIONS")
            self.assertNotIn("_NET_WM_ACTION_MAXIMIZE_HORZ", props, f"PipWindow should not be maximizable: {props!r}")
            self.assertNotIn("_NET_WM_ACTION_MINIMIZE", props, f"PipWindow should not be minimizable: {props!r}")
            self.assertIn("_NET_WM_ACTION_CLOSE", props, f"Unexpected PipWindow X11 properties: {props!r}")
        finally:
            self.bridge.call("ui.act", {"id": pip_btns[0]["id"], "action": "invoke"})
            wait_until(
                lambda: find_x11_window(self.client_proc, "Preview") is None, timeout=6.0, desc="PipWindow closed"
            )

        # Force a save and verify PresetWindowConfig ("Windows") keys in settings.json
        nav_wait_vm(self.bridge, "Settings", "ThemeEditorViewModel")
        for val in (False, True):
            self.bridge.vm_set("ThemeEditorViewModel", "ShowTreeBranchLines", val)
            self.bridge.vm_invoke("ThemeEditorViewModel", "Save", wait=True)

        ui_cfg = read_settings_json(self.client_proc).get("UiConfig") or {}
        win_presets = (ui_cfg.get("WindowSettings") or {}).get("Windows") or {}
        for expected_key in ("ProfileManager", "HackFileManager", "PipWindow"):
            self.assertIn(expected_key, win_presets, f"Missing preset {expected_key} in settings.json")
        pip_bounds = parse_vector4(win_presets["PipWindow"].get("PositionAndSize"))
        self.assertIsNotNone(pip_bounds)
        self.assertGreaterEqual(pip_bounds[2], 260)
        self.assertGreaterEqual(pip_bounds[3], 200)

    @tier(2)
    @feature("F6")
    def test_logged_out_nav_redirects_to_not_logged_in_view(self) -> None:
        self.bridge.call("session.logout")
        try:
            for page in ("HackFileManager", "DependencyGraph"):
                self.assertEqual(self.bridge.call("nav.go", {"page": page})["state"]["page"], "NotLoggedInView")
        finally:
            login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F6")
    def test_version_mismatch_blocks_protected_pages_and_search(self) -> None:
        with temporary_hp_settings(self.ctx.admin, {"client_version": ("char", "char_value", ">=99.0.0")}):
            res = attempt_login(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)
            self.assertIs(res.get("loggedIn"), False)
            self.assertTrue(res.get("versionMismatch"), f"Expected versionMismatch message: {res!r}")
            fm = self.bridge.call("nav.go", {"page": "HackFileManager"})
            self.assertEqual(fm["state"]["page"], "NotLoggedInView")

            sr = self.bridge.call("panels.search", {"action": "show"})
            self.assertIs(sr["searchDrawerOpen"], False)
            self.assertEqual(len(sr["windows"]), 1)
        login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F6")
    def test_ui_close_window_refuses_main_window_and_closes_detached(self) -> None:
        main_id = next(w["windowId"] for w in self.bridge.call("nav.current")["windows"] if w.get("isMain"))
        assert_command_error(
            self, lambda: self.bridge.call("ui.close_window", {"window_id": main_id}), "invalid_arguments"
        )

        det = self.bridge.call("panels.status", {"action": "detach"})
        secondary_ids = [w["windowId"] for w in det["windows"] if not w.get("isMain")]
        self.assertEqual(len(secondary_ids), 1)
        self.assertIs(self.bridge.call("ui.close_window", {"window_id": secondary_ids[0]}).get("closed"), True)
        wait_until(
            lambda: len(self.bridge.call("nav.current")["windows"]) == 1,
            timeout=5.0,
            desc="Detached window closed",
        )

    @tier(2)
    @feature("F6")
    def test_dialogs_respond_invalid_button_or_no_open_dialog_fails(self) -> None:
        self.close_open_dialogs_best_effort()
        assert_command_error(self, lambda: self.bridge.call("dialogs.respond", {"result": "OK"}), "not_found")

        nav_wait_vm(self.bridge, "Configuration", "OdooSettingsViewModel")
        self.bridge.vm_set("OdooSettingsViewModel", "OdooAddress", "")
        self.bridge.vm_invoke("OdooSettingsViewModel", "Submit", wait=False, dialogs="show")
        dlgs = wait_until(lambda: self.bridge.call("dialogs.list") or None, timeout=10.0, desc="OK-only dialog")
        self.assertEqual(dlgs[0]["buttons"], "OK")
        assert_command_error(
            self,
            lambda: self.bridge.call("dialogs.respond", {"id": dlgs[0]["id"], "result": "No"}),
            "invalid_arguments",
        )
        self.bridge.call("dialogs.respond", {"id": dlgs[0]["id"], "result": "OK"})

    @tier(2)
    @feature("F6")
    def test_nav_go_invalid_page_rejected(self) -> None:
        assert_command_error(self, lambda: self.bridge.call("nav.go", {"page": "NonExistentPage"}), "invalid_arguments")
