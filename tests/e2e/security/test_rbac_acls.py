"""RBAC hierarchy, /jsonrpc auth boundaries, and 17-model ACL matrix tests (F2)."""

from __future__ import annotations

import base64
import hashlib

from tests.e2e.harness.odoo_rpc import OdooRpcFault, b64_encode
from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    SecurityTestCase,
    unique_name,
)


_VIEWER_READABLE_MODELS = (
    "hp.directory",
    "hp.entry",
    "hp.version",
    "hp.version.property",
    "hp.type",
    "hp.property",
    "hp.category",
    "hp.category.property",
    "hp.release",
    "hp.release.version.rel",
    "hp.release.review",
    "hp.entry.name.filter",
    "hp.settings",
)


class TestRbacAndAcls(SecurityTestCase):
    """Opaque-box RBAC and ACL checks over live /jsonrpc."""

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_common_version_and_valid_role_logins(self) -> None:
        ver = self.ctx.client.version()
        self.assertIsInstance(ver, dict)
        self.assertIn("server_version", ver)
        self.assertTrue(str(ver["server_version"]).startswith("16."))

        g_viewer = self.ctx.group_ids["hackpdm.group_pdm_viewer"]
        g_user = self.ctx.group_ids["hackpdm.group_pdm_user"]
        g_admin = self.ctx.group_ids["hackpdm.group_pdm_admin"]
        g_sys = self.ctx.group_ids["base.group_system"]

        def _groups_of(uid: int) -> set[int]:
            return set(self.ctx.admin.read_one("res.users", uid, ["groups_id"]).get("groups_id") or [])

        role_matrix = (
            (self.ctx.vault.viewer, (g_viewer,), (g_user, g_admin)),
            (self.ctx.vault.engineer, (g_user, g_viewer), (g_admin,)),
            (self.ctx.vault.pdm_admin, (g_admin,), (g_sys,)),
            (self.ctx.vault.sys_admin, (g_sys, g_admin), ()),
        )
        for user, required_groups, forbidden_groups in role_matrix:
            sess = self.ctx.client.authenticate(user.login, user.password)
            self.assertGreater(sess.uid, 0)
            groups = _groups_of(sess.uid)
            for gid in required_groups:
                self.assertIn(gid, groups)
            for gid in forbidden_groups:
                self.assertNotIn(gid, groups)

        # Verify base.default_user template starts with group_pdm_user, not group_pdm_admin.
        default_uid = self.ctx.admin.lookup_xml_id("base", "default_user", required=False)
        self.assertIsNotNone(default_uid)
        default_groups = _groups_of(int(default_uid))
        self.assertIn(g_user, default_groups)
        self.assertNotIn(g_admin, default_groups)

    @tier(1)
    @feature("F2")
    def test_t1_viewer_read_only_vault_and_own_node_create(self) -> None:
        for model in _VIEWER_READABLE_MODELS:
            rows = self.ctx.viewer.search_read(model, [], fields=["id"], limit=5)
            self.assertIsInstance(rows, list, f"viewer search_read failed on {model}")

        node_id = self.create_managed(self.ctx.viewer, "hp.node", {"name": unique_name("viewer_node")})
        self.assertGreater(node_id, 0)

    @tier(1)
    @feature("F2")
    def test_t1_viewer_denied_all_mutating_vault_and_upload_acls(self) -> None:
        scratch_dir = self.scratch_dir(self.ctx.admin, prefix="vw_ro")
        eid, vid = self.make_entry(self.ctx.admin, scratch_dir, prefix="vw_file")
        # Entry without versions so hp.version.create reaches ir.model.access ACL check directly
        eid_no_ver = self.make_entry(self.ctx.admin, scratch_dir, prefix="vw_nover", with_version=False)
        node_id = self.create_managed(self.ctx.admin, "hp.node", {"name": unique_name("vw_n")})
        commit_id = self.create_commit(self.ctx.engineer, prefix="vw_c_ref", with_node=False)
        sha1 = hashlib.sha1(b"viewer").hexdigest()

        v = self.viewer
        vault = self.vault
        vw_entry = {"name": unique_name("vw_e", ".txt"), "dir_id": scratch_dir, "type_id": vault.sample_types["txt"]}
        staged_row = {"committing_id": commit_id, "target_model": "hp.entry", "payload": {"name": "x"}}
        self.assert_all_rpc_denied(
            (
                # Cannot create core vault/commit/upload records
                (v, "hp.directory", "create", [{"name": unique_name("vw_dir"), "parent_id": vault.root_dir_id}]),
                (v, "hp.entry", "create", [vw_entry]),
                (v, "hp.version", "create", [{"entry_id": eid_no_ver, "file_contents": b64_encode(b"x")}]),
                (v, "hp.pdm.commit", "create", [{"name": unique_name("vw_c")}]),
                (v, "hp.record.staged", "create", [staged_row]),
                (v, "hp.upload", "create", [{"size": 1, "checksum": "a" * 40}]),
                # Zero ACL on hp.upload (not even read or upload_begin)
                (v, "hp.upload", "upload_begin", [6, sha1]),
                (v, "hp.upload", "search_read", [[]], {"fields": ["id"]}),
                (v, "hp.upload", "read", [[1], ["id"]]),
                # Cannot write to hp.entry, hp.version, or hp.node
                (v, "hp.entry", "write", [[eid], {"deleted": True}]),
                (v, "hp.version", "write", [[vid], {"checkout_user": vault.viewer.uid}]),
                (v, "hp.node", "write", [[node_id], {"name": "hijack"}]),
            ),
            expected="AccessError",
        )

    @tier(1)
    @feature("F2")
    def test_t1_engineer_allowed_vault_workflow_acls(self) -> None:
        eng = self.ctx.engineer
        eng_dir = self.scratch_dir(eng, prefix="eng_ok")
        eid, vid = self.make_entry(eng, eng_dir, prefix="eng_part", content=b"engineer workflow content\n")
        self.assertGreater(eid, 0)
        self.assertGreater(vid, 0)

        self.assertTrue(eng.write("hp.entry", eid, {"deleted": True}))
        self.assertTrue(eng.write("hp.entry", eid, {"deleted": False}))

        node_id = self.create_managed(eng, "hp.node", {"name": unique_name("eng_node")})
        self.assertGreater(node_id, 0)

        commit_id = self.create_managed(eng, "hp.pdm.commit", {"name": unique_name("eng_commit"), "node_by": node_id})
        self.assertTrue(eng.write("hp.pdm.commit", commit_id, {"name": unique_name("eng_c2")}))

        staged_id = self.stage_row(
            eng, commit_id, "hp.entry", {"name": "x.txt"}, with_commit_id=False, cleanup=True
        )
        self.assertTrue(eng.write("hp.record.staged", staged_id, {"payload": {"name": "y.txt"}}))

        up_id = self.begin_upload_managed(eng, 3, hashlib.sha1(b"abc").hexdigest())
        self.assertGreater(up_id, 0)

    @tier(1)
    @feature("F2")
    def test_t1_engineer_denied_admin_config_and_unlink_acls(self) -> None:
        eng = self.ctx.engineer
        vault = self.ctx.vault
        scratch_dir = self.scratch_dir(eng, prefix="eng_no_del")
        eid, vid = self.make_entry(eng, scratch_dir, prefix="eng_nodel")
        node_id = self.create_managed(eng, "hp.node", {"name": unique_name("n_nodel")})
        commit_id = self.create_commit(eng, prefix="c_nodel", with_node=False)
        staged_id = self.stage_row(eng, commit_id, "hp.entry", {"name": "x"}, with_commit_id=False, cleanup=True)
        up_id = self.begin_upload_managed(eng, 1, hashlib.sha1(b"a").hexdigest())
        rev_id = self.create_review(self.ctx.admin, vid)
        vp_id = int(
            self.ctx.admin.create(
                "hp.version.property",
                {"version_id": vid, "prop_id": vault.sample_properties["PartNum"], "text_value": "P-1"},
            )
        )
        rel_row_id = self.create_managed(
            self.ctx.admin,
            "hp.release.version.rel",
            {"release_id": vault.sample_release_id, "release_version": vault.sample_versions["released"]},
        )

        cp_id = self.ctx.admin.search("hp.category.property", limit=1)[0]
        setting_id = self.ctx.admin.search("hp.settings", limit=1)[0]
        part_num_id = vault.sample_properties["PartNum"]
        docs_cat_id = vault.sample_categories["Docs"]
        rel_id = vault.sample_release_id
        txt_id = vault.sample_types["txt"]
        flt_id = vault.sample_filters["~$*"]
        x_desc = {"description": "x"}
        admin_models = (
            ("hp.type", {"file_ext": unique_name("t")[:10], "description": "x"}, txt_id, x_desc),
            ("hp.property", {"name": unique_name("p"), "prop_type": "text"}, part_num_id, {"prop_type": "text"}),
            ("hp.category", {"name": unique_name("cat")}, docs_cat_id, {"cat_description": "x"}),
            ("hp.category.property", {"cat_id": docs_cat_id, "prop_id": part_num_id}, cp_id, {"cat_id": docs_cat_id}),
            ("hp.release", {"release_version_id": vid}, rel_id, {"release_version_id": vid}),
            (
                "hp.release.version.rel",
                {"release_id": rel_id, "release_version": vid},
                rel_row_id,
                {"release_version": vid},
            ),
            ("hp.release.review", {"review_release_version_id": vid}, rev_id, {"release_note": "x"}),
            (
                "hp.version.property",
                {"version_id": vid, "prop_id": part_num_id, "text_value": "x"},
                vp_id,
                {"text_value": "y"},
            ),
            ("hp.settings", {"name": unique_name("s"), "type": "bool", "bool_value": False}, setting_id, x_desc),
            ("hp.entry.name.filter", {"name_proto": "*.tmp", "name_regex": r"\.tmp$"}, flt_id, x_desc),
        )
        probes = []
        for model, create_vals, existing_id, write_vals in admin_models:
            probes.extend(
                (
                    (eng, model, "create", [create_vals]),
                    (eng, model, "write", [[existing_id], write_vals]),
                    (eng, model, "unlink", [[existing_id]]),
                )
            )
        # write/unlink denied for engineer on hp.directory & hp.node
        for model, rec_id, wvals in (
            ("hp.directory", scratch_dir, {"name": unique_name("rename_dir")}),
            ("hp.node", node_id, {"name": unique_name("rename_node")}),
        ):
            probes.extend(((eng, model, "write", [[rec_id], wvals]), (eng, model, "unlink", [[rec_id]])))
        # unlink denied for engineer on vault/commit/upload models
        for model, rec_id in (
            ("hp.entry", eid),
            ("hp.version", vid),
            ("hp.pdm.commit", commit_id),
            ("hp.record.staged", staged_id),
            ("hp.upload", up_id),
        ):
            probes.append((eng, model, "unlink", [[rec_id]]))

        self.assert_all_rpc_denied(probes, expected="AccessError")

    @tier(1)
    @feature("F2")
    def test_t1_pdm_admin_and_sys_admin_full_crud_on_config_and_vault(self) -> None:
        adm = self.ctx.pdm_admin
        scratch_dir = self.scratch_dir(adm, prefix="adm_crud")
        _, vid = self.make_entry(adm, scratch_dir, prefix="adm_part")

        cat_id = self.create_managed(adm, "hp.category", {"name": unique_name("adm_cat")})
        prop_id = self.create_managed(adm, "hp.property", {"name": unique_name("adm_prop"), "prop_type": "text"})
        cp_id = self.create_managed(adm, "hp.category.property", {"cat_id": cat_id, "prop_id": prop_id})
        type_id = self.create_managed(
            adm, "hp.type", {"file_ext": unique_name("ext")[:12], "description": "Admin temp type", "cat_id": cat_id}
        )
        flt_id = self.create_managed(
            adm, "hp.entry.name.filter", {"name_proto": "*.adm", "name_regex": r"\.adm$", "description": "Temp filter"}
        )
        rev_id = self.create_review(adm, vid)
        rel_id = self.create_managed(
            adm,
            "hp.release",
            {"release_version_id": vid, "release_review_id": rev_id, "release_user_id": self.ctx.vault.engineer.uid},
        )
        rel_ver_id = self.create_managed(
            adm, "hp.release.version.rel", {"release_id": rel_id, "release_version": vid}
        )
        set_id = self.create_managed(
            adm, "hp.settings", {"name": unique_name("adm_setting"), "type": "char", "char_value": "v1"}
        )

        # Write & Read as pdm_admin and sys_admin
        for model, rec_id, vals in (
            ("hp.type", type_id, {"description": "Updated"}),
            ("hp.property", prop_id, {"prop_type": "number"}),
            ("hp.category", cat_id, {"cat_description": "Updated"}),
            ("hp.entry.name.filter", flt_id, {"description": "Updated"}),
            ("hp.release.review", rev_id, {"release_note": "Note"}),
            ("hp.release", rel_id, {"release_version_id": vid}),
            ("hp.settings", set_id, {"char_value": "v2"}),
        ):
            self.assertTrue(adm.write(model, rec_id, vals))

        self.assertTrue(self.ctx.sys_admin.write("hp.settings", set_id, {"char_value": "v3"}))
        self.assertEqual(self.ctx.sys_admin.read_one("hp.settings", set_id, ["char_value"])["char_value"], "v3")

        # Unlink in dependency order
        for sess, model, rec_id in (
            (adm, "hp.release.version.rel", rel_ver_id),
            (adm, "hp.release", rel_id),
            (adm, "hp.release.review", rev_id),
            (adm, "hp.entry.name.filter", flt_id),
            (adm, "hp.type", type_id),
            (adm, "hp.category.property", cp_id),
            (adm, "hp.property", prop_id),
            (adm, "hp.category", cat_id),
            (self.ctx.sys_admin, "hp.settings", set_id),
        ):
            self.assertTrue(sess.unlink(model, rec_id))

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_unauthenticated_wrong_db_and_bad_credentials_rejected(self) -> None:
        wrong_db = f"nonexistent_db_{unique_name('x')}"
        eng = self.ctx.vault.engineer
        self.assertIs(self.ctx.client.login(eng.login, "WrongPassword!999"), False)
        self.assertIs(self.ctx.client.login("no_such_e2e_user", "WrongPassword!999"), False)

        try:
            self.assertFalse(self.ctx.client.login(eng.login, eng.password, db_override=wrong_db))
        except OdooRpcFault:
            pass

        admin_uid = self.ctx.vault.admin.uid if hasattr(self.ctx.vault, "admin") else self.ctx.admin.uid
        for uid, pw, db_ov in (
            (0, "", None),
            (False, "", None),
            (99999999, "anything", None),
            (eng.uid, "WrongPassword!999", None),
            (admin_uid, "WrongAdminPw!", None),
            (eng.uid, eng.password, wrong_db),
        ):
            self.assert_fault(
                lambda u=uid, p=pw, d=db_ov: self.ctx.client.execute_kw(
                    u, p, "hp.entry", "search", [[]], {"limit": 1}, db_override=d
                )
            )

        self.assert_fault(
            lambda: self.ctx.client.raw_jsonrpc(
                "db", "create_database", ["wrong_master_secret", unique_name("evil_db"), False, "en_US", "admin"]
            ),
            expected="AccessDenied",
        )

    @tier(2)
    @feature("F2")
    def test_t2_private_methods_and_non_models_blocked_over_jsonrpc(self) -> None:
        sa = self.ctx.sys_admin
        self.assert_all_rpc_denied(
            (
                (self.ctx.engineer, "hp.upload", "_gc_uploads", []),
                (sa, "hp.upload", "_gc_uploads", []),
                (sa, "hp.upload", "_committable", [1]),
                (sa, "hp.pdm.commit", "_rollback_records_staged", [[]]),
                (sa, "hp.pdm.commit", "_create_all_records_atomically", []),
                (sa, "hp.entry", "_check_field_path", ["name"]),
                (sa, "hp.directory", "_recurse_directories_finding", [1, ["root"], 0, []]),
            ),
            expected=("AccessError", "Exception"),
        )
        self.assert_all_rpc_denied(
            ((sa, nm, "search", [[]]) for nm in ("hp.test", "hp.version.relationship")),
            expected=("KeyError", "UserError"),
            msg_substr="doesn't exist",
        )

    @tier(2)
    @feature("F2")
    def test_t2_node_create_blocks_node_latest_ids_for_non_admins(self) -> None:
        vid = self.ctx.vault.sample_versions["clean"]
        self.assert_all_rpc_denied(
            (
                (sess, "hp.node", "create", [{"name": unique_name("bad_node"), "node_latest_ids": [(6, 0, [vid])]}])
                for sess in (self.ctx.viewer, self.ctx.engineer)
            ),
            expected="AccessError",
        )
        adm_node_id = self.create_managed(
            self.ctx.pdm_admin, "hp.node", {"name": unique_name("adm_node"), "node_latest_ids": [(6, 0, [vid])]}
        )
        self.assertGreater(adm_node_id, 0)

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_acl_boundary_with_server_rpc_entry_points(self) -> None:
        scratch_dir = self.scratch_dir(self.ctx.admin, prefix="t3_acl_rpc")
        eid, vid = self.make_entry(
            self.ctx.admin, scratch_dir, prefix="t3_part", content=b"t3 pairwise acl rpc check\n"
        )
        rev_id = self.create_review(self.ctx.admin, vid)
        node_id = self.ctx.vault.sample_node_id

        # Viewer: allowed on read RPCs, denied on mutating & admin RPCs.
        self.assertEqual(len(self.ctx.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]])), 1)
        self.assertEqual(self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [eid, "children"])["roots"], [eid])
        chunk = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, 0, 1024])
        self.assertEqual(base64.b64decode(chunk["data"]), b"t3 pairwise acl rpc check\n")

        # Viewer denied checkout + admin RPCs; Engineer allowed checkout, denied admin RPCs.
        self.assert_rpc_denied(self.ctx.viewer, "hp.version", "checkout_entry", [vid, node_id], expected="AccessError")
        self.assertTrue(self.checkout(self.ctx.engineer, vid))
        self.assert_all_rpc_denied(
            (
                (sess, model, method, args)
                for sess in (self.ctx.viewer, self.ctx.engineer)
                for model, method, args in (
                    ("hp.release.review", "reviewer_decision", [rev_id, True, "no"]),
                    ("hp.version", "cleanup_filestore", []),
                    ("hp.entry", "permanent_delete", [[eid]]),
                )
            ),
            expected="AccessError",
        )

        # PDM Admin: allowed all admin RPCs.
        decision = self.ctx.pdm_admin.execute_kw("hp.release.review", "reviewer_decision", [rev_id, True, "approved"])
        self.assertTrue(decision["reviewed"])
        self.assertTrue(decision["accepted"])
        self.assertGreater(int(decision["release_id"]), 0)
        stats = self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", [])
        self.assertIn("orphan_attachments_removed", stats)
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[eid]]))
