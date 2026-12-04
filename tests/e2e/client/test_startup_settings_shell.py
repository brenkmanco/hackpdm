"""E2E tests for Features F5 (Async Startup, Settings I/O & Shutdown) and F6 (Shell, Nav, Dialogs & Windows)."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import time
import unittest

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    assert_command_error,
    find_x11_window,
    get_e2e_context,
    get_x11_window_props,
    login_bridge,
    parse_vector4,
    spawn_client,
    temporary_hp_settings,
    unique_name,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestStartupSettingsF5(unittest.TestCase):
    """Tier 1 & Tier 2 tests for F5 Client Async Startup, Settings I/O & Shutdown."""

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()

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
            written = bridge.call("settings.set", {"key": key, "value": payload})
            self.assertIs(written.get("written"), True)

            got = bridge.call("settings.get", {"key": key})
            self.assertIs(got.get("exists"), True)
            self.assertEqual(got.get("value"), payload)

            settings_file = proc.config_dir / "settings.json"
            self.assertTrue(settings_file.is_file(), f"Missing settings.json at {settings_file}")
            raw = json.loads(settings_file.read_text(encoding="utf-8"))
            self.assertEqual(raw.get(key), payload)

    @tier(1)
    @feature("F5")
    def test_ui_config_persists_across_restart(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f5_persist_home")
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            bridge.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(
                    v.get("key") == "ThemeEditorViewModel" for v in bridge.call("vm.list")
                ),
                timeout=10.0,
                desc="ThemeEditorViewModel loaded",
            )
            bridge.call(
                "vm.set",
                {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines", "value": False},
            )
            bridge.call(
                "vm.invoke",
                {"vm": "ThemeEditorViewModel", "command": "Save", "wait": True},
            )
            settings_file = proc.config_dir / "settings.json"
            raw = json.loads(settings_file.read_text(encoding="utf-8"))
            self.assertIn("UiConfig", raw)
            self.assertIs(raw["UiConfig"]["Theme"]["ShowTreeBranchLines"], False)

        # Restart in the exact same isolated_home and verify setting reloaded
        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge2):
            bridge2.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(
                    v.get("key") == "ThemeEditorViewModel" for v in bridge2.call("vm.list")
                ),
                timeout=10.0,
                desc="ThemeEditorViewModel loaded after restart",
            )
            val = bridge2.call(
                "vm.get",
                {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines"},
            )
            self.assertIs(val, False)

    @tier(1)
    @feature("F5")
    def test_concurrent_settings_saves_thread_safe(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            def _write_key(idx: int) -> dict:
                return bridge.call(
                    "settings.set",
                    {"key": f"e2e_conc_{idx}", "value": {"idx": idx, "ok": True}},
                    timeout=15.0,
                )

            with ThreadPoolExecutor(max_workers=4) as pool:
                results = list(pool.map(_write_key, range(20)))
            self.assertTrue(all(r.get("written") is True for r in results))

            settings_file = proc.config_dir / "settings.json"
            parsed = json.loads(settings_file.read_text(encoding="utf-8"))
            for i in range(20):
                self.assertEqual(parsed.get(f"e2e_conc_{i}"), {"idx": i, "ok": True})

            tail = bridge.call("logs.tail", {"lines": 200})
            joined = "\n".join(tail.get("lines") or [])
            self.assertNotIn("IOException", joined)
            self.assertNotIn("JsonException", joined)

    @tier(1)
    @feature("F5")
    def test_clean_window_closed_shutdown_and_discovery_cleanup(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            bridge.call("nav.go", {"page": "Settings", "timeout_ms": 25000}, timeout=30.0)
            metrics = proc.stop(timeout=10.0, prefer_wm_close=True)
            self.assertFalse(metrics.timed_out, f"Shutdown timed out: {metrics}")
            self.assertTrue(metrics.clean_exit, f"Unclean shutdown: {metrics}")
            self.assertLess(metrics.elapsed_ms, 10000.0)
            self.assertTrue(
                metrics.discovery_cleaned,
                f"Discovery file not cleaned on Window_Closed: {metrics}",
            )

    @tier(2)
    @feature("F5")
    def test_corrupt_settings_json_recovers_on_startup(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f5_corrupt_home")
        cfg_dir = isolated / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)
        (cfg_dir / "settings.json").write_text("{broken json!!!", encoding="utf-8")

        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge):
            self.assertIs(bridge.ping().get("pong"), True)
            nav = bridge.call("nav.current")
            self.assertTrue(nav.get("windows"))

    @tier(2)
    @feature("F5")
    def test_legacy_appconfig_migration_on_first_run(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f5_legacy_home")
        cfg_dir = isolated / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)
        (cfg_dir / "AppConfig.json").write_text(
            json.dumps(
                {
                    "Theme": {
                        "Palette": "NavyBlue",
                        "Form": "Fancy",
                        "ShowTreeBranchLines": False,
                    }
                }
            ),
            encoding="utf-8",
        )

        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            bridge.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(
                    v.get("key") == "ThemeEditorViewModel" for v in bridge.call("vm.list")
                ),
                timeout=10.0,
                desc="ThemeEditorViewModel after legacy migration",
            )
            branch_lines = bridge.call(
                "vm.get",
                {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines"},
            )
            self.assertIs(branch_lines, False)
            settings_file = proc.config_dir / "settings.json"
            self.assertTrue(settings_file.is_file())
            raw = json.loads(settings_file.read_text(encoding="utf-8"))
            self.assertIn("UiConfig", raw)

    @tier(2)
    @feature("F5")
    def test_shutdown_with_populated_temp_path_does_not_hang(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            custom_tmp = proc.isolated_home / "custom_temp"
            custom_tmp.mkdir(parents=True, exist_ok=True)
            (custom_tmp / "leftover.bin").write_bytes(b"temporary-data" * 100)
            bridge.call("settings.set", {"key": "TemporaryPath", "value": str(custom_tmp)})
            metrics = proc.stop(timeout=10.0, prefer_wm_close=True)
            self.assertFalse(metrics.timed_out)
            self.assertTrue(metrics.clean_exit)
            self.assertTrue(metrics.discovery_cleaned)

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
            nav = bridge.call("nav.current")
            self.assertTrue(nav.get("windows"))
            metrics = proc.stop(timeout=10.0, prefer_wm_close=True)
            self.assertFalse(metrics.timed_out)
            self.assertTrue(metrics.clean_exit)
            self.assertLess(metrics.elapsed_ms, 10000.0)
            self.assertTrue(metrics.discovery_cleaned)


class TestShellNavigationDialogsF6(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F6 Client Shell, Navigation, Dialogs & Windows."""

    LOGIN_ROLE = "engineer"

    def setUp(self) -> None:
        super().setUp()
        self.ensure_logged_in("engineer")
        self.close_open_dialogs_best_effort()
        self.bridge.call("panels.status", {"action": "close"}, raise_on_failure=False)
        self.bridge.call("panels.search", {"action": "close"}, raise_on_failure=False)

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

        back1 = self.bridge.call("nav.back")
        self.assertEqual(back1["page"], "ConfigurationView")

        back2 = self.bridge.call("nav.back")
        self.assertEqual(back2["page"], "ProfileManagerView")

    @tier(1)
    @feature("F6")
    def test_panels_status_and_search_dock_detach_minimal_close(self) -> None:
        st_show = self.bridge.call("panels.status", {"action": "show"})
        self.assertIs(st_show["statusDrawerOpen"], True)

        st_det = self.bridge.call("panels.status", {"action": "detach"})
        self.assertIs(st_det["statusDrawerOpen"], False)
        self.assertGreaterEqual(len(st_det["windows"]), 2)

        st_min = self.bridge.call("panels.status", {"action": "minimal"})
        self.assertGreaterEqual(len(st_min["windows"]), 2)

        st_full = self.bridge.call("panels.status", {"action": "full"})
        self.assertGreaterEqual(len(st_full["windows"]), 2)

        st_dock = self.bridge.call("panels.status", {"action": "dock"})
        self.assertIs(st_dock["statusDrawerOpen"], True)
        self.assertEqual(len(st_dock["windows"]), 1)

        st_close = self.bridge.call("panels.status", {"action": "close"})
        self.assertIs(st_close["statusDrawerOpen"], False)

        sr_show = self.bridge.call("panels.search", {"action": "show"})
        self.assertIs(sr_show["searchDrawerOpen"], True)
        sr_det = self.bridge.call("panels.search", {"action": "detach"})
        self.assertGreaterEqual(len(sr_det["windows"]), 2)
        sr_dock = self.bridge.call("panels.search", {"action": "dock"})
        self.assertIs(sr_dock["searchDrawerOpen"], True)
        sr_close = self.bridge.call("panels.search", {"action": "close"})
        self.assertIs(sr_close["searchDrawerOpen"], False)

    @tier(1)
    @feature("F6")
    def test_search_and_status_toggle_drawers(self) -> None:
        self.bridge.call("nav.go", {"page": "HackFileManager"})

        t1 = self.bridge.call("panels.search", {"action": "toggle"})
        self.assertIs(t1["searchDrawerOpen"], True)
        t2 = self.bridge.call("panels.search", {"action": "toggle"})
        self.assertIs(t2["searchDrawerOpen"], False)

        # Exercise the HackFileManager Search button (Ctrl+F equivalent toggle) via UI automation
        search_btns = self.bridge.call("ui.find", {"type": "Button", "text": "Search"})
        ctrl_f_btn = next(
            (b for b in search_btns if "ctrl+f" in (b.get("label") or "").lower() or b.get("label") == "Search"),
            search_btns[0],
        )
        self.bridge.call("ui.act", {"id": ctrl_f_btn["id"], "action": "invoke"})
        wait_until(
            lambda: self.bridge.call("nav.current").get("searchDrawerOpen") is True,
            timeout=5.0,
            desc="Search drawer opened via Ctrl+F Search button",
        )
        self.bridge.call("ui.act", {"id": ctrl_f_btn["id"], "action": "invoke"})
        wait_until(
            lambda: self.bridge.call("nav.current").get("searchDrawerOpen") is False,
            timeout=5.0,
            desc="Search drawer closed via Ctrl+F Search button",
        )

        s1 = self.bridge.call("panels.status", {"action": "toggle"})
        self.assertIs(s1["statusDrawerOpen"], True)
        s2 = self.bridge.call("panels.status", {"action": "toggle"})
        self.assertIs(s2["statusDrawerOpen"], False)

    @tier(1)
    @feature("F6")
    def test_dialogs_list_and_respond_confirm_yes_no_cancel(self) -> None:
        self.bridge.call("nav.go", {"page": "Configuration"})
        wait_until(
            lambda: any(
                v.get("key") == "OdooSettingsViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="OdooSettingsViewModel active",
        )
        before_cfg = self.bridge.call("config.get")["odoo"]
        orig_addr = before_cfg.get("OdooAddress")

        self.bridge.call(
            "vm.set",
            {"vm": "OdooSettingsViewModel", "property": "OdooAddress", "value": "unencrypted.e2e.invalid"},
        )
        self.bridge.call(
            "vm.set",
            {"vm": "OdooSettingsViewModel", "property": "OdooPort", "value": "8080"},
        )
        self.bridge.call(
            "vm.set",
            {"vm": "OdooSettingsViewModel", "property": "OdooUseHttps", "value": False},
        )
        self.bridge.call(
            "vm.invoke",
            {
                "vm": "OdooSettingsViewModel",
                "command": "Submit",
                "wait": False,
                "dialogs": "show",
            },
        )
        dlgs = wait_until(
            lambda: self.bridge.call("dialogs.list") or None,
            timeout=10.0,
            desc="Unencrypted HTTP confirmation dialog",
        )
        self.assertEqual(dlgs[0]["buttons"], "YesNoCancel")
        self.assertIn("No", dlgs[0]["results"])
        self.assertIn("Cancel", dlgs[0]["results"])

        ans = self.bridge.call(
            "dialogs.respond",
            {"id": dlgs[0]["id"], "result": "No"},
        )
        self.assertEqual(ans["result"], "No")
        wait_until(
            lambda: len(self.bridge.call("dialogs.list")) == 0,
            timeout=5.0,
            desc="Dialog closed after No response",
        )
        after_cfg = self.bridge.call("config.get")["odoo"]
        self.assertEqual(after_cfg.get("OdooAddress"), orig_addr)

    @tier(1)
    @feature("F6")
    def test_window_presets_and_saved_size_persisted(self) -> None:
        self.bridge.call("nav.go", {"page": "ProfileManager"})
        nav_pm = self.bridge.call("nav.current")
        self.assertTrue(nav_pm["windows"])
        self.bridge.call("nav.go", {"page": "HackFileManager"})
        nav_fm = self.bridge.call("nav.current")
        self.assertEqual(nav_fm["page"], "HackFileManagerView")
        main_win = next(w for w in nav_fm["windows"] if w.get("isMain"))
        self.assertGreater(main_win["size"]["width"], 500)
        self.assertGreater(main_win["size"]["height"], 400)

        # Launch PipWindow via the Picture-in-Picture preview button and verify X11 flags & preset
        pip_btns = self.bridge.call("ui.find", {"type": "Button", "text": "Picture-in-Picture"})
        self.assertTrue(pip_btns, "Missing Picture-in-Picture button in HackFileManagerView")
        self.bridge.call("ui.act", {"id": pip_btns[0]["id"], "action": "invoke"})
        try:
            pip_xid = wait_until(
                lambda: find_x11_window(self.client_proc, "Preview"),
                timeout=8.0,
                desc="PipWindow X11 window mapped",
            )
            props = get_x11_window_props(self.client_proc, pip_xid, "_NET_WM_STATE", "_NET_WM_ALLOWED_ACTIONS")
            self.assertNotIn("_NET_WM_ACTION_MAXIMIZE_HORZ", props, f"PipWindow should not be maximizable: {props!r}")
            self.assertNotIn("_NET_WM_ACTION_MINIMIZE", props, f"PipWindow should not be minimizable: {props!r}")
            self.assertIn("_NET_WM_ACTION_CLOSE", props, f"Unexpected PipWindow X11 properties: {props!r}")
        finally:
            self.bridge.call("ui.act", {"id": pip_btns[0]["id"], "action": "invoke"})
            wait_until(
                lambda: find_x11_window(self.client_proc, "Preview") is None,
                timeout=6.0,
                desc="PipWindow closed",
            )

        # Force a save and verify PresetWindowConfig ("Windows") keys in settings.json
        self.bridge.call("nav.go", {"page": "Settings"})
        wait_until(
            lambda: any(
                v.get("key") == "ThemeEditorViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="ThemeEditorViewModel active",
        )
        self.bridge.call(
            "vm.set",
            {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines", "value": False},
        )
        self.bridge.call("vm.invoke", {"vm": "ThemeEditorViewModel", "command": "Save", "wait": True})
        self.bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines", "value": True})
        self.bridge.call("vm.invoke", {"vm": "ThemeEditorViewModel", "command": "Save", "wait": True})

        settings_raw = json.loads((self.client_proc.config_dir / "settings.json").read_text(encoding="utf-8"))
        win_presets = ((settings_raw.get("UiConfig") or {}).get("WindowSettings") or {}).get("Windows") or {}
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
            fm = self.bridge.call("nav.go", {"page": "HackFileManager"})
            self.assertEqual(fm["state"]["page"], "NotLoggedInView")
            dg = self.bridge.call("nav.go", {"page": "DependencyGraph"})
            self.assertEqual(dg["state"]["page"], "NotLoggedInView")
        finally:
            login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F6")
    def test_version_mismatch_blocks_protected_pages_and_search(self) -> None:
        with temporary_hp_settings(
            self.ctx.admin,
            {"client_version": ("char", "char_value", ">=99.0.0")},
        ):
            res = self.bridge.call(
                "session.login",
                {
                    "address": self.ctx.odoo_host,
                    "port": str(self.ctx.odoo_port),
                    "https": False,
                    "database": self.ctx.config.db_name,
                    "user": self.ctx.vault.engineer.login,
                    "password": self.ctx.vault.engineer.password,
                    "vault_path": str(self.client_proc.vault_dir),
                    "dialogs": "auto_ok",
                },
                timeout=60.0,
            )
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
        nav = self.bridge.call("nav.current")
        main_id = next(w["windowId"] for w in nav["windows"] if w.get("isMain"))
        assert_command_error(
            self,
            lambda: self.bridge.call("ui.close_window", {"window_id": main_id}),
            "invalid_arguments",
        )

        det = self.bridge.call("panels.status", {"action": "detach"})
        secondary_ids = [w["windowId"] for w in det["windows"] if not w.get("isMain")]
        self.assertEqual(len(secondary_ids), 1)
        closed = self.bridge.call("ui.close_window", {"window_id": secondary_ids[0]})
        self.assertIs(closed.get("closed"), True)
        wait_until(
            lambda: len(self.bridge.call("nav.current")["windows"]) == 1,
            timeout=5.0,
            desc="Detached window closed",
        )

    @tier(2)
    @feature("F6")
    def test_dialogs_respond_invalid_button_or_no_open_dialog_fails(self) -> None:
        self.close_open_dialogs_best_effort()
        assert_command_error(
            self,
            lambda: self.bridge.call("dialogs.respond", {"result": "OK"}),
            "not_found",
        )

        self.bridge.call("nav.go", {"page": "Configuration"})
        wait_until(
            lambda: any(
                v.get("key") == "OdooSettingsViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="OdooSettingsViewModel active",
        )
        self.bridge.call(
            "vm.set",
            {"vm": "OdooSettingsViewModel", "property": "OdooAddress", "value": ""},
        )
        self.bridge.call(
            "vm.invoke",
            {
                "vm": "OdooSettingsViewModel",
                "command": "Submit",
                "wait": False,
                "dialogs": "show",
            },
        )
        dlgs = wait_until(
            lambda: self.bridge.call("dialogs.list") or None,
            timeout=10.0,
            desc="OK-only validation dialog opened",
        )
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
        assert_command_error(
            self,
            lambda: self.bridge.call("nav.go", {"page": "NonExistentPage"}),
            "invalid_arguments",
        )
