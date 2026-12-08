"""Record rules and ORM create/write/commit guard tests (F2)."""

from __future__ import annotations

import hashlib

from tests.e2e.harness.odoo_rpc import b64_encode
from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    MAX_CHUNK_BYTES,
    TINY_BMP_B64,
    TINY_GIF_B64,
    TINY_JPEG_B64,
    TINY_PNG_B64,
    SecurityTestCase,
    safe_permanent_delete,
    unique_name,
)


_DISALLOWED_STAGED_MODELS = (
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
_RES_USERS_SENSITIVE_FIELDS = ("login", "email", "partner_id", "login_date", "signature")


class TestRecordRulesAndGuards(SecurityTestCase):
    """Cross-user record rule isolation and server-side ORM guard tests."""

    def _immutable_version_payloads(self) -> tuple[dict, ...]:
        vault = self.ctx.vault
        bolt_vid = vault.sample_versions["bolt.sldprt"]
        bolt_att = self.ctx.admin.read_m2o_id("hp.version", bolt_vid, "attachment_id")
        return (
            {"parent_ids": [(6, 0, [bolt_vid])]},
            {"child_ids": [(6, 0, [bolt_vid])]},
            {"node_latest_ids": [(6, 0, [vault.sample_node_id])]},
            {"release_id": vault.sample_release_id},
            {"attachment_id": bolt_att},
            {"version_property_ids": [(0, 0, {"prop_id": vault.sample_properties["PartNum"], "text_value": "X"})]},
        )

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_record_rules_isolate_staged_upload_and_commit_per_user(self) -> None:
        commit_id = self.create_commit(self.ctx.engineer, prefix="iso_commit")
        staged_id = self.stage_row(
            self.ctx.engineer, commit_id, "hp.entry", {"name": "secret_staged.txt"}, cleanup=True
        )
        payload = b"engineer-private-upload"
        upload_id = self.begin_upload_managed(
            self.ctx.engineer, len(payload), hashlib.sha1(payload).hexdigest()
        )
        chunk_b64 = b64_encode(payload)

        # engineer2 & viewer see nothing via search and fail direct read/write/methods.
        for other in (self.ctx.engineer2, self.ctx.viewer):
            self.assertEqual(other.search("hp.pdm.commit", [("id", "=", commit_id)]), [])
            self.assertEqual(other.search("hp.record.staged", [("id", "=", staged_id)]), [])
            self.assert_all_rpc_denied(
                (
                    (other, "hp.pdm.commit", "read", [[commit_id], ["name"]]),
                    (other, "hp.record.staged", "read", [[staged_id], ["payload"]]),
                    (other, "hp.pdm.commit", "start_commit", [[commit_id]]),
                    (other, "hp.pdm.commit", "clear_commit", [commit_id]),
                ),
                expected="AccessError",
            )

        self.assertEqual(self.ctx.engineer2.search("hp.upload", [("id", "=", upload_id)]), [])
        self.assert_all_rpc_denied(
            (
                (self.ctx.engineer2, "hp.upload", "read", [[upload_id], ["token"]]),
                (self.ctx.engineer2, "hp.upload", "upload_chunk", [upload_id, 0, chunk_b64]),
                (self.ctx.engineer2, "hp.upload", "upload_finish", [upload_id]),
                # pdm_admin still cannot upload_chunk/finish engineer's upload.
                (self.ctx.pdm_admin, "hp.upload", "upload_chunk", [upload_id, 0, chunk_b64]),
                (self.ctx.pdm_admin, "hp.upload", "upload_finish", [upload_id]),
            ),
            expected="AccessError",
        )
        # pdm_admin can inspect commit & staged row.
        self.assertEqual(self.ctx.pdm_admin.search("hp.pdm.commit", [("id", "=", commit_id)]), [commit_id])
        self.assertEqual(self.ctx.pdm_admin.search("hp.record.staged", [("id", "=", staged_id)]), [staged_id])

    @tier(1)
    @feature("F2")
    def test_t1_version_create_valid_first_and_checked_out_second_version(self) -> None:
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="vcreate")
        eid, v1 = self.make_entry(eng, scratch_dir, prefix="vc", content=b"v1 bytes\n", preview_b64=TINY_PNG_B64)

        self.assertTrue(self.checkout(eng, v1))
        v2_vals = {"entry_id": eid, "dir_id": scratch_dir, "file_contents": b64_encode(b"v2 bytes\n")}
        v2 = int(eng.create("hp.version", v2_vals))
        self.assertGreater(v2, v1)

        entry_row = eng.read_one("hp.entry", eid, ["latest_version_id", "is_checked_out"])
        self.assertEqual(entry_row["latest_version_id"][0], v2)
        self.assertFalse(entry_row["is_checked_out"])

        v1_row = eng.read_one("hp.version", v1, ["checkout_user", "checkout_date", "checkout_node"])
        self.assertFalse(v1_row["checkout_user"])
        self.assertFalse(v1_row["checkout_date"])
        self.assertFalse(v1_row["checkout_node"])

    @tier(1)
    @feature("F2")
    def test_t1_version_write_checkout_and_preview_holder_permissions(self) -> None:
        scratch_dir = self.scratch_dir(self.ctx.engineer, prefix="vwrite")
        _, v1 = self.make_entry(self.ctx.engineer, scratch_dir, prefix="vw")
        preview = {"preview_image": TINY_PNG_B64}

        # Creator can update preview_image; unrelated engineer2 cannot while not checked out.
        self.assertTrue(self.ctx.engineer.write("hp.version", v1, preview))
        self.assert_rpc_denied(self.ctx.engineer2, "hp.version", "write", [[v1], preview], expected="AccessError")

        # Once engineer2 checks out, both checkout holder and pdm_admin can update preview_image.
        self.assertTrue(self.checkout(self.ctx.engineer2, v1))
        self.assertTrue(self.ctx.engineer2.write("hp.version", v1, preview))
        self.assertTrue(self.ctx.pdm_admin.write("hp.version", v1, preview))

    @tier(1)
    @feature("F2")
    def test_t1_entry_checkout_holder_lock_and_release(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="elock")
        eid, vid = self.make_entry(self.engineer, scratch_dir, prefix="locked")
        self.assertTrue(self.checkout(self.engineer, vid))

        # engineer2 cannot check out, soft-delete, rename, move, retype, or release
        self.assert_rpc_denied(
            self.engineer2, "hp.version", "checkout_entry", [vid, self.vault.sample_node_id], expected="UserError"
        )
        self.assert_all_rpc_denied(
            (
                (self.engineer2, "hp.entry", "write", [[eid], vals])
                for vals in (
                    {"deleted": True},
                    {"name": unique_name("hijack", ".txt")},
                    {"dir_id": self.vault.library_dir_id},
                    {"type_id": self.vault.sample_types["sldprt"]},
                    {"is_checked_out": False},
                    {"checkout_user": self.vault.engineer2.uid},
                )
            ),
            expected="UserError",
        )

        # Cannot check out even an unlocked entry in someone else's name
        unlocked_eid, _ = self.make_entry(self.engineer, scratch_dir, prefix="unlocked")
        self.assert_rpc_denied(
            self.engineer2,
            "hp.entry",
            "write",
            [[unlocked_eid], {"checkout_user": self.vault.engineer.uid}],
            expected="AccessError",
        )

        # Holder releases checkout via is_checked_out=False
        self.assertTrue(self.engineer.write("hp.entry", eid, {"is_checked_out": False}))
        row = self.engineer.read_one("hp.entry", eid, ["is_checked_out", "checkout_user", "checkout_node"])
        self.assertFalse(row["is_checked_out"])
        self.assertFalse(row["checkout_user"])
        self.assertFalse(row["checkout_node"])

        # Now engineer2 can check out, and pdm_admin can force-release it
        self.assertTrue(self.checkout(self.engineer2, vid))
        self.assertTrue(self.pdm_admin.write("hp.entry", eid, {"is_checked_out": False}))
        self.assertFalse(self.admin.read_field("hp.entry", eid, "is_checked_out"))

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_version_create_blocks_missing_entry_and_immutable_fields(self) -> None:
        eng = self.ctx.engineer
        vault = self.ctx.vault
        b64 = b64_encode(b"bad version")
        self.assert_all_rpc_denied(
            (
                (eng, "hp.version", "create", [{"entry_id": bad_eid, "file_contents": b64}])
                for bad_eid in (None, False, 0, -1, 999999999)
            ),
            expected="UserError",
        )

        scratch_dir = self.scratch_dir(eng, prefix="vc_imm")
        eid = self.make_entry(eng, scratch_dir, prefix="vc_imm", with_version=False)
        forbidden_payloads = (
            *self._immutable_version_payloads(),
            {"checkout_user": vault.engineer.uid},
            {"checkout_date": "2026-12-03 00:00:00"},
            {"checkout_node": vault.sample_node_id},
        )
        self.assert_all_rpc_denied(
            (
                (eng, "hp.version", "create", [{"entry_id": eid, "file_contents": b64, **extra}])
                for extra in forbidden_payloads
            ),
            expected="AccessError",
        )

        # Create legitimate v1; second version without checkout, locked_by_other, and deleted all -> UserError
        self.assertGreater(int(eng.create("hp.version", {"entry_id": eid, "file_contents": b64})), 0)
        self.assert_all_rpc_denied(
            (
                (eng, "hp.version", "create", [{"entry_id": target_eid, "file_contents": b64}])
                for target_eid in (eid, vault.sample_entries["locked_by_other"], vault.sample_entries["deleted"])
            ),
            expected="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_version_write_blocks_all_immutable_fields_including_release_and_node_latest(self) -> None:
        eng = self.ctx.engineer
        vault = self.ctx.vault
        scratch_dir = self.scratch_dir(eng, prefix="vw_imm")
        eid, vid = self.make_entry(eng, scratch_dir, prefix="vw_imm", content=b"original immutable content\n")
        other_eid, _ = self.make_entry(eng, scratch_dir, prefix="vw_other")

        immutable_attempts = (
            *self._immutable_version_payloads(),
            {"entry_id": other_eid},
            {"file_contents": b64_encode(b"tampered")},
            {"node_id": vault.sample_node_id},
            {"checkout_user": vault.engineer2.uid},
        )
        self.assert_all_rpc_denied(
            ((eng, "hp.version", "write", [[vid], bad_vals]) for bad_vals in immutable_attempts),
            expected="AccessError",
        )

        row = self.ctx.admin.read_one(
            "hp.version", vid, ["entry_id", "child_ids", "parent_ids", "release_id", "node_latest_ids"]
        )
        self.assertEqual(row["entry_id"][0], eid)
        self.assertEqual(row["child_ids"], [])
        self.assertEqual(row["parent_ids"], [])
        self.assertFalse(row["release_id"])
        self.assertEqual(row["node_latest_ids"], [])

    @tier(2)
    @feature("F2")
    def test_t2_version_preview_image_rejects_oversized_and_non_image_on_create_and_write(self) -> None:
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="prev")
        eid = self.make_entry(eng, scratch_dir, prefix="prev", with_version=False)

        file_b64 = b64_encode(b"preview test body\n")
        bad_previews = (
            "not-valid-base64!!!",
            b64_encode(b"not an image"),
            b64_encode(b"<svg><script>alert(1)</script></svg>"),
            b64_encode(b"RIFF1234AVI "),
            b64_encode(b"\x89PNG\r\n\x1a\n" + (b"\x00" * (4 * 1024 * 1024))),
        )
        self.assert_all_rpc_denied(
            (
                (eng, "hp.version", "create", [{"entry_id": eid, "file_contents": file_b64, "preview_image": bad}])
                for bad in bad_previews
            ),
            expected="ValidationError",
        )

        vid = int(eng.create("hp.version", {"entry_id": eid, "file_contents": file_b64, "preview_image": TINY_PNG_B64}))
        self.assert_all_rpc_denied(
            ((eng, "hp.version", "write", [[vid], {"preview_image": bad}]) for bad in bad_previews),
            expected="ValidationError",
        )
        for good_b64 in (TINY_PNG_B64, TINY_JPEG_B64, TINY_GIF_B64, TINY_BMP_B64):
            self.assertTrue(eng.write("hp.version", vid, {"preview_image": good_b64}))

    @tier(2)
    @feature("F2")
    def test_t2_upload_create_cannot_forge_state_done_or_token(self) -> None:
        forged = {"size": 10, "checksum": "a" * 40, "received": 10, "state": "done", "token": "forged-token"}
        self.assert_all_rpc_denied(
            ((sess, "hp.upload", "create", [forged]) for sess in (self.ctx.engineer, self.ctx.viewer)),
            expected="AccessError",
        )
        commit_id = self.create_commit(self.ctx.engineer, prefix="forge_up_c", with_node=False)
        staged_upload = {
            "committing_id": commit_id,
            "target_model": "hp.upload",
            "payload": {"size": 10, "checksum": "a" * 40, "state": "done"},
        }
        self.assert_rpc_denied(self.ctx.engineer, "hp.record.staged", "create", [staged_upload], expected="UserError")

    @tier(2)
    @feature("F2")
    def test_t2_upload_chunk_and_finish_integrity_boundaries(self) -> None:
        eng = self.ctx.engineer
        valid_sha1 = hashlib.sha1(b"hello").hexdigest()
        self.assert_all_rpc_denied(
            (
                *((eng, "hp.upload", "upload_begin", [sz, valid_sha1]) for sz in (-1, 2**31, True)),
                *((eng, "hp.upload", "upload_begin", [5, sh]) for sh in ("", "not-a-sha1", "z" * 40, "a" * 39)),
            ),
            expected="UserError",
        )

        up_id = self.begin_upload_managed(eng, 5, valid_sha1)
        oversized_b64 = b64_encode(b"x" * (MAX_CHUNK_BYTES + 1))
        self.assert_all_rpc_denied(
            (
                (eng, "hp.upload", "upload_chunk", [up_id, 0, "!!!not_b64!!!"]),
                (eng, "hp.upload", "upload_chunk", [up_id, 0, oversized_b64]),
                (eng, "hp.upload", "upload_chunk", [up_id, 0, b64_encode(b"too_long")]),
                (eng, "hp.upload", "upload_finish", [up_id]),
            ),
            expected="UserError",
        )

        # Wrong bytes of exact length 5 -> upload_finish returns False and resets received=0
        self.assertEqual(eng.execute_kw("hp.upload", "upload_chunk", [up_id, 0, b64_encode(b"wrong")]), 5)
        self.assertIs(eng.execute_kw("hp.upload", "upload_finish", [up_id]), False)
        row_reset = eng.read_one("hp.upload", up_id, ["received", "state"])
        self.assertEqual(row_reset["received"], 0)
        self.assertEqual(row_reset["state"], "open")

        # Exact bytes -> finish succeeds -> commit -> reused upload fails second commit
        self.assertEqual(eng.execute_kw("hp.upload", "upload_chunk", [up_id, 0, b64_encode(b"hello")]), 5)
        self.assertIs(eng.execute_kw("hp.upload", "upload_finish", [up_id]), True)

        scratch_dir = self.scratch_dir(eng, prefix="up_reuse")
        e1 = self.make_entry(eng, scratch_dir, prefix="up1", with_version=False)
        e2 = self.make_entry(eng, scratch_dir, prefix="up2", with_version=False)

        self.assert_commit_result(self.commit_existing_version(eng, e1, upload_id=up_id), committed=True)
        self.assert_commit_result(self.commit_existing_version(eng, e2, upload_id=up_id), committed=False)

    @tier(2)
    @feature("F2")
    def test_t2_entry_create_write_blocks_missing_deleted_dir_and_name_filters(self) -> None:
        eng = self.ctx.engineer
        vault = self.ctx.vault
        txt_type = vault.sample_types["txt"]
        scratch_dir = self.scratch_dir(eng, prefix="ew_guard")
        eid, _ = self.make_entry(eng, scratch_dir, prefix="ew")

        sldprt_type = vault.sample_types["sldprt"]
        bad_dir_probes = [
            (eng, "hp.entry", "create", [{"name": unique_name("bad_dir", ".txt"), "dir_id": d, "type_id": txt_type}])
            for d in (False, None, 999999999, vault.deleted_dir_id)
        ]
        filter_probes = [
            (
                sess,
                "hp.entry",
                "create",
                [{"name": f"~$lock_{unique_name('sw')}.sldprt", "dir_id": vault.sub_dir_id, "type_id": sldprt_type}],
            )
            for sess in (eng, self.ctx.pdm_admin)
        ]
        self.assert_all_rpc_denied(
            (
                *bad_dir_probes,
                *filter_probes,
                (eng, "hp.entry", "write", [[eid], {"dir_id": vault.deleted_dir_id}]),
                (eng, "hp.entry", "write", [[eid], {"name": f"~${unique_name('bad')}.txt"}]),
                (eng, "hp.entry", "write", [[vault.sample_entries["deleted"]], {"checkout_user": vault.engineer.uid}]),
            ),
            expected="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_stageable_blocks_admin_and_review_models_and_cross_commit_hijack(self) -> None:
        eng = self.engineer
        eng2 = self.engineer2
        c1 = self.create_commit(eng, prefix="st_c1", with_node=False)
        c2 = self.create_commit(eng2, prefix="st_c2", with_node=False)
        own_staged = self.stage_row(eng, c1, "hp.entry", {"name": "a.txt"}, with_commit_id=False, cleanup=True)
        c2_staged = self.stage_row(eng2, c2, "hp.entry", {"name": "e2.txt"}, with_commit_id=False, cleanup=True)

        disallowed_probes = [
            (eng, "hp.record.staged", "create", [{"committing_id": c1, "target_model": m, "payload": {"name": "evil"}}])
            for m in _DISALLOWED_STAGED_MODELS
        ]
        self.assert_all_rpc_denied(disallowed_probes, expected="UserError")
        hijack_row = {"committing_id": c2, "target_model": "hp.entry", "payload": {"name": "evil.txt"}}
        self.assert_all_rpc_denied(
            (
                (eng, "hp.record.staged", "create", [hijack_row]),
                (eng, "hp.record.staged", "write", [[own_staged], {"committing_id": c2}]),
                (eng, "hp.record.staged", "write", [[c2_staged], {"committing_id": c1}]),
            ),
            expected="AccessError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_settings_restrict_types_and_restrict_properties_enforced_server_side(self) -> None:
        self.manage_settings(("restrict_types", "restrict_properties"), restrict_types=True, restrict_properties=True)
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="restrict")
        eid, _ = self.make_entry(eng, scratch_dir, prefix="good")

        self.assert_all_rpc_denied(
            (
                (eng, "hp.entry", "create", [{"name": unique_name("bad", ".exe"), "dir_id": scratch_dir}]),
                (eng, "hp.entry", "create", [{"name": unique_name("noext"), "dir_id": scratch_dir}]),
                (eng, "hp.entry", "write", [[eid], {"name": unique_name("renamed", ".exe")}]),
            ),
            expected="UserError",
        )

        _, _, res_exe = self.stage_and_commit_managed(
            eng, [("hp.entry", {"name": unique_name("bad_commit", ".exe"), "dir_id": scratch_dir})]
        )
        self.assert_commit_result(res_exe, committed=False, err_substr="restrict_types")

        # pdm_admin bypasses restrict_types
        adm_eid = int(
            self.ctx.pdm_admin.create("hp.entry", {"name": unique_name("adm_ok", ".exe"), "dir_id": scratch_dir})
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [adm_eid])
        self.assertGreater(adm_eid, 0)

        # restrict_properties: inactive or missing prop_id rejected in start_commit
        inactive_prop = self.create_managed(
            self.ctx.admin, "hp.property", {"name": unique_name("inact_prop"), "prop_type": "text", "active": False}
        )
        for bad_prop in (inactive_prop, 999999999):
            c_prop = self.create_commit(eng, prefix="c_prop")
            _, s_ver = self.stage_entry_and_version(
                eng, c_prop, scratch_dir, unique_name("prop_file", ".txt"), content=b"prop body"
            )
            prop_vals = {"version_id": s_ver, "prop_id": bad_prop, "sw_config_name": "Default", "text_value": "val"}
            self.stage_row(eng, c_prop, "hp.version.property", prop_vals)
            self.assert_commit_result(
                self.start_commit(eng, c_prop), committed=False, err_substr="restrict_properties"
            )

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_staged_commit_rollback_on_guard_failure(self) -> None:
        self.manage_settings(("restrict_properties",), restrict_properties=True)
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="rb_atom")
        sub_name = unique_name("atomic_sub")
        entry_name = unique_name("atomic_part", ".txt")

        commit_id = self.create_commit(eng, prefix="c_atom")
        self.stage_row(eng, commit_id, "hp.directory", {"name": sub_name, "parent_id": scratch_dir})
        _, s_ver = self.stage_entry_and_version(eng, commit_id, scratch_dir, entry_name, content=b"rollback bytes")
        bad_prop = {"version_id": s_ver, "prop_id": 999999999, "sw_config_name": "Default", "text_value": "boom"}
        self.stage_row(eng, commit_id, "hp.version.property", bad_prop)

        res = self.start_commit(eng, commit_id)
        self.assert_commit_result(res, committed=False)
        self.assertEqual(res["staged_ids"], [])
        self.assertTrue(res["message_exception"])
        self.assertEqual(self.ctx.admin.search("hp.directory", [("name", "=", sub_name)]), [])
        self.assertEqual(self.ctx.admin.search("hp.entry", [("name", "=", entry_name)]), [])

    @tier(2)
    @feature("F2")
    def test_related_browse_empty_fields_list_blocked_on_res_users(self) -> None:
        eid = self.ctx.vault.sample_entries["clean"]
        vid = self.ctx.vault.sample_versions["clean"]
        for sess in (self.ctx.viewer, self.ctx.engineer):
            self.assert_all_rpc_denied(
                (
                    (sess, "hp.entry", "related_browse", [[eid], "create_uid", []]),
                    (sess, "hp.version", "related_browse", [[vid], "attachment_id", []]),
                ),
                expected="AccessError",
            )
            rows = sess.execute_kw("hp.entry", "related_browse", [[eid], "create_uid", ["id", "name"]])
            self.assertEqual(len(rows), 1)
            self.assertEqual(set(rows[0].keys()), {"id", "name"})

    @tier(2)
    @feature("F2")
    def test_res_users_direct_read_other_user_blocked(self) -> None:
        admin_uid = self.ctx.admin.uid
        sensitive_fields = ["login", "groups_id", "login_date", "partner_id", "signature"]
        for sess in (self.ctx.viewer, self.ctx.engineer):
            self.assert_all_rpc_denied(
                (
                    (sess, "res.users", "read", [[admin_uid], sensitive_fields]),
                    (sess, "res.users", "read", [[admin_uid], []]),
                    (sess, "res.users", "search_read", [[]], {"fields": ["name", "login"]}),
                ),
                expected="AccessError",
            )
            safe_rows = sess.read("res.users", admin_uid, ["name", "active"])
            self.assertEqual(len(safe_rows), 1)
            self.assertIn("name", safe_rows[0])
            self.assertEqual(sess.read_one("res.users", sess.uid, ["name", "login", "active"])["login"], sess.login)

    @tier(2)
    @feature("F2")
    def test_staged_foreign_commit_id_rejected_and_cannot_spoof_attribution(self) -> None:
        eng = self.ctx.engineer
        c_e1 = self.create_commit(eng, prefix="attr_e1")
        c_e2 = self.create_commit(self.ctx.engineer2, prefix="attr_e2")

        # Non-admin staging with foreign commit_id is rejected
        self.assert_rpc_denied(
            eng,
            "hp.record.staged",
            "create",
            [{
                "committing_id": c_e1,
                "commit_id": c_e2,
                "target_model": "hp.entry",
                "payload": {"name": unique_name("spoof", ".txt"), "dir_id": self.ctx.vault.sub_dir_id},
            }],
            expected="AccessError",
        )

        # Writing foreign commit_id on an existing own staged row is rejected; spoofed payload commit_id forced to c_e1
        fname = unique_name("honest_attr", ".txt")
        s_e, _ = self.stage_entry_and_version(
            eng,
            c_e1,
            self.ctx.vault.sub_dir_id,
            fname,
            content=b"attr-check",
            entry_extra={"commit_id": c_e2},
            version_extra={"commit_id": c_e2},
            cleanup_staged=True,
        )
        self.assert_rpc_denied(eng, "hp.record.staged", "write", [[s_e], {"commit_id": c_e2}], expected="AccessError")

        self.assert_commit_result(self.start_commit(eng, c_e1))

        eid = self.find_managed_entry(self.ctx.vault.sub_dir_id, fname)
        entry_row = self.ctx.admin.read_one("hp.entry", eid, ["commit_id", "latest_version_id"])
        self.assertEqual(entry_row["commit_id"][0], c_e1)
        self.assertEqual(self.ctx.admin.read_m2o_id("hp.version", entry_row["latest_version_id"][0], "commit_id"), c_e1)

    @tier(2)
    @feature("F2")
    def test_res_users_read_group_and_search_login_blocked(self) -> None:
        target_login = unique_name("secret_login_e2e")
        target_uid = self.create_managed(
            self.ctx.admin, "res.users", {"name": "Distinct Display Name E2E", "login": target_login}
        )
        blocked_domains = (
            [["login", "=", target_login]],
            [["login", "ilike", target_login[:10]]],
            [["email", "ilike", ""]],
            [["partner_id", "!=", False]],
            [["login_date", "!=", False]],
            [["signature", "!=", False]],
        )
        for sess in (self.ctx.viewer, self.ctx.engineer):
            probes = []
            for dom in blocked_domains:
                probes.extend(
                    (
                        (sess, "res.users", "search", [dom]),
                        (sess, "res.users", "search_read", [dom], {"fields": ["id", "name"]}),
                        (sess, "res.users", "read_group", [dom, ["id"], ["active"]]),
                    )
                )
            for grp in _RES_USERS_SENSITIVE_FIELDS:
                probes.extend(
                    (
                        (sess, "res.users", "read_group", [[], ["id"], [grp]]),
                        (sess, "res.users", "web_read_group", [], {"domain": [], "fields": ["id"], "groupby": [grp]}),
                        (sess, "res.users", "read_group", [[], [grp], ["active"]]),
                        (sess, "res.users", "search", [[]], {"order": grp}),
                    )
                )
            self.assert_all_rpc_denied(probes, expected="AccessError")

            self.assertEqual(sess.execute_kw("res.users", "name_search", [target_login]), [])
            self.assertIn(target_uid, sess.search("res.users", [["name", "=", "Distinct Display Name E2E"]]))
            self.assertTrue(sess.execute_kw("res.users", "read_group", [[], ["id"], ["active"]]))
