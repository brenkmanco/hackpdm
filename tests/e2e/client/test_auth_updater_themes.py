"""E2E tests for Feature F7: Authentication, Profiles, Updater, Themes & Settings Views."""

from __future__ import annotations

import json
from pathlib import Path
import stat
import unittest

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    assert_command_error,
    get_e2e_context,
    login_bridge,
    spawn_client,
    temporary_hp_settings,
    unique_name,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestAuthUpdaterThemesF7(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F7 Authentication, Profiles, Updater & Themes."""

    LOGIN_ROLE = "engineer"

    def setUp(self) -> None:
        super().setUp()
        self.ensure_logged_in("engineer")
        self.close_open_dialogs_best_effort()

    def _write_profile(self, path: Path, user_login: str, password: str) -> Path:
        data = {
            "OdooAddress": self.ctx.odoo_host,
            "OdooPort": str(self.ctx.odoo_port),
            "OdooUseHttps": False,
            "OdooDb": self.ctx.config.db_name,
            "PWAPathAbsolute": str(self.client_proc.vault_dir),
            "OdooCredentialTarget": "HackPDM_Odoo_E2E",
            "Username": user_login,
            "Password": password,
        }
        path.write_text(json.dumps(data, indent=2), encoding="utf-8")
        return path

    @tier(1)
    @feature("F7")
    def test_profile_save_and_apply_profile_switches_account(self) -> None:
        prof_dir = self.client_proc.isolated_home / "profiles"
        prof_dir.mkdir(parents=True, exist_ok=True)
        p1 = self._write_profile(
            prof_dir / "eng1.json",
            self.ctx.vault.engineer.login,
            self.ctx.vault.engineer.password,
        )
        p2 = self._write_profile(
            prof_dir / "eng2.json",
            self.ctx.vault.engineer2.login,
            self.ctx.vault.engineer2.password,
        )

        try:
            applied2 = self.bridge.call("session.apply_profile", {"path": str(p2)})
            self.assertIs(applied2.get("applied"), True)
            self.assertEqual(applied2.get("OdooUser"), self.ctx.vault.engineer2.login)
            self.assertIs(applied2.get("hasPassword"), True)

            login2 = self.bridge.call("session.login", {"dialogs": "auto_ok"}, timeout=90.0)
            self.assertIs(login2.get("loggedIn"), True)
            st2 = self.bridge.call("session.status")
            self.assertEqual((st2.get("server") or {}).get("user"), self.ctx.vault.engineer2.login)
            self.assertEqual(st2.get("uid"), self.ctx.vault.engineer2.uid)

            applied1 = self.bridge.call("session.apply_profile", {"path": str(p1)})
            self.assertIs(applied1.get("applied"), True)
            login1 = self.bridge.call("session.login", {"dialogs": "auto_ok"}, timeout=90.0)
            self.assertIs(login1.get("loggedIn"), True)
            st1 = self.bridge.call("session.status")
            self.assertEqual((st1.get("server") or {}).get("user"), self.ctx.vault.engineer.login)
            self.assertEqual(st1.get("uid"), self.ctx.vault.engineer.uid)
        finally:
            self.ensure_logged_in("engineer")

    @tier(1)
    @feature("F7")
    def test_profile_manager_test_connection_and_category_filters(self) -> None:
        self.bridge.call("nav.go", {"page": "ProfileManager"})
        wait_until(
            lambda: any(
                v.get("key") == "ProfileManagerViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="ProfileManagerViewModel live",
        )
        self.bridge.call(
            "vm.invoke",
            {"vm": "ProfileManagerViewModel", "command": "CheckStatus", "wait": True},
        )
        self.bridge.call(
            "vm.invoke",
            {"vm": "ProfileManagerViewModel", "command": "TestConnection", "wait": True},
        )

        ostatus = self.bridge.call(
            "vm.get",
            {"vm": "ProfileManagerViewModel", "property": "OStatus", "max_items": 200},
        )
        self.assertGreater(ostatus.get("total", 0), 0)

        self.bridge.call(
            "vm.set",
            {"vm": "ProfileManagerViewModel", "property": "SelectedCategoryFilterIndex", "value": 2},
        )
        filtered = self.bridge.call(
            "vm.get",
            {"vm": "ProfileManagerViewModel", "property": "FilteredStatus", "max_items": 200},
        )
        self.assertGreater(filtered.get("total", 0), 0)
        for item in filtered.get("items", []):
            self.assertEqual(item.get("Category"), "Connection")

        # Reset filter
        self.bridge.call(
            "vm.set",
            {"vm": "ProfileManagerViewModel", "property": "SelectedCategoryFilterIndex", "value": 0},
        )

    @tier(1)
    @feature("F7")
    def test_configuration_and_settings_tabs_and_file_types_view(self) -> None:
        self.bridge.call("nav.go", {"page": "Configuration"})
        wait_until(
            lambda: {
                v.get("key") for v in self.bridge.call("vm.list")
            }.issuperset({"OdooSettingsViewModel", "HackSettingsViewModel"}),
            timeout=10.0,
            desc="Configuration ViewModels loaded",
        )
        odoo_desc = self.bridge.call("vm.describe", {"vm": "OdooSettingsViewModel", "values": False})
        prop_names = {p["name"] for p in odoo_desc.get("properties", [])}
        self.assertIn("OdooAddress", prop_names)
        self.assertIn("OdooDb", prop_names)

        self.bridge.call("nav.go", {"page": "Settings"})
        for tab_name in ("StatusSection", "AccessibilitySection", "AboutSection", "ThemeSection"):
            self.bridge.call("ui.act", {"name": tab_name, "action": "invoke"})
        self.bridge.call("ui.act", {"name": "AboutSection", "action": "invoke"})
        wait_until(
            lambda: any(
                v.get("key") == "AboutUpdatesViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="AboutUpdatesViewModel live",
        )

        # Verify lookups for file types and ignore filters are populated cleanly
        lookups = self.bridge.call("session.lookups", {"tables": ["types", "filters", "categories"]})
        exts = {t.get("file_ext") for t in lookups.get("types", [])}
        self.assertTrue({"txt", "sldprt", "sldasm"}.issubset(exts))
        self.assertGreaterEqual(len(lookups.get("filters", [])), 1)

    @tier(1)
    @feature("F7")
    def test_updater_version_check_compatible_and_about_policy(self) -> None:
        with temporary_hp_settings(
            self.ctx.admin,
            {
                "client_version": ("char", "char_value", ">=1.1.0, <2.0.0"),
                "client_latest_version": ("char", "char_value", "99.0.0"),
            },
        ):
            login_res = login_bridge(
                self.bridge,
                self.ctx,
                self.client_proc,
                self.ctx.vault.engineer,
            )
            self.assertIs(login_res.get("loggedIn"), True)

            self.bridge.call("nav.go", {"page": "Settings"})
            self.bridge.call("ui.act", {"name": "AboutSection", "action": "invoke"})
            wait_until(
                lambda: any(
                    v.get("key") == "AboutUpdatesViewModel" for v in self.bridge.call("vm.list")
                ),
                timeout=10.0,
                desc="AboutUpdatesViewModel live",
            )
            self.bridge.call(
                "vm.call",
                {"vm": "AboutUpdatesViewModel", "method": "RefreshServerPolicy"},
            )
            policy_text = self.bridge.call(
                "vm.get",
                {"vm": "AboutUpdatesViewModel", "property": "ServerPolicyText"},
            )
            self.assertIn(">=1.1.0, <2.0.0", policy_text)
            self.assertIn("99.0.0", policy_text)

    @tier(2)
    @feature("F7")
    def test_login_wrong_password_and_wrong_db_fails_cleanly(self) -> None:
        try:
            bad_pw = self.bridge.call(
                "session.login",
                {
                    "address": self.ctx.odoo_host,
                    "port": str(self.ctx.odoo_port),
                    "https": False,
                    "database": self.ctx.config.db_name,
                    "user": self.ctx.vault.engineer.login,
                    "password": "WrongPassword!999",
                    "vault_path": str(self.client_proc.vault_dir),
                    "dialogs": "auto_ok",
                },
                timeout=60.0,
            )
            self.assertIs(bad_pw.get("loggedIn"), False)
            self.assertTrue(
                bad_pw.get("loginError") or bad_pw.get("messages"),
                f"Expected login error details: {bad_pw!r}",
            )

            bad_db = self.bridge.call(
                "session.login",
                {
                    "address": self.ctx.odoo_host,
                    "port": str(self.ctx.odoo_port),
                    "https": False,
                    "database": "nonexistent_e2e_db",
                    "user": self.ctx.vault.engineer.login,
                    "password": self.ctx.vault.engineer.password,
                    "vault_path": str(self.client_proc.vault_dir),
                    "dialogs": "auto_ok",
                },
                timeout=60.0,
            )
            self.assertIs(bad_db.get("loggedIn"), False)
        finally:
            login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F7")
    def test_odoo_settings_invalid_port_and_empty_address_rejected(self) -> None:
        self.bridge.call("nav.go", {"page": "Configuration"})
        wait_until(
            lambda: any(
                v.get("key") == "OdooSettingsViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="OdooSettingsViewModel active",
        )
        orig_addr = self.bridge.call("config.get")["odoo"].get("OdooAddress")

        # Empty address -> OK-only validation dialog
        self.bridge.call("vm.set", {"vm": "OdooSettingsViewModel", "property": "OdooAddress", "value": ""})
        self.bridge.call(
            "vm.invoke",
            {"vm": "OdooSettingsViewModel", "command": "Submit", "wait": False, "dialogs": "show"},
        )
        dlgs1 = wait_until(lambda: self.bridge.call("dialogs.list") or None, timeout=10.0, desc="Invalid address dialog")
        self.assertIn("Address", dlgs1[0]["caption"] + dlgs1[0]["message"])
        self.bridge.call("dialogs.respond", {"id": dlgs1[0]["id"], "result": "OK"})

        # Invalid port -> OK-only validation dialog
        self.bridge.call("vm.set", {"vm": "OdooSettingsViewModel", "property": "OdooAddress", "value": self.ctx.odoo_host})
        self.bridge.call("vm.set", {"vm": "OdooSettingsViewModel", "property": "OdooPort", "value": "99999"})
        self.bridge.call(
            "vm.invoke",
            {"vm": "OdooSettingsViewModel", "command": "Submit", "wait": False, "dialogs": "show"},
        )
        dlgs2 = wait_until(lambda: self.bridge.call("dialogs.list") or None, timeout=10.0, desc="Invalid port dialog")
        self.assertIn("Port", dlgs2[0]["caption"] + dlgs2[0]["message"])
        self.bridge.call("dialogs.respond", {"id": dlgs2[0]["id"], "result": "OK"})

        self.assertEqual(self.bridge.call("config.get")["odoo"].get("OdooAddress"), orig_addr)

    @tier(2)
    @feature("F7")
    def test_insecure_http_remote_host_rejected_unless_confirmed(self) -> None:
        self.bridge.call("nav.go", {"page": "Configuration"})
        wait_until(
            lambda: any(
                v.get("key") == "OdooSettingsViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="OdooSettingsViewModel active",
        )
        orig_addr = self.bridge.call("config.get")["odoo"].get("OdooAddress")

        self.bridge.call("vm.set", {"vm": "OdooSettingsViewModel", "property": "OdooAddress", "value": "remote.example.invalid"})
        self.bridge.call("vm.set", {"vm": "OdooSettingsViewModel", "property": "OdooPort", "value": "8080"})
        self.bridge.call("vm.set", {"vm": "OdooSettingsViewModel", "property": "OdooUseHttps", "value": False})
        self.bridge.call(
            "vm.invoke",
            {"vm": "OdooSettingsViewModel", "command": "Submit", "wait": True, "dialogs": "auto_decline"},
        )
        self.assertEqual(self.bridge.call("config.get")["odoo"].get("OdooAddress"), orig_addr)

    @tier(2)
    @feature("F7")
    def test_incompatible_client_version_denies_login_and_shows_mismatch(self) -> None:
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
            self.assertTrue(res.get("versionMismatch"), f"Expected versionMismatch: {res!r}")

        login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F7")
    def test_apply_profile_malformed_or_missing_file_rejected(self) -> None:
        missing = self.client_proc.isolated_home / "does_not_exist_profile.json"
        assert_command_error(
            self,
            lambda: self.bridge.call("session.apply_profile", {"path": str(missing)}),
            "not_found",
        )

        bad_json = self.client_proc.isolated_home / "malformed_profile.json"
        bad_json.write_text("{not valid json", encoding="utf-8")
        assert_command_error(
            self,
            lambda: self.bridge.call("session.apply_profile", {"path": str(bad_json)}),
            "invalid_arguments",
        )

    @tier(2)
    @feature("F7")
    def test_theme_revert_discards_unsaved_color_changes(self) -> None:
        self.bridge.call("nav.go", {"page": "Settings"})
        wait_until(
            lambda: any(
                v.get("key") == "ThemeEditorViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="ThemeEditorViewModel active",
        )
        orig_branch = self.bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines"})
        self.bridge.call(
            "vm.set",
            {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines", "value": not bool(orig_branch)},
        )
        self.assertIs(
            self.bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "HasUnsavedChanges"}),
            True,
        )
        self.bridge.call("vm.invoke", {"vm": "ThemeEditorViewModel", "command": "Revert", "wait": True})
        self.assertIs(
            self.bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "HasUnsavedChanges"}),
            False,
        )
        self.assertEqual(
            self.bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "ShowTreeBranchLines"}),
            orig_branch,
        )


class TestPersistenceAndThemeLifecycleF7(unittest.TestCase):
    """Dedicated restart-persistence Tier 1 tests for F7."""

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()

    @tier(1)
    @feature("F7")
    def test_login_logout_and_credentials_dat_persistence(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f7_creds_home")
        with spawn_client(
            self.ctx,
            isolated_home=isolated,
            auto_login_user=self.ctx.vault.engineer,
        ) as (proc, bridge):
            cred_file = proc.config_dir / "credentials.dat"
            self.assertTrue(cred_file.is_file(), f"Missing credentials.dat at {cred_file}")
            mode = stat.S_IMODE(cred_file.stat().st_mode)
            self.assertEqual(mode, 0o600, f"credentials.dat mode should be 0600, got {oct(mode)}")

            out = bridge.call("session.logout")
            self.assertIs(out.get("loggedIn"), False)

        # Restart in same isolated_home; stored password should allow login without passing password
        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge2):
            cfg = bridge2.call("config.get")["odoo"]
            self.assertIs(cfg.get("hasPassword"), True)
            self.assertEqual(cfg.get("OdooUser"), self.ctx.vault.engineer.login)

            relogin = bridge2.call("session.login", {"dialogs": "auto_ok"}, timeout=90.0)
            self.assertIs(relogin.get("loggedIn"), True)
            out2 = bridge2.call("session.logout")
            self.assertIs(out2.get("loggedIn"), False)

    @tier(1)
    @feature("F7")
    def test_theme_service_switch_save_and_startup_reload(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f7_theme_home")
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            bridge.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(
                    v.get("key") == "ThemeEditorViewModel" for v in bridge.call("vm.list")
                ),
                timeout=10.0,
                desc="ThemeEditorViewModel active",
            )
            palettes = bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "PaletteTitles"})["items"]
            forms = bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "FormTitles"})["items"]
            navy_idx = next(i for i, t in enumerate(palettes) if "navy" in t.lower())
            fancy_idx = next(i for i, t in enumerate(forms) if "fancy" in t.lower())

            bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedPaletteIndex", "value": navy_idx})
            bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedFormIndex", "value": fancy_idx})
            if bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "HasUnsavedChanges"}):
                bridge.call("vm.invoke", {"vm": "ThemeEditorViewModel", "command": "Save", "wait": True})

            # ThemeService.PersistPresetChoice uses debounced UIStorage.SaveSafe(); wait for disk flush
            def _saved_theme() -> dict | None:
                settings_file = proc.config_dir / "settings.json"
                if not settings_file.is_file():
                    return None
                raw = json.loads(settings_file.read_text(encoding="utf-8"))
                theme = (raw.get("UiConfig") or {}).get("Theme") or {}
                if theme.get("Palette") == "NavyBlue" and theme.get("Form") == "Fancy":
                    return theme
                return None

            theme = wait_until(_saved_theme, timeout=5.0, desc="NavyBlue/Fancy persisted to settings.json")
            self.assertEqual(theme.get("Palette"), "NavyBlue")
            self.assertEqual(theme.get("Form"), "Fancy")

        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge2):
            bridge2.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(
                    v.get("key") == "ThemeEditorViewModel" for v in bridge2.call("vm.list")
                ),
                timeout=10.0,
                desc="ThemeEditorViewModel active on restart",
            )
            self.assertEqual(
                bridge2.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "SelectedPaletteIndex"}),
                navy_idx,
            )
            self.assertEqual(
                bridge2.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "SelectedFormIndex"}),
                fancy_idx,
            )
