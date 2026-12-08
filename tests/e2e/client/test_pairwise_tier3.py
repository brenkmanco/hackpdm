"""Tier 3 pairwise combinatorial E2E tests across client & server feature boundaries."""

from __future__ import annotations

from pathlib import Path
import time

from tests.e2e.client._helpers import (
    ClientE2ETestCase,
    approve_release_review,
    assert_command_error,
    assert_commands_error,
    assert_non_admin_purge_rejected,
    assert_secrets_redacted,
    call_pdm_ok,
    find_x11_window,
    login_bridge,
    open_graph_with_root,
    parse_vector4,
    read_settings_json,
    resize_x11_window,
    run_responsive,
    seed_bulk_entries,
    select_theme_preset,
    spawn_client,
    unique_name,
    wait_file_manager_idle,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestPairwiseTier3(ClientE2ETestCase):
    """Tier 3 cross-feature pairwise interaction tests."""

    @tier(3)
    @feature("F10")
    def test_t3_f2_x_f10_rbac_roles_live_pdm_operations(self) -> None:
        """Pair F2 x F10: RBAC roles executing live client PDM operations."""
        dir_id, rel_path, tracked = self.isolated_folder("t3_f2_f10")
        fname = unique_name("rbac_part", ".txt")
        eid, vid = self.seed_managed_entry(dir_id, fname, b"rbac pairwise v1\n", tracked_eids=tracked)

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.viewer) as (proc, bridge):
            # Viewer can Get Latest, but cannot checkout, commit, or delete
            call_pdm_ok(self, bridge, "pdm.get_latest", {"entry_ids": [eid]})

            co_viewer = bridge.call("pdm.checkout", {"entry_ids": [eid], "latest": False}, raise_on_failure=False)
            self.assertFalse(
                self.ctx.admin.read_field("hp.entry", eid, "checkout_user"),
                f"Viewer must not check out entry: {co_viewer!r}",
            )

            viewer_fname = unique_name("viewer_new", ".txt")
            viewer_local = proc.vault_dir / Path(rel_path) / viewer_fname
            viewer_local.parent.mkdir(parents=True, exist_ok=True)
            viewer_local.write_text("viewer commit attempt", encoding="utf-8")
            cm_viewer = bridge.call("pdm.commit", {"paths": [str(viewer_local)]}, raise_on_failure=False)
            if cm_viewer.get("ok"):
                val = cm_viewer["value"]
                self.assertTrue(val.get("hadErrors") or not val.get("completedWithoutErrors"))
            created_by_viewer = self.ctx.admin.execute_kw(
                "hp.entry", "search_count", [[("name", "=", viewer_fname), ("dir_id", "=", dir_id)]]
            )
            self.assertEqual(
                created_by_viewer,
                0,
                f"Viewer must not create hp.entry on Odoo via pdm.commit: {cm_viewer!r}",
            )

            del_viewer = bridge.call("pdm.delete", {"entry_ids": [eid]}, raise_on_failure=False)
            self.assertEqual(
                self.ctx.admin.read_field("hp.entry", eid, "deleted"),
                False,
                f"Viewer must not delete entry: {del_viewer!r}",
            )

            # Switch to engineer: checkout, commit v2, delete & restore succeed; permanent_delete fails
            login_bridge(bridge, self.ctx, proc, self.ctx.vault.engineer)
            call_pdm_ok(self, bridge, "pdm.checkout", {"entry_ids": [eid], "latest": True})
            local_file = proc.vault_dir / Path(rel_path) / fname
            local_file.write_bytes(b"rbac pairwise v2 by engineer\n")
            call_pdm_ok(self, bridge, "pdm.commit", {"paths": [str(local_file)]}, timeout=45.0)
            call_pdm_ok(self, bridge, "pdm.delete", {"entry_ids": [eid]})
            call_pdm_ok(self, bridge, "pdm.restore", {"directory_id": dir_id})

            assert_non_admin_purge_rejected(self, bridge, eid)
            self.assertEqual(self.ctx.admin.search("hp.entry", [("id", "=", eid)]), [eid])

            # Switch to pdm_admin: permanent_delete succeeds
            login_bridge(bridge, self.ctx, proc, self.ctx.vault.pdm_admin)
            self.assertIs(bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0).get("deleted"), True)
            self.assert_records_absent((("hp.entry", eid), ("hp.version", vid)))

    @tier(3)
    @feature("F9")
    def test_t3_f4_x_f9_events_and_cancel_during_async_filemanager_load(self) -> None:
        """Pair F4 x F9: Automation events.subscribe + $/cancelRequest cancelling in-flight PDM/FM work."""
        bulk_dir_id, bulk_rel_path, tracked = self.isolated_folder("t3_f4_f9_bulk")
        tracked.extend(
            seed_bulk_entries(
                self.ctx.admin, bulk_dir_id, self.ctx.vault.sample_types["txt"], count=150, prefix="t3_cancel"
            )
        )

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (_, bridge):
            bridge.subscribe("")
            try:
                def _workload() -> tuple[dict, bool, dict]:
                    opened = bridge.call(
                        "file_manager.open_folder", {"path": bulk_rel_path, "timeout_ms": 60000}, timeout=65.0
                    )
                    bridge.call("file_manager.refresh")
                    wait_file_manager_idle(bridge, timeout=30.0)
                    req_id, fut = bridge.call_async("pdm.get_latest", {"directory_id": bulk_dir_id}, timeout=60.0)
                    bridge.wait_event(lambda e: e.get("kind") == "operation.started", timeout=15.0)
                    return opened, bridge.cancel(req_id), fut.result(timeout=20.0)

                (opened, cancelled, cancel_res), _ = run_responsive(self, bridge, _workload, desc="F4xF9 cancel")
                self.assertIs(opened.get("loaded"), True)
                self.assertEqual(opened.get("entryCount"), 150)
                self.assertIs(cancelled, True, "Expected $/cancelRequest to cancel in-flight pdm.get_latest")
                self.assertIs(cancel_res.get("ok"), False)
                self.assertEqual((cancel_res.get("error") or {}).get("code"), "cancelled")

                ev = bridge.wait_event(lambda e: e.get("kind") == "operation.completed", timeout=10.0)
                self.assertIs((ev.get("payload") or {}).get("WasCancelled"), True)
            finally:
                bridge.unsubscribe()

    @tier(3)
    @feature("F8")
    def test_t3_f7_x_f8_account_switch_and_theme_switch_on_active_graph(self) -> None:
        """Pair F7 x F8: Account switching + theme/form switching on active DependencyGraph (N-01)."""
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            open_graph_with_root(bridge, arm_id, direction="Both")
            select_theme_preset(bridge, "navy", "fancy")

            # Switch account to engineer2 and reload DependencyGraph
            eng2 = self.ctx.vault.engineer2
            login_bridge(bridge, self.ctx, proc, eng2)
            st = bridge.call("session.status")
            self.assertEqual((st.get("server") or {}).get("user"), eng2.login)
            self.assertEqual(st.get("uid"), eng2.uid)

            open_graph_with_root(bridge, arm_id, direction="Both")
            self.assertEqual(len(bridge.vm_get("DependencyGraphViewModel", "ShownGraph").get("Nodes", [])), 5)

    @tier(3)
    @feature("F5")
    def test_t3_f5_x_f6_detached_panels_and_window_size_persist_across_restart(self) -> None:
        """Pair F5 x F6: Detached panels & minimal mode + window size persist across restart."""
        isolated = self.ctx.config.artifacts_dir / unique_name("t3_f5_f6_home")
        with spawn_client(self.ctx, isolated_home=isolated) as (proc, bridge):
            time.sleep(0.45)  # allow WindowStateTracker.ProgrammaticSuppressMs (250ms) to expire
            pm_xid = wait_until(
                lambda: find_x11_window(proc, "Profile Manager"), timeout=8.0, desc="Profile Manager X11 window mapped"
            )
            self.assertTrue(resize_x11_window(proc, pm_xid, 780, 500), "Failed to resize Profile Manager X11 window")

            def _is_resized() -> bool:
                main_w = next((w for w in bridge.call("nav.current")["windows"] if w.get("isMain")), None)
                return main_w is not None and main_w["size"]["width"] < 900 and main_w["size"]["height"] < 580

            wait_until(_is_resized, timeout=6.0, desc="Profile Manager window resized via X11")
            time.sleep(0.4)  # allow WindowStateTracker SaveDebounceMs (250ms) to capture

            login_bridge(bridge, self.ctx, proc, self.ctx.vault.engineer)
            bridge.call("nav.go", {"page": "HackFileManager"})
            for panel in ("panels.status", "panels.search"):
                bridge.call(panel, {"action": "detach"})
                bridge.call(panel, {"action": "minimal"})

            self.assertTrue(proc.stop(timeout=10.0, prefer_wm_close=True).clean_exit)

            ui_cfg = read_settings_json(proc).get("UiConfig") or {}
            layout = ui_cfg.get("WorkspaceLayout") or {}
            self.assertIs(layout.get("StatusMinimalMode"), True)
            self.assertIs(layout.get("SearchMinimalMode"), True)

            win_cfg = ((ui_cfg.get("WindowSettings") or {}).get("Windows") or {}).get("ProfileManager") or {}
            self.assertIs(win_cfg.get("HasSavedSize"), True, f"ProfileManager HasSavedSize not persisted: {win_cfg!r}")
            self.assertIs(
                win_cfg.get("IsMaximized"), False, f"ProfileManager unexpectedly saved IsMaximized=True: {win_cfg!r}"
            )
            saved_bounds = parse_vector4(win_cfg.get("PositionAndSize"))
            self.assertIsNotNone(saved_bounds)
            self.assertTrue(700 <= saved_bounds[2] <= 860, f"Unexpected saved width: {saved_bounds}")
            self.assertTrue(450 <= saved_bounds[3] <= 560, f"Unexpected saved height: {saved_bounds}")

        with spawn_client(self.ctx, isolated_home=isolated) as (proc2, bridge2):
            main_after = next(w for w in bridge2.call("nav.current")["windows"] if w.get("isMain"))
            self.assertLess(
                main_after["size"]["width"], 920, f"Persisted width not restored (saved={win_cfg!r}): {main_after}"
            )
            self.assertLess(main_after["size"]["height"], 590, f"Persisted height not restored: {main_after}")

            login_bridge(bridge2, self.ctx, proc2, self.ctx.vault.engineer)
            self.assertGreaterEqual(len(bridge2.call("panels.status", {"action": "detach"}).get("windows", [])), 2)
            ui_cfg2 = read_settings_json(proc2).get("UiConfig") or {}
            self.assertIs((ui_cfg2.get("WorkspaceLayout") or {}).get("StatusMinimalMode"), True)
            win_cfg2 = ((ui_cfg2.get("WindowSettings") or {}).get("Windows") or {}).get("ProfileManager") or {}
            self.assertIs(win_cfg2.get("HasSavedSize"), True)
            self.assertEqual(parse_vector4(win_cfg2.get("PositionAndSize"))[2:], saved_bounds[2:])

    @tier(3)
    @feature("F10")
    def test_t3_f3_x_f10_deleted_and_release_invariants_with_search_restore_purge(self) -> None:
        """Pair F3 x F10: Server deleted=False & hp.release invariants with client search, restore & purge."""
        dir_id, _, tracked = self.isolated_folder("t3_f3_f10")
        fname = unique_name("rel_purge", ".txt")
        eid, vid = self.seed_managed_entry(dir_id, fname, b"release purge test\n", tracked_eids=tracked)
        review_id, release_id = approve_release_review(
            self.ctx.admin, vid, self.ctx.vault.engineer.uid, note="T3 approved", release_note="T3 review"
        )

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            def _search_ids(deleted: bool) -> list[int]:
                return [h.get("id") for h in bridge.call("search.entries", {"file_name": fname, "deleted": deleted})]

            call_pdm_ok(self, bridge, "pdm.delete", {"entry_ids": [eid]})
            self.assertNotIn(eid, _search_ids(False))
            self.assertIn(eid, _search_ids(True))

            call_pdm_ok(self, bridge, "pdm.restore", {"directory_id": dir_id})
            self.assertIn(eid, _search_ids(False))

            login_bridge(bridge, self.ctx, proc, self.ctx.vault.pdm_admin)
            self.assertIs(bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0).get("deleted"), True)
            self.assert_records_absent(
                (("hp.entry", eid), ("hp.version", vid), ("hp.release", release_id), ("hp.release.review", review_id))
            )

    @tier(3)
    @feature("F4")
    def test_t3_f4_x_f7_policy_lockdown_with_login_and_secret_redaction(self) -> None:
        """Pair F4 x F7: READONLY & NO_DESTRUCTIVE combined with login, config.get & logs.tail redaction."""
        eng_pw = self.ctx.vault.engineer.password
        with spawn_client(self.ctx, no_destructive=True, auto_login_user=self.ctx.vault.engineer) as (_, bridge):
            assert_secrets_redacted(self, bridge, eng_pw)
            clean_eid = self.ctx.vault.sample_entries["clean"]
            assert_command_error(self, lambda: bridge.call("pdm.delete", {"entry_ids": [clean_eid]}), "disabled")

        with spawn_client(self.ctx, read_only=True) as (_, bridge_ro):
            assert_commands_error(
                self,
                bridge_ro,
                (
                    ("session.login", {"user": self.ctx.vault.engineer.login}),
                    ("settings.set", {"key": "e2e_ro", "value": "1"}),
                ),
                "disabled",
            )
            self.assertNotIn(eng_pw, str(bridge_ro.call("config.get")))
