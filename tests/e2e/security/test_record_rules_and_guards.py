"""Record rules and ORM create/write/commit guard tests (F2)."""

from __future__ import annotations

import base64
import hashlib
import unittest

from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    MAX_CHUNK_BYTES,
    TINY_BMP_B64,
    TINY_GIF_B64,
    TINY_JPEG_B64,
    TINY_PNG_B64,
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


class TestRecordRulesAndGuards(unittest.TestCase):
    """Cross-user record rule isolation and server-side ORM guard tests."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.ctx = get_security_context()

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_record_rules_isolate_staged_upload_and_commit_per_user(self) -> None:
        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("iso_commit"), "node_by": self.ctx.vault.sample_node_id}],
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
                        "payload": {"name": "secret_staged.txt"},
                    }
                ],
            )
        )
        payload = b"engineer-private-upload"
        up = self.ctx.engineer.execute_kw(
            "hp.upload", "upload_begin", [len(payload), hashlib.sha1(payload).hexdigest()]
        )
        upload_id = int(up["id"])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [staged_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [upload_id])

        # engineer2 & viewer see nothing via search and fail direct read/write/methods.
        for other in (self.ctx.engineer2, self.ctx.viewer):
            self.assertEqual(
                other.execute_kw("hp.pdm.commit", "search", [[("id", "=", commit_id)]]), []
            )
            self.assertEqual(
                other.execute_kw("hp.record.staged", "search", [[("id", "=", staged_id)]]), []
            )
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw("hp.pdm.commit", "read", [[commit_id], ["name"]]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw("hp.record.staged", "read", [[staged_id], ["payload"]]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw("hp.pdm.commit", "clear_commit", [commit_id]),
                expected_names="AccessError",
            )

        self.assertEqual(
            self.ctx.engineer2.execute_kw("hp.upload", "search", [[("id", "=", upload_id)]]), []
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.upload", "read", [[upload_id], ["token"]]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.upload", "upload_chunk", [upload_id, 0, base64.b64encode(payload).decode("ascii")]
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.upload", "upload_finish", [upload_id]),
            expected_names="AccessError",
        )

        # pdm_admin can inspect commit & staged row, but still cannot upload_chunk/finish engineer's upload.
        self.assertEqual(
            self.ctx.pdm_admin.execute_kw("hp.pdm.commit", "search", [[("id", "=", commit_id)]]),
            [commit_id],
        )
        self.assertEqual(
            self.ctx.pdm_admin.execute_kw("hp.record.staged", "search", [[("id", "=", staged_id)]]),
            [staged_id],
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw(
                "hp.upload", "upload_chunk", [upload_id, 0, base64.b64encode(payload).decode("ascii")]
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.pdm_admin.execute_kw("hp.upload", "upload_finish", [upload_id]),
            expected_names="AccessError",
        )

    @tier(1)
    @feature("F2")
    def test_t1_version_create_valid_first_and_checked_out_second_version(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="vcreate")
        eid, v1 = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("vc", ".txt"),
            self.ctx.vault.sample_types["txt"],
            content=b"v1 bytes\n",
            preview_b64=TINY_PNG_B64,
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id])
        )
        v2 = int(
            self.ctx.engineer.execute_kw(
                "hp.version",
                "create",
                [
                    {
                        "entry_id": eid,
                        "dir_id": scratch_dir,
                        "file_contents": base64.b64encode(b"v2 bytes\n").decode("ascii"),
                    }
                ],
            )
        )
        self.assertGreater(v2, v1)

        entry_row = self.ctx.engineer.execute_kw(
            "hp.entry", "read", [[eid], ["latest_version_id", "is_checked_out"]]
        )[0]
        self.assertEqual(entry_row["latest_version_id"][0], v2)
        self.assertFalse(entry_row["is_checked_out"])

        v1_row = self.ctx.engineer.execute_kw(
            "hp.version", "read", [[v1], ["checkout_user", "checkout_date", "checkout_node"]]
        )[0]
        self.assertFalse(v1_row["checkout_user"])
        self.assertFalse(v1_row["checkout_date"])
        self.assertFalse(v1_row["checkout_node"])

    @tier(1)
    @feature("F2")
    def test_t1_version_write_checkout_and_preview_holder_permissions(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="vwrite")
        eid, v1 = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("vw", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        # Creator can update preview_image
        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "write", [[v1], {"preview_image": TINY_PNG_B64}])
        )

        # Unrelated engineer2 cannot update preview_image while not checked out
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.version", "write", [[v1], {"preview_image": TINY_PNG_B64}]),
            expected_names="AccessError",
        )

        # Once engineer2 checks out the entry, engineer2 (checkout holder) can update preview_image
        self.assertTrue(
            self.ctx.engineer2.execute_kw("hp.version", "checkout_entry", [v1, self.ctx.vault.sample_node_id])
        )
        self.assertTrue(
            self.ctx.engineer2.execute_kw("hp.version", "write", [[v1], {"preview_image": TINY_PNG_B64}])
        )

        # pdm_admin can also update preview_image while held by engineer2
        self.assertTrue(
            self.ctx.pdm_admin.execute_kw("hp.version", "write", [[v1], {"preview_image": TINY_PNG_B64}])
        )

    @tier(1)
    @feature("F2")
    def test_t1_entry_checkout_holder_lock_and_release(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="elock")
        eid, vid = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("locked", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [vid, self.ctx.vault.sample_node_id])
        )

        # engineer2 cannot check out, soft-delete, rename, move, retype, or release
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.version", "checkout_entry", [vid, self.ctx.vault.sample_node_id]),
            expected_names="UserError",
        )
        for bad_vals in (
            {"deleted": True},
            {"name": unique_name("hijack", ".txt")},
            {"dir_id": self.ctx.vault.library_dir_id},
            {"type_id": self.ctx.vault.sample_types["sldprt"]},
            {"is_checked_out": False},
            {"checkout_user": self.ctx.vault.engineer2.uid},
        ):
            assert_rpc_fault(
                self,
                lambda v=bad_vals: self.ctx.engineer2.execute_kw("hp.entry", "write", [[eid], v]),
                expected_names="UserError",
            )

        # Cannot check out even an unlocked entry in someone else's name
        unlocked_eid, _ = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("unlocked", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [unlocked_eid])
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw(
                "hp.entry", "write", [[unlocked_eid], {"checkout_user": self.ctx.vault.engineer.uid}]
            ),
            expected_names="AccessError",
        )

        # Holder releases checkout via is_checked_out=False
        self.assertTrue(self.ctx.engineer.execute_kw("hp.entry", "write", [[eid], {"is_checked_out": False}]))
        row = self.ctx.engineer.execute_kw(
            "hp.entry", "read", [[eid], ["is_checked_out", "checkout_user", "checkout_node"]]
        )[0]
        self.assertFalse(row["is_checked_out"])
        self.assertFalse(row["checkout_user"])
        self.assertFalse(row["checkout_node"])

        # Now engineer2 can check out, and pdm_admin can force-release it
        self.assertTrue(
            self.ctx.engineer2.execute_kw("hp.version", "checkout_entry", [vid, self.ctx.vault.sample_node_id])
        )
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.entry", "write", [[eid], {"is_checked_out": False}]))
        row2 = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["is_checked_out"]])[0]
        self.assertFalse(row2["is_checked_out"])

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_version_create_blocks_missing_entry_and_immutable_fields(self) -> None:
        b64 = base64.b64encode(b"bad version").decode("ascii")
        for bad_eid in (None, False, 0, -1, 999999999):
            assert_rpc_fault(
                self,
                lambda e=bad_eid: self.ctx.engineer.execute_kw(
                    "hp.version", "create", [{"entry_id": e, "file_contents": b64}]
                ),
                expected_names="UserError",
            )

        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="vc_imm")
        eid = int(
            self.ctx.engineer.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("vc_imm", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        bolt_vid = self.ctx.vault.sample_versions["bolt.sldprt"]
        bolt_att = self.ctx.admin.execute_kw("hp.version", "read", [[bolt_vid], ["attachment_id"]])[0]["attachment_id"][0]
        forbidden_payloads = (
            {"parent_ids": [(6, 0, [bolt_vid])]},
            {"child_ids": [(6, 0, [bolt_vid])]},
            {"node_latest_ids": [(6, 0, [self.ctx.vault.sample_node_id])]},
            {"release_id": self.ctx.vault.sample_release_id},
            {"attachment_id": bolt_att},
            {"version_property_ids": [(0, 0, {"prop_id": self.ctx.vault.sample_properties["PartNum"], "text_value": "X"})]},
            {"checkout_user": self.ctx.vault.engineer.uid},
            {"checkout_date": "2026-12-03 00:00:00"},
            {"checkout_node": self.ctx.vault.sample_node_id},
        )
        for extra in forbidden_payloads:
            vals = {"entry_id": eid, "file_contents": b64, **extra}
            assert_rpc_fault(
                self,
                lambda v=vals: self.ctx.engineer.execute_kw("hp.version", "create", [v]),
                expected_names="AccessError",
            )

        # Create legitimate v1; second version without checkout -> UserError
        v1 = int(
            self.ctx.engineer.execute_kw(
                "hp.version", "create", [{"entry_id": eid, "file_contents": b64}]
            )
        )
        self.assertGreater(v1, 0)
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version", "create", [{"entry_id": eid, "file_contents": b64}]
            ),
            expected_names="UserError",
        )
        # Checked out to another user -> UserError
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version",
                "create",
                [{"entry_id": self.ctx.vault.sample_entries["locked_by_other"], "file_contents": b64}],
            ),
            expected_names="UserError",
        )
        # Deleted entry -> UserError
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.version",
                "create",
                [{"entry_id": self.ctx.vault.sample_entries["deleted"], "file_contents": b64}],
            ),
            expected_names="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_version_write_blocks_all_immutable_fields_including_release_and_node_latest(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="vw_imm")
        eid, vid = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("vw_imm", ".txt"),
            self.ctx.vault.sample_types["txt"],
            content=b"original immutable content\n",
        )
        other_eid, _ = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("vw_other", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid, other_eid])

        bolt_vid = self.ctx.vault.sample_versions["bolt.sldprt"]
        bolt_att = self.ctx.admin.execute_kw("hp.version", "read", [[bolt_vid], ["attachment_id"]])[0]["attachment_id"][0]

        immutable_attempts = (
            {"entry_id": other_eid},
            {"file_contents": base64.b64encode(b"tampered").decode("ascii")},
            {"attachment_id": bolt_att},
            {"node_id": self.ctx.vault.sample_node_id},
            {"child_ids": [(6, 0, [bolt_vid])]},
            {"parent_ids": [(6, 0, [bolt_vid])]},
            {"version_property_ids": [(0, 0, {"prop_id": self.ctx.vault.sample_properties["PartNum"], "text_value": "X"})]},
            {"release_id": self.ctx.vault.sample_release_id},
            {"node_latest_ids": [(6, 0, [self.ctx.vault.sample_node_id])]},
            {"checkout_user": self.ctx.vault.engineer2.uid},
        )
        for bad_vals in immutable_attempts:
            assert_rpc_fault(
                self,
                lambda v=bad_vals: self.ctx.engineer.execute_kw("hp.version", "write", [[vid], v]),
                expected_names="AccessError",
            )

        # Verify version remained untouched
        row = self.ctx.admin.execute_kw(
            "hp.version", "read", [[vid], ["entry_id", "child_ids", "parent_ids", "release_id", "node_latest_ids"]]
        )[0]
        self.assertEqual(row["entry_id"][0], eid)
        self.assertEqual(row["child_ids"], [])
        self.assertEqual(row["parent_ids"], [])
        self.assertFalse(row["release_id"])
        self.assertEqual(row["node_latest_ids"], [])

    @tier(2)
    @feature("F2")
    def test_t2_version_preview_image_rejects_oversized_and_non_image_on_create_and_write(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="prev")
        eid = int(
            self.ctx.engineer.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("prev", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        file_b64 = base64.b64encode(b"preview test body\n").decode("ascii")
        oversized_png_b64 = base64.b64encode(
            b"\x89PNG\r\n\x1a\n" + (b"\x00" * (4 * 1024 * 1024))
        ).decode("ascii")
        bad_previews = (
            "not-valid-base64!!!",
            base64.b64encode(b"not an image").decode("ascii"),
            base64.b64encode(b"<svg><script>alert(1)</script></svg>").decode("ascii"),
            base64.b64encode(b"RIFF1234AVI ").decode("ascii"),
            oversized_png_b64,
        )
        for bad in bad_previews:
            assert_rpc_fault(
                self,
                lambda p=bad: self.ctx.engineer.execute_kw(
                    "hp.version",
                    "create",
                    [{"entry_id": eid, "file_contents": file_b64, "preview_image": p}],
                ),
                expected_names="ValidationError",
            )

        vid = int(
            self.ctx.engineer.execute_kw(
                "hp.version",
                "create",
                [{"entry_id": eid, "file_contents": file_b64, "preview_image": TINY_PNG_B64}],
            )
        )
        for bad in bad_previews:
            assert_rpc_fault(
                self,
                lambda p=bad: self.ctx.engineer.execute_kw(
                    "hp.version", "write", [[vid], {"preview_image": p}]
                ),
                expected_names="ValidationError",
            )

        # Valid PNG, JPEG, GIF, and BMP formats must succeed
        for good_b64 in (TINY_PNG_B64, TINY_JPEG_B64, TINY_GIF_B64, TINY_BMP_B64):
            self.assertTrue(
                self.ctx.engineer.execute_kw("hp.version", "write", [[vid], {"preview_image": good_b64}])
            )

    @tier(2)
    @feature("F2")
    def test_t2_upload_create_cannot_forge_state_done_or_token(self) -> None:
        for role_sess in (self.ctx.engineer, self.ctx.viewer):
            assert_rpc_fault(
                self,
                lambda s=role_sess: s.execute_kw(
                    "hp.upload",
                    "create",
                    [
                        {
                            "size": 10,
                            "checksum": "a" * 40,
                            "received": 10,
                            "state": "done",
                            "token": "forged-token",
                        }
                    ],
                ),
                expected_names="AccessError",
            )

        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("forge_up_c")}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "target_model": "hp.upload",
                        "payload": {"size": 10, "checksum": "a" * 40, "state": "done"},
                    }
                ],
            ),
            expected_names="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_upload_chunk_and_finish_integrity_boundaries(self) -> None:
        valid_sha1 = hashlib.sha1(b"hello").hexdigest()
        for bad_size in (-1, 2**31, True):
            assert_rpc_fault(
                self,
                lambda sz=bad_size: self.ctx.engineer.execute_kw("hp.upload", "upload_begin", [sz, valid_sha1]),
                expected_names="UserError",
            )
        for bad_sha in ("", "not-a-sha1", "z" * 40, "a" * 39):
            assert_rpc_fault(
                self,
                lambda sh=bad_sha: self.ctx.engineer.execute_kw("hp.upload", "upload_begin", [5, sh]),
                expected_names="UserError",
            )

        # Open an upload of size 5 with expected sha1 of b"hello"
        up = self.ctx.engineer.execute_kw("hp.upload", "upload_begin", [5, valid_sha1])
        up_id = int(up["id"])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [up_id])

        # Invalid base64
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.upload", "upload_chunk", [up_id, 0, "!!!not_b64!!!"]),
            expected_names="UserError",
        )
        # Oversized chunk (> 8 MiB)
        oversized_b64 = base64.b64encode(b"x" * (MAX_CHUNK_BYTES + 1)).decode("ascii")
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.upload", "upload_chunk", [up_id, 0, oversized_b64]),
            expected_names="UserError",
        )
        # Overflow beyond declared size
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.upload", "upload_chunk", [up_id, 0, base64.b64encode(b"too_long").decode("ascii")]
            ),
            expected_names="UserError",
        )
        # Finish before all bytes received -> UserError
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.upload", "upload_finish", [up_id]),
            expected_names="UserError",
        )

        # Send wrong bytes of exact length 5 -> upload_finish returns False and resets received=0
        self.assertEqual(
            self.ctx.engineer.execute_kw(
                "hp.upload", "upload_chunk", [up_id, 0, base64.b64encode(b"wrong").decode("ascii")]
            ),
            5,
        )
        self.assertIs(self.ctx.engineer.execute_kw("hp.upload", "upload_finish", [up_id]), False)
        row_reset = self.ctx.engineer.execute_kw("hp.upload", "read", [[up_id], ["received", "state"]])[0]
        self.assertEqual(row_reset["received"], 0)
        self.assertEqual(row_reset["state"], "open")

        # Now send exact bytes -> finish succeeds -> commit -> reused upload fails second commit
        self.assertEqual(
            self.ctx.engineer.execute_kw(
                "hp.upload", "upload_chunk", [up_id, 0, base64.b64encode(b"hello").decode("ascii")]
            ),
            5,
        )
        self.assertIs(self.ctx.engineer.execute_kw("hp.upload", "upload_finish", [up_id]), True)

        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="up_reuse")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        e1 = int(
            self.ctx.engineer.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("up1", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            )
        )
        e2 = int(
            self.ctx.engineer.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("up2", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            )
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [e1, e2])

        c1, _, res1 = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [("hp.version", {"__internal__existing": True, "entry_id": e1, "upload_id": up_id})],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c1])
        self.assertTrue(res1["committed"])
        self.assertFalse(res1["errored"])

        c2, _, res2 = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [("hp.version", {"__internal__existing": True, "entry_id": e2, "upload_id": up_id})],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c2])
        self.assertFalse(res2["committed"])
        self.assertTrue(res2["errored"])

    @tier(2)
    @feature("F2")
    def test_t2_entry_create_write_blocks_missing_deleted_dir_and_name_filters(self) -> None:
        txt_type = self.ctx.vault.sample_types["txt"]
        for bad_dir in (False, None, 999999999, self.ctx.vault.deleted_dir_id):
            assert_rpc_fault(
                self,
                lambda d=bad_dir: self.ctx.engineer.execute_kw(
                    "hp.entry",
                    "create",
                    [{"name": unique_name("bad_dir", ".txt"), "dir_id": d, "type_id": txt_type}],
                ),
                expected_names="UserError",
            )

        # Name filter blocks both engineer and pdm_admin
        for sess in (self.ctx.engineer, self.ctx.pdm_admin):
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw(
                    "hp.entry",
                    "create",
                    [
                        {
                            "name": f"~$lock_{unique_name('sw')}.sldprt",
                            "dir_id": self.ctx.vault.sub_dir_id,
                            "type_id": self.ctx.vault.sample_types["sldprt"],
                        }
                    ],
                ),
                expected_names="UserError",
            )

        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="ew_guard")
        eid, _ = make_entry_and_version(
            self.ctx.engineer, scratch_dir, unique_name("ew", ".txt"), txt_type
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry", "write", [[eid], {"dir_id": self.ctx.vault.deleted_dir_id}]
            ),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry", "write", [[eid], {"name": f"~${unique_name('bad')}.txt"}]
            ),
            expected_names="UserError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry",
                "write",
                [[self.ctx.vault.sample_entries["deleted"]], {"checkout_user": self.ctx.vault.engineer.uid}],
            ),
            expected_names="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_stageable_blocks_admin_and_review_models_and_cross_commit_hijack(self) -> None:
        c1 = int(self.ctx.engineer.execute_kw("hp.pdm.commit", "create", [{"name": unique_name("st_c1")}]))
        c2 = int(self.ctx.engineer2.execute_kw("hp.pdm.commit", "create", [{"name": unique_name("st_c2")}]))
        own_staged = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [{"committing_id": c1, "target_model": "hp.entry", "payload": {"name": "a.txt"}}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [own_staged])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c1, c2])

        disallowed_models = (
            "hp.settings",
            "hp.release.review",
            "hp.release",
            "hp.type",
            "hp.property",
            "hp.category",
            "hp.category.property",
            "hp.entry.name.filter",
            "hp.upload",
            "res.users",
        )
        for model in disallowed_models:
            assert_rpc_fault(
                self,
                lambda m=model: self.ctx.engineer.execute_kw(
                    "hp.record.staged",
                    "create",
                    [{"committing_id": c1, "target_model": m, "payload": {"name": "evil"}}],
                ),
                expected_names="UserError",
            )

        # Cross-commit staging hijack into engineer2's commit
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [{"committing_id": c2, "target_model": "hp.entry", "payload": {"name": "evil.txt"}}],
            ),
            expected_names="AccessError",
        )
        # Moving own staged row into engineer2's commit
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.record.staged", "write", [[own_staged], {"committing_id": c2}]
            ),
            expected_names="AccessError",
        )
        # Moving engineer2's staged row into engineer's commit
        c2_staged = int(
            self.ctx.engineer2.execute_kw(
                "hp.record.staged",
                "create",
                [{"committing_id": c2, "target_model": "hp.entry", "payload": {"name": "e2.txt"}}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [c2_staged])
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.record.staged", "write", [[c2_staged], {"committing_id": c1}]
            ),
            expected_names="AccessError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_settings_restrict_types_and_restrict_properties_enforced_server_side(self) -> None:
        orig = snapshot_settings(self.ctx.admin, ["restrict_types", "restrict_properties"])
        self.addCleanup(restore_settings, self.ctx.admin, orig)
        set_bool_setting(self.ctx.admin, "restrict_types", True)
        set_bool_setting(self.ctx.admin, "restrict_properties", True)

        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="restrict")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        # Direct create blocked for .exe and extensionless files
        for bad_name in (unique_name("bad", ".exe"), unique_name("noext")):
            assert_rpc_fault(
                self,
                lambda n=bad_name: self.ctx.engineer.execute_kw(
                    "hp.entry", "create", [{"name": n, "dir_id": scratch_dir}]
                ),
                expected_names="UserError",
            )

        # Commit blocked for .exe
        c_exe, _, res_exe = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [("hp.entry", {"name": unique_name("bad_commit", ".exe"), "dir_id": scratch_dir})],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_exe])
        self.assertFalse(res_exe["committed"])
        self.assertTrue(res_exe["errored"])
        self.assertIn("restrict_types", res_exe["message_exception"])

        # Renaming valid .txt entry to .exe blocked for engineer
        eid, _ = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("good", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry", "write", [[eid], {"name": unique_name("renamed", ".exe")}]
            ),
            expected_names="UserError",
        )

        # pdm_admin bypasses restrict_types
        adm_eid = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.entry", "create", [{"name": unique_name("adm_ok", ".exe"), "dir_id": scratch_dir}]
            )
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [adm_eid])
        self.assertGreater(adm_eid, 0)

        # restrict_properties: inactive or missing prop_id rejected in start_commit
        inactive_prop = int(
            self.ctx.admin.execute_kw(
                "hp.property",
                "create",
                [{"name": unique_name("inact_prop"), "prop_type": "text", "active": False}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.property", [inactive_prop])

        for bad_prop in (inactive_prop, 999999999):
            c_prop = int(
                self.ctx.engineer.execute_kw(
                    "hp.pdm.commit", "create", [{"name": unique_name("c_prop"), "node_by": self.ctx.vault.sample_node_id}]
                )
            )
            self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_prop])
            s_entry = int(
                self.ctx.engineer.execute_kw(
                    "hp.record.staged",
                    "create",
                    [
                        {
                            "committing_id": c_prop,
                            "commit_id": c_prop,
                            "target_model": "hp.entry",
                            "payload": {
                                "name": unique_name("prop_file", ".txt"),
                                "dir_id": scratch_dir,
                                "type_id": self.ctx.vault.sample_types["txt"],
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
                            "committing_id": c_prop,
                            "commit_id": c_prop,
                            "target_model": "hp.version",
                            "payload": {
                                "entry_id": s_entry,
                                "dir_id": scratch_dir,
                                "file_contents": base64.b64encode(b"prop body").decode("ascii"),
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
                        "committing_id": c_prop,
                        "commit_id": c_prop,
                        "target_model": "hp.version.property",
                        "payload": {
                            "version_id": s_ver,
                            "prop_id": bad_prop,
                            "sw_config_name": "Default",
                            "text_value": "val",
                        },
                    }
                ],
            )
            res_prop = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c_prop]])[0]
            self.assertFalse(res_prop["committed"])
            self.assertTrue(res_prop["errored"])
            self.assertIn("restrict_properties", res_prop["message_exception"])

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_staged_commit_rollback_on_guard_failure(self) -> None:
        orig = snapshot_settings(self.ctx.admin, ["restrict_properties"])
        self.addCleanup(restore_settings, self.ctx.admin, orig)
        set_bool_setting(self.ctx.admin, "restrict_properties", True)

        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="rb_atom")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        sub_name = unique_name("atomic_sub")
        entry_name = unique_name("atomic_part", ".txt")
        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("c_atom"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])

        # Stage valid directory + valid entry + valid version + invalid version.property
        self.ctx.engineer.execute_kw(
            "hp.record.staged",
            "create",
            [
                {
                    "committing_id": commit_id,
                    "commit_id": commit_id,
                    "target_model": "hp.directory",
                    "payload": {"name": sub_name, "parent_id": scratch_dir},
                }
            ],
        )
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
                            "name": entry_name,
                            "dir_id": scratch_dir,
                            "type_id": self.ctx.vault.sample_types["txt"],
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
                            "dir_id": scratch_dir,
                            "file_contents": base64.b64encode(b"rollback bytes").decode("ascii"),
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
                    "committing_id": commit_id,
                    "commit_id": commit_id,
                    "target_model": "hp.version.property",
                    "payload": {
                        "version_id": s_ver,
                        "prop_id": 999999999,
                        "sw_config_name": "Default",
                        "text_value": "boom",
                    },
                }
            ],
        )

        res = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]])[0]
        self.assertFalse(res["committed"])
        self.assertTrue(res["errored"])
        self.assertEqual(res["staged_ids"], [])
        self.assertTrue(res["message_exception"])

        # Savepoint rolled back ALL staged creations atomically.
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.directory", "search", [[("name", "=", sub_name)]]), []
        )
        self.assertEqual(
            self.ctx.admin.execute_kw("hp.entry", "search", [[("name", "=", entry_name)]]), []
        )

    @tier(2)
    @feature("F2")
    def test_related_browse_empty_fields_list_blocked_on_res_users(self) -> None:
        eid = self.ctx.vault.sample_entries["clean"]
        vid = self.ctx.vault.sample_versions["clean"]
        for sess in (self.ctx.viewer, self.ctx.engineer):
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw("hp.entry", "related_browse", [[eid], "create_uid", []]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw("hp.version", "related_browse", [[vid], "attachment_id", []]),
                expected_names="AccessError",
            )
            rows = sess.execute_kw("hp.entry", "related_browse", [[eid], "create_uid", ["id", "name"]])
            self.assertEqual(len(rows), 1)
            self.assertEqual(set(rows[0].keys()), {"id", "name"})

    @tier(2)
    @feature("F2")
    def test_res_users_direct_read_other_user_blocked(self) -> None:
        admin_uid = self.ctx.admin.uid
        for sess in (self.ctx.viewer, self.ctx.engineer):
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw(
                    "res.users",
                    "read",
                    [[admin_uid], ["login", "groups_id", "login_date", "partner_id", "signature"]],
                ),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw("res.users", "read", [[admin_uid], []]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda s=sess: s.execute_kw("res.users", "search_read", [[]], {"fields": ["name", "login"]}),
                expected_names="AccessError",
            )
            safe_rows = sess.execute_kw("res.users", "read", [[admin_uid], ["name", "active"]])
            self.assertEqual(len(safe_rows), 1)
            self.assertIn("name", safe_rows[0])
            own_rows = sess.execute_kw("res.users", "read", [[sess.uid], ["name", "login", "active"]])
            self.assertEqual(own_rows[0]["login"], sess.login)

    @tier(2)
    @feature("F2")
    def test_staged_foreign_commit_id_rejected_and_cannot_spoof_attribution(self) -> None:
        c_e1 = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("attr_e1"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        c_e2 = int(
            self.ctx.engineer2.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("attr_e2"), "node_by": self.ctx.vault.sample_node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_e1, c_e2])

        # Non-admin staging with foreign commit_id is rejected
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_e1,
                        "commit_id": c_e2,
                        "target_model": "hp.entry",
                        "payload": {"name": unique_name("spoof", ".txt"), "dir_id": self.ctx.vault.sub_dir_id},
                    }
                ],
            ),
            expected_names="AccessError",
        )

        # Writing foreign commit_id on an existing own staged row is rejected
        fname = unique_name("honest_attr", ".txt")
        s_e = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_e1,
                        "commit_id": c_e1,
                        "target_model": "hp.entry",
                        "payload": {
                            "name": fname,
                            "dir_id": self.ctx.vault.sub_dir_id,
                            "type_id": self.ctx.vault.sample_types["txt"],
                            "commit_id": c_e2,
                        },
                    }
                ],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [s_e])
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.record.staged", "write", [[s_e], {"commit_id": c_e2}]),
            expected_names="AccessError",
        )

        # Stage version with payload commit_id spoof attempt; start_commit must force commit_id = c_e1
        s_v = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": c_e1,
                        "commit_id": c_e1,
                        "target_model": "hp.version",
                        "payload": {
                            "entry_id": s_e,
                            "dir_id": self.ctx.vault.sub_dir_id,
                            "file_contents": base64.b64encode(b"attr-check").decode("ascii"),
                            "commit_id": c_e2,
                        },
                    }
                ],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [s_v])

        res = self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[c_e1]])[0]
        self.assertTrue(res["committed"], res.get("message_exception"))

        eid = self.ctx.admin.execute_kw(
            "hp.entry", "search", [[("dir_id", "=", self.ctx.vault.sub_dir_id), ("name", "=", fname)]]
        )[0]
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        entry_row = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["commit_id", "latest_version_id"]])[0]
        self.assertEqual(entry_row["commit_id"][0], c_e1)
        vid = entry_row["latest_version_id"][0]
        ver_row = self.ctx.admin.execute_kw("hp.version", "read", [[vid], ["commit_id"]])[0]
        self.assertEqual(ver_row["commit_id"][0], c_e1)

    @tier(2)
    @feature("F2")
    def test_res_users_read_group_and_search_login_blocked(self) -> None:
        target_login = unique_name("secret_login_e2e")
        target_uid = int(
            self.ctx.admin.execute_kw(
                "res.users",
                "create",
                [{"name": "Distinct Display Name E2E", "login": target_login}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "res.users", [target_uid])

        for sess in (self.ctx.viewer, self.ctx.engineer):
            for domain in (
                [["login", "=", target_login]],
                [["login", "ilike", target_login[:10]]],
                [["email", "ilike", ""]],
                [["partner_id", "!=", False]],
                [["login_date", "!=", False]],
                [["signature", "!=", False]],
            ):
                assert_rpc_fault(
                    self,
                    lambda s=sess, d=domain: s.execute_kw("res.users", "search", [d]),
                    expected_names="AccessError",
                )
                assert_rpc_fault(
                    self,
                    lambda s=sess, d=domain: s.execute_kw("res.users", "search_read", [d], {"fields": ["id", "name"]}),
                    expected_names="AccessError",
                )
                assert_rpc_fault(
                    self,
                    lambda s=sess, d=domain: s.execute_kw("res.users", "read_group", [d, ["id"], ["active"]]),
                    expected_names="AccessError",
                )

            for grp in ("login", "email", "partner_id", "login_date", "signature"):
                assert_rpc_fault(
                    self,
                    lambda s=sess, g=grp: s.execute_kw("res.users", "read_group", [[], ["id"], [g]]),
                    expected_names="AccessError",
                )
                assert_rpc_fault(
                    self,
                    lambda s=sess, g=grp: s.execute_kw("res.users", "web_read_group", [], {"domain": [], "fields": ["id"], "groupby": [g]}),
                    expected_names="AccessError",
                )
                assert_rpc_fault(
                    self,
                    lambda s=sess, g=grp: s.execute_kw("res.users", "read_group", [[], [g], ["active"]]),
                    expected_names="AccessError",
                )
                assert_rpc_fault(
                    self,
                    lambda s=sess, g=grp: s.execute_kw("res.users", "search", [[]], {"order": g}),
                    expected_names="AccessError",
                )

            # name_search must not match by login
            self.assertEqual(sess.execute_kw("res.users", "name_search", [target_login]), [])
            # Safe queries still work
            self.assertIn(target_uid, sess.execute_kw("res.users", "search", [[["name", "=", "Distinct Display Name E2E"]]]))
            self.assertTrue(sess.execute_kw("res.users", "read_group", [[], ["id"], ["active"]]))
