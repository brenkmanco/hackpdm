"""Tier 4 real-world end-to-end workload scenarios (TEST_INFRA.md § 3.4)."""

from __future__ import annotations

from pathlib import Path

from tests.e2e.client._helpers import (
    KITBOT_SCREW_PARTS,
    KITBOT_SUBDIR,
    ClientE2ETestCase,
    assert_commands_error,
    assert_non_admin_purge_rejected,
    assert_png_screenshot,
    assert_read_only_file,
    assert_secrets_redacted,
    assert_writable_file,
    call_pdm_ok,
    login_bridge,
    make_large_payload_file,
    open_graph_with_root,
    run_responsive,
    safe_unlink,
    select_theme_preset,
    sha1_of_file,
    spawn_client,
    unique_name,
    wait_file_manager_idle,
)
from tests.e2e.harness.odoo_rpc import OdooRpcFault, b64_encode
from tests.e2e.harness.reporting import feature, tier


class TestScenariosTier4(ClientE2ETestCase):
    """Tier 4 real-world multi-step E2E scenarios 1–6."""

    @tier(4)
    @feature("F10")
    def test_scenario_1_engineer_cad_assembly_lifecycle(self) -> None:
        """Scenario 1: Multi-user CAD assembly get-latest, checkout, edit, commit, and sync."""
        kitbot_root = self.ctx.config.repo_root / KITBOT_SUBDIR
        bolt_v1_bytes, bolt_v2_bytes, plate_v1_bytes = (
            (kitbot_root / part).read_bytes() for part in KITBOT_SCREW_PARTS
        )

        dir_id, rel_path, tracked = self.isolated_folder("sc1_cad_collab")
        bolt_eid, bolt_vid = self.seed_managed_entry(
            dir_id, "sc1_bolt.sldprt", bolt_v1_bytes, type_key="sldprt", tracked_eids=tracked
        )
        _, plate_vid = self.seed_managed_entry(
            dir_id, "sc1_plate.sldprt", plate_v1_bytes, type_key="sldprt", tracked_eids=tracked
        )
        _, arm_vid = self.seed_managed_entry(
            dir_id, "sc1_arm.sldasm", b"arm v1\n", type_key="sldasm",
            tracked_eids=tracked, child_version_ids=[bolt_vid, plate_vid],
        )
        frame_eid, _ = self.seed_managed_entry(
            dir_id, "sc1_frame.sldasm", b"frame v1\n", type_key="sldasm",
            tracked_eids=tracked, child_version_ids=[arm_vid, bolt_vid],
        )

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc1, bridge1):
            seeded_frame = self.ctx.vault.sample_entries["frame.sldasm"]
            call_pdm_ok(self, bridge1, "pdm.get_latest", {"entry_ids": [seeded_frame]}, timeout=45.0)
            for fname in ("frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt"):
                assert_read_only_file(self, proc1.vault_dir / "Projects" / "Assembly" / fname)

            call_pdm_ok(self, bridge1, "pdm.get_latest", {"entry_ids": [frame_eid]})
            for fname in ("sc1_frame.sldasm", "sc1_arm.sldasm", "sc1_bolt.sldprt", "sc1_plate.sldprt"):
                assert_read_only_file(self, proc1.vault_dir / Path(rel_path) / fname)

            call_pdm_ok(self, bridge1, "pdm.checkout", {"entry_ids": [bolt_eid], "latest": True})
            bolt_path1 = proc1.vault_dir / Path(rel_path) / "sc1_bolt.sldprt"
            assert_writable_file(self, bolt_path1)
            bolt_path1.write_bytes(bolt_v2_bytes)
            call_pdm_ok(self, bridge1, "pdm.commit", {"paths": [str(bolt_path1)]}, timeout=45.0)

        # Engineer 2 refreshes File Manager and downloads updated bolt
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer2) as (proc2, bridge2):
            bridge2.call("file_manager.open_folder", {"path": rel_path}, timeout=30.0)
            bridge2.call("file_manager.refresh")
            wait_file_manager_idle(bridge2, timeout=25.0)
            call_pdm_ok(self, bridge2, "pdm.get_latest", {"entry_ids": [bolt_eid]})
            bolt_path2 = proc2.vault_dir / Path(rel_path) / "sc1_bolt.sldprt"
            assert_read_only_file(self, bolt_path2)
            self.assertEqual(bolt_path2.read_bytes(), bolt_v2_bytes)

    @tier(4)
    @feature("F10")
    def test_scenario_2_checkout_conflict_and_undo_checkout_preservation(self) -> None:
        """Scenario 2: Checkout conflict isolation + Undo Check Out preserving local edits."""
        dir_id, rel_path, tracked = self.isolated_folder("sc2_conflict")
        eid, _ = self.seed_managed_entry(dir_id, "sc2_bracket.txt", b"bracket v1\n", tracked_eids=tracked)
        eng2_sess = self.ctx.session_for("engineer2")

        with (
            spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc1, bridge1),
            spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer2) as (proc2, bridge2),
        ):
            call_pdm_ok(self, bridge1, "pdm.checkout", {"entry_ids": [eid], "latest": True})
            local1 = proc1.vault_dir / Path(rel_path) / "sc2_bracket.txt"
            edited = b"engineer1 uncommitted local edit\n"
            local1.write_bytes(edited)

            # Engineer2 client checkout & direct /jsonrpc hp.version.create must both fail
            bridge2.call("pdm.checkout", {"entry_ids": [eid], "latest": False}, raise_on_failure=False)
            self.assertEqual(
                self.ctx.admin.read_m2o_id("hp.entry", eid, "checkout_user"), self.ctx.vault.engineer.uid
            )
            with self.assertRaises(OdooRpcFault):
                eng2_sess.create(
                    "hp.version", {"entry_id": eid, "dir_id": dir_id, "file_contents": b64_encode(b"hijack")}
                )

            # Engineer1 Undo Check Out releases lock while preserving local edit writable
            call_pdm_ok(self, bridge1, "pdm.undo_checkout", {"entry_ids": [eid]})
            assert_writable_file(self, local1)
            self.assertEqual(local1.read_bytes(), edited)

            # Engineer2 now checks out cleanly
            call_pdm_ok(self, bridge2, "pdm.checkout", {"entry_ids": [eid], "latest": True})
            self.assertEqual(
                self.ctx.admin.read_m2o_id("hp.entry", eid, "checkout_user"), self.ctx.vault.engineer2.uid
            )
            assert_writable_file(self, proc2.vault_dir / Path(rel_path) / "sc2_bracket.txt")
            bridge2.call("pdm.undo_checkout", {"entry_ids": [eid]}, timeout=30.0)

    @tier(4)
    @feature("F9")
    def test_scenario_3_large_file_over_8mib_chunked_transfer_and_ui_stall(self) -> None:
        """Scenario 3: >8 MiB chunked upload/download + continuous <250ms UI responsiveness probe."""
        dir_id, rel_path, tracked = self.isolated_folder("sc3_large_8mib")
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            fname = unique_name("sc3_chunk", ".txt")
            dst = make_large_payload_file(proc.vault_dir / Path(rel_path), filename=fname, size_bytes=9_600_000)
            expected_sha1 = sha1_of_file(dst)
            self.assertGreater(dst.stat().st_size, 8 * 1024 * 1024)

            def _commit_and_download() -> dict:
                call_pdm_ok(self, bridge, "pdm.commit", {"paths": [str(dst)]}, timeout=120.0)
                eid, _ = self.find_managed_entry(dir_id, fname, tracked_eids=tracked)
                dst.unlink()
                return bridge.call("pdm.get_latest", {"entry_ids": [eid]}, timeout=120.0)

            dl_res, _ = run_responsive(
                self, bridge, _commit_and_download, desc=">8 MiB chunked transfer", check_errors=True
            )
            self.assertIs(dl_res.get("completedWithoutErrors"), True)
            assert_read_only_file(self, dst)
            self.assertEqual(sha1_of_file(dst), expected_sha1)

    @tier(4)
    @feature("F8")
    def test_scenario_4_dependency_graph_impact_analysis_and_theme_consistency(self) -> None:
        """Scenario 4: DependencyGraph Both mode + theme switches + Search detach + nav.back + screenshot."""
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            def _scenario_flow() -> dict:
                open_graph_with_root(bridge, arm_id, direction="Both")
                for palette_key, form_key in (("navy", "fancy"), ("light", "modern")):
                    select_theme_preset(bridge, palette_key, form_key)
                    self.assertEqual(bridge.call("nav.back")["page"], "DependencyGraphView")

                self.assertGreaterEqual(len(bridge.call("panels.search", {"action": "detach"})["windows"]), 2)
                bolt_hits = bridge.call("search.entries", {"file_name": "bolt.sldprt", "comparer": "ilike"})
                self.assertTrue(any(h.get("name") == "bolt.sldprt" for h in bolt_hits))
                bridge.call("panels.search", {"action": "close"})

                shown = bridge.vm_get("DependencyGraphViewModel", "ShownGraph")
                self.assertEqual(len(shown.get("Nodes", [])), 5)

                shot_path = proc.isolated_home / "sc4_graph.png"
                shot = bridge.call("ui.screenshot", {"save_path": str(shot_path), "include_data": True}, timeout=20.0)
                return {"shown": shown, "shot": shot, "shot_path": shot_path}

            res, _ = run_responsive(self, bridge, _scenario_flow, desc="Scenario 4")
            assert_png_screenshot(self, res["shot"], res["shot_path"], check_mime=True, check_dimensions=False)

    @tier(4)
    @feature("F10")
    def test_scenario_5_release_review_logical_delete_restore_and_admin_purge(self) -> None:
        """Scenario 5: Release review RBAC + logical delete/restore + admin permanent cascade purge."""
        dir_id, rel_path, tracked = self.isolated_folder("sc5_release_purge")
        eng_sess = self.ctx.session_for("engineer")
        pdm_adm_sess = self.ctx.session_for("pdm_admin")

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            local_file = proc.vault_dir / Path(rel_path) / unique_name("sc5_part", ".txt")
            local_file.parent.mkdir(parents=True, exist_ok=True)
            local_file.write_bytes(b"scenario 5 release part\n")
            call_pdm_ok(self, bridge, "pdm.commit", {"paths": [str(local_file)]}, timeout=45.0)
            eid, vid = self.find_managed_entry(dir_id, local_file.name, tracked_eids=tracked)

            # Non-admin engineer cannot create or approve release reviews; pdm_admin creates & approves
            eng_uid = self.ctx.vault.engineer.uid
            with self.assertRaises(OdooRpcFault):
                eng_sess.create(
                    "hp.release.review",
                    {"review_release_version_id": vid, "review_user_id": eng_uid, "release_note": "SC5 unauth"},
                )
            review_id = int(
                pdm_adm_sess.create(
                    "hp.release.review",
                    {"review_release_version_id": vid, "review_user_id": eng_uid, "release_note": "SC5 review"},
                )
            )
            with self.assertRaises(OdooRpcFault):
                eng_sess.execute_kw("hp.release.review", "reviewer_decision", [review_id, True, "self-approve"])

            decision = pdm_adm_sess.execute_kw(
                "hp.release.review", "reviewer_decision", [review_id, True, "Approved by pdm_admin"]
            )
            release_id = int(decision["release_id"])

            call_pdm_ok(self, bridge, "pdm.delete", {"entry_ids": [eid]})
            call_pdm_ok(self, bridge, "pdm.restore", {"directory_id": dir_id})
            assert_non_admin_purge_rejected(self, bridge, eid)

            login_bridge(bridge, self.ctx, proc, self.ctx.vault.pdm_admin)
            self.assertIs(bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0).get("deleted"), True)
            self.assert_records_absent(
                (("hp.entry", eid), ("hp.version", vid), ("hp.release", release_id), ("hp.release.review", review_id))
            )

    @tier(4)
    @feature("F4")
    def test_scenario_6_adversarial_security_and_automation_policy_lockdown(self) -> None:
        """Scenario 6: Unauth/viewer RPC attacks rejected + NO_DESTRUCTIVE lockdown + redaction."""
        viewer_sess = self.ctx.session_for("viewer")
        eng_sess = self.ctx.session_for("engineer")
        v = self.ctx.vault

        # 1 & 2. Unauthenticated, wrong-DB, and viewer privilege escalation probes
        rpc = self.ctx.rpc_client
        db_name = self.ctx.config.db_name
        forged_up = {"name": "forged", "total_size": 10, "received": 10, "state": "done", "token": "forged"}
        trav_entry = {"name": "../../etc/passwd", "dir_id": v.sub_dir_id, "type_id": v.sample_types["txt"]}
        for bad_call in (
            lambda: rpc.raw_jsonrpc("object", "execute_kw", [db_name, 0, "", "hp.entry", "search", [[]]]),
            lambda: rpc.raw_jsonrpc("common", "login", ["wrong_e2e_db", v.engineer.login, v.engineer.password]),
            lambda: viewer_sess.create("hp.upload", forged_up),
            lambda: viewer_sess.write("hp.version", v.sample_versions["arm.sldasm"], {"child_ids": [(6, 0, [])]}),
            lambda: viewer_sess.write("hp.settings", 1, {"char_value": ">=0.0.1"}),
            lambda: viewer_sess.create("hp.entry", trav_entry),
        ):
            with self.assertRaises(OdooRpcFault):
                bad_call()

        # Cross-user hp.record.staged isolation
        commit_id = int(
            eng_sess.create("hp.pdm.commit", {"name": unique_name("sc6_commit"), "node_by": v.sample_node_id})
        )
        staged_vals = {
            "committing_id": commit_id,
            "commit_id": commit_id,
            "target_model": "hp.entry",
            "payload": {"name": "staged_probe.txt"},
        }
        staged_id = int(eng_sess.create("hp.record.staged", staged_vals))
        self.addCleanup(
            lambda: (
                safe_unlink(self.ctx.admin, "hp.record.staged", [staged_id]),
                safe_unlink(self.ctx.admin, "hp.pdm.commit", [commit_id]),
            )
        )
        self.assertEqual(viewer_sess.search("hp.record.staged", [("id", "=", staged_id)]), [])

        # 3. Desktop client under NO_DESTRUCTIVE blocks destructive calls and redacts secrets
        with spawn_client(self.ctx, no_destructive=True, auto_login_user=v.engineer) as (_, bridge):
            clean_eid = v.sample_entries["clean"]
            assert_commands_error(
                self,
                bridge,
                (
                    ("pdm.delete", {"entry_ids": [clean_eid]}),
                    ("pdm.permanent_delete", {"entry_ids": [clean_eid]}),
                    ("odoo.unlink", {"model": "hp.entry", "ids": [clean_eid]}),
                    ("odoo.write", {"model": "hp.entry", "ids": [clean_eid], "values": {"name": "hacked"}}),
                    ("odoo.create", {"model": "hp.entry", "values": {"name": "hacked"}}),
                ),
                "disabled",
            )
            assert_secrets_redacted(self, bridge, v.engineer.password)
