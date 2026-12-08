"""Tier 3 pairwise combinatorial E2E tests across client & server feature boundaries."""

from __future__ import annotations

from pathlib import Path
import time

from tests.e2e.client._helpers import (
    ClientE2ETestCase,
    approve_release_review,
    find_x11_window,
    parse_vector4,
    resize_x11_window,
    seed_bulk_entries,
    unique_name,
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

        with self.spawn_client(role="viewer") as (proc, bridge):
            self.pdm_ok("pdm.get_latest", {"entry_ids": [eid]}, bridge=bridge)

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
            self.assertEqual(created_by_viewer, 0, f"Viewer must not create hp.entry via pdm.commit: {cm_viewer!r}")

            del_viewer = bridge.call("pdm.delete", {"entry_ids": [eid]}, raise_on_failure=False)
            self.assertEqual(
                self.ctx.admin.read_field("hp.entry", eid, "deleted"), False,
                f"Viewer must not delete entry: {del_viewer!r}",
            )

            self.login_as("engineer", bridge=bridge, proc=proc)
            self.pdm_ok("pdm.checkout", {"entry_ids": [eid], "latest": True}, bridge=bridge)
            local_file = proc.vault_dir / Path(rel_path) / fname
            local_file.write_bytes(b"rbac pairwise v2 by engineer\n")
            self.pdm_ok("pdm.commit", {"paths": [str(local_file)]}, bridge=bridge, timeout=45.0)
            self.pdm_ok("pdm.delete", {"entry_ids": [eid]}, bridge=bridge)
            self.pdm_ok("pdm.restore", {"directory_id": dir_id}, bridge=bridge)

            self.assert_non_admin_purge_rejected(eid, bridge=bridge)
            self.assertEqual(self.ctx.admin.search("hp.entry", [("id", "=", eid)]), [eid])
            self.admin_purge_and_verify(eid, (("hp.entry", eid), ("hp.version", vid)), bridge=bridge, proc=proc)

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

        with self.spawn_client(role="engineer") as (_, bridge):
            bridge.subscribe("")
            try:
                def _workload() -> tuple[dict, bool, dict]:
                    opened = bridge.call(
                        "file_manager.open_folder", {"path": bulk_rel_path, "timeout_ms": 60000}, timeout=65.0
                    )
                    bridge.call("file_manager.refresh")
                    self.wait_fm_idle(bridge=bridge, timeout=30.0)
                    req_id, fut = bridge.call_async("pdm.get_latest", {"directory_id": bulk_dir_id}, timeout=60.0)
                    bridge.wait_event(lambda e: e.get("kind") == "operation.started", timeout=15.0)
                    return opened, bridge.cancel(req_id), fut.result(timeout=20.0)

                (opened, cancelled, cancel_res), _ = self.run_responsive(_workload, bridge=bridge, desc="F4xF9 cancel")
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
        with self.spawn_client(role="engineer") as (proc, bridge):
            self.open_graph(arm_id, direction="Both", bridge=bridge)
            self.select_theme("navy", "fancy", bridge=bridge)

            eng2 = self.ctx.vault.engineer2
            self.login_as(eng2, bridge=bridge, proc=proc)
            st = bridge.call("session.status")
            self.assertEqual((st.get("server") or {}).get("user"), eng2.login)
            self.assertEqual(st.get("uid"), eng2.uid)

            self.open_graph(arm_id, direction="Both", bridge=bridge)
            self.assertEqual(len(bridge.vm_get("DependencyGraphViewModel", "ShownGraph").get("Nodes", [])), 5)

    @tier(3)
    @feature("F5")
    def test_t3_f5_x_f6_detached_panels_and_window_size_persist_across_restart(self) -> None:
        """Pair F5 x F6: Detached panels & minimal mode + window size persist across restart."""
        isolated = self.ctx.config.artifacts_dir / unique_name("t3_f5_f6_home")
        with self.spawn_client(isolated_home=isolated) as (proc, bridge):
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

            self.login_as("engineer", bridge=bridge, proc=proc)
            bridge.call("nav.go", {"page": "HackFileManager"})
            for panel in ("panels.status", "panels.search"):
                bridge.call(panel, {"action": "detach"})
                bridge.call(panel, {"action": "minimal"})

            self.assertTrue(proc.stop(timeout=10.0, prefer_wm_close=True).clean_exit)

            ui_cfg = self.read_settings(proc).get("UiConfig") or {}
            layout = ui_cfg.get("WorkspaceLayout") or {}
            self.assertIs(layout.get("StatusMinimalMode"), True)
            self.assertIs(layout.get("SearchMinimalMode"), True)

            win_cfg = ((ui_cfg.get("WindowSettings") or {}).get("Windows") or {}).get("ProfileManager") or {}
            self.assertIs(win_cfg.get("HasSavedSize"), True, f"ProfileManager HasSavedSize not persisted: {win_cfg!r}")
            self.assertIs(win_cfg.get("IsMaximized"), False, f"ProfileManager saved IsMaximized=True: {win_cfg!r}")
            saved_bounds = parse_vector4(win_cfg.get("PositionAndSize"))
            self.assertIsNotNone(saved_bounds)
            self.assertTrue(700 <= saved_bounds[2] <= 860, f"Unexpected saved width: {saved_bounds}")
            self.assertTrue(450 <= saved_bounds[3] <= 560, f"Unexpected saved height: {saved_bounds}")

        with self.spawn_client(isolated_home=isolated) as (proc2, bridge2):
            main_after = next(w for w in bridge2.call("nav.current")["windows"] if w.get("isMain"))
            self.assertLess(
                main_after["size"]["width"], 920,
                f"Persisted width not restored: {main_after} (saved={win_cfg!r})",
            )
            self.assertLess(main_after["size"]["height"], 590, f"Persisted height not restored: {main_after}")

            self.login_as("engineer", bridge=bridge2, proc=proc2)
            self.assertGreaterEqual(len(bridge2.call("panels.status", {"action": "detach"}).get("windows", [])), 2)
            ui_cfg2 = self.read_settings(proc2).get("UiConfig") or {}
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

        with self.spawn_client(role="engineer") as (proc, bridge):
            def _search_ids(deleted: bool) -> list[int]:
                return [h.get("id") for h in bridge.call("search.entries", {"file_name": fname, "deleted": deleted})]

            self.pdm_ok("pdm.delete", {"entry_ids": [eid]}, bridge=bridge)
            self.assertNotIn(eid, _search_ids(False))
            self.assertIn(eid, _search_ids(True))
            self.pdm_ok("pdm.restore", {"directory_id": dir_id}, bridge=bridge)
            self.assertIn(eid, _search_ids(False))

            self.admin_purge_and_verify(
                eid,
                (("hp.entry", eid), ("hp.version", vid), ("hp.release", release_id), ("hp.release.review", review_id)),
                bridge=bridge, proc=proc,
            )

    @tier(3)
    @feature("F4")
    def test_t3_f4_x_f7_policy_lockdown_with_login_and_secret_redaction(self) -> None:
        """Pair F4 x F7: READONLY & NO_DESTRUCTIVE combined with login, config.get & logs.tail redaction."""
        eng_pw = self.ctx.vault.engineer.password
        with self.spawn_client(no_destructive=True, role="engineer") as (_, bridge):
            self.assert_secrets_redacted(eng_pw, bridge=bridge)
            clean_eid = self.ctx.vault.sample_entries["clean"]
            self.assert_cmd_error(lambda: bridge.call("pdm.delete", {"entry_ids": [clean_eid]}), "disabled")

        with self.spawn_client(read_only=True) as (_, bridge_ro):
            self.assert_cmds_error((
                ("session.login", {"user": self.ctx.vault.engineer.login}),
                ("settings.set", {"key": "e2e_ro", "value": "1"}),
            ), "disabled", bridge=bridge_ro)
            self.assertNotIn(eng_pw, str(bridge_ro.call("config.get")))
