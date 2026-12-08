"""E2E tests for Feature F7: Authentication, Profiles, Updater, Themes & Settings Views."""

from __future__ import annotations

import json
from pathlib import Path
import stat

from tests.e2e.client._helpers import (
    ClientE2ETestCase,
    SharedClientTestCase,
    assert_command_error,
    attempt_login,
    login_bridge,
    nav_wait_vm,
    select_theme_preset,
    spawn_client,
    temporary_hp_settings,
    unique_name,
    wait_and_respond_dialog,
    wait_settings_json,
)
from tests.e2e.harness.reporting import feature, tier


class TestAuthUpdaterThemesF7(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F7 Authentication, Profiles, Updater & Themes."""

    LOGIN_ROLE = "engineer"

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
        eng1 = self.ctx.vault.engineer
        eng2 = self.ctx.vault.engineer2
        p1 = self._write_profile(prof_dir / "eng1.json", eng1.login, eng1.password)
        p2 = self._write_profile(prof_dir / "eng2.json", eng2.login, eng2.password)

        try:
            for profile_path, user in ((p2, eng2), (p1, eng1)):
                applied = self.bridge.call("session.apply_profile", {"path": str(profile_path)})
                self.assertIs(applied.get("applied"), True)
                self.assertEqual(applied.get("OdooUser"), user.login)
                self.assertIs(applied.get("hasPassword"), True)

                self.assertIs(
                    self.bridge.call("session.login", {"dialogs": "auto_ok"}, timeout=90.0).get("loggedIn"), True
                )
                st = self.bridge.call("session.status")
                self.assertEqual((st.get("server") or {}).get("user"), user.login)
                self.assertEqual(st.get("uid"), user.uid)
        finally:
            self.ensure_logged_in("engineer")

    @tier(1)
    @feature("F7")
    def test_profile_manager_test_connection_and_category_filters(self) -> None:
        nav_wait_vm(self.bridge, "ProfileManager", "ProfileManagerViewModel")
        self.bridge.vm_invoke("ProfileManagerViewModel", "CheckStatus", wait=True)
        self.bridge.vm_invoke("ProfileManagerViewModel", "TestConnection", wait=True)
        self.assertGreater(self.bridge.vm_get("ProfileManagerViewModel", "OStatus", max_items=200).get("total", 0), 0)

        self.bridge.vm_set("ProfileManagerViewModel", "SelectedCategoryFilterIndex", 2)
        filtered = self.bridge.vm_get("ProfileManagerViewModel", "FilteredStatus", max_items=200)
        self.assertGreater(filtered.get("total", 0), 0)
        for item in filtered.get("items", []):
            self.assertEqual(item.get("Category"), "Connection")

        self.bridge.vm_set("ProfileManagerViewModel", "SelectedCategoryFilterIndex", 0)

    @tier(1)
    @feature("F7")
    def test_configuration_and_settings_tabs_and_file_types_view(self) -> None:
        nav_wait_vm(self.bridge, "Configuration", ("OdooSettingsViewModel", "HackSettingsViewModel"))
        odoo_desc = self.bridge.call("vm.describe", {"vm": "OdooSettingsViewModel", "values": False})
        prop_names = {p["name"] for p in odoo_desc.get("properties", [])}
        self.assertTrue({"OdooAddress", "OdooDb"}.issubset(prop_names))

        self.bridge.call("nav.go", {"page": "Settings"})
        for tab_name in ("StatusSection", "AccessibilitySection", "AboutSection", "ThemeSection", "AboutSection"):
            self.bridge.call("ui.act", {"name": tab_name, "action": "invoke"})
        self.bridge.wait_vm("AboutUpdatesViewModel")

        lookups = self.bridge.call("session.lookups", {"tables": ["types", "filters", "categories"]})
        self.assertTrue({"txt", "sldprt", "sldasm"}.issubset({t.get("file_ext") for t in lookups.get("types", [])}))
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
            login_res = login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)
            self.assertIs(login_res.get("loggedIn"), True)

            self.bridge.call("nav.go", {"page": "Settings"})
            self.bridge.call("ui.act", {"name": "AboutSection", "action": "invoke"})
            self.bridge.wait_vm("AboutUpdatesViewModel")
            self.bridge.vm_call("AboutUpdatesViewModel", "RefreshServerPolicy")
            policy_text = self.bridge.vm_get("AboutUpdatesViewModel", "ServerPolicyText")
            self.assertIn(">=1.1.0, <2.0.0", policy_text)
            self.assertIn("99.0.0", policy_text)

    @tier(2)
    @feature("F7")
    def test_login_wrong_password_and_wrong_db_fails_cleanly(self) -> None:
        try:
            bad_pw = attempt_login(
                self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer, password="WrongPassword!999"
            )
            self.assertIs(bad_pw.get("loggedIn"), False)
            self.assertTrue(
                bad_pw.get("loginError") or bad_pw.get("messages"),
                f"Expected login error details: {bad_pw!r}",
            )

            bad_db = attempt_login(
                self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer, database="nonexistent_e2e_db"
            )
            self.assertIs(bad_db.get("loggedIn"), False)
        finally:
            login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F7")
    def test_odoo_settings_invalid_port_and_empty_address_rejected(self) -> None:
        nav_wait_vm(self.bridge, "Configuration", "OdooSettingsViewModel")
        orig_addr = self.bridge.call("config.get")["odoo"].get("OdooAddress")

        for field_updates, expected_word, desc in (
            ((("OdooAddress", ""),), "Address", "Invalid address dialog"),
            ((("OdooAddress", self.ctx.odoo_host), ("OdooPort", "99999")), "Port", "Invalid port dialog"),
        ):
            for prop, val in field_updates:
                self.bridge.vm_set("OdooSettingsViewModel", prop, val)
            self.bridge.vm_invoke("OdooSettingsViewModel", "Submit", wait=False, dialogs="show")
            dlg = wait_and_respond_dialog(self.bridge, result="OK", desc=desc)
            self.assertIn(expected_word, dlg["caption"] + dlg["message"])

        self.assertEqual(self.bridge.call("config.get")["odoo"].get("OdooAddress"), orig_addr)

    @tier(2)
    @feature("F7")
    def test_insecure_http_remote_host_rejected_unless_confirmed(self) -> None:
        nav_wait_vm(self.bridge, "Configuration", "OdooSettingsViewModel")
        orig_addr = self.bridge.call("config.get")["odoo"].get("OdooAddress")

        for prop, val in (
            ("OdooAddress", "remote.example.invalid"),
            ("OdooPort", "8080"),
            ("OdooUseHttps", False),
        ):
            self.bridge.vm_set("OdooSettingsViewModel", prop, val)
        self.bridge.vm_invoke("OdooSettingsViewModel", "Submit", wait=True, dialogs="auto_decline")
        self.assertEqual(self.bridge.call("config.get")["odoo"].get("OdooAddress"), orig_addr)

    @tier(2)
    @feature("F7")
    def test_incompatible_client_version_denies_login_and_shows_mismatch(self) -> None:
        with temporary_hp_settings(self.ctx.admin, {"client_version": ("char", "char_value", ">=99.0.0")}):
            res = attempt_login(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)
            self.assertIs(res.get("loggedIn"), False)
            self.assertTrue(res.get("versionMismatch"), f"Expected versionMismatch: {res!r}")
        login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(2)
    @feature("F7")
    def test_apply_profile_malformed_or_missing_file_rejected(self) -> None:
        missing = self.client_proc.isolated_home / "does_not_exist_profile.json"
        assert_command_error(
            self, lambda: self.bridge.call("session.apply_profile", {"path": str(missing)}), "not_found"
        )

        bad_json = self.client_proc.isolated_home / "malformed_profile.json"
        bad_json.write_text("{not valid json", encoding="utf-8")
        assert_command_error(
            self, lambda: self.bridge.call("session.apply_profile", {"path": str(bad_json)}), "invalid_arguments"
        )

    @tier(2)
    @feature("F7")
    def test_theme_revert_discards_unsaved_color_changes(self) -> None:
        nav_wait_vm(self.bridge, "Settings", "ThemeEditorViewModel")
        orig_branch = self.bridge.vm_get("ThemeEditorViewModel", "ShowTreeBranchLines")
        self.bridge.vm_set("ThemeEditorViewModel", "ShowTreeBranchLines", not bool(orig_branch))
        self.assertIs(self.bridge.vm_get("ThemeEditorViewModel", "HasUnsavedChanges"), True)

        self.bridge.vm_invoke("ThemeEditorViewModel", "Revert", wait=True)
        self.assertIs(self.bridge.vm_get("ThemeEditorViewModel", "HasUnsavedChanges"), False)
        self.assertEqual(self.bridge.vm_get("ThemeEditorViewModel", "ShowTreeBranchLines"), orig_branch)


class TestPersistenceAndThemeLifecycleF7(ClientE2ETestCase):
    """Dedicated restart-persistence Tier 1 tests for F7."""

    @tier(1)
    @feature("F7")
    def test_login_logout_and_credentials_dat_persistence(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f7_creds_home")
        with spawn_client(self.ctx, isolated_home=isolated, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            cred_file = proc.config_dir / "credentials.dat"
            self.assertTrue(cred_file.is_file(), f"Missing credentials.dat at {cred_file}")
            mode = stat.S_IMODE(cred_file.stat().st_mode)
            self.assertEqual(mode, 0o600, f"credentials.dat mode should be 0600, got {oct(mode)}")
            self.assertIs(bridge.call("session.logout").get("loggedIn"), False)

        # Restart in same isolated_home; stored password should allow login without passing password
        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge2):
            cfg = bridge2.call("config.get")["odoo"]
            self.assertIs(cfg.get("hasPassword"), True)
            self.assertEqual(cfg.get("OdooUser"), self.ctx.vault.engineer.login)
            self.assertIs(bridge2.call("session.login", {"dialogs": "auto_ok"}, timeout=90.0).get("loggedIn"), True)
            self.assertIs(bridge2.call("session.logout").get("loggedIn"), False)

    @tier(1)
    @feature("F7")
    def test_theme_service_switch_save_and_startup_reload(self) -> None:
        isolated = self.ctx.config.artifacts_dir / unique_name("f7_theme_home")
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            navy_idx, fancy_idx = select_theme_preset(bridge, "navy", "fancy", save=True)

            # ThemeService.PersistPresetChoice uses debounced UIStorage.SaveSafe(); wait for disk flush
            theme = wait_settings_json(
                proc,
                lambda raw: (
                    t
                    if (t := (raw.get("UiConfig") or {}).get("Theme") or {}).get("Palette") == "NavyBlue"
                    and t.get("Form") == "Fancy"
                    else None
                ),
                desc="NavyBlue/Fancy persisted to settings.json",
            )
            self.assertEqual(theme.get("Palette"), "NavyBlue")
            self.assertEqual(theme.get("Form"), "Fancy")

        with spawn_client(self.ctx, isolated_home=isolated) as (_, bridge2):
            nav_wait_vm(bridge2, "Settings", "ThemeEditorViewModel")
            self.assertEqual(bridge2.vm_get("ThemeEditorViewModel", "SelectedPaletteIndex"), navy_idx)
            self.assertEqual(bridge2.vm_get("ThemeEditorViewModel", "SelectedFormIndex"), fancy_idx)
