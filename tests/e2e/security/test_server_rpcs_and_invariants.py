"""Odoo 16.0 Server RPC behavior, invariants, pairwise, and Tier 4 scenarios (F2 & F3)."""

from __future__ import annotations

import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import threading
import unittest

from tests.e2e.harness.odoo_rpc import OdooRpcFault
from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    MAX_CHUNK_BYTES,
    assert_rpc_fault,
    get_security_context,
    make_entry_and_version,
    make_scratch_dir,
    restore_settings,
    safe_permanent_delete,
    safe_unlink,
    set_bool_setting,
    snapshot_settings,
    stage_and_commit,
    unique_name,
    upload_bytes,
)


class TestServerRpcsAndInvariants(unittest.TestCase):
    """Opaque-box tests for F3 server RPCs, invariants, pairwise interactions, and Tier 4 scenarios."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.ctx = get_security_context()

    # ------------------------------------------------------------------ Tier 1 (F3)

    @tier(1)
    @feature("F3")
    def test_t1_root_and_last_available_directory_case_insensitive_walk(self) -> None:
        root_row = self.ctx.viewer.execute_kw(
            "hp.directory", "read", [[1], ["id", "name", "parent_id"]]
        )[0]
        self.assertEqual(root_row["id"], 1)
        self.assertEqual(root_row["name"], "root")
        self.assertFalse(root_row["parent_id"])

        walk1 = self.ctx.engineer.execute_kw(
            "hp.directory",
            "last_available_directory",
            [["pwa", "PROJECTS", "parts", "NewSub"]],
        )
        self.assertEqual(walk1["dir_id"], self.ctx.vault.sub_dir_id)
        self.assertEqual(walk1["index"], 2)
        self.assertEqual(
            walk1["known"],
            [self.ctx.vault.root_dir_id, self.ctx.vault.projects_dir_id, self.ctx.vault.sub_dir_id],
        )

        # Nested list unwrapped
        walk2 = self.ctx.viewer.execute_kw(
            "hp.directory",
            "last_available_directory",
            [[["pwa", "Projects", "Assembly"]]],
        )
        self.assertEqual(walk2["dir_id"], self.ctx.vault.assembly_dir_id)
        self.assertEqual(walk2["index"], 2)
        self.assertEqual(
            walk2["known"],
            [self.ctx.vault.root_dir_id, self.ctx.vault.projects_dir_id, self.ctx.vault.assembly_dir_id],
        )

    @tier(1)
    @feature("F3")
    def test_t1_directory_listing_and_recursive_entry_ids_deleted_filtering(self) -> None:
        active_map = self.ctx.viewer.execute_kw(
            "hp.directory", "get_entries", [[self.ctx.vault.sub_dir_id, False]]
        )
        self.assertIn("bracket.txt", active_map)
        self.assertNotIn("obsolete.txt", active_map)

        all_map = self.ctx.viewer.execute_kw(
            "hp.directory", "get_entries", [[self.ctx.vault.sub_dir_id, True]]
        )
        self.assertIn("bracket.txt", all_map)
        self.assertIn("obsolete.txt", all_map)
        self.assertTrue(all_map["obsolete.txt"]["deleted"])

        tree_no_entries = self.ctx.viewer.execute_kw(
            "hp.directory", "get_children_directories_by_id", [self.ctx.vault.root_dir_id, False]
        )
        self.assertEqual(tree_no_entries["id"], self.ctx.vault.root_dir_id)
        self.assertEqual(tree_no_entries["entries"], {})
        self.assertIn("Projects", tree_no_entries["directories"])
        self.assertNotIn("ArchiveDeleted", tree_no_entries["directories"])

        tree_with_entries = self.ctx.viewer.execute_kw(
            "hp.directory", "get_children_directories_by_id", [self.ctx.vault.root_dir_id, True]
        )
        parts_node = tree_with_entries["directories"]["Projects"]["directories"]["Parts"]
        self.assertIn("bracket.txt", parts_node["entries"])
        self.assertNotIn("obsolete.txt", parts_node["entries"])

        ids_active = set(
            self.ctx.viewer.execute_kw(
                "hp.directory", "get_all_entry_ids", [self.ctx.vault.root_dir_id, False, True]
            )
        )
        ids_with_deleted = set(
            self.ctx.viewer.execute_kw(
                "hp.directory", "get_all_entry_ids", [self.ctx.vault.root_dir_id, True, True]
            )
        )
        self.assertIn(self.ctx.vault.sample_entries["clean"], ids_active)
        self.assertNotIn(self.ctx.vault.sample_entries["deleted"], ids_active)
        self.assertIn(self.ctx.vault.sample_entries["deleted"], ids_with_deleted)

        # Direct entries only (withSubEntries=False) at root excludes Parts/bracket.txt
        root_only_ids = set(
            self.ctx.viewer.execute_kw(
                "hp.directory", "get_all_entry_ids", [self.ctx.vault.root_dir_id, False, False]
            )
        )
        self.assertNotIn(self.ctx.vault.sample_entries["clean"], root_only_ids)

    @tier(1)
    @feature("F3")
    def test_t1_recursive_dependencies_and_chunked_read_contents_roundtrip(self) -> None:
        drw_vid = self.ctx.vault.sample_versions["frame.slddrw"]
        drw_eid = self.ctx.vault.sample_entries["frame.slddrw"]
        expected_vids = {
            self.ctx.vault.sample_versions[k]
            for k in ("frame.slddrw", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt")
        }
        expected_eids = {
            self.ctx.vault.sample_entries[k]
            for k in ("frame.slddrw", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt")
        }

        got_vids = set(
            self.ctx.viewer.execute_kw(
                "hp.version", "get_recursive_dependency_versions", [[drw_vid]]
            )
        )
        self.assertEqual(got_vids, expected_vids)

        got_eids = set(
            self.ctx.viewer.execute_kw(
                "hp.version", "get_recursive_dependency_entries", [[drw_vid]]
            )
        )
        self.assertEqual(got_eids, expected_eids)

        got_by_entries = set(
            self.ctx.viewer.execute_kw(
                "hp.version", "get_recursive_dependency_entries_by_entries", [[drw_eid]]
            )
        )
        self.assertEqual(got_by_entries, expected_eids)

        # Chunked read_contents roundtrip on 6,000,000-byte frame.sldasm
        frame_vid = self.ctx.vault.sample_versions["frame.sldasm"]
        buf = bytearray()
        offset = 0
        expected_sha = None
        while True:
            piece = self.ctx.viewer.execute_kw(
                "hp.version", "read_contents", [frame_vid, offset, 1_000_000]
            )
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
        scratch_dir = make_scratch_dir(self.ctx.admin, self.ctx.vault.assembly_dir_id, prefix="dg_lat")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        bolt_eid = self.ctx.vault.sample_entries["bolt.sldprt"]
        bolt_vid = self.ctx.vault.sample_versions["bolt.sldprt"]
        plate_eid = self.ctx.vault.sample_entries["plate.sldprt"]
        arm_eid = self.ctx.vault.sample_entries["arm.sldasm"]
        frame_eid = self.ctx.vault.sample_entries["frame.sldasm"]
        drw_eid = self.ctx.vault.sample_entries["frame.slddrw"]

        # Create old.sldasm v1 depending on bolt.sldprt, then v2 with NO dependencies
        old_eid, old_v1 = make_entry_and_version(
            self.ctx.admin,
            scratch_dir,
            unique_name("old", ".sldasm"),
            self.ctx.vault.sample_types["sldasm"],
            content=b"old v1",
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [old_eid])
        self.ctx.admin.execute_kw("hp.version", "write", [[old_v1], {"child_ids": [(6, 0, [bolt_vid])]}])
        self.ctx.admin.execute_kw(
            "hp.version",
            "create",
            [{"entry_id": old_eid, "dir_id": scratch_dir, "file_contents": base64.b64encode(b"old v2").decode("ascii")}],
        )

        # children from frame.sldasm -> frame, arm, bolt, plate
        g_children = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [frame_eid, "children"])
        child_node_ids = {n["id"] for n in g_children["nodes"]}
        self.assertEqual(child_node_ids, {frame_eid, arm_eid, bolt_eid, plate_eid})
        self.assertFalse(g_children["truncated"])

        # parents from bolt.sldprt excludes old.sldasm (only latest versions count)
        g_parents = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [bolt_eid, "parents"])
        parent_node_ids = {n["id"] for n in g_parents["nodes"]}
        self.assertNotIn(old_eid, parent_node_ids)
        self.assertTrue({bolt_eid, arm_eid, frame_eid, drw_eid}.issubset(parent_node_ids))

        # both from arm.sldasm -> parents (frame, drw) + arm + children (bolt, plate)
        g_both = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [arm_eid, "both"])
        both_node_ids = {n["id"] for n in g_both["nodes"]}
        self.assertTrue({drw_eid, frame_eid, arm_eid, bolt_eid, plate_eid}.issubset(both_node_ids))
        for node in g_both["nodes"]:
            self.assertIn("name", node)
            self.assertIn("version_id", node)
            self.assertIn("path", node)

    @tier(1)
    @feature("F3")
    def test_t1_release_review_approve_and_reject_workflows(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="rel_wf")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        e1, v1 = make_entry_and_version(
            self.ctx.pdm_admin, scratch_dir, unique_name("rel_ok", ".txt"), self.ctx.vault.sample_types["txt"]
        )
        e2, v2 = make_entry_and_version(
            self.ctx.pdm_admin, scratch_dir, unique_name("rel_rej", ".txt"), self.ctx.vault.sample_types["txt"]
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [e1, e2])

        r1 = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [
                    {
                        "review_release_version_id": v1,
                        "review_user_id": self.ctx.vault.engineer.uid,
                        "review_deadline": "2026-12-31 00:00:00",
                    }
                ],
            )
        )
        r2 = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": v2, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [r1, r2])

        res_ok = self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [r1, True, "OK"])
        self.assertTrue(res_ok["reviewed"])
        self.assertTrue(res_ok["accepted"])
        rel_id = int(res_ok["release_id"])
        self.assertGreater(rel_id, 0)

        r1_row = self.ctx.pdm_admin.execute_kw(
            "hp.release.review", "read", [[r1], ["review_deadline", "release_id"]]
        )[0]
        self.assertFalse(r1_row["review_deadline"])
        self.assertEqual(r1_row["release_id"][0], rel_id)
        v1_row = self.ctx.pdm_admin.execute_kw("hp.version", "read", [[v1], ["release_id"]])[0]
        self.assertEqual(v1_row["release_id"][0], rel_id)
        e1_row = self.ctx.pdm_admin.execute_kw("hp.entry", "read", [[e1], ["latest_release_id", "name"]])[0]
        self.assertEqual(e1_row["latest_release_id"][0], rel_id)
        entries_map = self.ctx.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]])
        self.assertEqual(entries_map[e1_row["name"]]["release"], rel_id)

        res_rej = self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [r2, False, "Rejected"])
        self.assertTrue(res_rej["reviewed"])
        self.assertFalse(res_rej["accepted"])
        self.assertIs(res_rej["release_id"], False)
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.release", "search", [[("release_version_id", "=", v2)]]),
            [],
        )

    @tier(1)
    @feature("F3")
    def test_t1_chunked_upload_and_atomic_start_commit_lifecycle(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.assembly_dir_id, prefix="big_commit")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        # > 8 MiB payload split across 2 upload_chunk calls
        payload = b"ABCD1234" * ((MAX_CHUNK_BYTES + 4096) // 8)
        expected_sha = hashlib.sha1(payload).hexdigest()
        upload_id = upload_bytes(self.ctx.engineer, payload, chunk_size=MAX_CHUNK_BYTES)
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [upload_id])

        asm_name = unique_name("big_asm", ".sldasm")
        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("big_c"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])

        s_entry = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.entry",
                        "payload": {
                            "name": asm_name,
                            "dir_id": scratch_dir,
                            "type_id": self.ctx.vault.sample_types["sldasm"],
                        },
                    }
                ],
            )
        )
        s_ver = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.version",
                        "payload": {"entry_id": s_entry, "dir_id": scratch_dir, "upload_id": upload_id},
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": commit_id,
                    "commit_id": commit_id,
                    "target_model": "hp.version.property",
                    "payload": {
                        "version_id": s_ver,
                        "prop_id": self.ctx.vault.sample_properties["PartNum"],
                        "sw_config_name": "Default",
                        "text_value": "ASM-BIG-01",
                    },
                }
            ],
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": commit_id,
                    "commit_id": commit_id,
                    "target_model": "hp.version.relationship",
                    "payload": {
                        "version": {"version_staged_id": s_ver},
                        "windows_complete_name": "root\\Projects\\Assembly\\bolt.sldprt",
                        "path": "bolt.sldprt",
                    },
                }
            ],
        )

        res = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]])[0]
        self.assertTrue(res["committed"])
        self.assertFalse(res["errored"])

        created_eid = self.ctx.admin.execute_kw(
            "hp.entry", "search", [[("dir_id", "=", scratch_dir), ("name", "=", asm_name)]]
        )[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [created_eid])

        entry_row = self.ctx.admin.execute_kw(
            "hp.entry", "read", [[created_eid], ["latest_version_id"]]
        )[0]
        vid = entry_row["latest_version_id"][0]
        ver_row = self.ctx.admin.execute_kw(
            "hp.version", "read", [[vid], ["file_size", "checksum", "child_ids", "version_property_ids"]]
        )[0]
        self.assertEqual(ver_row["file_size"], len(payload))
        self.assertEqual(ver_row["checksum"], expected_sha)
        self.assertIn(self.ctx.vault.sample_versions["bolt.sldprt"], ver_row["child_ids"])
        self.assertEqual(len(ver_row["version_property_ids"]), 1)

        up_row = self.ctx.admin.execute_kw("hp.upload", "read", [[upload_id], ["state"]])[0]
        self.assertEqual(up_row["state"], "used")

        # Download back via read_contents in 2 pieces
        p1 = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, 0, MAX_CHUNK_BYTES])
        p2 = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, MAX_CHUNK_BYTES, MAX_CHUNK_BYTES])
        downloaded = base64.b64decode(p1["data"]) + base64.b64decode(p2["data"])
        self.assertEqual(downloaded, payload)

    @tier(1)
    @feature("F3")
    def test_t1_admin_permanent_delete_cascades_releases_reviews_and_versions(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="pdel")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        eid, vid = make_entry_and_version(
            self.ctx.pdm_admin,
            scratch_dir,
            unique_name("purge_me", ".sldasm"),
            self.ctx.vault.sample_types["sldasm"],
            content=b"purge payload\n",
        )
        bolt_vid = self.ctx.vault.sample_versions["bolt.sldprt"]
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[vid], {"child_ids": [(6, 0, [bolt_vid])]}])
        vp_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.version.property",
                "create",
                [
                    {
                        "version_id": vid,
                        "prop_id": self.ctx.vault.sample_properties["PartNum"],
                        "text_value": "PURGE-1",
                    }
                ],
            )
        )
        rev_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        dec = self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [rev_id, True, "ship"])
        rel_id = int(dec["release_id"])
        rel_ver_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.version.rel",
                "create",
                [{"release_id": rel_id, "release_version": bolt_vid}],
            )
        )
        att_ids = self.ctx.admin.execute_kw(
            "ir.attachment",
            "search",
            [[("res_model", "=", "hp.version"), ("res_id", "=", vid), ("res_field", "=", "file_contents")]],
        )
        self.assertTrue(att_ids)

        self.assertIs(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[eid]]), True)

        for model, rec_id in (
            ("hp.entry", eid),
            ("hp.version", vid),
            ("hp.version.property", vp_id),
            ("hp.release", rel_id),
            ("hp.release.review", rev_id),
            ("hp.release.version.rel", rel_ver_id),
        ):
            self.assertEqual(self.ctx.admin.execute_kw(model, "search", [[("id", "=", rec_id)]]), [])
        self.assertEqual(
            self.ctx.admin.execute_kw("ir.attachment", "search", [[("id", "in", att_ids)]]), []
        )
        # Referenced child bolt.sldprt remains intact
        self.assertEqual(self.ctx.admin.execute_kw("hp.version", "search", [[("id", "=", bolt_vid)]]), [bolt_vid])

    # ------------------------------------------------------------------ Tier 2 (F3)

    @tier(2)
    @feature("F3")
    def test_t2_deleted_directories_excluded_from_last_available_and_traversal(self) -> None:
        sub_del_dir = make_scratch_dir(self.ctx.admin, self.ctx.vault.root_dir_id, prefix="DelSubDir")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [sub_del_dir])
        del_sub_eid, _ = make_entry_and_version(
            self.ctx.admin,
            sub_del_dir,
            unique_name("inside_deleted_dir", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [del_sub_eid])
        self.ctx.pdm_admin.execute_kw("hp.directory", "write", [[sub_del_dir], {"deleted": True}])

        sub_del_name = self.ctx.admin.execute_kw("hp.directory", "read", [[sub_del_dir], ["name"]])[0]["name"]
        for folder_name, folder_id in (("ArchiveDeleted", self.ctx.vault.deleted_dir_id), (sub_del_name, sub_del_dir)):
            walk = self.ctx.engineer.execute_kw(
                "hp.directory", "last_available_directory", [["pwa", folder_name, "Sub"]]
            )
            self.assertEqual(walk["index"], 0)
            self.assertEqual(walk["dir_id"], self.ctx.vault.root_dir_id)

            self.assertEqual(
                self.ctx.engineer.execute_kw(
                    "hp.directory", "get_children_directories_by_id", [folder_id, True]
                ),
                {},
            )
            self.assertEqual(
                self.ctx.engineer.execute_kw(
                    "hp.directory", "get_entries", [[folder_id, False]]
                ),
                {},
            )
            self.assertEqual(
                self.ctx.engineer.execute_kw(
                    "hp.directory", "get_all_entry_ids", [folder_id, False, True]
                ),
                [],
            )

        self.assertIn(
            del_sub_eid,
            {
                v["id"]
                for v in self.ctx.engineer.execute_kw(
                    "hp.directory", "get_entries", [[sub_del_dir, True]]
                ).values()
            },
        )

    @tier(2)
    @feature("F3")
    def test_t2_recursive_deps_cycle_safe_and_skip_deleted_entries(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.admin, self.ctx.vault.assembly_dir_id, prefix="cyc_dep")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        ea, va = make_entry_and_version(
            self.ctx.admin, scratch_dir, unique_name("cycA", ".sldasm"), self.ctx.vault.sample_types["sldasm"]
        )
        eb, vb = make_entry_and_version(
            self.ctx.admin, scratch_dir, unique_name("cycB", ".sldasm"), self.ctx.vault.sample_types["sldasm"]
        )
        ec, vc = make_entry_and_version(
            self.ctx.admin, scratch_dir, unique_name("cycC", ".sldasm"), self.ctx.vault.sample_types["sldasm"]
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [ea, eb, ec])

        self.ctx.admin.execute_kw("hp.version", "write", [[va], {"child_ids": [(6, 0, [vb])]}])
        self.ctx.admin.execute_kw("hp.version", "write", [[vb], {"child_ids": [(6, 0, [vc])]}])
        self.ctx.admin.execute_kw("hp.version", "write", [[vc], {"child_ids": [(6, 0, [va])]}])

        self.assertEqual(
            set(self.ctx.engineer.execute_kw("hp.version", "get_recursive_dependency_versions", [[va]])),
            {va, vb, vc},
        )
        self.assertEqual(
            set(self.ctx.engineer.execute_kw("hp.version", "get_recursive_dependency_entries", [[va]])),
            {ea, eb, ec},
        )
        self.assertEqual(
            set(self.ctx.engineer.execute_kw("hp.version", "get_recursive_dependency_entries_by_entries", [[ea]])),
            {ea, eb, ec},
        )

        # Mark B deleted -> traversal stops at A, excluding B and C
        self.ctx.pdm_admin.execute_kw("hp.entry", "write", [[eb], {"deleted": True}])
        self.assertEqual(
            set(self.ctx.engineer.execute_kw("hp.version", "get_recursive_dependency_entries", [[va]])),
            {ea},
        )
        self.assertEqual(
            set(self.ctx.engineer.execute_kw("hp.version", "get_recursive_dependency_entries_by_entries", [[ea]])),
            {ea},
        )

    @tier(2)
    @feature("F3")
    def test_t2_dependency_graph_both_cycle_and_tight_limits(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.assembly_dir_id, prefix="dg_lim")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        asm_type = self.ctx.vault.sample_types["sldasm"]
        er, vr = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("R", ".sldasm"), asm_type)
        ec, vc = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("C", ".sldasm"), asm_type)
        ep, vp = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("P", ".sldasm"), asm_type)
        ex, vx = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("X", ".sldasm"), asm_type)
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [er, ec, ep, ex])

        # R -> C -> P -> R plus X -> P
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[vr], {"child_ids": [(6, 0, [vc])]}])
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[vc], {"child_ids": [(6, 0, [vp])]}])
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[vp], {"child_ids": [(6, 0, [vr])]}])
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[vx], {"child_ids": [(6, 0, [vp])]}])

        g_both = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [er, "both"])
        both_ids = {n["id"] for n in g_both["nodes"]}
        self.assertEqual(both_ids, {er, ec, ep, ex})

        # Hub with 4 children + 2 parents and max_nodes=4
        hub_e, hub_v = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("HUB", ".sldasm"), asm_type)
        children = [
            make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name(f"HC{i}", ".sldasm"), asm_type)
            for i in range(4)
        ]
        parents = [
            make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name(f"HP{i}", ".sldasm"), asm_type)
            for i in range(2)
        ]
        self.addCleanup(
            safe_permanent_delete,
            self.ctx.admin,
            [hub_e] + [e for e, _ in children] + [e for e, _ in parents],
        )
        self.ctx.pdm_admin.execute_kw(
            "hp.version", "write", [[hub_v], {"child_ids": [(6, 0, [v for _, v in children])]}]
        )
        for _, pv in parents:
            self.ctx.pdm_admin.execute_kw("hp.version", "write", [[pv], {"child_ids": [(6, 0, [hub_v])]}])

        g_cap = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [hub_e, "both", 50, 4])
        cap_ids = {n["id"] for n in g_cap["nodes"]}
        self.assertTrue(g_cap["truncated"])
        self.assertLessEqual(len(cap_ids), 4)
        self.assertTrue(cap_ids & {e for e, _ in children})
        self.assertTrue(cap_ids & {e for e, _ in parents})

        # max_depth=1 stops before grandparent/grandchild
        g_e, g_v = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("DG_G", ".sldasm"), asm_type)
        h_e, h_v = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("DG_H", ".sldasm"), asm_type)
        i_e, i_v = make_entry_and_version(self.ctx.pdm_admin, scratch_dir, unique_name("DG_I", ".sldasm"), asm_type)
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [g_e, h_e, i_e])
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[g_v], {"child_ids": [(6, 0, [h_v])]}])
        self.ctx.pdm_admin.execute_kw("hp.version", "write", [[h_v], {"child_ids": [(6, 0, [i_v])]}])

        g_depth = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [g_e, "children", 1, 50])
        depth_ids = {n["id"] for n in g_depth["nodes"]}
        self.assertEqual(depth_ids, {g_e, h_e})
        self.assertTrue(g_depth["truncated"])

    @tier(2)
    @feature("F3")
    def test_t2_release_review_error_cases_and_deleted_target_guard(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="rev_err")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        eid, vid = make_entry_and_version(
            self.ctx.pdm_admin, scratch_dir, unique_name("rev_err", ".txt"), self.ctx.vault.sample_types["txt"]
        )
        del_eid, del_vid = make_entry_and_version(
            self.ctx.pdm_admin, scratch_dir, unique_name("rev_del", ".txt"), self.ctx.vault.sample_types["txt"]
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid, del_eid])

        r_ok = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        r_del = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": del_vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [r_ok, r_del])

        # Non-admin denied
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.release.review", "reviewer_decision", [r_ok, True, "no"]),
            expected_names="AccessError",
        )
        # accepted=None -> ValidationError
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [r_ok, None, "bad"]),
            expected_names="ValidationError",
        )
        # Missing review_id -> UserError
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [999999999, True, "missing"]),
            expected_names="UserError",
        )
        # Approve once, then duplicate -> UserError
        self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [r_ok, True, "first"])
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [r_ok, False, "dup"]),
            expected_names="UserError",
        )
        # Approve deleted target -> UserError, no release created
        self.ctx.pdm_admin.execute_kw("hp.entry", "write", [[del_eid], {"deleted": True}])
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [r_del, True, "deleted"]),
            expected_names="UserError",
        )
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.release", "search", [[("release_version_id", "=", del_vid)]]),
            [],
        )

    @tier(2)
    @feature("F3")
    def test_t2_commit_relationship_exact_path_no_cross_folder_fallback(self) -> None:
        decoy_name = unique_name("decoy", ".sldprt")
        decoy_eid, _ = make_entry_and_version(
            self.ctx.engineer,
            self.ctx.vault.sub_dir_id,
            decoy_name,
            self.ctx.vault.sample_types["sldprt"],
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [decoy_eid])

        asm_name = unique_name("lib_asm", ".sldasm")
        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("c_nofallback"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])

        s_entry = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.entry",
                        "payload": {
                            "name": asm_name,
                            "dir_id": self.ctx.vault.library_dir_id,
                            "type_id": self.ctx.vault.sample_types["sldasm"],
                        },
                    }
                ],
            )
        )
        s_ver = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.version",
                        "payload": {
                            "entry_id": s_entry,
                            "dir_id": self.ctx.vault.library_dir_id,
                            "file_contents": base64.b64encode(b"asm bytes").decode("ascii"),
                        },
                    }
                ],
            )
        )
        s_rel = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.version.relationship",
                        "payload": {
                            "version": {"version_staged_id": s_ver},
                            "windows_complete_name": f"root\\Library\\{decoy_name}",
                            "path": decoy_name,
                        },
                    }
                ],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [s_entry, s_ver, s_rel])

        res = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]])[0]
        self.assertTrue(res["committed"])
        self.assertFalse(res["errored"])

        asm_eid = self.ctx.admin.execute_kw(
            "hp.entry", "search", [[("dir_id", "=", self.ctx.vault.library_dir_id), ("name", "=", asm_name)]]
        )[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [asm_eid])

        asm_vid = self.ctx.admin.execute_kw("hp.entry", "read", [[asm_eid], ["latest_version_id"]])[0]["latest_version_id"][0]
        asm_vrow = self.ctx.admin.execute_kw("hp.version", "read", [[asm_vid], ["child_ids"]])[0]
        self.assertEqual(asm_vrow["child_ids"], [])

        rel_row = self.ctx.admin.execute_kw("hp.record.staged", "read", [[s_rel], ["payload"]])[0]
        self.assertIs(rel_row["payload"].get("skipped"), True)
        self.assertIs(rel_row["payload"].get("complete"), False)

    @tier(2)
    @feature("F3")
    def test_t2_settings_noupdate_and_cleanup_filestore_boundaries(self) -> None:
        for xml_name in ("hp_settings_restrict_properties", "hp_settings_restrict_types"):
            rows = self.ctx.admin.execute_kw(
                "ir.model.data",
                "search_read",
                [[("module", "=", "hackpdm"), ("name", "=", xml_name)]],
                {"fields": ["noupdate"], "limit": 1},
            )
            self.assertEqual(len(rows), 1, f"Missing ir.model.data hackpdm.{xml_name}")
            self.assertTrue(rows[0]["noupdate"], f"Expected noupdate=True on hackpdm.{xml_name}")

        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.version", "cleanup_filestore", []),
            expected_names="AccessError",
        )
        stats = self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", [])
        self.assertIn("orphan_attachments_removed", stats)
        self.assertIn("uploads_removed", stats)
        self.assertIn("orphan_spools_removed", stats)

    @tier(2)
    @feature("F3")
    def test_t2_checkout_old_version_locks_latest_and_rejects_deleted(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="co_old")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        eid, v1 = make_entry_and_version(
            self.ctx.engineer, scratch_dir, unique_name("co_old", ".txt"), self.ctx.vault.sample_types["txt"], b"v1"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id])
        v2 = int(
            self.ctx.engineer.execute_kw(
                "hp.version",
                "create",
                [{"entry_id": eid, "dir_id": scratch_dir, "file_contents": base64.b64encode(b"v2").decode("ascii")}],
            )
        )

        # Calling checkout_entry with OLD v1 locks latest version v2
        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id])
        )
        v2_row = self.ctx.admin.execute_kw("hp.version", "read", [[v2], ["checkout_user"]])[0]
        self.assertEqual(v2_row["checkout_user"][0], self.ctx.vault.engineer.uid)

        # engineer2 cannot check out or create v3
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.version", "checkout_entry", [v2, self.ctx.vault.sample_node_id]),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.version",
                "create",
                [{"entry_id": eid, "file_contents": base64.b64encode(b"v3").decode("ascii")}],
            ),
            expected_names="UserError",
        )

        # Deleted entry cannot be checked out
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version", "checkout_entry", [self.ctx.vault.sample_versions["deleted"], self.ctx.vault.sample_node_id]
            ),
            expected_names="UserError",
        )

    @tier(2)
    @feature("F3")
    def test_t2_permanent_delete_denies_non_admin_and_ignores_missing_ids(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.admin, self.ctx.vault.sub_dir_id, prefix="pd_perm")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        eid, _ = make_entry_and_version(
            self.ctx.admin, scratch_dir, unique_name("keep_me", ".txt"), self.ctx.vault.sample_types["txt"]
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        for sess in (self.ctx.viewer, self.ctx.engineer):
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw("hp.entry", "permanent_delete", [[eid]]),
                expected_names="AccessError",
            )
        self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [eid])

        self.assertIs(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[]]), True)
        self.assertIs(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[999999999]]), True)

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_checkout_lock_release_and_commit_checkin_invariant(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="t3_co")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        eid, v1 = make_entry_and_version(
            self.ctx.engineer, scratch_dir, unique_name("co_ci", ".txt"), self.ctx.vault.sample_types["txt"], b"v1"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id])
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.version",
                "create",
                [{"entry_id": eid, "file_contents": base64.b64encode(b"hijack").decode("ascii")}],
            ),
            expected_names="UserError",
        )
        c_bad, _, r_bad = stage_and_commit(
            self.ctx.engineer2,
            self.ctx.vault.sample_node_id,
            [
                (
                    "hp.version",
                    {
                        "__internal__existing": True,
                        "entry_id": eid,
                        "dir_id": scratch_dir,
                        "file_contents": base64.b64encode(b"hijack").decode("ascii"),
                    },
                )
            ],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_bad])
        self.assertFalse(r_bad["committed"])
        self.assertTrue(r_bad["errored"])

        # engineer commits v2 via start_commit -> clears checkout on v1
        c_ok, _, r_ok = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [
                (
                    "hp.version",
                    {
                        "__internal__existing": True,
                        "entry_id": eid,
                        "dir_id": scratch_dir,
                        "file_contents": base64.b64encode(b"v2").decode("ascii"),
                    },
                )
            ],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_ok])
        self.assertTrue(r_ok["committed"])

        v2 = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["latest_version_id"]])[0]["latest_version_id"][0]
        self.assertTrue(
            self.ctx.engineer2.execute_kw("hp.version", "checkout_entry", [v2, self.ctx.vault.sample_node_id])
        )

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_logical_delete_and_restore_across_directory_and_dep_rpcs(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.assembly_dir_id, prefix="t3_del")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        leaf_name = unique_name("leaf", ".sldprt")
        leaf_e, leaf_v = make_entry_and_version(
            self.ctx.engineer, scratch_dir, leaf_name, self.ctx.vault.sample_types["sldprt"], b"leaf"
        )
        top_e, top_v = make_entry_and_version(
            self.ctx.engineer, scratch_dir, unique_name("top", ".sldasm"), self.ctx.vault.sample_types["sldasm"], b"top"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [leaf_e, top_e])
        self.ctx.admin.execute_kw("hp.version", "write", [[top_v], {"child_ids": [(6, 0, [leaf_v])]}])

        # Soft-delete leaf
        self.ctx.engineer.execute_kw("hp.entry", "write", [[leaf_e], {"deleted": True}])
        self.assertNotIn(
            leaf_name,
            self.ctx.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]]),
        )
        self.assertNotIn(
            leaf_e,
            self.ctx.viewer.execute_kw("hp.directory", "get_all_entry_ids", [scratch_dir, False, True]),
        )
        self.assertNotIn(
            leaf_e,
            self.ctx.viewer.execute_kw("hp.version", "get_recursive_dependency_entries", [[top_v]]),
        )

        # Restore leaf
        self.ctx.engineer.execute_kw("hp.entry", "write", [[leaf_e], {"deleted": False}])
        self.assertIn(
            leaf_name,
            self.ctx.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]]),
        )
        self.assertIn(
            leaf_e,
            self.ctx.viewer.execute_kw("hp.directory", "get_all_entry_ids", [scratch_dir, False, True]),
        )
        self.assertIn(
            leaf_e,
            self.ctx.viewer.execute_kw("hp.version", "get_recursive_dependency_entries", [[top_v]]),
        )

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_restrict_types_commit_failure_and_clear_commit_recovery(self) -> None:
        orig = snapshot_settings(self.ctx.admin, ["restrict_types"])
        self.addCleanup(restore_settings, self.ctx.admin, orig)
        set_bool_setting(self.ctx.admin, "restrict_types", True)

        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="t3_rt")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        good_name = unique_name("recover_good", ".txt")
        bad_name = unique_name("recover_bad", ".exe")
        c1, _, r1 = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [
                ("hp.entry", {"name": good_name, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}),
                ("hp.entry", {"name": bad_name, "dir_id": scratch_dir}),
            ],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c1])
        self.assertFalse(r1["committed"])
        self.assertTrue(r1["errored"])
        self.assertEqual(r1["staged_ids"], [])
        self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("name", "=", good_name)]]), [])

        # Stage on fresh commit, clear_commit, re-stage valid entry + version, and commit cleanly
        c2 = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("c2_rec"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c2])
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c2,
                    "commit_id": c2,
                    "target_model": "hp.entry",
                    "payload": {"name": unique_name("discard", ".txt"), "dir_id": scratch_dir},
                }
            ],
        )
        self.assertIs(self.ctx.engineer.execute_kw("hp.pdm.commit", "clear_commit", [[c2]]), True)
        c2_row = self.ctx.engineer.execute_kw("hp.pdm.commit", "read", [[c2], ["staged_ids", "errored"]])[0]
        self.assertEqual(c2_row["staged_ids"], [])
        self.assertFalse(c2_row["errored"])

        s_e = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c2,
                        "commit_id": c2,
                        "target_model": "hp.entry",
                        "payload": {"name": good_name, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]},
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c2,
                    "commit_id": c2,
                    "target_model": "hp.version",
                    "payload": {
                        "entry_id": s_e,
                        "dir_id": scratch_dir,
                        "file_contents": base64.b64encode(b"recovered").decode("ascii"),
                    },
                }
            ],
        )
        r2 = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c2]])[0]
        self.assertTrue(r2["committed"])
        self.assertFalse(r2["errored"])
        created_eid = self.ctx.admin.execute_kw("hp.entry", "search", [[("name", "=", good_name)]])[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [created_eid])

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_upload_spool_isolation_with_atomic_commit_failure(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="t3_up")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        dup_name = unique_name("dup_guard", ".txt")
        dup_eid, _ = make_entry_and_version(
            self.ctx.engineer, scratch_dir, dup_name, self.ctx.vault.sample_types["txt"], b"existing"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [dup_eid])

        payload = b"spool-isolation-payload-12345"
        upload_id = upload_bytes(self.ctx.engineer, payload)
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [upload_id])

        # engineer2 tries to steal engineer's upload_id
        e2_eid = int(
            self.ctx.engineer2.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("steal", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            )
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [e2_eid])
        c_steal, _, r_steal = stage_and_commit(
            self.ctx.engineer2,
            self.ctx.vault.sample_node_id,
            [("hp.version", {"__internal__existing": True, "entry_id": e2_eid, "upload_id": upload_id})],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_steal])
        self.assertFalse(r_steal["committed"])
        self.assertTrue(r_steal["errored"])
        self.assertEqual(self.ctx.admin.execute_kw("hp.upload", "read", [[upload_id], ["state"]])[0]["state"], "done")

        # engineer stages upload_id alongside a duplicate entry name -> rollback -> upload stays 'done'
        new_name = unique_name("clean_up", ".txt")
        c_rb = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("c_rb"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_rb])
        s_new = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_rb,
                        "commit_id": c_rb,
                        "target_model": "hp.entry",
                        "payload": {"name": new_name, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]},
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c_rb,
                    "commit_id": c_rb,
                    "target_model": "hp.version",
                    "payload": {"entry_id": s_new, "dir_id": scratch_dir, "upload_id": upload_id},
                }
            ],
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c_rb,
                    "commit_id": c_rb,
                    "target_model": "hp.entry",
                    "payload": {"name": dup_name, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]},
                }
            ],
        )
        r_rb = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c_rb]])[0]
        self.assertFalse(r_rb["committed"])
        self.assertTrue(r_rb["errored"])
        self.assertEqual(self.ctx.admin.execute_kw("hp.upload", "read", [[upload_id], ["state"]])[0]["state"], "done")

        # Clean commit succeeds and marks upload 'used'
        c_ok = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("c_ok"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_ok])
        s_new2 = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_ok,
                        "commit_id": c_ok,
                        "target_model": "hp.entry",
                        "payload": {"name": new_name, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]},
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c_ok,
                    "commit_id": c_ok,
                    "target_model": "hp.version",
                    "payload": {"entry_id": s_new2, "dir_id": scratch_dir, "upload_id": upload_id},
                }
            ],
        )
        r_ok = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c_ok]])[0]
        self.assertTrue(r_ok["committed"])
        created_eid = self.ctx.admin.execute_kw("hp.entry", "search", [[("name", "=", new_name)]])[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [created_eid])
        self.assertEqual(self.ctx.admin.execute_kw("hp.upload", "read", [[upload_id], ["state"]])[0]["state"], "used")

    # ------------------------------------------------------------------ Tier 4 (Multi-actor scenarios)

    @tier(4)
    @feature("F2")
    def test_t4_scenario_multi_actor_privilege_escalation_gauntlet(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.assembly_dir_id, prefix="t4_esc")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        part_e, part_v = make_entry_and_version(
            self.ctx.engineer, scratch_dir, unique_name("esc_part", ".sldprt"), self.ctx.vault.sample_types["sldprt"], b"part"
        )
        asm_e, asm_v = make_entry_and_version(
            self.ctx.engineer, scratch_dir, unique_name("esc_asm", ".sldasm"), self.ctx.vault.sample_types["sldasm"], b"asm"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [part_e, asm_e])
        self.ctx.admin.execute_kw("hp.version", "write", [[asm_v], {"child_ids": [(6, 0, [part_v])]}])

        eng_commit = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("esc_c"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [eng_commit])

        # 1. Unauthenticated probe
        assert_rpc_fault(
            self,
            lambda: self.ctx.client.execute_kw(0, "wrong", "hp.entry", "search", [[]]),
        )

        # 2. Viewer escalation probes
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.upload", "upload_begin", [1, "a" * 40]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.version", "checkout_entry", [asm_v, self.ctx.vault.sample_node_id]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("vw", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            ),
            expected_names="AccessError",
        )

        # 3. Engineer2 escalation probes against engineer's assets
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.upload",
                "create",
                [{"size": 1, "checksum": "a" * 40, "state": "done", "token": "hijack"}],
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.record.staged",
                "create",
                [{"committing_id": eng_commit, "target_model": "hp.entry", "payload": {"name": "x.txt"}}],
            ),
            expected_names="AccessError",
        )
        for bad_ver_vals in (
            {"child_ids": [(6, 0, [])]},
            {"release_id": self.ctx.vault.sample_release_id},
            {"node_latest_ids": [(6, 0, [self.ctx.vault.sample_node_id])]},
        ):
            assert_rpc_fault(
                self,
                lambda v=bad_ver_vals: self.ctx.engineer2.execute_kw("hp.version", "write", [[asm_v], v]),
                expected_names="AccessError",
            )

        polyglot = base64.b64encode(b"<html><script>alert(1)</script></html>").decode("ascii")
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.version", "write", [[asm_v], {"preview_image": polyglot}]),
            expected_names="AccessError",
        )
        oversized = base64.b64encode(b"\x89PNG\r\n\x1a\n" + b"\x00" * (4 * 1024 * 1024)).decode("ascii")
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.version", "write", [[asm_v], {"preview_image": oversized}]),
            expected_names="ValidationError",
        )

        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.release.review", "create", [{"review_release_version_id": asm_v}]
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.release.review", "reviewer_decision", [self.ctx.vault.sample_review_id, True, "hijack"]
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.entry", "permanent_delete", [[asm_e]]),
            expected_names="AccessError",
        )

        # Target assembly, links, and commit remain completely intact
        asm_row = self.ctx.admin.execute_kw(
            "hp.version", "read", [[asm_v], ["child_ids", "release_id", "node_latest_ids"]]
        )[0]
        self.assertEqual(asm_row["child_ids"], [part_v])
        self.assertFalse(asm_row["release_id"])
        self.assertEqual(asm_row["node_latest_ids"], [])
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.pdm.commit", "read", [[eng_commit], ["staged_ids"]])[0]["staged_ids"],
            [],
        )

    @tier(4)
    @feature("F3")
    def test_t4_scenario_concurrent_checkout_commit_release_and_admin_purge(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="t4_life")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        payload_v1 = b"LIFESTREAM-V1-" * 650_000  # ~9.1 MB
        up1 = upload_bytes(self.ctx.engineer, payload_v1, chunk_size=MAX_CHUNK_BYTES)
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [up1])

        fname = unique_name("lifecycle", ".txt")
        c1 = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("lc1"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c1])
        s_e = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c1,
                        "commit_id": c1,
                        "target_model": "hp.entry",
                        "payload": {"name": fname, "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]},
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c1,
                    "commit_id": c1,
                    "target_model": "hp.version",
                    "payload": {"entry_id": s_e, "dir_id": scratch_dir, "upload_id": up1},
                }
            ],
        )
        r1 = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c1]])[0]
        self.assertTrue(r1["committed"])

        eid = self.ctx.admin.execute_kw("hp.entry", "search", [[("name", "=", fname), ("dir_id", "=", scratch_dir)]])[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        v1 = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["latest_version_id"]])[0]["latest_version_id"][0]

        # Checkout by engineer blocks engineer2
        self.assertTrue(self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id]))
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id]),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.entry", "write", [[eid], {"deleted": True}]),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.entry", "write", [[eid], {"name": unique_name("ren", ".txt")}]),
            expected_names="UserError",
        )

        # engineer commits v2 (clears checkout)
        c2, _, r2 = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [
                (
                    "hp.version",
                    {
                        "__internal__existing": True,
                        "entry_id": eid,
                        "dir_id": scratch_dir,
                        "file_contents": base64.b64encode(b"v2 final").decode("ascii"),
                    },
                )
            ],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c2])
        self.assertTrue(r2["committed"])
        v2 = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["latest_version_id"]])[0]["latest_version_id"][0]

        # pdm_admin creates & approves release review
        rev_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": v2, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [rev_id])
        dec = self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [rev_id, True, "released"])
        rel_id = int(dec["release_id"])
        self.assertEqual(self.ctx.admin.execute_kw("hp.version", "read", [[v2], ["release_id"]])[0]["release_id"][0], rel_id)

        # engineer fails permanent_delete; pdm_admin succeeds & cascades cleanly
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.entry", "permanent_delete", [[eid]]),
            expected_names="AccessError",
        )
        self.assertIs(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[eid]]), True)
        self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [])
        self.assertEqual(self.ctx.admin.execute_kw("hp.version", "search", [[("id", "in", [v1, v2])]]), [])
        self.assertEqual(self.ctx.admin.execute_kw("hp.release", "search", [[("id", "=", rel_id)]]), [])
        self.assertEqual(self.ctx.admin.execute_kw("hp.release.review", "search", [[("id", "=", rev_id)]]), [])
        stats = self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", [])
        self.assertIsInstance(stats, dict)

    @tier(4)
    @feature("F2")
    def test_t4_scenario_injection_traversal_and_cross_tenant_read_audit(self) -> None:
        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("t4_aud_c"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        staged_id = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.entry",
                        "payload": {"name": "uncommitted_secret_part.sldprt"},
                    }
                ],
            )
        )
        up = self.ctx.engineer.execute_kw(
            "hp.upload", "upload_begin", [3, hashlib.sha1(b"xyz").hexdigest()]
        )
        upload_id = int(up["id"])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [staged_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [upload_id])

        # SQLi domains return [] without damaging tables
        self.assertEqual(
            self.ctx.engineer2.execute_kw(
                "hp.entry", "search", [[("name", "ilike", "' OR 1=1 --")]]
            ),
            [],
        )
        # Dotted password traversal must raise AccessError or return only empty/masked values
        try:
            pw_rows = self.ctx.engineer2.execute_kw(
                "hp.entry",
                "smart_read",
                [None, [self.ctx.vault.sample_entries["clean"]], ["create_uid.password"]],
            )
            for row in pw_rows:
                for item in row.get("create_uid.password") or []:
                    self.assertIn(item.get("value"), ("", False, None, "********"))
        except OdooRpcFault as exc:
            self.assertIn("AccessError", exc.exception_name or "")
        # Cross-tenant staged/upload reads blocked
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.pdm.commit", "related_browse", [[commit_id], "staged_ids", ["payload"]]
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.pdm.commit", "fast_read", [[commit_id], ["name"]]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.upload", "read", [[upload_id], ["token"]]),
            expected_names="AccessError",
        )
        self.assertEqual(
            self.ctx.engineer2.execute_kw("hp.upload", "search_read", [[("id", "=", upload_id)]], {"fields": ["token"]}),
            [],
        )

        # Unsafe names & filters rejected on dir/entry creation
        for bad in ("..\\evil.txt", "CON.txt", f"~${unique_name('lock')}.txt"):
            assert_rpc_fault(
                self,
                lambda n=bad: self.ctx.engineer2.execute_kw(
                    "hp.entry",
                    "create",
                    [{"name": n, "dir_id": self.ctx.vault.sub_dir_id, "type_id": self.ctx.vault.sample_types["txt"]}],
                ),
                expected_names=("ValidationError", "UserError"),
            )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.directory",
                "create",
                [{"name": "NUL", "parent_id": self.ctx.vault.sub_dir_id}],
            ),
            expected_names="ValidationError",
        )

        # Malformed JSON-RPC frames handled cleanly
        assert_rpc_fault(self, lambda: self.ctx.client.raw_jsonrpc(raw_payload=b"not json"))

        # Legitimate viewer operations still succeed cleanly afterward
        graph = self.ctx.viewer.execute_kw(
            "hp.entry", "dependency_graph", [self.ctx.vault.sample_entries["arm.sldasm"], "children"]
        )
        self.assertGreaterEqual(len(graph["nodes"]), 3)
        entries_map = self.ctx.viewer.execute_kw(
            "hp.directory", "get_entries", [[self.ctx.vault.sub_dir_id, False]]
        )
        self.assertIn("bracket.txt", entries_map)

    @tier(4)
    @feature("F3")
    def test_t4_scenario_deleted_tree_dependency_and_noupdate_integrity(self) -> None:
        orig = snapshot_settings(self.ctx.admin, ["restrict_types"])
        self.addCleanup(restore_settings, self.ctx.admin, orig)

        proj_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.root_dir_id, prefix="T4Proj")
        sub_a = make_scratch_dir(self.ctx.engineer, proj_dir, prefix="SubA")
        leaf_dir = make_scratch_dir(self.ctx.engineer, sub_a, prefix="Leaf")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [leaf_dir, sub_a, proj_dir])

        asm_type = self.ctx.vault.sample_types["sldasm"]
        top_e, top_v = make_entry_and_version(
            self.ctx.engineer, proj_dir, unique_name("Top", ".sldasm"), asm_type, b"top"
        )
        sub_e, sub_v = make_entry_and_version(
            self.ctx.engineer, sub_a, unique_name("Sub", ".sldasm"), asm_type, b"sub"
        )
        leaf_e, leaf_v = make_entry_and_version(
            self.ctx.engineer, leaf_dir, unique_name("Leaf", ".sldasm"), asm_type, b"leaf"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [top_e, sub_e, leaf_e])

        # Cyclic DAG Top -> Sub -> Leaf -> Top
        self.ctx.admin.execute_kw("hp.version", "write", [[top_v], {"child_ids": [(6, 0, [sub_v])]}])
        self.ctx.admin.execute_kw("hp.version", "write", [[sub_v], {"child_ids": [(6, 0, [leaf_v])]}])
        self.ctx.admin.execute_kw("hp.version", "write", [[leaf_v], {"child_ids": [(6, 0, [top_v])]}])

        # Soft-delete SubA folder
        self.ctx.pdm_admin.execute_kw("hp.directory", "write", [[sub_a], {"deleted": True}])

        tree = self.ctx.viewer.execute_kw("hp.directory", "get_children_directories_by_id", [proj_dir, True])
        self.assertEqual(tree["directories"], {})
        self.assertEqual(
            self.ctx.viewer.execute_kw("hp.directory", "get_all_entry_ids", [proj_dir, False, True]),
            [top_e],
        )
        proj_name = self.ctx.admin.execute_kw("hp.directory", "read", [[proj_dir], ["name"]])[0]["name"]
        sub_name = self.ctx.admin.execute_kw("hp.directory", "read", [[sub_a], ["name"]])[0]["name"]
        walk = self.ctx.engineer.execute_kw(
            "hp.directory", "last_available_directory", [["pwa", proj_name, sub_name, "Leaf"]]
        )
        self.assertEqual(walk["dir_id"], proj_dir)
        self.assertEqual(walk["index"], 1)

        # Folder deletion does not mark entries deleted, so dependency resolution still finds Leaf
        self.assertEqual(
            set(self.ctx.viewer.execute_kw("hp.version", "get_recursive_dependency_entries", [[top_v]])),
            {top_e, sub_e, leaf_e},
        )
        # Once Leaf entry itself is deleted (admin inside deleted folder), Leaf is excluded
        self.ctx.pdm_admin.execute_kw("hp.entry", "write", [[leaf_e], {"deleted": True}])
        self.assertEqual(
            set(self.ctx.viewer.execute_kw("hp.version", "get_recursive_dependency_entries", [[top_v]])),
            {top_e, sub_e},
        )

        # Toggle restrict_types as pdm_admin and verify XML noupdate=True
        set_bool_setting(self.ctx.pdm_admin, "restrict_types", False)
        noupdate_row = self.ctx.sys_admin.execute_kw(
            "ir.model.data",
            "search_read",
            [[("module", "=", "hackpdm"), ("name", "=", "hp_settings_restrict_types")]],
            {"fields": ["noupdate"], "limit": 1},
        )[0]
        self.assertTrue(noupdate_row["noupdate"])

        # Restore restrict_types=True and purge test entries
        set_bool_setting(self.ctx.pdm_admin, "restrict_types", True)
        self.assertIs(
            self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[top_e, sub_e, leaf_e]]), True
        )

    @tier(2)
    @feature("F3")
    def test_concurrent_first_version_create_serializes_single_winner(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="race_v1")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        txt_type = self.ctx.vault.sample_types["txt"]
        created_eids: list[int] = []
        self.addCleanup(safe_permanent_delete, self.ctx.admin, created_eids)

        for trial in range(3):
            eid = int(
                self.ctx.engineer.execute_kw(
                    "hp.entry",
                    "create",
                    [{"name": unique_name(f"race_{trial}", ".txt"), "dir_id": scratch_dir, "type_id": txt_type}],
                )
            )
            created_eids.append(eid)
            barrier = threading.Barrier(2)

            def _create_first(sess, body_bytes: bytes) -> tuple[str, int | str]:
                b64 = base64.b64encode(body_bytes).decode("ascii")
                barrier.wait(timeout=10.0)
                try:
                    vid = sess.execute_kw("hp.version", "create", [{"entry_id": eid, "file_contents": b64}])
                    return ("OK", int(vid))
                except OdooRpcFault as exc:
                    return ("ERR", exc.exception_name or str(exc))

            with ThreadPoolExecutor(max_workers=2) as pool:
                f1 = pool.submit(_create_first, self.ctx.engineer, b"eng1-first")
                f2 = pool.submit(_create_first, self.ctx.engineer2, b"eng2-first")
                outcomes = [f1.result(timeout=20.0), f2.result(timeout=20.0)]

            oks = [o for o in outcomes if o[0] == "OK"]
            errs = [o for o in outcomes if o[0] == "ERR"]
            self.assertEqual(len(oks), 1, f"Expected single winner on trial {trial}, got {outcomes!r}")
            self.assertEqual(len(errs), 1, f"Expected single loser on trial {trial}, got {outcomes!r}")
            versions = self.ctx.admin.execute_kw("hp.version", "search", [[("entry_id", "=", eid)]])
            self.assertEqual(len(versions), 1, f"Duplicate initial versions created on trial {trial}: {versions!r}")

    @tier(2)
    @feature("F3")
    def test_failed_commit_savepoint_rollback_preserves_upload_spool(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="rb_spool")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        # Existing file owned/checked out by nobody (or engineer2) so engineer's commit fails on item 2
        locked_eid, _ = make_entry_and_version(
            self.ctx.engineer2,
            scratch_dir,
            unique_name("not_checked_out", ".txt"),
            self.ctx.vault.sample_types["txt"],
            content=b"existing",
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [locked_eid])

        payload = b"spool-must-survive-commit-rollback-" * 200
        upload_id = upload_bytes(self.ctx.engineer, payload)
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [upload_id])

        c_fail = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("c_rb_spool"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_fail])

        s_entry = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_fail,
                        "commit_id": c_fail,
                        "target_model": "hp.entry",
                        "payload": {
                            "name": unique_name("rb_good", ".txt"),
                            "dir_id": scratch_dir,
                            "type_id": self.ctx.vault.sample_types["txt"],
                        },
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c_fail,
                    "commit_id": c_fail,
                    "target_model": "hp.version",
                    "payload": {"entry_id": s_entry, "dir_id": scratch_dir, "upload_id": upload_id},
                }
            ],
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c_fail,
                    "commit_id": c_fail,
                    "target_model": "hp.version",
                    "payload": {
                        "__internal__existing": True,
                        "entry_id": locked_eid,
                        "dir_id": scratch_dir,
                        "file_contents": base64.b64encode(b"hijack").decode("ascii"),
                    },
                }
            ],
        )

        res_fail = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c_fail]])[0]
        self.assertFalse(res_fail["committed"])
        self.assertTrue(res_fail["errored"])
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.upload", "read", [[upload_id], ["state"]])[0]["state"],
            "done",
        )

        # Retry the SAME upload_id in a valid commit: spool file must still exist and succeed
        retry_name = unique_name("rb_retry_ok", ".txt")
        c_ok = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("c_ok_spool"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_ok])
        s_e2 = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_ok,
                        "commit_id": c_ok,
                        "target_model": "hp.entry",
                        "payload": {
                            "name": retry_name,
                            "dir_id": scratch_dir,
                            "type_id": self.ctx.vault.sample_types["txt"],
                        },
                    }
                ],
            )
        )
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": c_ok,
                    "commit_id": c_ok,
                    "target_model": "hp.version",
                    "payload": {"entry_id": s_e2, "dir_id": scratch_dir, "upload_id": upload_id},
                }
            ],
        )
        res_ok = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c_ok]])[0]
        self.assertTrue(res_ok["committed"], res_ok.get("message_exception"))
        self.assertFalse(res_ok["errored"])

        created_eid = self.ctx.admin.execute_kw(
            "hp.entry", "search", [[("dir_id", "=", scratch_dir), ("name", "=", retry_name)]]
        )[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [created_eid])
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.upload", "read", [[upload_id], ["state"]])[0]["state"],
            "used",
        )

    @tier(2)
    @feature("F3")
    def test_restore_entry_inside_deleted_directory_rejected(self) -> None:
        parent_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="del_p")
        child_dir = make_scratch_dir(self.ctx.pdm_admin, parent_dir, prefix="del_c")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [child_dir, parent_dir])

        eid, _ = make_entry_and_version(
            self.ctx.engineer,
            child_dir,
            unique_name("orphan_restore", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        self.ctx.engineer.execute_kw("hp.entry", "write", [[eid], {"deleted": True}])
        self.ctx.pdm_admin.execute_kw("hp.directory", "write", [[parent_dir], {"deleted": True}])

        # Cascading soft-delete marks child_dir deleted as well
        self.assertTrue(self.ctx.admin.execute_kw("hp.directory", "read", [[child_dir], ["deleted"]])[0]["deleted"])

        # Attempting to restore entry inside deleted directory is rejected
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.entry", "write", [[eid], {"deleted": False}]),
            expected_names="UserError",
        )
        self.assertTrue(self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["deleted"]])[0]["deleted"])

        # Attempting to restore child_dir inside deleted parent_dir is also rejected
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.directory", "write", [[child_dir], {"deleted": False}]),
            expected_names="UserError",
        )

        # Non-admin restoring/moving entry out of deleted directory is rejected
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry", "write", [[eid], {"deleted": False, "dir_id": self.ctx.vault.sub_dir_id}]
            ),
            expected_names="UserError",
        )
        self.assertTrue(self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["deleted"]])[0]["deleted"])

        # Administrator restoring while moving to an active directory succeeds
        self.assertTrue(
            self.ctx.pdm_admin.execute_kw(
                "hp.entry", "write", [[eid], {"deleted": False, "dir_id": self.ctx.vault.sub_dir_id}]
            )
        )
        self.assertFalse(self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["deleted"]])[0]["deleted"])

    @tier(2)
    @feature("F3")
    def test_checkout_and_version_create_rejected_inside_deleted_directory(self) -> None:
        parent_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="del_co_p")
        child_dir = make_scratch_dir(self.ctx.pdm_admin, parent_dir, prefix="del_co_c")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [child_dir, parent_dir])

        txt_type = self.ctx.vault.sample_types["txt"]
        e_free, v_free = make_entry_and_version(
            self.ctx.engineer, child_dir, unique_name("del_free", ".txt"), txt_type, b"v1"
        )
        e_held, v_held = make_entry_and_version(
            self.ctx.engineer, child_dir, unique_name("del_held", ".txt"), txt_type, b"v1"
        )
        e_nover = int(
            self.ctx.engineer.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("del_nv", ".txt"), "dir_id": child_dir, "type_id": txt_type}],
            )
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [e_free, e_held, e_nover])

        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v_held, self.ctx.vault.sample_node_id])
        )
        self.ctx.pdm_admin.execute_kw("hp.directory", "write", [[parent_dir], {"deleted": True}])

        # Checkout attempts rejected inside deleted directory tree
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v_free, self.ctx.vault.sample_node_id]),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version", "write", [[v_free], {"checkout_user": self.ctx.vault.engineer.uid}]
            ),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry", "write", [[e_free], {"checkout_user": self.ctx.vault.engineer.uid}]
            ),
            expected_names="UserError",
        )

        # Direct version creation rejected inside deleted directory tree
        b64_body = base64.b64encode(b"v2-bypass").decode("ascii")
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version", "create", [{"entry_id": e_nover, "file_contents": b64_body}]
            ),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version", "create", [{"entry_id": e_held, "file_contents": b64_body}]
            ),
            expected_names="UserError",
        )

        # Staged commit into entry inside deleted directory rejected
        c_del, _, r_del = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [
                (
                    "hp.version",
                    {
                        "__internal__existing": True,
                        "entry_id": e_held,
                        "dir_id": child_dir,
                        "file_contents": b64_body,
                    },
                )
            ],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_del])
        self.assertFalse(r_del["committed"])
        self.assertTrue(r_del["errored"])
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.version", "search", [[("entry_id", "=", e_held)]]),
            [v_held],
        )

    @tier(2)
    @feature("F3")
    def test_gc_uploads_skips_locked_upload_during_commit(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="gc_race")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        txt_type = self.ctx.vault.sample_types["txt"]

        for trial in range(3):
            # Seed a 'used' upload so cleanup_filestore -> _gc_uploads always exercises unlink + spool GC
            used_up = upload_bytes(self.ctx.engineer, f"used-{trial}".encode("ascii"))
            self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [used_up])
            c_used, _, r_used = stage_and_commit(
                self.ctx.engineer,
                self.ctx.vault.sample_node_id,
                [
                    ("hp.entry", {"name": unique_name(f"gc_used_{trial}", ".txt"), "dir_id": scratch_dir, "type_id": txt_type}),
                ],
            )
            self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_used])
            self.assertTrue(r_used["committed"])
            used_eid = self.ctx.admin.execute_kw(
                "hp.entry", "search", [[("commit_id", "=", c_used)]]
            )[0]
            self.addCleanup(safe_permanent_delete, self.ctx.admin, [used_eid])

            # Stage an active commit using a finished upload_id
            payload = (f"ACTIVE-GC-RACE-{trial}-" * 2048).encode("ascii")
            active_up = upload_bytes(self.ctx.engineer, payload)
            self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [active_up])

            commit_id = int(
                self.ctx.engineer.execute_kw(
                    "hp.pdm.commit",
                    "create",
                    [{"name": unique_name(f"c_gc_{trial}"), "node_by": self.ctx.vault.sample_node_id}],
                )
            )
            self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
            target_name = unique_name(f"gc_active_{trial}", ".txt")
            s_e = int(
                self.ctx.engineer.execute_kw(
                    "hp.record.staged",
                    "create",
                    [
                        {
                            "committing_id": commit_id,
                            "commit_id": commit_id,
                            "target_model": "hp.entry",
                            "payload": {"name": target_name, "dir_id": scratch_dir, "type_id": txt_type},
                        }
                    ],
                )
            )
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.version",
                        "payload": {"entry_id": s_e, "dir_id": scratch_dir, "upload_id": active_up},
                    }
                ],
            )

            barrier = threading.Barrier(2)

            def _commit_fn():
                barrier.wait(timeout=10.0)
                return self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]])[0]

            def _gc_fn():
                barrier.wait(timeout=10.0)
                return self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", [])

            with ThreadPoolExecutor(max_workers=2) as pool:
                f_commit = pool.submit(_commit_fn)
                f_gc = pool.submit(_gc_fn)
                res_commit = f_commit.result(timeout=30.0)
                res_gc = f_gc.result(timeout=30.0)

            self.assertTrue(res_commit["committed"], res_commit.get("message_exception"))
            self.assertFalse(res_commit["errored"])
            self.assertIsInstance(res_gc, dict)

            created_eid = self.ctx.admin.execute_kw(
                "hp.entry", "search", [[("dir_id", "=", scratch_dir), ("name", "=", target_name)]]
            )[0]
            self.addCleanup(safe_permanent_delete, self.ctx.admin, [created_eid])
            vid = self.ctx.admin.execute_kw(
                "hp.entry", "read", [[created_eid], ["latest_version_id"]]
            )[0]["latest_version_id"][0]
            read_res = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, 0, len(payload)])
            self.assertEqual(base64.b64decode(read_res["data"]), payload)

    @tier(2)
    @feature("F3")
    def test_deleted_directory_blocks_release_and_entry_move(self) -> None:
        parent_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="del_rm_p")
        child_dir = make_scratch_dir(self.ctx.pdm_admin, parent_dir, prefix="del_rm_c")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [child_dir, parent_dir])

        txt_type = self.ctx.vault.sample_types["txt"]
        eid, vid = make_entry_and_version(
            self.ctx.engineer, child_dir, unique_name("del_rel_mv", ".txt"), txt_type, b"v1"
        )
        held_eid, held_vid = make_entry_and_version(
            self.ctx.engineer, child_dir, unique_name("del_held_mv", ".txt"), txt_type, b"v1"
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid, held_eid])

        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [held_vid, self.ctx.vault.sample_node_id])
        )
        rev_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [rev_id])

        # Soft-delete parent directory (cascades to child_dir)
        self.ctx.pdm_admin.execute_kw("hp.directory", "write", [[parent_dir], {"deleted": True}])

        # Release approval for entry in deleted directory must fail
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [rev_id, True, "bad"]),
            expected_names="UserError",
        )
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.release", "search", [[("release_version_id", "=", vid)]]),
            [],
        )

        # Non-admin entry move / rename / delete / combined release+move must fail
        for vals in (
            {"dir_id": self.ctx.vault.sub_dir_id},
            {"name": unique_name("escaped", ".txt")},
            {"deleted": True},
            {"deleted": False},
        ):
            assert_rpc_fault(
                self,
                lambda v=vals: self.ctx.engineer.execute_kw("hp.entry", "write", [[eid], v]),
                expected_names="UserError",
            )
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["dir_id"]])[0]["dir_id"][0],
            child_dir,
        )

        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry", "write", [[held_eid], {"is_checked_out": False, "dir_id": self.ctx.vault.sub_dir_id}]
            ),
            expected_names="UserError",
        )

        # Releasing existing checkout by holder remains allowed
        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.entry", "write", [[held_eid], {"is_checked_out": False}])
        )
        self.assertFalse(self.ctx.admin.execute_kw("hp.entry", "read", [[held_eid], ["checkout_user"]])[0]["checkout_user"])
