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
    "hp.settings", "hp.release.review", "hp.release", "hp.type", "hp.property",
    "hp.category", "hp.category.property", "hp.entry.name.filter", "hp.upload", "res.users",
)
_RES_USERS_SENSITIVE_FIELDS = ("login", "email", "partner_id", "login_date", "signature")


class TestRecordRulesAndGuards(SecurityTestCase):
    """Cross-user record rule isolation and server-side ORM guard tests."""

    def _immutable_version_payloads(self) -> tuple[dict, ...]:
        bolt_vid = self.vault.sample_versions["bolt.sldprt"]
        bolt_att = self.admin.read_m2o_id("hp.version", bolt_vid, "attachment_id")
        return (
            {"parent_ids": [(6, 0, [bolt_vid])]},
            {"child_ids": [(6, 0, [bolt_vid])]},
            {"node_latest_ids": [(6, 0, [self.vault.sample_node_id])]},
            {"release_id": self.vault.sample_release_id},
            {"attachment_id": bolt_att},
            {"version_property_ids": [(0, 0, {"prop_id": self.vault.sample_properties["PartNum"], "text_value": "X"})]},
        )

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_record_rules_isolate_staged_upload_and_commit_per_user(self) -> None:
        commit_id = self.create_commit(self.engineer, prefix="iso_commit")
        staged_id = self.stage_row(self.engineer, commit_id, "hp.entry", {"name": "secret_staged.txt"}, cleanup=True)
        payload = b"engineer-private-upload"
        upload_id = self.begin_upload_managed(self.engineer, len(payload), hashlib.sha1(payload).hexdigest())
        chunk_b64 = b64_encode(payload)

        for other in (self.engineer2, self.viewer):
            self.assertEqual(other.search("hp.pdm.commit", [("id", "=", commit_id)]), [])
            self.assertEqual(other.search("hp.record.staged", [("id", "=", staged_id)]), [])
            self.assert_calls_denied(other, (
                ("hp.pdm.commit", "read", [[commit_id], ["name"]]),
                ("hp.record.staged", "read", [[staged_id], ["payload"]]),
                ("hp.pdm.commit", "start_commit", [[commit_id]]),
                ("hp.pdm.commit", "clear_commit", [commit_id]),
            ))

        self.assertEqual(self.engineer2.search("hp.upload", [("id", "=", upload_id)]), [])
        self.assert_rpc_denied(self.engineer2, "hp.upload", "read", [[upload_id], ["token"]])
        for sess in (self.engineer2, self.pdm_admin):
            self.assert_calls_denied(sess, (
                ("hp.upload", "upload_chunk", [upload_id, 0, chunk_b64]),
                ("hp.upload", "upload_finish", [upload_id]),
            ))
        self.assertEqual(self.pdm_admin.search("hp.pdm.commit", [("id", "=", commit_id)]), [commit_id])
        self.assertEqual(self.pdm_admin.search("hp.record.staged", [("id", "=", staged_id)]), [staged_id])

    @tier(1)
    @feature("F2")
    def test_t1_version_create_valid_first_and_checked_out_second_version(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="vcreate")
        eid, v1 = self.make_entry(
            self.engineer, scratch_dir, prefix="vc", content=b"v1 bytes\n", preview_b64=TINY_PNG_B64
        )
        self.assertTrue(self.checkout(self.engineer, v1))
        v2 = int(self.engineer.create(
            "hp.version", {"entry_id": eid, "dir_id": scratch_dir, "file_contents": b64_encode(b"v2 bytes\n")}
        ))
        self.assertGreater(v2, v1)
        entry_row = self.engineer.read_one("hp.entry", eid, ["latest_version_id", "is_checked_out"])
        self.assertEqual(entry_row["latest_version_id"][0], v2)
        self.assertFalse(entry_row["is_checked_out"])
        self.assert_falsy_fields(
            self.engineer.read_one("hp.version", v1, ["checkout_user", "checkout_date", "checkout_node"]),
            "checkout_user", "checkout_date", "checkout_node",
        )

    @tier(1)
    @feature("F2")
    def test_t1_version_write_checkout_and_preview_holder_permissions(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="vwrite")
        _, v1 = self.make_entry(self.engineer, scratch_dir, prefix="vw")
        preview = {"preview_image": TINY_PNG_B64}

        self.assertTrue(self.engineer.write("hp.version", v1, preview))
        self.assert_rpc_denied(self.engineer2, "hp.version", "write", [[v1], preview])
        self.assertTrue(self.checkout(self.engineer2, v1))
        self.assertTrue(self.engineer2.write("hp.version", v1, preview))
        self.assertTrue(self.pdm_admin.write("hp.version", v1, preview))

    @tier(1)
    @feature("F2")
    def test_t1_entry_checkout_holder_lock_and_release(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="elock")
        eid, vid = self.make_entry(self.engineer, scratch_dir, prefix="locked")
        self.assertTrue(self.checkout(self.engineer, vid))

        self.assert_rpc_denied(
            self.engineer2, "hp.version", "checkout_entry", [vid, self.vault.sample_node_id], expected="UserError"
        )
        self.assert_writes_denied(self.engineer2, "hp.entry", eid, (
            {"deleted": True}, {"name": unique_name("hijack", ".txt")},
            {"dir_id": self.vault.library_dir_id}, {"type_id": self.vault.sample_types["sldprt"]},
            {"is_checked_out": False}, {"checkout_user": self.vault.engineer2.uid},
        ), expected="UserError")

        unlocked_eid, _ = self.make_entry(self.engineer, scratch_dir, prefix="unlocked")
        self.assert_rpc_denied(
            self.engineer2, "hp.entry", "write", [[unlocked_eid], {"checkout_user": self.vault.engineer.uid}]
        )

        self.assertTrue(self.engineer.write("hp.entry", eid, {"is_checked_out": False}))
        self.assert_falsy_fields(
            self.engineer.read_one("hp.entry", eid, ["is_checked_out", "checkout_user", "checkout_node"]),
            "is_checked_out", "checkout_user", "checkout_node",
        )
        self.assertTrue(self.checkout(self.engineer2, vid))
        self.assertTrue(self.pdm_admin.write("hp.entry", eid, {"is_checked_out": False}))
        self.assertFalse(self.admin.read_field("hp.entry", eid, "is_checked_out"))

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_version_create_blocks_missing_entry_and_immutable_fields(self) -> None:
        b64 = b64_encode(b"bad version")
        self.assert_creates_denied(
            self.engineer, "hp.version",
            ({"entry_id": bad_eid, "file_contents": b64} for bad_eid in (None, False, 0, -1, 999999999)),
            expected="UserError",
        )
        scratch_dir = self.scratch_dir(self.engineer, prefix="vc_imm")
        eid = self.make_entry(self.engineer, scratch_dir, prefix="vc_imm", with_version=False)
        forbidden = (
            *self._immutable_version_payloads(),
            {"checkout_user": self.vault.engineer.uid},
            {"checkout_date": "2026-12-03 00:00:00"},
            {"checkout_node": self.vault.sample_node_id},
        )
        self.assert_creates_denied(
            self.engineer, "hp.version", ({"entry_id": eid, "file_contents": b64, **extra} for extra in forbidden)
        )

        self.assertGreater(int(self.engineer.create("hp.version", {"entry_id": eid, "file_contents": b64})), 0)
        targets = (eid, self.vault.sample_entries["locked_by_other"], self.vault.sample_entries["deleted"])
        self.assert_creates_denied(
            self.engineer, "hp.version", ({"entry_id": t, "file_contents": b64} for t in targets), expected="UserError"
        )

    @tier(2)
    @feature("F2")
    def test_t2_version_write_blocks_all_immutable_fields_including_release_and_node_latest(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="vw_imm")
        eid, vid = self.make_entry(self.engineer, scratch_dir, prefix="vw_imm", content=b"original immutable content\n")
        other_eid, _ = self.make_entry(self.engineer, scratch_dir, prefix="vw_other")

        self.assert_writes_denied(self.engineer, "hp.version", vid, (
            *self._immutable_version_payloads(),
            {"entry_id": other_eid}, {"file_contents": b64_encode(b"tampered")},
            {"node_id": self.vault.sample_node_id}, {"checkout_user": self.vault.engineer2.uid},
        ))
        row = self.admin.read_one(
            "hp.version", vid, ["entry_id", "child_ids", "parent_ids", "release_id", "node_latest_ids"]
        )
        self.assertEqual(row["entry_id"][0], eid)
        self.assert_fields(row, {"child_ids": [], "parent_ids": [], "node_latest_ids": []})
        self.assertFalse(row["release_id"])

    @tier(2)
    @feature("F2")
    def test_t2_version_preview_image_rejects_oversized_and_non_image_on_create_and_write(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="prev")
        eid = self.make_entry(self.engineer, scratch_dir, prefix="prev", with_version=False)
        file_b64 = b64_encode(b"preview test body\n")
        bad_previews = (
            "not-valid-base64!!!", b64_encode(b"not an image"),
            b64_encode(b"<svg><script>alert(1)</script></svg>"), b64_encode(b"RIFF1234AVI "),
            b64_encode(b"\x89PNG\r\n\x1a\n" + (b"\x00" * (4 * 1024 * 1024))),
        )
        self.assert_creates_denied(
            self.engineer, "hp.version",
            ({"entry_id": eid, "file_contents": file_b64, "preview_image": bad} for bad in bad_previews),
            expected="ValidationError",
        )
        vid = int(self.engineer.create(
            "hp.version", {"entry_id": eid, "file_contents": file_b64, "preview_image": TINY_PNG_B64}
        ))
        self.assert_writes_denied(
            self.engineer, "hp.version", vid, ({"preview_image": bad} for bad in bad_previews),
            expected="ValidationError",
        )
        for good_b64 in (TINY_PNG_B64, TINY_JPEG_B64, TINY_GIF_B64, TINY_BMP_B64):
            self.assertTrue(self.engineer.write("hp.version", vid, {"preview_image": good_b64}))

    @tier(2)
    @feature("F2")
    def test_t2_upload_create_cannot_forge_state_done_or_token(self) -> None:
        forged = {"size": 10, "checksum": "a" * 40, "received": 10, "state": "done", "token": "forged-token"}
        for sess in (self.engineer, self.viewer):
            self.assert_rpc_denied(sess, "hp.upload", "create", [forged])
        commit_id = self.create_commit(self.engineer, prefix="forge_up_c", with_node=False)
        staged_upload = {
            "committing_id": commit_id, "target_model": "hp.upload",
            "payload": {"size": 10, "checksum": "a" * 40, "state": "done"},
        }
        self.assert_rpc_denied(self.engineer, "hp.record.staged", "create", [staged_upload], expected="UserError")

    @tier(2)
    @feature("F2")
    def test_t2_upload_chunk_and_finish_integrity_boundaries(self) -> None:
        valid_sha1 = hashlib.sha1(b"hello").hexdigest()
        self.assert_args_denied(self.engineer, "hp.upload", "upload_begin", (
            *([sz, valid_sha1] for sz in (-1, 2**31, True)),
            *([5, sh] for sh in ("", "not-a-sha1", "z" * 40, "a" * 39)),
        ))

        up_id = self.begin_upload_managed(self.engineer, 5, valid_sha1)
        oversized_b64 = b64_encode(b"x" * (MAX_CHUNK_BYTES + 1))
        self.assert_calls_denied(self.engineer, (
            ("hp.upload", "upload_chunk", [up_id, 0, "!!!not_b64!!!"]),
            ("hp.upload", "upload_chunk", [up_id, 0, oversized_b64]),
            ("hp.upload", "upload_chunk", [up_id, 0, b64_encode(b"too_long")]),
            ("hp.upload", "upload_finish", [up_id]),
        ), expected="UserError")

        self.assertEqual(self.engineer.execute_kw("hp.upload", "upload_chunk", [up_id, 0, b64_encode(b"wrong")]), 5)
        self.assertIs(self.engineer.execute_kw("hp.upload", "upload_finish", [up_id]), False)
        self.assert_fields(
            self.engineer.read_one("hp.upload", up_id, ["received", "state"]), {"received": 0, "state": "open"}
        )

        self.assertEqual(self.engineer.execute_kw("hp.upload", "upload_chunk", [up_id, 0, b64_encode(b"hello")]), 5)
        self.assertIs(self.engineer.execute_kw("hp.upload", "upload_finish", [up_id]), True)

        scratch_dir = self.scratch_dir(self.engineer, prefix="up_reuse")
        e1 = self.make_entry(self.engineer, scratch_dir, prefix="up1", with_version=False)
        e2 = self.make_entry(self.engineer, scratch_dir, prefix="up2", with_version=False)
        self.assert_commit_result(self.commit_existing_version(self.engineer, e1, upload_id=up_id), committed=True)
        self.assert_commit_result(self.commit_existing_version(self.engineer, e2, upload_id=up_id), committed=False)

    @tier(2)
    @feature("F2")
    def test_t2_entry_create_write_blocks_missing_deleted_dir_and_name_filters(self) -> None:
        txt_type = self.vault.sample_types["txt"]
        sldprt_type = self.vault.sample_types["sldprt"]
        scratch_dir = self.scratch_dir(self.engineer, prefix="ew_guard")
        eid, _ = self.make_entry(self.engineer, scratch_dir, prefix="ew")

        self.assert_creates_denied(
            self.engineer, "hp.entry",
            ({"name": unique_name("bad_dir", ".txt"), "dir_id": d, "type_id": txt_type}
             for d in (False, None, 999999999, self.vault.deleted_dir_id)),
            expected="UserError",
        )
        for sess in (self.engineer, self.pdm_admin):
            flt_vals = {
                "name": f"~$lock_{unique_name('sw')}.sldprt", "dir_id": self.vault.sub_dir_id, "type_id": sldprt_type,
            }
            self.assert_rpc_denied(sess, "hp.entry", "create", [flt_vals], expected="UserError")
        self.assert_writes_denied(
            self.engineer, "hp.entry", eid,
            ({"dir_id": self.vault.deleted_dir_id}, {"name": f"~${unique_name('bad')}.txt"}),
            expected="UserError",
        )
        self.assert_rpc_denied(
            self.engineer, "hp.entry", "write",
            [[self.vault.sample_entries["deleted"]], {"checkout_user": self.vault.engineer.uid}],
            expected="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_stageable_blocks_admin_and_review_models_and_cross_commit_hijack(self) -> None:
        c1 = self.create_commit(self.engineer, prefix="st_c1", with_node=False)
        c2 = self.create_commit(self.engineer2, prefix="st_c2", with_node=False)
        own_staged = self.stage_row(
            self.engineer, c1, "hp.entry", {"name": "a.txt"}, with_commit_id=False, cleanup=True
        )
        c2_staged = self.stage_row(
            self.engineer2, c2, "hp.entry", {"name": "e2.txt"}, with_commit_id=False, cleanup=True
        )

        self.assert_creates_denied(
            self.engineer, "hp.record.staged",
            ({"committing_id": c1, "target_model": m, "payload": {"name": "evil"}} for m in _DISALLOWED_STAGED_MODELS),
            expected="UserError",
        )
        hijack_row = {"committing_id": c2, "target_model": "hp.entry", "payload": {"name": "evil.txt"}}
        self.assert_calls_denied(self.engineer, (
            ("hp.record.staged", "create", [hijack_row]),
            ("hp.record.staged", "write", [[own_staged], {"committing_id": c2}]),
            ("hp.record.staged", "write", [[c2_staged], {"committing_id": c1}]),
        ))

    @tier(2)
    @feature("F2")
    def test_t2_settings_restrict_types_and_restrict_properties_enforced_server_side(self) -> None:
        self.manage_settings(("restrict_types", "restrict_properties"), restrict_types=True, restrict_properties=True)
        scratch_dir = self.scratch_dir(self.engineer, prefix="restrict")
        eid, _ = self.make_entry(self.engineer, scratch_dir, prefix="good")

        self.assert_calls_denied(self.engineer, (
            ("hp.entry", "create", [{"name": unique_name("bad", ".exe"), "dir_id": scratch_dir}]),
            ("hp.entry", "create", [{"name": unique_name("noext"), "dir_id": scratch_dir}]),
            ("hp.entry", "write", [[eid], {"name": unique_name("renamed", ".exe")}]),
        ), expected="UserError")

        _, _, res_exe = self.stage_and_commit_managed(
            self.engineer, [("hp.entry", {"name": unique_name("bad_commit", ".exe"), "dir_id": scratch_dir})]
        )
        self.assert_commit_result(res_exe, committed=False, err_substr="restrict_types")

        adm_eid = int(self.pdm_admin.create("hp.entry", {"name": unique_name("adm_ok", ".exe"), "dir_id": scratch_dir}))
        self.addCleanup(safe_permanent_delete, self.admin, [adm_eid])
        self.assertGreater(adm_eid, 0)

        inactive_prop = self.create_managed(
            self.admin, "hp.property", {"name": unique_name("inact_prop"), "prop_type": "text", "active": False}
        )
        for bad_prop in (inactive_prop, 999999999):
            c_prop = self.create_commit(self.engineer, prefix="c_prop")
            _, s_ver = self.stage_entry_and_version(
                self.engineer, c_prop, scratch_dir, unique_name("prop_file", ".txt"), content=b"prop body"
            )
            prop_vals = {"version_id": s_ver, "prop_id": bad_prop, "sw_config_name": "Default", "text_value": "val"}
            self.stage_row(self.engineer, c_prop, "hp.version.property", prop_vals)
            self.assert_commit_result(
                self.start_commit(self.engineer, c_prop), committed=False, err_substr="restrict_properties"
            )

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_staged_commit_rollback_on_guard_failure(self) -> None:
        self.manage_settings(("restrict_properties",), restrict_properties=True)
        scratch_dir = self.scratch_dir(self.engineer, prefix="rb_atom")
        sub_name = unique_name("atomic_sub")
        entry_name = unique_name("atomic_part", ".txt")

        commit_id = self.create_commit(self.engineer, prefix="c_atom")
        self.stage_row(self.engineer, commit_id, "hp.directory", {"name": sub_name, "parent_id": scratch_dir})
        _, s_ver = self.stage_entry_and_version(
            self.engineer, commit_id, scratch_dir, entry_name, content=b"rollback bytes"
        )
        bad_prop = {"version_id": s_ver, "prop_id": 999999999, "sw_config_name": "Default", "text_value": "boom"}
        self.stage_row(self.engineer, commit_id, "hp.version.property", bad_prop)

        res = self.start_commit(self.engineer, commit_id)
        self.assert_commit_result(res, committed=False)
        self.assertEqual(res["staged_ids"], [])
        self.assertTrue(res["message_exception"])
        self.assertEqual(self.admin.search("hp.directory", [("name", "=", sub_name)]), [])
        self.assertEqual(self.admin.search("hp.entry", [("name", "=", entry_name)]), [])

    @tier(2)
    @feature("F2")
    def test_related_browse_empty_fields_list_blocked_on_res_users(self) -> None:
        eid = self.vault.sample_entries["clean"]
        vid = self.vault.sample_versions["clean"]
        for sess in (self.viewer, self.engineer):
            self.assert_calls_denied(sess, (
                ("hp.entry", "related_browse", [[eid], "create_uid", []]),
                ("hp.version", "related_browse", [[vid], "attachment_id", []]),
            ))
            rows = sess.execute_kw("hp.entry", "related_browse", [[eid], "create_uid", ["id", "name"]])
            self.assertEqual(len(rows), 1)
            self.assertEqual(set(rows[0].keys()), {"id", "name"})

    @tier(2)
    @feature("F2")
    def test_res_users_direct_read_other_user_blocked(self) -> None:
        admin_uid = self.admin.uid
        sensitive = ["login", "groups_id", "login_date", "partner_id", "signature"]
        for sess in (self.viewer, self.engineer):
            self.assert_calls_denied(sess, (
                ("res.users", "read", [[admin_uid], sensitive]),
                ("res.users", "read", [[admin_uid], []]),
                ("res.users", "search_read", [[]], {"fields": ["name", "login"]}),
            ))
            safe_rows = sess.read("res.users", admin_uid, ["name", "active"])
            self.assertEqual(len(safe_rows), 1)
            self.assertIn("name", safe_rows[0])
            self.assertEqual(sess.read_one("res.users", sess.uid, ["name", "login", "active"])["login"], sess.login)

    @tier(2)
    @feature("F2")
    def test_staged_foreign_commit_id_rejected_and_cannot_spoof_attribution(self) -> None:
        c_e1 = self.create_commit(self.engineer, prefix="attr_e1")
        c_e2 = self.create_commit(self.engineer2, prefix="attr_e2")
        self.assert_rpc_denied(self.engineer, "hp.record.staged", "create", [{
            "committing_id": c_e1, "commit_id": c_e2, "target_model": "hp.entry",
            "payload": {"name": unique_name("spoof", ".txt"), "dir_id": self.vault.sub_dir_id},
        }])

        fname = unique_name("honest_attr", ".txt")
        s_e, _ = self.stage_entry_and_version(
            self.engineer, c_e1, self.vault.sub_dir_id, fname, content=b"attr-check",
            entry_extra={"commit_id": c_e2}, version_extra={"commit_id": c_e2}, cleanup_staged=True,
        )
        self.assert_rpc_denied(self.engineer, "hp.record.staged", "write", [[s_e], {"commit_id": c_e2}])
        self.assert_commit_result(self.start_commit(self.engineer, c_e1))

        eid = self.find_managed_entry(self.vault.sub_dir_id, fname)
        entry_row = self.admin.read_one("hp.entry", eid, ["commit_id", "latest_version_id"])
        self.assertEqual(entry_row["commit_id"][0], c_e1)
        self.assertEqual(self.admin.read_m2o_id("hp.version", entry_row["latest_version_id"][0], "commit_id"), c_e1)

    @tier(2)
    @feature("F2")
    def test_res_users_read_group_and_search_login_blocked(self) -> None:
        target_login = unique_name("secret_login_e2e")
        target_uid = self.create_managed(
            self.admin, "res.users", {"name": "Distinct Display Name E2E", "login": target_login}
        )
        blocked_domains = (
            [["login", "=", target_login]], [["login", "ilike", target_login[:10]]], [["email", "ilike", ""]],
            [["partner_id", "!=", False]], [["login_date", "!=", False]], [["signature", "!=", False]],
        )
        for sess in (self.viewer, self.engineer):
            calls = [
                call
                for dom in blocked_domains
                for call in (
                    ("res.users", "search", [dom]),
                    ("res.users", "search_read", [dom], {"fields": ["id", "name"]}),
                    ("res.users", "read_group", [dom, ["id"], ["active"]]),
                )
            ] + [
                call
                for grp in _RES_USERS_SENSITIVE_FIELDS
                for call in (
                    ("res.users", "read_group", [[], ["id"], [grp]]),
                    ("res.users", "web_read_group", [], {"domain": [], "fields": ["id"], "groupby": [grp]}),
                    ("res.users", "read_group", [[], [grp], ["active"]]),
                    ("res.users", "search", [[]], {"order": grp}),
                )
            ]
            self.assert_calls_denied(sess, calls)
            self.assertEqual(sess.execute_kw("res.users", "name_search", [target_login]), [])
            self.assertIn(target_uid, sess.search("res.users", [["name", "=", "Distinct Display Name E2E"]]))
            self.assertTrue(sess.execute_kw("res.users", "read_group", [[], ["id"], ["active"]]))
