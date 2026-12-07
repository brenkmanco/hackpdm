"""Tier 4 real-world end-to-end workload scenarios (TEST_INFRA.md § 3.4)."""

from __future__ import annotations

import base64
from pathlib import Path
import unittest

from tests.e2e.client._helpers import (
    KITBOT_SCREW_PARTS,
    KITBOT_SUBDIR,
    assert_command_error,
    assert_read_only_file,
    assert_writable_file,
    create_isolated_server_folder,
    get_e2e_context,
    login_bridge,
    make_large_payload_file,
    safe_permanent_delete,
    safe_unlink,
    seed_entry_with_version,
    sha1_of_file,
    spawn_client,
    unique_name,
    wait_file_manager_idle,
    wait_graph_idle,
    wait_until,
)
from tests.e2e.harness.odoo_rpc import OdooRpcFault
from tests.e2e.harness.reporting import feature, tier


class TestScenariosTier4(unittest.TestCase):
    """Tier 4 real-world multi-step E2E scenarios 1–6."""

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()

    @tier(4)
    @feature("F10")
    def test_scenario_1_engineer_cad_assembly_lifecycle(self) -> None:
        """Scenario 1: Multi-user CAD assembly get-latest, checkout, edit, commit, and sync."""
        kitbot_root = self.ctx.config.repo_root / KITBOT_SUBDIR
        bolt_v1_bytes = (kitbot_root / KITBOT_SCREW_PARTS[0]).read_bytes()
        bolt_v2_bytes = (kitbot_root / KITBOT_SCREW_PARTS[1]).read_bytes()
        plate_v1_bytes = (kitbot_root / KITBOT_SCREW_PARTS[2]).read_bytes()

        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "sc1_cad_collab"
        )
        bolt_eid, bolt_vid = seed_entry_with_version(
            self.ctx.admin, dir_id, "sc1_bolt.sldprt", self.ctx.vault.sample_types["sldprt"], bolt_v1_bytes
        )
        plate_eid, plate_vid = seed_entry_with_version(
            self.ctx.admin, dir_id, "sc1_plate.sldprt", self.ctx.vault.sample_types["sldprt"], plate_v1_bytes
        )
        arm_eid, arm_vid = seed_entry_with_version(
            self.ctx.admin,
            dir_id,
            "sc1_arm.sldasm",
            self.ctx.vault.sample_types["sldasm"],
            b"arm v1\n",
            child_version_ids=[bolt_vid, plate_vid],
        )
        frame_eid, _ = seed_entry_with_version(
            self.ctx.admin,
            dir_id,
            "sc1_frame.sldasm",
            self.ctx.vault.sample_types["sldasm"],
            b"frame v1\n",
            child_version_ids=[arm_vid, bolt_vid],
        )
        all_eids = [frame_eid, arm_eid, plate_eid, bolt_eid]
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, all_eids), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc1, bridge1):
            # Also verify seeded frame.sldasm transitive download works
            seeded_gl = bridge1.call(
                "pdm.get_latest",
                {"entry_ids": [self.ctx.vault.sample_entries["frame.sldasm"]]},
                timeout=45.0,
            )
            self.assertIs(seeded_gl.get("completedWithoutErrors"), True)
            for fname in ("frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt"):
                assert_read_only_file(self, proc1.vault_dir / "Projects" / "Assembly" / fname)

            # Isolated collaboration assembly lifecycle
            gl1 = bridge1.call("pdm.get_latest", {"entry_ids": [frame_eid]}, timeout=30.0)
            self.assertIs(gl1.get("completedWithoutErrors"), True)
            for fname in ("sc1_frame.sldasm", "sc1_arm.sldasm", "sc1_bolt.sldprt", "sc1_plate.sldprt"):
                assert_read_only_file(self, proc1.vault_dir / Path(rel_path) / fname)

            co1 = bridge1.call("pdm.checkout", {"entry_ids": [bolt_eid], "latest": True}, timeout=30.0)
            self.assertIs(co1.get("completedWithoutErrors"), True)
            bolt_path1 = proc1.vault_dir / Path(rel_path) / "sc1_bolt.sldprt"
            assert_writable_file(self, bolt_path1)

            v2_bytes = bolt_v2_bytes
            bolt_path1.write_bytes(v2_bytes)
            cm1 = bridge1.call("pdm.commit", {"paths": [str(bolt_path1)]}, timeout=45.0)
            self.assertIs(cm1.get("completedWithoutErrors"), True)

        # Engineer 2 refreshes File Manager and downloads updated bolt
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer2) as (proc2, bridge2):
            bridge2.call("file_manager.open_folder", {"path": rel_path}, timeout=30.0)
            bridge2.call("file_manager.refresh")
            wait_file_manager_idle(bridge2, timeout=25.0)
            gl2 = bridge2.call("pdm.get_latest", {"entry_ids": [bolt_eid]}, timeout=30.0)
            self.assertIs(gl2.get("completedWithoutErrors"), True)
            bolt_path2 = proc2.vault_dir / Path(rel_path) / "sc1_bolt.sldprt"
            assert_read_only_file(self, bolt_path2)
            self.assertEqual(bolt_path2.read_bytes(), v2_bytes)

    @tier(4)
    @feature("F10")
    def test_scenario_2_checkout_conflict_and_undo_checkout_preservation(self) -> None:
        """Scenario 2: Checkout conflict isolation + Undo Check Out preserving local edits."""
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "sc2_conflict"
        )
        eid, _ = seed_entry_with_version(
            self.ctx.admin, dir_id, "sc2_bracket.txt", self.ctx.vault.sample_types["txt"], b"bracket v1\n"
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))
        eng2_sess = self.ctx.session_for("engineer2")

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc1, bridge1), \
             spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer2) as (proc2, bridge2):
            co1 = bridge1.call("pdm.checkout", {"entry_ids": [eid], "latest": True}, timeout=30.0)
            self.assertIs(co1.get("completedWithoutErrors"), True)
            local1 = proc1.vault_dir / Path(rel_path) / "sc2_bracket.txt"
            edited = b"engineer1 uncommitted local edit\n"
            local1.write_bytes(edited)

            # Engineer2 client checkout & direct /jsonrpc hp.version.create must both fail
            bridge2.call("pdm.checkout", {"entry_ids": [eid], "latest": False}, raise_on_failure=False)
            row = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["checkout_user"]])[0]
            self.assertEqual(row["checkout_user"][0], self.ctx.vault.engineer.uid)

            with self.assertRaises(OdooRpcFault):
                eng2_sess.execute_kw(
                    "hp.version",
                    "create",
                    [{"entry_id": eid, "dir_id": dir_id, "file_contents": base64.b64encode(b"hijack").decode("ascii")}],
                )

            # Engineer1 Undo Check Out releases lock while preserving local edit writable
            undo1 = bridge1.call("pdm.undo_checkout", {"entry_ids": [eid]}, timeout=30.0)
            self.assertIs(undo1.get("completedWithoutErrors"), True)
            assert_writable_file(self, local1)
            self.assertEqual(local1.read_bytes(), edited)

            # Engineer2 now checks out cleanly
            co2 = bridge2.call("pdm.checkout", {"entry_ids": [eid], "latest": True}, timeout=30.0)
            self.assertIs(co2.get("completedWithoutErrors"), True)
            row2 = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["checkout_user"]])[0]
            self.assertEqual(row2["checkout_user"][0], self.ctx.vault.engineer2.uid)
            assert_writable_file(self, proc2.vault_dir / Path(rel_path) / "sc2_bracket.txt")
            bridge2.call("pdm.undo_checkout", {"entry_ids": [eid]}, timeout=30.0)

    @tier(4)
    @feature("F9")
    def test_scenario_3_large_file_over_8mib_chunked_transfer_and_ui_stall(self) -> None:
        """Scenario 3: >8 MiB chunked upload/download + continuous <250ms UI responsiveness probe."""
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "sc3_large_8mib"
        )
        created_eids: list[int] = []
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, created_eids), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            local_dir = proc.vault_dir / Path(rel_path)
            fname = unique_name("sc3_chunk", ".txt")
            dst = make_large_payload_file(local_dir, filename=fname, size_bytes=9_600_000)
            expected_sha1 = sha1_of_file(dst)
            self.assertGreater(dst.stat().st_size, 8 * 1024 * 1024)

            def _commit_and_download() -> dict:
                cm = bridge.call("pdm.commit", {"paths": [str(dst)]}, timeout=120.0)
                self.assertIs(cm.get("completedWithoutErrors"), True)
                entries = self.ctx.admin.execute_kw(
                    "hp.entry",
                    "search_read",
                    [[("dir_id", "=", dir_id), ("name", "=", fname)]],
                    {"fields": ["id"]},
                )
                self.assertEqual(len(entries), 1)
                eid = int(entries[0]["id"])
                created_eids.append(eid)
                dst.unlink()
                return bridge.call("pdm.get_latest", {"entry_ids": [eid]}, timeout=120.0)

            dl_res, metrics = bridge.measure_ui_responsiveness(
                _commit_and_download,
                probe_interval_s=0.05,
                probe_method="nav.current",
                stall_threshold_ms=250.0,
            )
            self.assertIs(dl_res.get("completedWithoutErrors"), True)
            assert_read_only_file(self, dst)
            self.assertEqual(sha1_of_file(dst), expected_sha1)
            self.assertEqual(metrics.error_count, 0)
            self.assertEqual(
                metrics.stalled_probes,
                0,
                f"UI stalled during >8 MiB chunked transfer: max={metrics.max_latency_ms:.1f}ms ({metrics})",
            )

    @tier(4)
    @feature("F8")
    def test_scenario_4_dependency_graph_impact_analysis_and_theme_consistency(self) -> None:
        """Scenario 4: DependencyGraph Both mode + theme switches + Search detach + nav.back + screenshot."""
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            def _scenario_flow() -> dict:
                bridge.call("nav.go", {"page": "DependencyGraph"})
                wait_until(
                    lambda: any(v.get("key") == "DependencyGraphViewModel" for v in bridge.call("vm.list")),
                    timeout=10.0,
                    desc="DependencyGraphViewModel active",
                )
                bridge.call("vm.set", {"vm": "DependencyGraphViewModel", "property": "Direction", "value": "Both"})
                bridge.call("vm.call", {"vm": "DependencyGraphViewModel", "method": "SetRoots", "args": [[arm_id], False]})
                wait_graph_idle(bridge, timeout=20.0)

                for palette_key, form_key in (("navy", "fancy"), ("light", "modern")):
                    bridge.call("nav.go", {"page": "Settings"})
                    wait_until(
                        lambda: any(v.get("key") == "ThemeEditorViewModel" for v in bridge.call("vm.list")),
                        timeout=10.0,
                        desc="ThemeEditorViewModel active",
                    )
                    palettes = bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "PaletteTitles"})["items"]
                    forms = bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "FormTitles"})["items"]
                    p_idx = next(i for i, t in enumerate(palettes) if palette_key in t.lower())
                    f_idx = next(i for i, t in enumerate(forms) if form_key in t.lower())
                    bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedPaletteIndex", "value": p_idx})
                    bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedFormIndex", "value": f_idx})
                    back_nav = bridge.call("nav.back")
                    self.assertEqual(back_nav["page"], "DependencyGraphView")

                # Detach Search panel and locate bolt.sldprt
                det_nav = bridge.call("panels.search", {"action": "detach"})
                self.assertGreaterEqual(len(det_nav["windows"]), 2)
                bolt_hits = bridge.call("search.entries", {"file_name": "bolt.sldprt", "comparer": "ilike"})
                self.assertTrue(any(h.get("name") == "bolt.sldprt" for h in bolt_hits))
                bridge.call("panels.search", {"action": "close"})

                shown = bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})
                self.assertEqual(len(shown.get("Nodes", [])), 5)

                shot_path = proc.isolated_home / "sc4_graph.png"
                shot = bridge.call("ui.screenshot", {"save_path": str(shot_path), "include_data": True}, timeout=20.0)
                return {"shown": shown, "shot": shot, "shot_path": str(shot_path)}

            res, metrics = bridge.measure_ui_responsiveness(
                _scenario_flow,
                probe_interval_s=0.05,
                probe_method="nav.current",
                stall_threshold_ms=250.0,
            )
            shot = res["shot"]
            shot_path = Path(res["shot_path"])
            self.assertEqual(shot["mimeType"], "image/png")
            raw = shot_path.read_bytes()
            self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"))
            self.assertEqual(shot["bytes"], len(raw))
            self.assertTrue((shot.get("base64") or "").startswith("iVBORw0KGgo"))
            self.assertEqual(metrics.stalled_probes, 0, f"UI stalled in Scenario 4: {metrics}")

    @tier(4)
    @feature("F10")
    def test_scenario_5_release_review_logical_delete_restore_and_admin_purge(self) -> None:
        """Scenario 5: Release review RBAC + logical delete/restore + admin permanent cascade purge."""
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "sc5_release_purge"
        )
        created_eids: list[int] = []
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, created_eids), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))
        eng_sess = self.ctx.session_for("engineer")
        pdm_adm_sess = self.ctx.session_for("pdm_admin")

        with spawn_client(self.ctx, auto_login_user=self.ctx.vault.engineer) as (proc, bridge):
            local_file = proc.vault_dir / Path(rel_path) / unique_name("sc5_part", ".txt")
            local_file.parent.mkdir(parents=True, exist_ok=True)
            local_file.write_bytes(b"scenario 5 release part\n")
            cm = bridge.call("pdm.commit", {"paths": [str(local_file)]}, timeout=45.0)
            self.assertIs(cm.get("completedWithoutErrors"), True)

            entries = self.ctx.admin.execute_kw(
                "hp.entry",
                "search_read",
                [[("dir_id", "=", dir_id), ("name", "=", local_file.name)]],
                {"fields": ["id", "latest_version_id"]},
            )
            self.assertEqual(len(entries), 1)
            eid = int(entries[0]["id"])
            vid = int(entries[0]["latest_version_id"][0])
            created_eids.append(eid)

            # Non-admin engineer cannot create or approve release reviews; pdm_admin creates & approves
            with self.assertRaises(OdooRpcFault):
                eng_sess.execute_kw(
                    "hp.release.review",
                    "create",
                    [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid, "release_note": "SC5 unauth"}],
                )
            review_id = int(
                pdm_adm_sess.execute_kw(
                    "hp.release.review",
                    "create",
                    [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid, "release_note": "SC5 review"}],
                )
            )
            with self.assertRaises(OdooRpcFault):
                eng_sess.execute_kw("hp.release.review", "reviewer_decision", [review_id, True, "self-approve"])

            # pdm_admin approves release
            decision = pdm_adm_sess.execute_kw(
                "hp.release.review", "reviewer_decision", [review_id, True, "Approved by pdm_admin"]
            )
            release_id = int(decision["release_id"])

            # Engineer logical delete & restore; permanent_delete fails
            self.assertIs(bridge.call("pdm.delete", {"entry_ids": [eid]}).get("completedWithoutErrors"), True)
            self.assertIs(bridge.call("pdm.restore", {"directory_id": dir_id}).get("completedWithoutErrors"), True)
            non_adm = bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, raise_on_failure=False)
            if non_adm.get("ok"):
                self.assertIs((non_adm.get("value") or {}).get("deleted"), False)

            # pdm_admin permanent_delete cascades across entry, version, release, review
            login_bridge(bridge, self.ctx, proc, self.ctx.vault.pdm_admin)
            purged = bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0)
            self.assertIs(purged.get("deleted"), True)
            self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.version", "search", [[("id", "=", vid)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.release", "search", [[("id", "=", release_id)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.release.review", "search", [[("id", "=", review_id)]]), [])

    @tier(4)
    @feature("F4")
    def test_scenario_6_adversarial_security_and_automation_policy_lockdown(self) -> None:
        """Scenario 6: Unauth/viewer RPC attacks rejected + NO_DESTRUCTIVE lockdown + redaction."""
        viewer_sess = self.ctx.session_for("viewer")
        eng_sess = self.ctx.session_for("engineer")

        # 1. Unauthenticated & wrong-DB /jsonrpc probes
        with self.assertRaises(OdooRpcFault):
            self.ctx.rpc_client.raw_jsonrpc(
                "object",
                "execute_kw",
                [self.ctx.config.db_name, 0, "", "hp.entry", "search", [[]]],
            )
        with self.assertRaises(OdooRpcFault):
            self.ctx.rpc_client.raw_jsonrpc(
                "common",
                "login",
                ["wrong_e2e_db", self.ctx.vault.engineer.login, self.ctx.vault.engineer.password],
            )

        # 2. Viewer privilege escalation probes
        with self.assertRaises(OdooRpcFault):
            viewer_sess.execute_kw(
                "hp.upload",
                "create",
                [{"name": "forged", "total_size": 10, "received": 10, "state": "done", "token": "forged"}],
            )
        with self.assertRaises(OdooRpcFault):
            viewer_sess.execute_kw(
                "hp.version",
                "write",
                [[self.ctx.vault.sample_versions["arm.sldasm"]], {"child_ids": [(6, 0, [])]}],
            )
        with self.assertRaises(OdooRpcFault):
            viewer_sess.execute_kw(
                "hp.settings",
                "write",
                [[1], {"char_value": ">=0.0.1"}],
            )
        with self.assertRaises(OdooRpcFault):
            viewer_sess.execute_kw(
                "hp.entry",
                "create",
                [{"name": "../../etc/passwd", "dir_id": self.ctx.vault.sub_dir_id, "type_id": self.ctx.vault.sample_types["txt"]}],
            )

        # Cross-user hp.record.staged isolation: engineer creates commit, viewer cannot read it
        commit_id = int(
            eng_sess.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("sc6_commit"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        staged_id = int(
            eng_sess.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.entry",
                        "payload": {"name": "staged_probe.txt"},
                    }
                ],
            )
        )
        self.addCleanup(lambda: (safe_unlink(self.ctx.admin, "hp.record.staged", [staged_id]), safe_unlink(self.ctx.admin, "hp.pdm.commit", [commit_id])))
        self.assertEqual(
            viewer_sess.execute_kw("hp.record.staged", "search", [[("id", "=", staged_id)]]),
            [],
        )

        # 3. Desktop client under NO_DESTRUCTIVE blocks destructive calls and redacts secrets
        eng_pw = self.ctx.vault.engineer.password
        with spawn_client(
            self.ctx,
            no_destructive=True,
            auto_login_user=self.ctx.vault.engineer,
        ) as (_, bridge):
            clean_eid = self.ctx.vault.sample_entries["clean"]
            for cmd, args in (
                ("pdm.delete", {"entry_ids": [clean_eid]}),
                ("pdm.permanent_delete", {"entry_ids": [clean_eid]}),
                ("odoo.unlink", {"model": "hp.entry", "ids": [clean_eid]}),
                ("odoo.write", {"model": "hp.entry", "ids": [clean_eid], "values": {"name": "hacked"}}),
                ("odoo.create", {"model": "hp.entry", "values": {"name": "hacked"}}),
            ):
                assert_command_error(self, lambda c=cmd, a=args: bridge.call(c, a), "disabled")

            st = bridge.call("session.status")
            cfg = bridge.call("config.get")
            tail = bridge.call("logs.tail", {"lines": 300})
            self.assertNotIn(eng_pw, str(st))
            self.assertNotIn(eng_pw, str(cfg))
            self.assertNotIn(eng_pw, "\n".join(tail.get("lines") or []))
