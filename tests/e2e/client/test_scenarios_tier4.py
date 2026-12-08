"""Tier 4 real-world end-to-end workload scenarios (TEST_INFRA.md § 3.4)."""

from __future__ import annotations

from pathlib import Path

from tests.e2e.client._helpers import (
    KITBOT_SCREW_PARTS,
    KITBOT_SUBDIR,
    ClientE2ETestCase,
    make_large_payload_file,
    safe_unlink,
    sha1_of_file,
    unique_name,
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

        with self.spawn_client(role="engineer") as (proc1, bridge1):
            seeded_frame = self.ctx.vault.sample_entries["frame.sldasm"]
            self.pdm_ok("pdm.get_latest", {"entry_ids": [seeded_frame]}, bridge=bridge1, timeout=45.0)
            for fname in ("frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt"):
                self.assert_read_only(proc1.vault_dir / "Projects" / "Assembly" / fname)

            self.pdm_ok("pdm.get_latest", {"entry_ids": [frame_eid]}, bridge=bridge1)
            for fname in ("sc1_frame.sldasm", "sc1_arm.sldasm", "sc1_bolt.sldprt", "sc1_plate.sldprt"):
                self.assert_read_only(proc1.vault_dir / Path(rel_path) / fname)

            self.pdm_ok("pdm.checkout", {"entry_ids": [bolt_eid], "latest": True}, bridge=bridge1)
            bolt_path1 = proc1.vault_dir / Path(rel_path) / "sc1_bolt.sldprt"
            self.assert_writable(bolt_path1)
            bolt_path1.write_bytes(bolt_v2_bytes)
            self.pdm_ok("pdm.commit", {"paths": [str(bolt_path1)]}, bridge=bridge1, timeout=45.0)

        with self.spawn_client(role="engineer2") as (proc2, bridge2):
            bridge2.call("file_manager.open_folder", {"path": rel_path}, timeout=30.0)
            bridge2.call("file_manager.refresh")
            self.wait_fm_idle(bridge=bridge2, timeout=25.0)
            self.pdm_ok("pdm.get_latest", {"entry_ids": [bolt_eid]}, bridge=bridge2)
            bolt_path2 = proc2.vault_dir / Path(rel_path) / "sc1_bolt.sldprt"
            self.assert_read_only(bolt_path2)
            self.assertEqual(bolt_path2.read_bytes(), bolt_v2_bytes)

    @tier(4)
    @feature("F10")
    def test_scenario_2_checkout_conflict_and_undo_checkout_preservation(self) -> None:
        """Scenario 2: Checkout conflict isolation + Undo Check Out preserving local edits."""
        dir_id, rel_path, tracked = self.isolated_folder("sc2_conflict")
        eid, _ = self.seed_managed_entry(dir_id, "sc2_bracket.txt", b"bracket v1\n", tracked_eids=tracked)
        eng2_sess = self.ctx.session_for("engineer2")

        with (
            self.spawn_client(role="engineer") as (proc1, bridge1),
            self.spawn_client(role="engineer2") as (proc2, bridge2),
        ):
            self.pdm_ok("pdm.checkout", {"entry_ids": [eid], "latest": True}, bridge=bridge1)
            local1 = proc1.vault_dir / Path(rel_path) / "sc2_bracket.txt"
            edited = b"engineer1 uncommitted local edit\n"
            local1.write_bytes(edited)

            bridge2.call("pdm.checkout", {"entry_ids": [eid], "latest": False}, raise_on_failure=False)
            self.assertEqual(self.ctx.admin.read_m2o_id("hp.entry", eid, "checkout_user"), self.ctx.vault.engineer.uid)
            with self.assertRaises(OdooRpcFault):
                eng2_sess.create(
                    "hp.version", {"entry_id": eid, "dir_id": dir_id, "file_contents": b64_encode(b"hijack")}
                )

            self.pdm_ok("pdm.undo_checkout", {"entry_ids": [eid]}, bridge=bridge1)
            self.assert_writable(local1)
            self.assertEqual(local1.read_bytes(), edited)

            self.pdm_ok("pdm.checkout", {"entry_ids": [eid], "latest": True}, bridge=bridge2)
            self.assertEqual(self.ctx.admin.read_m2o_id("hp.entry", eid, "checkout_user"), self.ctx.vault.engineer2.uid)
            self.assert_writable(proc2.vault_dir / Path(rel_path) / "sc2_bracket.txt")
            bridge2.call("pdm.undo_checkout", {"entry_ids": [eid]}, timeout=30.0)

    @tier(4)
    @feature("F9")
    def test_scenario_3_large_file_over_8mib_chunked_transfer_and_ui_stall(self) -> None:
        """Scenario 3: >8 MiB chunked upload/download + continuous <250ms UI responsiveness probe."""
        dir_id, rel_path, tracked = self.isolated_folder("sc3_large_8mib")
        with self.spawn_client(role="engineer") as (proc, bridge):
            fname = unique_name("sc3_chunk", ".txt")
            dst = make_large_payload_file(proc.vault_dir / Path(rel_path), filename=fname, size_bytes=9_600_000)
            expected_sha1 = sha1_of_file(dst)
            self.assertGreater(dst.stat().st_size, 8 * 1024 * 1024)

            def _commit_and_download() -> dict:
                self.pdm_ok("pdm.commit", {"paths": [str(dst)]}, bridge=bridge, timeout=120.0)
                eid, _ = self.find_managed_entry(dir_id, fname, tracked_eids=tracked)
                dst.unlink()
                return bridge.call("pdm.get_latest", {"entry_ids": [eid]}, timeout=120.0)

            dl_res, _ = self.run_responsive(
                _commit_and_download, bridge=bridge, desc=">8 MiB chunked transfer", check_errors=True
            )
            self.assertIs(dl_res.get("completedWithoutErrors"), True)
            self.assert_read_only(dst)
            self.assertEqual(sha1_of_file(dst), expected_sha1)

    @tier(4)
    @feature("F8")
    def test_scenario_4_dependency_graph_impact_analysis_and_theme_consistency(self) -> None:
        """Scenario 4: DependencyGraph Both mode + theme switches + Search detach + nav.back + screenshot."""
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        with self.spawn_client(role="engineer") as (proc, bridge):
            def _scenario_flow() -> dict:
                self.open_graph(arm_id, direction="Both", bridge=bridge)
                for palette_key, form_key in (("navy", "fancy"), ("light", "modern")):
                    self.select_theme(palette_key, form_key, bridge=bridge)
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

            res, _ = self.run_responsive(_scenario_flow, bridge=bridge, desc="Scenario 4")
            self.assert_png_screenshot(res["shot"], res["shot_path"], check_mime=True, check_dimensions=False)

    @tier(4)
    @feature("F10")
    def test_scenario_5_release_review_logical_delete_restore_and_admin_purge(self) -> None:
        """Scenario 5: Release review RBAC + logical delete/restore + admin permanent cascade purge."""
        dir_id, rel_path, tracked = self.isolated_folder("sc5_release_purge")
        eng_sess = self.ctx.session_for("engineer")
        pdm_adm_sess = self.ctx.session_for("pdm_admin")

        with self.spawn_client(role="engineer") as (proc, bridge):
            local_file = proc.vault_dir / Path(rel_path) / unique_name("sc5_part", ".txt")
            local_file.parent.mkdir(parents=True, exist_ok=True)
            local_file.write_bytes(b"scenario 5 release part\n")
            self.pdm_ok("pdm.commit", {"paths": [str(local_file)]}, bridge=bridge, timeout=45.0)
            eid, vid = self.find_managed_entry(dir_id, local_file.name, tracked_eids=tracked)

            eng_uid = self.ctx.vault.engineer.uid
            with self.assertRaises(OdooRpcFault):
                eng_sess.create(
                    "hp.release.review",
                    {"review_release_version_id": vid, "review_user_id": eng_uid, "release_note": "SC5 unauth"},
                )
            review_id = int(pdm_adm_sess.create(
                "hp.release.review",
                {"review_release_version_id": vid, "review_user_id": eng_uid, "release_note": "SC5 review"},
            ))
            with self.assertRaises(OdooRpcFault):
                eng_sess.execute_kw("hp.release.review", "reviewer_decision", [review_id, True, "self-approve"])

            decision = pdm_adm_sess.execute_kw(
                "hp.release.review", "reviewer_decision", [review_id, True, "Approved by pdm_admin"]
            )
            release_id = int(decision["release_id"])

            self.pdm_ok("pdm.delete", {"entry_ids": [eid]}, bridge=bridge)
            self.pdm_ok("pdm.restore", {"directory_id": dir_id}, bridge=bridge)
            self.assert_non_admin_purge_rejected(eid, bridge=bridge)

            self.admin_purge_and_verify(
                eid,
                (("hp.entry", eid), ("hp.version", vid), ("hp.release", release_id), ("hp.release.review", review_id)),
                bridge=bridge, proc=proc,
            )

    @tier(4)
    @feature("F4")
    def test_scenario_6_adversarial_security_and_automation_policy_lockdown(self) -> None:
        """Scenario 6: Unauth/viewer RPC attacks rejected + NO_DESTRUCTIVE lockdown + redaction."""
        viewer_sess = self.ctx.session_for("viewer")
        eng_sess = self.ctx.session_for("engineer")
        v = self.ctx.vault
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

        commit_id = int(
            eng_sess.create("hp.pdm.commit", {"name": unique_name("sc6_commit"), "node_by": v.sample_node_id})
        )
        staged_id = int(eng_sess.create("hp.record.staged", {
            "committing_id": commit_id, "commit_id": commit_id,
            "target_model": "hp.entry", "payload": {"name": "staged_probe.txt"},
        }))
        self.addCleanup(
            lambda: (
                safe_unlink(self.ctx.admin, "hp.record.staged", [staged_id]),
                safe_unlink(self.ctx.admin, "hp.pdm.commit", [commit_id]),
            )
        )
        self.assertEqual(viewer_sess.search("hp.record.staged", [("id", "=", staged_id)]), [])

        with self.spawn_client(no_destructive=True, role="engineer") as (_, bridge):
            clean_eid = v.sample_entries["clean"]
            self.assert_cmds_error((
                ("pdm.delete", {"entry_ids": [clean_eid]}),
                ("pdm.permanent_delete", {"entry_ids": [clean_eid]}),
                ("odoo.unlink", {"model": "hp.entry", "ids": [clean_eid]}),
                ("odoo.write", {"model": "hp.entry", "ids": [clean_eid], "values": {"name": "hacked"}}),
                ("odoo.create", {"model": "hp.entry", "values": {"name": "hacked"}}),
            ), "disabled", bridge=bridge)
            self.assert_secrets_redacted(v.engineer.password, bridge=bridge)
