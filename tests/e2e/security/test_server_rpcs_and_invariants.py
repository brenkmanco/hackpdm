"""Odoo 16.0 Server RPC behavior, invariants, pairwise, and Tier 4 scenarios (F2 & F3)."""

from __future__ import annotations

import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import threading

from tests.e2e.harness.odoo_rpc import OdooRpcFault, b64_encode
from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    MAX_CHUNK_BYTES,
    SecurityTestCase,
    safe_permanent_delete,
    set_bool_setting,
    unique_name,
)


class TestServerRpcsAndInvariants(SecurityTestCase):
    """Opaque-box tests for F3 server RPCs, invariants, pairwise interactions, and Tier 4 scenarios."""

    def _stage_and_commit_entry_version(
        self, sess, dir_id: int, name: str, *, type_key: str = "txt", content: bytes | None = None,
        upload_id: int | None = None, commit_prefix: str = "c_ev", extra_rows: tuple[tuple[str, dict], ...] = (),
    ) -> dict:
        cid = self.create_commit(sess, prefix=commit_prefix)
        self.stage_entry_and_version(sess, cid, dir_id, name, type_key=type_key, content=content, upload_id=upload_id)
        for model, payload in extra_rows:
            self.stage_row(sess, cid, model, payload)
        return self.start_commit(sess, cid)

    def _latest_version_id(self, entry_id: int) -> int:
        return int(self.ctx.admin.read_m2o_id("hp.entry", entry_id, "latest_version_id"))

    def _dep_entries(self, sess, version_id: int) -> set[int]:
        return set(sess.execute_kw("hp.version", "get_recursive_dependency_entries", [[version_id]]))

    def _graph_node_ids(self, entry_id: int, direction: str, *extra_args) -> tuple[dict, set[int]]:
        graph = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [entry_id, direction, *extra_args])
        return graph, {n["id"] for n in graph["nodes"]}

    def _assert_noupdate(self, sess, xml_name: str) -> None:
        rows = sess.search_read(
            "ir.model.data", [("module", "=", "hackpdm"), ("name", "=", xml_name)], fields=["noupdate"], limit=1
        )
        self.assertEqual(len(rows), 1, f"Missing ir.model.data hackpdm.{xml_name}")
        self.assertTrue(rows[0]["noupdate"], f"Expected noupdate=True on hackpdm.{xml_name}")

    @staticmethod
    def _run_concurrent(fn1, fn2, timeout: float = 20.0) -> tuple:
        barrier = threading.Barrier(2)

        def _sync(fn):
            barrier.wait(timeout=10.0)
            return fn()

        with ThreadPoolExecutor(max_workers=2) as pool:
            f1 = pool.submit(_sync, fn1)
            f2 = pool.submit(_sync, fn2)
            return f1.result(timeout=timeout), f2.result(timeout=timeout)

    # ------------------------------------------------------------------ Tier 1 (F3)

    @tier(1)
    @feature("F3")
    def test_t1_root_and_last_available_directory_case_insensitive_walk(self) -> None:
        v = self.vault
        root_row = self.viewer.read_one("hp.directory", 1, ["id", "name", "parent_id"])
        self.assertEqual(root_row["id"], 1)
        self.assertEqual(root_row["name"], "root")
        self.assertFalse(root_row["parent_id"])

        walk1 = self.ctx.engineer.execute_kw(
            "hp.directory", "last_available_directory", [["pwa", "PROJECTS", "parts", "NewSub"]]
        )
        self.assertEqual(walk1["dir_id"], v.sub_dir_id)
        self.assertEqual(walk1["index"], 2)
        self.assertEqual(walk1["known"], [v.root_dir_id, v.projects_dir_id, v.sub_dir_id])

        walk2 = self.ctx.viewer.execute_kw(
            "hp.directory", "last_available_directory", [[["pwa", "Projects", "Assembly"]]]
        )
        self.assertEqual(walk2["dir_id"], v.assembly_dir_id)
        self.assertEqual(walk2["index"], 2)
        self.assertEqual(walk2["known"], [v.root_dir_id, v.projects_dir_id, v.assembly_dir_id])

    @tier(1)
    @feature("F3")
    def test_t1_directory_listing_and_recursive_entry_ids_deleted_filtering(self) -> None:
        viewer = self.viewer
        v = self.vault
        active_map = viewer.execute_kw("hp.directory", "get_entries", [[v.sub_dir_id, False]])
        self.assertIn("bracket.txt", active_map)
        self.assertNotIn("obsolete.txt", active_map)

        all_map = viewer.execute_kw("hp.directory", "get_entries", [[v.sub_dir_id, True]])
        self.assertIn("bracket.txt", all_map)
        self.assertIn("obsolete.txt", all_map)
        self.assertTrue(all_map["obsolete.txt"]["deleted"])

        tree_no_entries = viewer.execute_kw("hp.directory", "get_children_directories_by_id", [v.root_dir_id, False])
        self.assertEqual(tree_no_entries["id"], v.root_dir_id)
        self.assertEqual(tree_no_entries["entries"], {})
        self.assertIn("Projects", tree_no_entries["directories"])
        self.assertNotIn("ArchiveDeleted", tree_no_entries["directories"])

        tree_with_entries = viewer.execute_kw("hp.directory", "get_children_directories_by_id", [v.root_dir_id, True])
        parts_entries = tree_with_entries["directories"]["Projects"]["directories"]["Parts"]["entries"]
        self.assertIn("bracket.txt", parts_entries)
        self.assertNotIn("obsolete.txt", parts_entries)

        ids_active = set(viewer.execute_kw("hp.directory", "get_all_entry_ids", [v.root_dir_id, False, True]))
        ids_with_deleted = set(viewer.execute_kw("hp.directory", "get_all_entry_ids", [v.root_dir_id, True, True]))
        root_only_ids = set(viewer.execute_kw("hp.directory", "get_all_entry_ids", [v.root_dir_id, False, False]))
        self.assertIn(v.sample_entries["clean"], ids_active)
        self.assertNotIn(v.sample_entries["deleted"], ids_active)
        self.assertIn(v.sample_entries["deleted"], ids_with_deleted)
        self.assertNotIn(v.sample_entries["clean"], root_only_ids)

    @tier(1)
    @feature("F3")
    def test_t1_recursive_dependencies_and_chunked_read_contents_roundtrip(self) -> None:
        viewer = self.viewer
        v = self.vault
        drw_vid = v.sample_versions["frame.slddrw"]
        drw_eid = v.sample_entries["frame.slddrw"]
        dag_names = ("frame.slddrw", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt")
        expected_vids = {v.sample_versions[k] for k in dag_names}
        expected_eids = {v.sample_entries[k] for k in dag_names}

        got_vids = set(viewer.execute_kw("hp.version", "get_recursive_dependency_versions", [[drw_vid]]))
        self.assertEqual(got_vids, expected_vids)
        self.assertEqual(self._dep_entries(viewer, drw_vid), expected_eids)
        self.assertEqual(
            set(viewer.execute_kw("hp.version", "get_recursive_dependency_entries_by_entries", [[drw_eid]])),
            expected_eids,
        )

        # Chunked read_contents roundtrip on 6,000,000-byte frame.sldasm
        frame_vid = v.sample_versions["frame.sldasm"]
        buf = bytearray()
        offset = 0
        expected_sha = None
        while True:
            piece = viewer.execute_kw("hp.version", "read_contents", [frame_vid, offset, 1_000_000])
            expected_sha = piece["checksum"]
            raw = base64.b64decode(piece["data"])
            if not raw:
                break
            buf.extend(raw)
            offset += len(raw)
            if offset >= piece["size"]:
                break

        self.assertEqual(len(buf), 6_000_000)
        self.assertEqual(hashlib.sha1(buf).hexdigest(), expected_sha)

    @tier(1)
    @feature("F3")
    def test_t1_dependency_graph_children_parents_both_and_latest_only(self) -> None:
        v = self.vault
        scratch_dir = self.scratch_dir(self.admin, parent_id=v.assembly_dir_id, prefix="dg_lat")
        e = v.sample_entries
        bolt_eid = e["bolt.sldprt"]
        bolt_vid = v.sample_versions["bolt.sldprt"]
        plate_eid = e["plate.sldprt"]
        arm_eid = e["arm.sldasm"]
        frame_eid = e["frame.sldasm"]
        drw_eid = e["frame.slddrw"]

        # Create old.sldasm v1 depending on bolt.sldprt, then v2 with NO dependencies
        old_eid, old_v1 = self.make_entry(
            self.ctx.admin, scratch_dir, prefix="old", type_key="sldasm", content=b"old v1"
        )
        self.set_children(self.ctx.admin, old_v1, [bolt_vid])
        self.ctx.admin.create(
            "hp.version", {"entry_id": old_eid, "dir_id": scratch_dir, "file_contents": b64_encode(b"old v2")}
        )

        g_children, child_ids = self._graph_node_ids(frame_eid, "children")
        self.assertEqual(child_ids, {frame_eid, arm_eid, bolt_eid, plate_eid})
        self.assertFalse(g_children["truncated"])

        _, parent_ids = self._graph_node_ids(bolt_eid, "parents")
        self.assertNotIn(old_eid, parent_ids)
        self.assertTrue({bolt_eid, arm_eid, frame_eid, drw_eid}.issubset(parent_ids))

        g_both, both_ids = self._graph_node_ids(arm_eid, "both")
        self.assertTrue({drw_eid, frame_eid, arm_eid, bolt_eid, plate_eid}.issubset(both_ids))
        for node in g_both["nodes"]:
            for key in ("name", "version_id", "path"):
                self.assertIn(key, node)

    @tier(1)
    @feature("F3")
    def test_t1_release_review_approve_and_reject_workflows(self) -> None:
        adm = self.ctx.pdm_admin
        scratch_dir = self.scratch_dir(adm, prefix="rel_wf")
        e1, v1 = self.make_entry(adm, scratch_dir, prefix="rel_ok")
        _, v2 = self.make_entry(adm, scratch_dir, prefix="rel_rej")

        r1 = self.create_review(adm, v1, review_deadline="2026-12-31 00:00:00")
        r2 = self.create_review(adm, v2)

        res_ok = adm.execute_kw("hp.release.review", "reviewer_decision", [r1, True, "OK"])
        self.assertTrue(res_ok["reviewed"])
        self.assertTrue(res_ok["accepted"])
        rel_id = int(res_ok["release_id"])
        self.assertGreater(rel_id, 0)

        r1_row = adm.read_one("hp.release.review", r1, ["review_deadline", "release_id"])
        self.assertFalse(r1_row["review_deadline"])
        self.assertEqual(r1_row["release_id"][0], rel_id)
        self.assertEqual(adm.read_m2o_id("hp.version", v1, "release_id"), rel_id)
        e1_row = adm.read_one("hp.entry", e1, ["latest_release_id", "name"])
        self.assertEqual(e1_row["latest_release_id"][0], rel_id)
        entries_map = self.ctx.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]])
        self.assertEqual(entries_map[e1_row["name"]]["release"], rel_id)

        res_rej = adm.execute_kw("hp.release.review", "reviewer_decision", [r2, False, "Rejected"])
        self.assertTrue(res_rej["reviewed"])
        self.assertFalse(res_rej["accepted"])
        self.assertIs(res_rej["release_id"], False)
        self.assertEqual(self.ctx.admin.search("hp.release", [("release_version_id", "=", v2)]), [])

    @tier(1)
    @feature("F3")
    def test_t1_chunked_upload_and_atomic_start_commit_lifecycle(self) -> None:
        eng = self.engineer
        v = self.vault
        scratch_dir = self.scratch_dir(eng, parent_id=v.assembly_dir_id, prefix="big_commit")

        # > 8 MiB payload split across 2 upload_chunk calls
        payload = b"ABCD1234" * ((MAX_CHUNK_BYTES + 4096) // 8)
        expected_sha = hashlib.sha1(payload).hexdigest()
        upload_id = self.upload_managed(eng, payload, chunk_size=MAX_CHUNK_BYTES)

        asm_name = unique_name("big_asm", ".sldasm")
        commit_id = self.create_commit(eng, prefix="big_c")
        _, s_ver = self.stage_entry_and_version(
            eng, commit_id, scratch_dir, asm_name, type_key="sldasm", upload_id=upload_id
        )
        prop_payload = {
            "version_id": s_ver,
            "prop_id": v.sample_properties["PartNum"],
            "sw_config_name": "Default",
            "text_value": "ASM-BIG-01",
        }
        self.stage_row(eng, commit_id, "hp.version.property", prop_payload)
        self.stage_row(
            eng,
            commit_id,
            "hp.version.relationship",
            {
                "version": {"version_staged_id": s_ver},
                "windows_complete_name": "root\\Projects\\Assembly\\bolt.sldprt",
                "path": "bolt.sldprt",
            },
        )

        self.assert_commit_result(self.start_commit(eng, commit_id))

        created_eid = self.find_managed_entry(scratch_dir, asm_name)
        vid = self._latest_version_id(created_eid)
        ver_row = self.ctx.admin.read_one(
            "hp.version", vid, ["file_size", "checksum", "child_ids", "version_property_ids"]
        )
        self.assertEqual(ver_row["file_size"], len(payload))
        self.assertEqual(ver_row["checksum"], expected_sha)
        self.assertIn(v.sample_versions["bolt.sldprt"], ver_row["child_ids"])
        self.assertEqual(len(ver_row["version_property_ids"]), 1)
        self.assertEqual(self.ctx.admin.read_field("hp.upload", upload_id, "state"), "used")

        # Download back via read_contents in 2 pieces
        p1 = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, 0, MAX_CHUNK_BYTES])
        p2 = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, MAX_CHUNK_BYTES, MAX_CHUNK_BYTES])
        self.assertEqual(base64.b64decode(p1["data"]) + base64.b64decode(p2["data"]), payload)

    @tier(1)
    @feature("F3")
    def test_t1_admin_permanent_delete_cascades_releases_reviews_and_versions(self) -> None:
        adm = self.pdm_admin
        v = self.vault
        scratch_dir = self.scratch_dir(adm, prefix="pdel")
        eid, vid = self.make_entry(adm, scratch_dir, prefix="purge_me", type_key="sldasm", content=b"purge payload\n")
        bolt_vid = v.sample_versions["bolt.sldprt"]
        self.set_children(adm, vid, [bolt_vid])
        vp_id = int(
            adm.create(
                "hp.version.property",
                {"version_id": vid, "prop_id": v.sample_properties["PartNum"], "text_value": "PURGE-1"},
            )
        )
        rev_id, rel_id = self.approve_review(adm, vid, note="ship")
        rel_ver_id = int(adm.create("hp.release.version.rel", {"release_id": rel_id, "release_version": bolt_vid}))
        att_domain = [("res_model", "=", "hp.version"), ("res_id", "=", vid), ("res_field", "=", "file_contents")]
        att_ids = self.ctx.admin.search("ir.attachment", att_domain)
        self.assertTrue(att_ids)

        self.assertIs(adm.execute_kw("hp.entry", "permanent_delete", [[eid]]), True)
        self.assert_records_absent(
            (
                ("hp.entry", eid),
                ("hp.version", vid),
                ("hp.version.property", vp_id),
                ("hp.release", rel_id),
                ("hp.release.review", rev_id),
                ("hp.release.version.rel", rel_ver_id),
                ("ir.attachment", att_ids),
            )
        )
        self.assertEqual(self.ctx.admin.search("hp.version", [("id", "=", bolt_vid)]), [bolt_vid])

    # ------------------------------------------------------------------ Tier 2 (F3)

    @tier(2)
    @feature("F3")
    def test_t2_deleted_directories_excluded_from_last_available_and_traversal(self) -> None:
        v = self.ctx.vault
        sub_del_dir = self.scratch_dir(self.ctx.admin, parent_id=v.root_dir_id, prefix="DelSubDir")
        del_sub_eid, _ = self.make_entry(self.ctx.admin, sub_del_dir, prefix="inside_deleted_dir")
        self.ctx.pdm_admin.write("hp.directory", sub_del_dir, {"deleted": True})
        sub_del_name = self.ctx.admin.read_field("hp.directory", sub_del_dir, "name")

        eng = self.ctx.engineer
        for folder_name, folder_id in (("ArchiveDeleted", v.deleted_dir_id), (sub_del_name, sub_del_dir)):
            walk = eng.execute_kw("hp.directory", "last_available_directory", [["pwa", folder_name, "Sub"]])
            self.assertEqual(walk["index"], 0)
            self.assertEqual(walk["dir_id"], v.root_dir_id)
            self.assertEqual(eng.execute_kw("hp.directory", "get_children_directories_by_id", [folder_id, True]), {})
            self.assertEqual(eng.execute_kw("hp.directory", "get_entries", [[folder_id, False]]), {})
            self.assertEqual(eng.execute_kw("hp.directory", "get_all_entry_ids", [folder_id, False, True]), [])

        deleted_entries = eng.execute_kw("hp.directory", "get_entries", [[sub_del_dir, True]]).values()
        self.assertIn(del_sub_eid, {row["id"] for row in deleted_entries})

    @tier(2)
    @feature("F3")
    def test_t2_recursive_deps_cycle_safe_and_skip_deleted_entries(self) -> None:
        scratch_dir = self.scratch_dir(self.ctx.admin, parent_id=self.ctx.vault.assembly_dir_id, prefix="cyc_dep")
        ea, va = self.make_entry(self.ctx.admin, scratch_dir, prefix="cycA", type_key="sldasm")
        eb, vb = self.make_entry(self.ctx.admin, scratch_dir, prefix="cycB", type_key="sldasm")
        ec, vc = self.make_entry(self.ctx.admin, scratch_dir, prefix="cycC", type_key="sldasm")
        for parent_v, child_v in ((va, vb), (vb, vc), (vc, va)):
            self.set_children(self.ctx.admin, parent_v, [child_v])

        eng = self.ctx.engineer
        self.assertEqual(set(eng.execute_kw("hp.version", "get_recursive_dependency_versions", [[va]])), {va, vb, vc})
        self.assertEqual(self._dep_entries(eng, va), {ea, eb, ec})
        self.assertEqual(
            set(eng.execute_kw("hp.version", "get_recursive_dependency_entries_by_entries", [[ea]])), {ea, eb, ec}
        )

        # Mark B deleted -> traversal stops at A, excluding B and C
        self.ctx.pdm_admin.write("hp.entry", eb, {"deleted": True})
        self.assertEqual(self._dep_entries(eng, va), {ea})
        self.assertEqual(set(eng.execute_kw("hp.version", "get_recursive_dependency_entries_by_entries", [[ea]])), {ea})

    @tier(2)
    @feature("F3")
    def test_t2_dependency_graph_both_cycle_and_tight_limits(self) -> None:
        adm = self.ctx.pdm_admin
        scratch_dir = self.scratch_dir(adm, parent_id=self.ctx.vault.assembly_dir_id, prefix="dg_lim")

        def _asm(prefix: str) -> tuple[int, int]:
            return self.make_entry(adm, scratch_dir, prefix=prefix, type_key="sldasm")

        er, vr = _asm("R")
        ec, vc = _asm("C")
        ep, vp = _asm("P")
        ex, vx = _asm("X")
        for parent_v, child_v in ((vr, vc), (vc, vp), (vp, vr), (vx, vp)):
            self.set_children(adm, parent_v, [child_v])

        _, both_ids = self._graph_node_ids(er, "both")
        self.assertEqual(both_ids, {er, ec, ep, ex})

        # Hub with 4 children + 2 parents and max_nodes=4
        hub_e, hub_v = _asm("HUB")
        children = [_asm(f"HC{i}") for i in range(4)]
        parents = [_asm(f"HP{i}") for i in range(2)]
        self.set_children(adm, hub_v, [v for _, v in children])
        for _, pv in parents:
            self.set_children(adm, pv, [hub_v])

        g_cap, cap_ids = self._graph_node_ids(hub_e, "both", 50, 4)
        self.assertTrue(g_cap["truncated"])
        self.assertLessEqual(len(cap_ids), 4)
        self.assertTrue(cap_ids & {e for e, _ in children})
        self.assertTrue(cap_ids & {e for e, _ in parents})

        # max_depth=1 stops before grandparent/grandchild
        g_e, g_v = _asm("DG_G")
        h_e, h_v = _asm("DG_H")
        _, i_v = _asm("DG_I")
        self.set_children(adm, g_v, [h_v])
        self.set_children(adm, h_v, [i_v])

        g_depth, depth_ids = self._graph_node_ids(g_e, "children", 1, 50)
        self.assertEqual(depth_ids, {g_e, h_e})
        self.assertTrue(g_depth["truncated"])

    @tier(2)
    @feature("F3")
    def test_t2_release_review_error_cases_and_deleted_target_guard(self) -> None:
        adm = self.ctx.pdm_admin
        scratch_dir = self.scratch_dir(adm, prefix="rev_err")
        _, vid = self.make_entry(adm, scratch_dir, prefix="rev_err")
        del_eid, del_vid = self.make_entry(adm, scratch_dir, prefix="rev_del")
        r_ok = self.create_review(adm, vid)
        r_del = self.create_review(adm, del_vid)

        def _deny_decision(sess, args, expected: str) -> None:
            self.assert_rpc_denied(sess, "hp.release.review", "reviewer_decision", args, expected=expected)

        _deny_decision(self.ctx.engineer, [r_ok, True, "no"], "AccessError")
        _deny_decision(adm, [r_ok, None, "bad"], "ValidationError")
        _deny_decision(adm, [999999999, True, "missing"], "UserError")

        adm.execute_kw("hp.release.review", "reviewer_decision", [r_ok, True, "first"])
        _deny_decision(adm, [r_ok, False, "dup"], "UserError")

        adm.write("hp.entry", del_eid, {"deleted": True})
        _deny_decision(adm, [r_del, True, "deleted"], "UserError")
        self.assertEqual(self.ctx.admin.search("hp.release", [("release_version_id", "=", del_vid)]), [])

    @tier(2)
    @feature("F3")
    def test_t2_commit_relationship_exact_path_no_cross_folder_fallback(self) -> None:
        eng = self.engineer
        v = self.vault
        decoy_name = unique_name("decoy", ".sldprt")
        self.make_entry(eng, v.sub_dir_id, name=decoy_name, type_key="sldprt")

        asm_name = unique_name("lib_asm", ".sldasm")
        commit_id = self.create_commit(eng, prefix="c_nofallback")
        _, s_ver = self.stage_entry_and_version(
            eng, commit_id, v.library_dir_id, asm_name, type_key="sldasm", content=b"asm bytes", cleanup_staged=True
        )
        rel_payload = {
            "version": {"version_staged_id": s_ver},
            "windows_complete_name": f"root\\Library\\{decoy_name}",
            "path": decoy_name,
        }
        s_rel = self.stage_row(eng, commit_id, "hp.version.relationship", rel_payload, cleanup=True)

        self.assert_commit_result(self.start_commit(eng, commit_id))

        asm_eid = self.find_managed_entry(v.library_dir_id, asm_name)
        asm_vid = self._latest_version_id(asm_eid)
        self.assertEqual(self.ctx.admin.read_field("hp.version", asm_vid, "child_ids"), [])
        rel_payload = self.ctx.admin.read_field("hp.record.staged", s_rel, "payload")
        self.assertIs(rel_payload.get("skipped"), True)
        self.assertIs(rel_payload.get("complete"), False)

    @tier(2)
    @feature("F3")
    def test_t2_settings_noupdate_and_cleanup_filestore_boundaries(self) -> None:
        for xml_name in ("hp_settings_restrict_properties", "hp_settings_restrict_types"):
            self._assert_noupdate(self.ctx.admin, xml_name)

        self.assert_rpc_denied(self.ctx.engineer, "hp.version", "cleanup_filestore", [], expected="AccessError")
        stats = self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", [])
        for key in ("orphan_attachments_removed", "uploads_removed", "orphan_spools_removed"):
            self.assertIn(key, stats)

    @tier(2)
    @feature("F3")
    def test_t2_checkout_old_version_locks_latest_and_rejects_deleted(self) -> None:
        eng = self.engineer
        eng2 = self.engineer2
        v = self.vault
        scratch_dir = self.scratch_dir(eng, prefix="co_old")
        eid, v1 = self.make_entry(eng, scratch_dir, prefix="co_old", content=b"v1")
        self.checkout(eng, v1)
        v2 = int(eng.create("hp.version", {"entry_id": eid, "dir_id": scratch_dir, "file_contents": b64_encode(b"v2")}))

        # Calling checkout_entry with OLD v1 locks latest version v2
        self.assertTrue(self.checkout(eng, v1))
        self.assertEqual(self.admin.read_m2o_id("hp.version", v2, "checkout_user"), v.engineer.uid)

        self.assert_all_rpc_denied(
            (
                (eng2, "hp.version", "checkout_entry", [v2, v.sample_node_id]),
                (eng2, "hp.version", "create", [{"entry_id": eid, "file_contents": b64_encode(b"v3")}]),
                (eng, "hp.version", "checkout_entry", [v.sample_versions["deleted"], v.sample_node_id]),
            ),
            expected="UserError",
        )

    @tier(2)
    @feature("F3")
    def test_t2_permanent_delete_denies_non_admin_and_ignores_missing_ids(self) -> None:
        scratch_dir = self.scratch_dir(self.ctx.admin, prefix="pd_perm")
        eid, _ = self.make_entry(self.ctx.admin, scratch_dir, prefix="keep_me")

        self.assert_all_rpc_denied(
            ((sess, "hp.entry", "permanent_delete", [[eid]]) for sess in (self.ctx.viewer, self.ctx.engineer)),
            expected="AccessError",
        )
        self.assertEqual(self.ctx.admin.search("hp.entry", [("id", "=", eid)]), [eid])
        self.assertIs(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[]]), True)
        self.assertIs(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[999999999]]), True)

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_checkout_lock_release_and_commit_checkin_invariant(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="t3_co")
        eid, v1 = self.make_entry(self.engineer, scratch_dir, prefix="co_ci", content=b"v1")

        self.assertTrue(self.checkout(self.engineer, v1))
        self.assert_rpc_denied(
            self.engineer2,
            "hp.version",
            "create",
            [{"entry_id": eid, "file_contents": b64_encode(b"hijack")}],
            expected="UserError",
        )
        r_bad = self.commit_existing_version(self.engineer2, eid, dir_id=scratch_dir, content=b"hijack")
        self.assert_commit_result(r_bad, committed=False)

        r_ok = self.commit_existing_version(self.engineer, eid, dir_id=scratch_dir, content=b"v2")
        self.assert_commit_result(r_ok, committed=True)
        self.assertTrue(self.checkout(self.engineer2, self._latest_version_id(eid)))

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_logical_delete_and_restore_across_directory_and_dep_rpcs(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, parent_id=self.vault.assembly_dir_id, prefix="t3_del")
        leaf_name = unique_name("leaf", ".sldprt")
        leaf_e, leaf_v = self.make_entry(self.engineer, scratch_dir, name=leaf_name, type_key="sldprt", content=b"leaf")
        _, top_v = self.make_entry(self.engineer, scratch_dir, prefix="top", type_key="sldasm", content=b"top")
        self.set_children(self.admin, top_v, [leaf_v])

        # Soft-delete leaf, then restore leaf
        for deleted, check in ((True, self.assertNotIn), (False, self.assertIn)):
            self.engineer.write("hp.entry", leaf_e, {"deleted": deleted})
            check(leaf_name, self.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]]))
            check(leaf_e, self.viewer.execute_kw("hp.directory", "get_all_entry_ids", [scratch_dir, False, True]))
            check(leaf_e, self.viewer.execute_kw("hp.version", "get_recursive_dependency_entries", [[top_v]]))

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_restrict_types_commit_failure_and_clear_commit_recovery(self) -> None:
        self.manage_settings(("restrict_types",), restrict_types=True)
        eng = self.engineer
        scratch_dir = self.scratch_dir(eng, prefix="t3_rt")
        good_name = unique_name("recover_good", ".txt")
        bad_name = unique_name("recover_bad", ".exe")

        _, _, r1 = self.stage_and_commit_managed(
            eng,
            [
                ("hp.entry", {"name": good_name, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}),
                ("hp.entry", {"name": bad_name, "dir_id": scratch_dir}),
            ],
        )
        self.assert_commit_result(r1, committed=False)
        self.assertEqual(r1["staged_ids"], [])
        self.assertEqual(self.ctx.admin.search("hp.entry", [("name", "=", good_name)]), [])

        # Stage on fresh commit, clear_commit, re-stage valid entry + version, and commit cleanly
        c2 = self.create_commit(eng, prefix="c2_rec")
        self.stage_row(eng, c2, "hp.entry", {"name": unique_name("discard", ".txt"), "dir_id": scratch_dir})
        self.assertIs(eng.execute_kw("hp.pdm.commit", "clear_commit", [[c2]]), True)
        c2_row = eng.read_one("hp.pdm.commit", c2, ["staged_ids", "errored"])
        self.assertEqual(c2_row["staged_ids"], [])
        self.assertFalse(c2_row["errored"])

        self.stage_entry_and_version(eng, c2, scratch_dir, good_name, content=b"recovered")
        self.assert_commit_result(self.start_commit(eng, c2))
        self.find_managed_entry(scratch_dir, good_name)

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_upload_spool_isolation_with_atomic_commit_failure(self) -> None:
        eng = self.engineer
        eng2 = self.engineer2
        scratch_dir = self.scratch_dir(eng, prefix="t3_up")
        dup_name = unique_name("dup_guard", ".txt")
        self.make_entry(eng, scratch_dir, name=dup_name, content=b"existing")
        upload_id = self.upload_managed(eng, b"spool-isolation-payload-12345")

        # engineer2 tries to steal engineer's upload_id
        e2_eid = self.make_entry(eng2, scratch_dir, prefix="steal", with_version=False)
        self.assert_commit_result(self.commit_existing_version(eng2, e2_eid, upload_id=upload_id), committed=False)
        self.assertEqual(self.admin.read_field("hp.upload", upload_id, "state"), "done")

        # engineer stages upload_id alongside a duplicate entry name -> rollback -> upload stays 'done'
        new_name = unique_name("clean_up", ".txt")
        dup_vals = {"name": dup_name, "dir_id": scratch_dir, "type_id": self.vault.sample_types["txt"]}
        r_rb = self._stage_and_commit_entry_version(
            eng, scratch_dir, new_name, upload_id=upload_id, commit_prefix="c_rb", extra_rows=(("hp.entry", dup_vals),)
        )
        self.assert_commit_result(r_rb, committed=False)
        self.assertEqual(self.admin.read_field("hp.upload", upload_id, "state"), "done")

        # Clean commit succeeds and marks upload 'used'
        r_ok = self._stage_and_commit_entry_version(
            eng, scratch_dir, new_name, upload_id=upload_id, commit_prefix="c_ok"
        )
        self.assertTrue(r_ok["committed"])
        self.find_managed_entry(scratch_dir, new_name)
        self.assertEqual(self.admin.read_field("hp.upload", upload_id, "state"), "used")

    # ------------------------------------------------------------------ Tier 4 (Multi-actor scenarios)

    @tier(4)
    @feature("F2")
    def test_t4_scenario_multi_actor_privilege_escalation_gauntlet(self) -> None:
        v = self.vault
        scratch_dir = self.scratch_dir(self.engineer, parent_id=v.assembly_dir_id, prefix="t4_esc")
        _, part_v = self.make_entry(self.engineer, scratch_dir, prefix="esc_part", type_key="sldprt", content=b"part")
        asm_e, asm_v = self.make_entry(self.engineer, scratch_dir, prefix="esc_asm", type_key="sldasm", content=b"asm")
        self.set_children(self.admin, asm_v, [part_v])
        eng_commit = self.create_commit(self.engineer, prefix="esc_c")

        # 1. Unauthenticated probe
        self.assert_fault(lambda: self.ctx.client.execute_kw(0, "wrong", "hp.entry", "search", [[]]))

        # 2 & 3. Viewer & Engineer2 escalation probes against engineer's assets
        polyglot = b64_encode(b"<html><script>alert(1)</script></html>")
        vw_entry = {"name": unique_name("vw", ".txt"), "dir_id": scratch_dir, "type_id": v.sample_types["txt"]}
        hijack_staged = {"committing_id": eng_commit, "target_model": "hp.entry", "payload": {"name": "x.txt"}}
        forged_up = {"size": 1, "checksum": "a" * 40, "state": "done", "token": "hijack"}
        self.assert_all_rpc_denied(
            (
                (self.viewer, "hp.upload", "upload_begin", [1, "a" * 40]),
                (self.viewer, "hp.version", "checkout_entry", [asm_v, v.sample_node_id]),
                (self.viewer, "hp.entry", "create", [vw_entry]),
                (self.engineer2, "hp.upload", "create", [forged_up]),
                (self.engineer2, "hp.record.staged", "create", [hijack_staged]),
                (self.engineer2, "hp.version", "write", [[asm_v], {"child_ids": [(6, 0, [])]}]),
                (self.engineer2, "hp.version", "write", [[asm_v], {"release_id": v.sample_release_id}]),
                (self.engineer2, "hp.version", "write", [[asm_v], {"node_latest_ids": [(6, 0, [v.sample_node_id])]}]),
                (self.engineer2, "hp.version", "write", [[asm_v], {"preview_image": polyglot}]),
                (self.engineer2, "hp.release.review", "create", [{"review_release_version_id": asm_v}]),
                (self.engineer2, "hp.release.review", "reviewer_decision", [v.sample_review_id, True, "hijack"]),
                (self.engineer2, "hp.entry", "permanent_delete", [[asm_e]]),
            ),
            expected="AccessError",
        )
        oversized = b64_encode(b"\x89PNG\r\n\x1a\n" + b"\x00" * (4 * 1024 * 1024))
        self.assert_rpc_denied(
            self.engineer, "hp.version", "write", [[asm_v], {"preview_image": oversized}], expected="ValidationError"
        )

        asm_row = self.admin.read_one("hp.version", asm_v, ["child_ids", "release_id", "node_latest_ids"])
        self.assertEqual(asm_row["child_ids"], [part_v])
        self.assertFalse(asm_row["release_id"])
        self.assertEqual(asm_row["node_latest_ids"], [])
        self.assertEqual(self.admin.read_field("hp.pdm.commit", eng_commit, "staged_ids"), [])

    @tier(4)
    @feature("F3")
    def test_t4_scenario_concurrent_checkout_commit_release_and_admin_purge(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="t4_life")
        up1 = self.upload_managed(self.engineer, b"LIFESTREAM-V1-" * 650_000, chunk_size=MAX_CHUNK_BYTES)
        fname = unique_name("lifecycle", ".txt")

        r1 = self._stage_and_commit_entry_version(self.engineer, scratch_dir, fname, upload_id=up1, commit_prefix="lc1")
        self.assertTrue(r1["committed"])
        eid = self.find_managed_entry(scratch_dir, fname)
        v1 = self._latest_version_id(eid)

        # Checkout by engineer blocks engineer2
        self.assertTrue(self.checkout(self.engineer, v1))
        self.assert_all_rpc_denied(
            (
                (self.engineer2, "hp.version", "checkout_entry", [v1, self.vault.sample_node_id]),
                (self.engineer2, "hp.entry", "write", [[eid], {"deleted": True}]),
                (self.engineer2, "hp.entry", "write", [[eid], {"name": unique_name("ren", ".txt")}]),
            ),
            expected="UserError",
        )

        # engineer commits v2 (clears checkout), pdm_admin creates & approves release review
        self.assert_commit_result(
            self.commit_existing_version(self.engineer, eid, dir_id=scratch_dir, content=b"v2 final")
        )
        v2 = self._latest_version_id(eid)

        rev_id, rel_id = self.approve_review(self.pdm_admin, v2, note="released")
        self.assertEqual(self.admin.read_m2o_id("hp.version", v2, "release_id"), rel_id)

        # engineer fails permanent_delete; pdm_admin succeeds & cascades cleanly
        self.assert_rpc_denied(self.engineer, "hp.entry", "permanent_delete", [[eid]], expected="AccessError")
        self.assertIs(self.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[eid]]), True)
        self.assert_records_absent(
            (("hp.entry", eid), ("hp.version", [v1, v2]), ("hp.release", rel_id), ("hp.release.review", rev_id))
        )
        self.assertIsInstance(self.pdm_admin.execute_kw("hp.version", "cleanup_filestore", []), dict)

    @tier(4)
    @feature("F2")
    def test_t4_scenario_injection_traversal_and_cross_tenant_read_audit(self) -> None:
        eng2 = self.engineer2
        v = self.vault
        commit_id = self.create_commit(self.engineer, prefix="t4_aud_c")
        self.stage_row(self.engineer, commit_id, "hp.entry", {"name": "uncommitted_secret_part.sldprt"}, cleanup=True)
        upload_id = self.begin_upload_managed(self.engineer, 3, hashlib.sha1(b"xyz").hexdigest())

        self.assertEqual(eng2.search("hp.entry", [("name", "ilike", "' OR 1=1 --")]), [])
        self.assert_no_password_leak(eng2, v.sample_entries["clean"], ("create_uid.password",))

        self.assert_all_rpc_denied(
            (
                (eng2, "hp.pdm.commit", "related_browse", [[commit_id], "staged_ids", ["payload"]]),
                (eng2, "hp.pdm.commit", "fast_read", [[commit_id], ["name"]]),
                (eng2, "hp.upload", "read", [[upload_id], ["token"]]),
            ),
            expected="AccessError",
        )
        self.assertEqual(eng2.search_read("hp.upload", [("id", "=", upload_id)], fields=["token"]), [])

        # Unsafe names & filters rejected on dir/entry creation
        self.assert_all_rpc_denied(
            (
                (eng2, "hp.entry", "create", [{"name": bad, "dir_id": v.sub_dir_id, "type_id": v.sample_types["txt"]}])
                for bad in ("..\\evil.txt", "CON.txt", f"~${unique_name('lock')}.txt")
            ),
            expected=("ValidationError", "UserError"),
        )
        self.assert_rpc_denied(
            eng2, "hp.directory", "create", [{"name": "NUL", "parent_id": v.sub_dir_id}], expected="ValidationError"
        )
        self.assert_fault(lambda: self.ctx.client.raw_jsonrpc(raw_payload=b"not json"))

        # Legitimate viewer operations still succeed cleanly afterward
        graph = self.viewer.execute_kw("hp.entry", "dependency_graph", [v.sample_entries["arm.sldasm"], "children"])
        self.assertGreaterEqual(len(graph["nodes"]), 3)
        self.assertIn("bracket.txt", self.viewer.execute_kw("hp.directory", "get_entries", [[v.sub_dir_id, False]]))

    @tier(4)
    @feature("F3")
    def test_t4_scenario_deleted_tree_dependency_and_noupdate_integrity(self) -> None:
        self.manage_settings(("restrict_types",))
        proj_dir = self.scratch_dir(self.engineer, parent_id=self.vault.root_dir_id, prefix="T4Proj")
        sub_a = self.scratch_dir(self.engineer, parent_id=proj_dir, prefix="SubA")
        leaf_dir = self.scratch_dir(self.engineer, parent_id=sub_a, prefix="Leaf")

        top_e, top_v = self.make_entry(self.engineer, proj_dir, prefix="Top", type_key="sldasm", content=b"top")
        sub_e, sub_v = self.make_entry(self.engineer, sub_a, prefix="Sub", type_key="sldasm", content=b"sub")
        leaf_e, leaf_v = self.make_entry(self.engineer, leaf_dir, prefix="Leaf", type_key="sldasm", content=b"leaf")
        for parent_v, child_v in ((top_v, sub_v), (sub_v, leaf_v), (leaf_v, top_v)):
            self.set_children(self.admin, parent_v, [child_v])

        self.pdm_admin.write("hp.directory", sub_a, {"deleted": True})
        tree = self.viewer.execute_kw("hp.directory", "get_children_directories_by_id", [proj_dir, True])
        self.assertEqual(tree["directories"], {})
        self.assertEqual(self.viewer.execute_kw("hp.directory", "get_all_entry_ids", [proj_dir, False, True]), [top_e])

        proj_name = self.admin.read_field("hp.directory", proj_dir, "name")
        sub_name = self.admin.read_field("hp.directory", sub_a, "name")
        walk = self.engineer.execute_kw(
            "hp.directory", "last_available_directory", [["pwa", proj_name, sub_name, "Leaf"]]
        )
        self.assertEqual(walk["dir_id"], proj_dir)
        self.assertEqual(walk["index"], 1)

        # Folder deletion does not mark entries deleted; explicit entry deletion excludes Leaf
        self.assertEqual(self._dep_entries(self.viewer, top_v), {top_e, sub_e, leaf_e})
        self.pdm_admin.write("hp.entry", leaf_e, {"deleted": True})
        self.assertEqual(self._dep_entries(self.viewer, top_v), {top_e, sub_e})

        # Toggle restrict_types as pdm_admin and verify XML noupdate=True
        set_bool_setting(self.pdm_admin, "restrict_types", False)
        self._assert_noupdate(self.sys_admin, "hp_settings_restrict_types")
        set_bool_setting(self.pdm_admin, "restrict_types", True)
        self.assertIs(self.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[top_e, sub_e, leaf_e]]), True)

    @tier(2)
    @feature("F3")
    def test_concurrent_first_version_create_serializes_single_winner(self) -> None:
        scratch_dir = self.scratch_dir(self.ctx.engineer, prefix="race_v1")
        for trial in range(3):
            eid = self.make_entry(self.ctx.engineer, scratch_dir, prefix=f"race_{trial}", with_version=False)

            def _create_first(sess, body_bytes: bytes) -> tuple[str, int | str]:
                try:
                    vid = sess.create("hp.version", {"entry_id": eid, "file_contents": b64_encode(body_bytes)})
                    return ("OK", int(vid))
                except OdooRpcFault as exc:
                    return ("ERR", exc.exception_name or str(exc))

            outcomes = list(
                self._run_concurrent(
                    lambda: _create_first(self.ctx.engineer, b"eng1-first"),
                    lambda: _create_first(self.ctx.engineer2, b"eng2-first"),
                )
            )
            tags = [tag for tag, _ in outcomes]
            self.assertEqual(tags.count("OK"), 1, f"Expected single winner on trial {trial}: {outcomes!r}")
            self.assertEqual(tags.count("ERR"), 1, f"Expected single loser on trial {trial}: {outcomes!r}")
            versions = self.ctx.admin.search("hp.version", [("entry_id", "=", eid)])
            self.assertEqual(len(versions), 1, f"Duplicate initial versions created on trial {trial}: {versions!r}")

    @tier(2)
    @feature("F3")
    def test_failed_commit_savepoint_rollback_preserves_upload_spool(self) -> None:
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="rb_spool")
        locked_eid, _ = self.make_entry(self.ctx.engineer2, scratch_dir, prefix="not_checked_out", content=b"existing")
        upload_id = self.upload_managed(eng, b"spool-must-survive-commit-rollback-" * 200)

        hijack_ver = {
            "__internal__existing": True,
            "entry_id": locked_eid,
            "dir_id": scratch_dir,
            "file_contents": b64_encode(b"hijack"),
        }
        r_fail = self._stage_and_commit_entry_version(
            eng,
            scratch_dir,
            unique_name("rb_good", ".txt"),
            upload_id=upload_id,
            commit_prefix="c_rb_spool",
            extra_rows=(("hp.version", hijack_ver),),
        )
        self.assert_commit_result(r_fail, committed=False)
        self.assertEqual(self.ctx.admin.read_field("hp.upload", upload_id, "state"), "done")

        # Retry the SAME upload_id in a valid commit: spool file must still exist and succeed
        retry_name = unique_name("rb_retry_ok", ".txt")
        res_ok = self._stage_and_commit_entry_version(
            eng, scratch_dir, retry_name, upload_id=upload_id, commit_prefix="c_ok_spool"
        )
        self.assert_commit_result(res_ok)
        self.find_managed_entry(scratch_dir, retry_name)
        self.assertEqual(self.ctx.admin.read_field("hp.upload", upload_id, "state"), "used")

    @tier(2)
    @feature("F3")
    def test_restore_entry_inside_deleted_directory_rejected(self) -> None:
        eng = self.engineer
        adm = self.pdm_admin
        parent_dir = self.scratch_dir(adm, prefix="del_p")
        child_dir = self.scratch_dir(adm, parent_id=parent_dir, prefix="del_c")
        eid, _ = self.make_entry(eng, child_dir, prefix="orphan_restore")

        eng.write("hp.entry", eid, {"deleted": True})
        adm.write("hp.directory", parent_dir, {"deleted": True})
        self.assertTrue(self.admin.read_field("hp.directory", child_dir, "deleted"))

        self.assert_all_rpc_denied(
            (
                (eng, "hp.entry", "write", [[eid], {"deleted": False}]),
                (adm, "hp.directory", "write", [[child_dir], {"deleted": False}]),
                (eng, "hp.entry", "write", [[eid], {"deleted": False, "dir_id": self.vault.sub_dir_id}]),
            ),
            expected="UserError",
        )
        self.assertTrue(self.admin.read_field("hp.entry", eid, "deleted"))

        # Administrator restoring while moving to an active directory succeeds
        self.assertTrue(adm.write("hp.entry", eid, {"deleted": False, "dir_id": self.vault.sub_dir_id}))
        self.assertFalse(self.admin.read_field("hp.entry", eid, "deleted"))

    @tier(2)
    @feature("F3")
    def test_checkout_and_version_create_rejected_inside_deleted_directory(self) -> None:
        parent_dir = self.scratch_dir(self.pdm_admin, prefix="del_co_p")
        child_dir = self.scratch_dir(self.pdm_admin, parent_id=parent_dir, prefix="del_co_c")

        e_free, v_free = self.make_entry(self.engineer, child_dir, prefix="del_free", content=b"v1")
        e_held, v_held = self.make_entry(self.engineer, child_dir, prefix="del_held", content=b"v1")
        e_nover = self.make_entry(self.engineer, child_dir, prefix="del_nv", with_version=False)

        self.assertTrue(self.checkout(self.engineer, v_held))
        self.pdm_admin.write("hp.directory", parent_dir, {"deleted": True})

        b64_body = b64_encode(b"v2-bypass")
        self.assert_all_rpc_denied(
            (
                (self.engineer, "hp.version", "checkout_entry", [v_free, self.vault.sample_node_id]),
                (self.engineer, "hp.version", "write", [[v_free], {"checkout_user": self.vault.engineer.uid}]),
                (self.engineer, "hp.entry", "write", [[e_free], {"checkout_user": self.vault.engineer.uid}]),
                (self.engineer, "hp.version", "create", [{"entry_id": e_nover, "file_contents": b64_body}]),
                (self.engineer, "hp.version", "create", [{"entry_id": e_held, "file_contents": b64_body}]),
            ),
            expected="UserError",
        )

        self.assert_commit_result(
            self.commit_existing_version(self.engineer, e_held, dir_id=child_dir, content=b"v2-bypass"),
            committed=False,
        )
        self.assertEqual(self.admin.search("hp.version", [("entry_id", "=", e_held)]), [v_held])

    @tier(2)
    @feature("F3")
    def test_gc_uploads_skips_locked_upload_during_commit(self) -> None:
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="gc_race")
        txt_type = self.ctx.vault.sample_types["txt"]

        for trial in range(3):
            # Seed a 'used' upload so cleanup_filestore -> _gc_uploads always exercises unlink + spool GC
            self.upload_managed(eng, f"used-{trial}".encode("ascii"))
            used_row = {"name": unique_name(f"gc_used_{trial}", ".txt"), "dir_id": scratch_dir, "type_id": txt_type}
            c_used, _, r_used = self.stage_and_commit_managed(eng, [("hp.entry", used_row)])
            self.assertTrue(r_used["committed"])
            used_eid = self.ctx.admin.search("hp.entry", [("commit_id", "=", c_used)])[0]
            self.addCleanup(safe_permanent_delete, self.ctx.admin, [used_eid])

            payload = (f"ACTIVE-GC-RACE-{trial}-" * 2048).encode("ascii")
            active_up = self.upload_managed(eng, payload)
            commit_id = self.create_commit(eng, prefix=f"c_gc_{trial}")
            target_name = unique_name(f"gc_active_{trial}", ".txt")
            self.stage_entry_and_version(eng, commit_id, scratch_dir, target_name, upload_id=active_up)

            res_commit, res_gc = self._run_concurrent(
                lambda: self.start_commit(eng, commit_id),
                lambda: self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", []),
                timeout=30.0,
            )

            self.assert_commit_result(res_commit)
            self.assertIsInstance(res_gc, dict)

            created_eid = self.find_managed_entry(scratch_dir, target_name)
            read_res = self.ctx.viewer.execute_kw(
                "hp.version", "read_contents", [self._latest_version_id(created_eid), 0, len(payload)]
            )
            self.assertEqual(base64.b64decode(read_res["data"]), payload)

    @tier(2)
    @feature("F3")
    def test_deleted_directory_blocks_release_and_entry_move(self) -> None:
        parent_dir = self.scratch_dir(self.pdm_admin, prefix="del_rm_p")
        child_dir = self.scratch_dir(self.pdm_admin, parent_id=parent_dir, prefix="del_rm_c")
        eid, vid = self.make_entry(self.engineer, child_dir, prefix="del_rel_mv", content=b"v1")
        held_eid, held_vid = self.make_entry(self.engineer, child_dir, prefix="del_held_mv", content=b"v1")

        self.assertTrue(self.checkout(self.engineer, held_vid))
        rev_id = self.create_review(self.pdm_admin, vid)
        self.pdm_admin.write("hp.directory", parent_dir, {"deleted": True})

        self.assert_rpc_denied(
            self.pdm_admin, "hp.release.review", "reviewer_decision", [rev_id, True, "bad"], expected="UserError"
        )
        self.assertEqual(self.admin.search("hp.release", [("release_version_id", "=", vid)]), [])

        sub_dir_id = self.vault.sub_dir_id
        self.assert_all_rpc_denied(
            (
                (self.engineer, "hp.entry", "write", [[eid], {"dir_id": sub_dir_id}]),
                (self.engineer, "hp.entry", "write", [[eid], {"name": unique_name("escaped", ".txt")}]),
                (self.engineer, "hp.entry", "write", [[eid], {"deleted": True}]),
                (self.engineer, "hp.entry", "write", [[eid], {"deleted": False}]),
                (self.engineer, "hp.entry", "write", [[held_eid], {"is_checked_out": False, "dir_id": sub_dir_id}]),
            ),
            expected="UserError",
        )
        self.assertEqual(self.admin.read_m2o_id("hp.entry", eid, "dir_id"), child_dir)

        # Releasing existing checkout by holder remains allowed
        self.assertTrue(self.engineer.write("hp.entry", held_eid, {"is_checked_out": False}))
        self.assertFalse(self.admin.read_field("hp.entry", held_eid, "checkout_user"))
