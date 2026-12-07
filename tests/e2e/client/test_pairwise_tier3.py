"""Tier 3 pairwise combinatorial E2E tests across client & server feature boundaries."""

from __future__ import annotations

import json
from pathlib import Path
import time
import unittest

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    assert_command_error,
    create_isolated_server_folder,
    find_x11_window,
    get_e2e_context,
    login_bridge,
    parse_vector4,
    resize_x11_window,
    safe_permanent_delete,
    safe_unlink,
    seed_bulk_entries,
    seed_entry_with_version,
    spawn_client,
    unique_name,
    wait_file_manager_idle,
    wait_graph_idle,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestPairwiseTier3(unittest.TestCase):
    """Tier 3 cross-feature pairwise interaction tests."""

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()

    @tier(3)
    @feature("F10")
    def test_t3_f2_x_f10_rbac_roles_live_pdm_operations(self) -> None:
        """Pair F2 x F10: RBAC roles executing live client PDM operations."""
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "t3_f2_f10"
        )
        fname = unique_name("rbac_part", ".txt")
        eid, vid = seed_entry_with_version(
            self.ctx.admin, dir_id, fname, self.ctx.vault.sample_types["txt"], b"rbac pairwise v1\n"
        )
        extra_eids: list[int] = [eid]
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, extra_eids), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.viewer) as (proc, bridge):
            # Viewer can Get Latest, but cannot checkout, commit, or delete
            gl = bridge.call("pdm.get_latest", {"entry_ids": [eid]}, timeout=30.0)
            self.assertIs(gl.get("completedWithoutErrors"), True)

            co_viewer = bridge.call(
                "pdm.checkout", {"entry_ids": [eid], "latest": False}, raise_on_failure=False
            )
            row = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["checkout_user"]])[0]
            self.assertFalse(row["checkout_user"], f"Viewer must not check out entry: {co_viewer!r}")

            viewer_fname = unique_name("viewer_new", ".txt")
            viewer_local = proc.vault_dir / Path(rel_path) / viewer_fname
            viewer_local.parent.mkdir(parents=True, exist_ok=True)
            viewer_local.write_text("viewer commit attempt", encoding="utf-8")
            cm_viewer = bridge.call("pdm.commit", {"paths": [str(viewer_local)]}, raise_on_failure=False)
            if cm_viewer.get("ok"):
                val = cm_viewer["value"]
                self.assertTrue(val.get("hadErrors") or not val.get("completedWithoutErrors"))
            created_by_viewer = self.ctx.admin.execute_kw(
                "hp.entry",
                "search_count",
                [[("name", "=", viewer_fname), ("dir_id", "=", dir_id)]],
            )
            self.assertEqual(
                created_by_viewer,
                0,
                f"Viewer must not create hp.entry on Odoo via pdm.commit: {cm_viewer!r}",
            )

            del_viewer = bridge.call("pdm.delete", {"entry_ids": [eid]}, raise_on_failure=False)
            self.assertEqual(
                self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["deleted"]])[0]["deleted"],
                False,
                f"Viewer must not delete entry: {del_viewer!r}",
            )

            # Switch to engineer: checkout, commit v2, delete succeeds; permanent_delete fails
            login_bridge(bridge, self.ctx, proc, self.ctx.vault.engineer)
            self.assertIs(bridge.call("pdm.checkout", {"entry_ids": [eid], "latest": True}).get("completedWithoutErrors"), True)
            local_file = proc.vault_dir / Path(rel_path) / fname
            local_file.write_bytes(b"rbac pairwise v2 by engineer\n")
            self.assertIs(bridge.call("pdm.commit", {"paths": [str(local_file)]}, timeout=45.0).get("completedWithoutErrors"), True)
            self.assertIs(bridge.call("pdm.delete", {"entry_ids": [eid]}).get("completedWithoutErrors"), True)
            self.assertIs(bridge.call("pdm.restore", {"directory_id": dir_id}).get("completedWithoutErrors"), True)

            non_adm = bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, raise_on_failure=False)
            if non_adm.get("ok"):
                self.assertIs((non_adm.get("value") or {}).get("deleted"), False)
            self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [eid])

            # Switch to pdm_admin: permanent_delete succeeds
            login_bridge(bridge, self.ctx, proc, self.ctx.vault.pdm_admin)
            adm_del = bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0)
            self.assertIs(adm_del.get("deleted"), True)
            self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.version", "search", [[("id", "=", vid)]]), [])

    @tier(3)
    @feature("F9")
    def test_t3_f4_x_f9_events_and_cancel_during_async_filemanager_load(self) -> None:
        """Pair F4 x F9: Automation events.subscribe + $/cancelRequest cancelling in-flight PDM/FM work."""
        bulk_dir_id, _, bulk_rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "t3_f4_f9_bulk"
        )
        bulk_entry_ids = seed_bulk_entries(
            self.ctx.admin,
            bulk_dir_id,
            self.ctx.vault.sample_types["txt"],
            count=150,
            prefix="t3_cancel",
        )
        self.addCleanup(
            lambda: (
                safe_permanent_delete(self.ctx.admin, bulk_entry_ids),
                safe_unlink(self.ctx.admin, "hp.directory", [bulk_dir_id]),
            )
        )

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (_, bridge):
            bridge.subscribe("")
            try:
                def _workload() -> tuple[dict, bool, dict]:
                    opened = bridge.call(
                        "file_manager.open_folder",
                        {"path": bulk_rel_path, "timeout_ms": 60000},
                        timeout=65.0,
                    )
                    bridge.call("file_manager.refresh")
                    wait_file_manager_idle(bridge, timeout=30.0)

                    # Launch an in-flight bulk pdm.get_latest and cancel it via $/cancelRequest
                    req_id, fut = bridge.call_async(
                        "pdm.get_latest",
                        {"directory_id": bulk_dir_id},
                        timeout=60.0,
                    )
                    bridge.wait_event(lambda e: e.get("kind") == "operation.started", timeout=15.0)
                    cancelled = bridge.cancel(req_id)
                    cancel_res = fut.result(timeout=20.0)
                    return opened, cancelled, cancel_res

                (opened, cancelled, cancel_res), metrics = bridge.measure_ui_responsiveness(
                    _workload,
                    probe_interval_s=0.05,
                    probe_method="nav.current",
                    stall_threshold_ms=250.0,
                )
                self.assertIs(opened.get("loaded"), True)
                self.assertEqual(opened.get("entryCount"), 150)
                self.assertIs(cancelled, True, "Expected $/cancelRequest to cancel in-flight pdm.get_latest")
                self.assertIs(cancel_res.get("ok"), False)
                self.assertEqual((cancel_res.get("error") or {}).get("code"), "cancelled")

                ev = bridge.wait_event(lambda e: e.get("kind") == "operation.completed", timeout=10.0)
                self.assertIs((ev.get("payload") or {}).get("WasCancelled"), True)
                self.assertEqual(metrics.stalled_probes, 0, f"UI stalled: {metrics}")
            finally:
                bridge.unsubscribe()

    @tier(3)
    @feature("F8")
    def test_t3_f7_x_f8_account_switch_and_theme_switch_on_active_graph(self) -> None:
        """Pair F7 x F8: Account switching + theme/form switching on active DependencyGraph (N-01)."""
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            bridge.call("nav.go", {"page": "DependencyGraph"})
            wait_until(
                lambda: any(v.get("key") == "DependencyGraphViewModel" for v in bridge.call("vm.list")),
                timeout=10.0,
                desc="DependencyGraphViewModel active",
            )
            bridge.call("vm.set", {"vm": "DependencyGraphViewModel", "property": "Direction", "value": "Both"})
            bridge.call("vm.call", {"vm": "DependencyGraphViewModel", "method": "SetRoots", "args": [[arm_id], False]})
            wait_graph_idle(bridge, timeout=20.0)

            # Switch theme
            bridge.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(v.get("key") == "ThemeEditorViewModel" for v in bridge.call("vm.list")),
                timeout=10.0,
                desc="ThemeEditorViewModel active",
            )
            palettes = bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "PaletteTitles"})["items"]
            forms = bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "FormTitles"})["items"]
            navy_idx = next(i for i, t in enumerate(palettes) if "navy" in t.lower())
            fancy_idx = next(i for i, t in enumerate(forms) if "fancy" in t.lower())
            bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedPaletteIndex", "value": navy_idx})
            bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedFormIndex", "value": fancy_idx})

            # Switch account to engineer2 and reload DependencyGraph
            login_bridge(bridge, self.ctx, proc, self.ctx.vault.engineer2)
            st = bridge.call("session.status")
            self.assertEqual((st.get("server") or {}).get("user"), self.ctx.vault.engineer2.login)
            self.assertEqual(st.get("uid"), self.ctx.vault.engineer2.uid)

            bridge.call("nav.go", {"page": "DependencyGraph"})
            wait_until(
                lambda: any(v.get("key") == "DependencyGraphViewModel" for v in bridge.call("vm.list")),
                timeout=10.0,
                desc="DependencyGraphViewModel active after switch",
            )
            bridge.call("vm.set", {"vm": "DependencyGraphViewModel", "property": "Direction", "value": "Both"})
            bridge.call("vm.call", {"vm": "DependencyGraphViewModel", "method": "SetRoots", "args": [[arm_id], False]})
            wait_graph_idle(bridge, timeout=20.0)
            shown = bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})
            self.assertEqual(len(shown.get("Nodes", [])), 5)

    @tier(3)
    @feature("F5")
    def test_t3_f5_x_f6_detached_panels_and_window_size_persist_across_restart(self) -> None:
        """Pair F5 x F6: Detached panels & minimal mode + window size persist across restart."""
        isolated = self.ctx.config.artifacts_dir / unique_name("t3_f5_f6_home")
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            # Resize the initial ProfileManager window (default 1000x600) and verify bounds persist across restart
            time.sleep(0.45)  # allow WindowStateTracker.ProgrammaticSuppressMs (250ms) to expire
            pm_xid = wait_until(
                lambda: find_x11_window(proc, "Profile Manager"),
                timeout=8.0,
                desc="Profile Manager X11 window mapped",
            )
            self.assertTrue(resize_x11_window(proc, pm_xid, 780, 500), "Failed to resize Profile Manager X11 window")
            wait_until(
                lambda: (
                    lambda main_w: main_w is not None and main_w["size"]["width"] < 900 and main_w["size"]["height"] < 580
                )(next((w for w in bridge.call("nav.current")["windows"] if w.get("isMain")), None)),
                timeout=6.0,
                desc="Profile Manager window resized via X11",
            )
            time.sleep(0.4)  # allow WindowStateTracker SaveDebounceMs (250ms) to capture

            login_bridge(bridge, self.ctx, proc, self.ctx.vault.engineer)
            bridge.call("nav.go", {"page": "HackFileManager"})
            bridge.call("panels.status", {"action": "detach"})
            bridge.call("panels.status", {"action": "minimal"})
            bridge.call("panels.search", {"action": "detach"})
            bridge.call("panels.search", {"action": "minimal"})

            metrics = proc.stop(timeout=10.0, prefer_wm_close=True)
            self.assertTrue(metrics.clean_exit)

            settings_raw = json.loads((proc.config_dir / "settings.json").read_text(encoding="utf-8"))
            ui_cfg = settings_raw.get("UiConfig") or {}
            layout = ui_cfg.get("WorkspaceLayout") or {}
            self.assertIs(layout.get("StatusMinimalMode"), True)
            self.assertIs(layout.get("SearchMinimalMode"), True)

            win_cfg = ((ui_cfg.get("WindowSettings") or {}).get("Windows") or {}).get("ProfileManager") or {}
            self.assertIs(win_cfg.get("HasSavedSize"), True, f"ProfileManager HasSavedSize not persisted: {win_cfg!r}")
            self.assertIs(win_cfg.get("IsMaximized"), False, f"ProfileManager unexpectedly saved IsMaximized=True: {win_cfg!r}")
            saved_bounds = parse_vector4(win_cfg.get("PositionAndSize"))
            self.assertIsNotNone(saved_bounds)
            self.assertTrue(700 <= saved_bounds[2] <= 860, f"Unexpected saved width: {saved_bounds}")
            self.assertTrue(450 <= saved_bounds[3] <= 560, f"Unexpected saved height: {saved_bounds}")

        with spawn_client(self.ctx, isolated_home=isolated) as (proc2, bridge2):
            nav_start = bridge2.call("nav.current")
            main_after = next(w for w in nav_start["windows"] if w.get("isMain"))
            self.assertLess(
                main_after["size"]["width"],
                920,
                f"Persisted ProfileManager width not restored on startup (saved={win_cfg!r}): {main_after}",
            )
            self.assertLess(main_after["size"]["height"], 590, f"Persisted ProfileManager height not restored: {main_after}")

            login_bridge(bridge2, self.ctx, proc2, self.ctx.vault.engineer)
            det = bridge2.call("panels.status", {"action": "detach"})
            self.assertGreaterEqual(len(det.get("windows", [])), 2)
            settings_raw2 = json.loads((proc2.config_dir / "settings.json").read_text(encoding="utf-8"))
            ui_cfg2 = settings_raw2.get("UiConfig") or {}
            layout2 = ui_cfg2.get("WorkspaceLayout") or {}
            self.assertIs(layout2.get("StatusMinimalMode"), True)
            win_cfg2 = ((ui_cfg2.get("WindowSettings") or {}).get("Windows") or {}).get("ProfileManager") or {}
            self.assertIs(win_cfg2.get("HasSavedSize"), True)
            self.assertEqual(parse_vector4(win_cfg2.get("PositionAndSize"))[2:], saved_bounds[2:])

    @tier(3)
    @feature("F10")
    def test_t3_f3_x_f10_deleted_and_release_invariants_with_search_restore_purge(self) -> None:
        """Pair F3 x F10: Server deleted=False & hp.release invariants with client search, restore & purge."""
        dir_id, _, _ = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "t3_f3_f10"
        )
        fname = unique_name("rel_purge", ".txt")
        eid, vid = seed_entry_with_version(
            self.ctx.admin, dir_id, fname, self.ctx.vault.sample_types["txt"], b"release purge test\n"
        )
        review_id = int(
            self.ctx.admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid, "release_note": "T3 review"}],
            )
        )
        decision = self.ctx.admin.execute_kw(
            "hp.release.review", "reviewer_decision", [review_id, True, "T3 approved"]
        )
        release_id = int(decision["release_id"])
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            self.assertIs(bridge.call("pdm.delete", {"entry_ids": [eid]}).get("completedWithoutErrors"), True)

            active_hits = bridge.call("search.entries", {"file_name": fname, "deleted": False})
            self.assertEqual([h for h in active_hits if h.get("id") == eid], [])

            deleted_hits = bridge.call("search.entries", {"file_name": fname, "deleted": True})
            self.assertTrue(any(h.get("id") == eid for h in deleted_hits))

            self.assertIs(bridge.call("pdm.restore", {"directory_id": dir_id}).get("completedWithoutErrors"), True)
            restored_hits = bridge.call("search.entries", {"file_name": fname, "deleted": False})
            self.assertTrue(any(h.get("id") == eid for h in restored_hits))

            login_bridge(bridge, self.ctx, proc, self.ctx.vault.pdm_admin)
            purged = bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0)
            self.assertIs(purged.get("deleted"), True)

            self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.version", "search", [[("id", "=", vid)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.release", "search", [[("id", "=", release_id)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.release.review", "search", [[("id", "=", review_id)]]), [])

    @tier(3)
    @feature("F4")
    def test_t3_f4_x_f7_policy_lockdown_with_login_and_secret_redaction(self) -> None:
        """Pair F4 x F7: READONLY & NO_DESTRUCTIVE combined with login, config.get & logs.tail redaction."""
        eng_pw = self.ctx.vault.engineer.password
        # 1. NO_DESTRUCTIVE allows login while blocking destructive commands and redacting secrets
        with spawn_client(
            self.ctx,
            no_destructive=True,
            auto_login_user=self.ctx.vault.engineer,
        ) as (_, bridge):
            st = bridge.call("session.status")
            cfg = bridge.call("config.get")
            tail = bridge.call("logs.tail", {"lines": 300})
            self.assertNotIn(eng_pw, str(st))
            self.assertNotIn(eng_pw, str(cfg))
            self.assertNotIn(eng_pw, "\n".join(tail.get("lines") or []))
            assert_command_error(
                self,
                lambda: bridge.call("pdm.delete", {"entry_ids": [self.ctx.vault.sample_entries["clean"]]}),
                "disabled",
            )

        # 2. READONLY blocks session.login & settings.set while keeping config.get & logs.tail safe
        with spawn_client(self.ctx, read_only=True) as (_, bridge_ro):
            assert_command_error(
                self,
                lambda: bridge_ro.call("session.login", {"user": self.ctx.vault.engineer.login}),
                "disabled",
            )
            assert_command_error(
                self,
                lambda: bridge_ro.call("settings.set", {"key": "e2e_ro", "value": "1"}),
                "disabled",
            )
            cfg_ro = bridge_ro.call("config.get")
            self.assertNotIn(eng_pw, str(cfg_ro))
