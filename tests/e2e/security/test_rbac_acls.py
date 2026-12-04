"""RBAC hierarchy, /jsonrpc auth boundaries, and 17-model ACL matrix tests (F2)."""

from __future__ import annotations

import base64
import hashlib
import unittest

from tests.e2e.harness.odoo_rpc import OdooRpcFault
from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    assert_rpc_fault,
    get_security_context,
    make_entry_and_version,
    make_scratch_dir,
    safe_permanent_delete,
    safe_unlink,
    unique_name,
)


class TestRbacAndAcls(unittest.TestCase):
    """Opaque-box RBAC and ACL checks over live /jsonrpc."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.ctx = get_security_context()

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_common_version_and_valid_role_logins(self) -> None:
        ver = self.ctx.client.version()
        self.assertIsInstance(ver, dict)
        self.assertIn("server_version", ver)
        self.assertTrue(str(ver["server_version"]).startswith("16."))

        # Verify each role authenticates with a positive integer UID and expected groups.
        g_viewer = self.ctx.group_ids["hackpdm.group_pdm_viewer"]
        g_user = self.ctx.group_ids["hackpdm.group_pdm_user"]
        g_admin = self.ctx.group_ids["hackpdm.group_pdm_admin"]
        g_sys = self.ctx.group_ids["base.group_system"]

        def _groups_of(uid: int) -> set[int]:
            row = self.ctx.admin.execute_kw("res.users", "read", [[uid], ["groups_id"]])[0]
            return set(row.get("groups_id") or [])

        viewer_sess = self.ctx.client.authenticate(
            self.ctx.vault.viewer.login, self.ctx.vault.viewer.password
        )
        self.assertGreater(viewer_sess.uid, 0)
        viewer_groups = _groups_of(viewer_sess.uid)
        self.assertIn(g_viewer, viewer_groups)
        self.assertNotIn(g_user, viewer_groups)
        self.assertNotIn(g_admin, viewer_groups)

        eng_sess = self.ctx.client.authenticate(
            self.ctx.vault.engineer.login, self.ctx.vault.engineer.password
        )
        self.assertGreater(eng_sess.uid, 0)
        eng_groups = _groups_of(eng_sess.uid)
        self.assertIn(g_user, eng_groups)
        self.assertIn(g_viewer, eng_groups)
        self.assertNotIn(g_admin, eng_groups)

        pdm_admin_sess = self.ctx.client.authenticate(
            self.ctx.vault.pdm_admin.login, self.ctx.vault.pdm_admin.password
        )
        self.assertGreater(pdm_admin_sess.uid, 0)
        pdm_admin_groups = _groups_of(pdm_admin_sess.uid)
        self.assertIn(g_admin, pdm_admin_groups)
        self.assertNotIn(g_sys, pdm_admin_groups)

        sys_admin_sess = self.ctx.client.authenticate(
            self.ctx.vault.sys_admin.login, self.ctx.vault.sys_admin.password
        )
        self.assertGreater(sys_admin_sess.uid, 0)
        sys_admin_groups = _groups_of(sys_admin_sess.uid)
        self.assertIn(g_sys, sys_admin_groups)
        self.assertIn(g_admin, sys_admin_groups)

        # Verify base.default_user template starts with group_pdm_user, not group_pdm_admin.
        default_tpl = self.ctx.admin.execute_kw(
            "ir.model.data",
            "search_read",
            [[("module", "=", "base"), ("name", "=", "default_user")]],
            {"fields": ["res_id"], "limit": 1},
        )
        self.assertTrue(default_tpl)
        default_groups = _groups_of(int(default_tpl[0]["res_id"]))
        self.assertIn(g_user, default_groups)
        self.assertNotIn(g_admin, default_groups)

    @tier(1)
    @feature("F2")
    def test_t1_viewer_read_only_vault_and_own_node_create(self) -> None:
        readable_models = (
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
        for model in readable_models:
            rows = self.ctx.viewer.execute_kw(model, "search_read", [[]], {"fields": ["id"], "limit": 5})
            self.assertIsInstance(rows, list, f"viewer search_read failed on {model}")

        node_id = int(
            self.ctx.viewer.execute_kw("hp.node", "create", [{"name": unique_name("viewer_node")}])
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.node", [node_id])
        self.assertGreater(node_id, 0)

    @tier(1)
    @feature("F2")
    def test_t1_viewer_denied_all_mutating_vault_and_upload_acls(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.admin, self.ctx.vault.sub_dir_id, prefix="vw_ro")
        eid, vid = make_entry_and_version(
            self.ctx.admin,
            scratch_dir,
            unique_name("vw_file", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        # Entry without versions so hp.version.create reaches ir.model.access ACL check directly
        eid_no_ver = int(
            self.ctx.admin.execute_kw(
                "hp.entry",
                "create",
                [{"name": unique_name("vw_nover", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}],
            )
        )
        node_id = int(self.ctx.admin.execute_kw("hp.node", "create", [{"name": unique_name("vw_n")}]))
        commit_id = int(self.ctx.engineer.execute_kw("hp.pdm.commit", "create", [{"name": unique_name("vw_c_ref")}]))
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid, eid_no_ver])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.node", [node_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])

        # Viewer cannot create core vault/commit/upload records.
        for model, vals in (
            ("hp.directory", {"name": unique_name("vw_dir"), "parent_id": self.ctx.vault.root_dir_id}),
            ("hp.entry", {"name": unique_name("vw_e", ".txt"), "dir_id": scratch_dir, "type_id": self.ctx.vault.sample_types["txt"]}),
            ("hp.version", {"entry_id": eid_no_ver, "file_contents": base64.b64encode(b"x").decode("ascii")}),
            ("hp.pdm.commit", {"name": unique_name("vw_c")}),
            ("hp.record.staged", {"committing_id": commit_id, "target_model": "hp.entry", "payload": {"name": "x"}}),
            ("hp.upload", {"size": 1, "checksum": "a" * 40}),
        ):
            assert_rpc_fault(
                self,
                lambda m=model, v=vals: self.ctx.viewer.execute_kw(m, "create", [v]),
                expected_names="AccessError",
            )

        # Viewer has zero ACL on hp.upload (not even read or upload_begin).
        sha1 = hashlib.sha1(b"viewer").hexdigest()
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.upload", "upload_begin", [6, sha1]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.upload", "search_read", [[]], {"fields": ["id"]}),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.upload", "read", [[1], ["id"]]),
            expected_names="AccessError",
        )

        # Viewer cannot write to hp.entry, hp.version, or hp.node.
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.entry", "write", [[eid], {"deleted": True}]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw(
                "hp.version", "write", [[vid], {"checkout_user": self.ctx.vault.viewer.uid}]
            ),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.node", "write", [[node_id], {"name": "hijack"}]),
            expected_names="AccessError",
        )

    @tier(1)
    @feature("F2")
    def test_t1_engineer_allowed_vault_workflow_acls(self) -> None:
        eng_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="eng_ok")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [eng_dir])

        fname = unique_name("eng_part", ".txt")
        eid, vid = make_entry_and_version(
            self.ctx.engineer,
            eng_dir,
            fname,
            self.ctx.vault.sample_types["txt"],
            content=b"engineer workflow content\n",
        )
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        self.assertGreater(eid, 0)
        self.assertGreater(vid, 0)

        # Write unlocked entry (soft delete then restore).
        self.assertTrue(self.ctx.engineer.execute_kw("hp.entry", "write", [[eid], {"deleted": True}]))
        self.assertTrue(self.ctx.engineer.execute_kw("hp.entry", "write", [[eid], {"deleted": False}]))

        # Node, commit, staged row, upload_begin.
        node_id = int(
            self.ctx.engineer.execute_kw("hp.node", "create", [{"name": unique_name("eng_node")}])
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.node", [node_id])
        self.assertGreater(node_id, 0)

        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit", "create", [{"name": unique_name("eng_commit"), "node_by": node_id}]
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.pdm.commit", "write", [[commit_id], {"name": unique_name("eng_c2")}])
        )

        staged_id = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [{"committing_id": commit_id, "target_model": "hp.entry", "payload": {"name": "x.txt"}}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [staged_id])
        self.assertTrue(
            self.ctx.engineer.execute_kw(
                "hp.record.staged", "write", [[staged_id], {"payload": {"name": "y.txt"}}]
            )
        )

        sha1 = hashlib.sha1(b"abc").hexdigest()
        up = self.ctx.engineer.execute_kw("hp.upload", "upload_begin", [3, sha1])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [up["id"]])
        self.assertGreater(int(up["id"]), 0)

    @tier(1)
    @feature("F2")
    def test_t1_engineer_denied_admin_config_and_unlink_acls(self) -> None:
        # Scratch records owned/created for safe negative unlink checks (never touch seeded rows).
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="eng_no_del")
        eid, vid = make_entry_and_version(
            self.ctx.engineer,
            scratch_dir,
            unique_name("eng_nodel", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        node_id = int(self.ctx.engineer.execute_kw("hp.node", "create", [{"name": unique_name("n_nodel")}]))
        commit_id = int(self.ctx.engineer.execute_kw("hp.pdm.commit", "create", [{"name": unique_name("c_nodel")}]))
        staged_id = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [{"committing_id": commit_id, "target_model": "hp.entry", "payload": {"name": "x"}}],
            )
        )
        up = self.ctx.engineer.execute_kw(
            "hp.upload", "upload_begin", [1, hashlib.sha1(b"a").hexdigest()]
        )
        up_id = int(up["id"])
        rev_id = int(
            self.ctx.admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        vp_id = int(
            self.ctx.admin.execute_kw(
                "hp.version.property",
                "create",
                [
                    {
                        "version_id": vid,
                        "prop_id": self.ctx.vault.sample_properties["PartNum"],
                        "text_value": "P-1",
                    }
                ],
            )
        )

        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [rev_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.node", [node_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [staged_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [up_id])

        admin_models: list[tuple[str, dict, int, dict]] = [
            ("hp.type", {"file_ext": unique_name("t")[:10], "description": "x"}, self.ctx.vault.sample_types["txt"], {"description": "x"}),
            ("hp.property", {"name": unique_name("p"), "prop_type": "text"}, self.ctx.vault.sample_properties["PartNum"], {"prop_type": "text"}),
            ("hp.category", {"name": unique_name("cat")}, self.ctx.vault.sample_categories["Docs"], {"cat_description": "x"}),
            (
                "hp.category.property",
                {"cat_id": self.ctx.vault.sample_categories["Docs"], "prop_id": self.ctx.vault.sample_properties["PartNum"]},
                self.ctx.admin.execute_kw("hp.category.property", "search", [[]], {"limit": 1})[0],
                {"cat_id": self.ctx.vault.sample_categories["Docs"]},
            ),
            ("hp.release", {"release_version_id": vid}, self.ctx.vault.sample_release_id, {"release_version_id": vid}),
            (
                "hp.release.version.rel",
                {"release_id": self.ctx.vault.sample_release_id, "release_version": vid},
                self.ctx.admin.execute_kw(
                    "hp.release.version.rel",
                    "create",
                    [{"release_id": self.ctx.vault.sample_release_id, "release_version": self.ctx.vault.sample_versions["released"]}],
                ),
                {"release_version": vid},
            ),
            ("hp.release.review", {"review_release_version_id": vid}, rev_id, {"release_note": "x"}),
            ("hp.version.property", {"version_id": vid, "prop_id": self.ctx.vault.sample_properties["PartNum"], "text_value": "x"}, vp_id, {"text_value": "y"}),
            ("hp.settings", {"name": unique_name("s"), "type": "bool", "bool_value": False}, self.ctx.admin.execute_kw("hp.settings", "search", [[]], {"limit": 1})[0], {"description": "x"}),
            ("hp.entry.name.filter", {"name_proto": "*.tmp", "name_regex": r"\.tmp$"}, self.ctx.vault.sample_filters["~$*"], {"description": "x"}),
        ]
        rel_row_id = admin_models[5][2]
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.version.rel", [rel_row_id])

        for model, create_vals, existing_id, write_vals in admin_models:
            assert_rpc_fault(
                self,
                lambda m=model, v=create_vals: self.ctx.engineer.execute_kw(m, "create", [v]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda m=model, i=existing_id, v=write_vals: self.ctx.engineer.execute_kw(m, "write", [[i], v]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda m=model, i=existing_id: self.ctx.engineer.execute_kw(m, "unlink", [[i]]),
                expected_names="AccessError",
            )

        # write/unlink denied for engineer on hp.directory & hp.node
        for model, rec_id, wvals in (
            ("hp.directory", scratch_dir, {"name": unique_name("rename_dir")}),
            ("hp.node", node_id, {"name": unique_name("rename_node")}),
        ):
            assert_rpc_fault(
                self,
                lambda m=model, i=rec_id, v=wvals: self.ctx.engineer.execute_kw(m, "write", [[i], v]),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda m=model, i=rec_id: self.ctx.engineer.execute_kw(m, "unlink", [[i]]),
                expected_names="AccessError",
            )

        # unlink denied for engineer on vault/commit/upload models
        for model, rec_id in (
            ("hp.entry", eid),
            ("hp.version", vid),
            ("hp.pdm.commit", commit_id),
            ("hp.record.staged", staged_id),
            ("hp.upload", up_id),
        ):
            assert_rpc_fault(
                self,
                lambda m=model, i=rec_id: self.ctx.engineer.execute_kw(m, "unlink", [[i]]),
                expected_names="AccessError",
            )

    @tier(1)
    @feature("F2")
    def test_t1_pdm_admin_and_sys_admin_full_crud_on_config_and_vault(self) -> None:
        # Prove pdm_admin (without base.group_system) has full CRUD on config & release models.
        scratch_dir = make_scratch_dir(self.ctx.pdm_admin, self.ctx.vault.sub_dir_id, prefix="adm_crud")
        eid, vid = make_entry_and_version(
            self.ctx.pdm_admin,
            scratch_dir,
            unique_name("adm_part", ".txt"),
            self.ctx.vault.sample_types["txt"],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

        cat_id = int(self.ctx.pdm_admin.execute_kw("hp.category", "create", [{"name": unique_name("adm_cat")}]))
        prop_id = int(
            self.ctx.pdm_admin.execute_kw("hp.property", "create", [{"name": unique_name("adm_prop"), "prop_type": "text"}])
        )
        cp_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.category.property", "create", [{"cat_id": cat_id, "prop_id": prop_id}]
            )
        )
        type_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.type",
                "create",
                [{"file_ext": unique_name("ext")[:12], "description": "Admin temp type", "cat_id": cat_id}],
            )
        )
        flt_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.entry.name.filter",
                "create",
                [{"name_proto": "*.adm", "name_regex": r"\.adm$", "description": "Temp filter"}],
            )
        )
        rev_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        rel_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release",
                "create",
                [{"release_version_id": vid, "release_review_id": rev_id, "release_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        rel_ver_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.release.version.rel",
                "create",
                [{"release_id": rel_id, "release_version": vid}],
            )
        )
        set_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.settings",
                "create",
                [{"name": unique_name("adm_setting"), "type": "char", "char_value": "v1"}],
            )
        )

        self.addCleanup(safe_unlink, self.ctx.admin, "hp.settings", [set_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.version.rel", [rel_ver_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release", [rel_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [rev_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.entry.name.filter", [flt_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.type", [type_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.category.property", [cp_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.property", [prop_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.category", [cat_id])

        # Write & Read & Unlink as pdm_admin
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.type", "write", [[type_id], {"description": "Updated"}]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.property", "write", [[prop_id], {"prop_type": "number"}]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.category", "write", [[cat_id], {"cat_description": "Updated"}]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.entry.name.filter", "write", [[flt_id], {"description": "Updated"}]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.release.review", "write", [[rev_id], {"release_note": "Note"}]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.release", "write", [[rel_id], {"release_version_id": vid}]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.settings", "write", [[set_id], {"char_value": "v2"}]))

        # sys_admin also writes & reads & unlinks the test hp.settings row
        self.assertTrue(self.ctx.sys_admin.execute_kw("hp.settings", "write", [[set_id], {"char_value": "v3"}]))
        read_back = self.ctx.sys_admin.execute_kw("hp.settings", "read", [[set_id], ["char_value"]])
        self.assertEqual(read_back[0]["char_value"], "v3")

        # Unlink in dependency order as pdm_admin
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.release.version.rel", "unlink", [[rel_ver_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.release", "unlink", [[rel_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.release.review", "unlink", [[rev_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.entry.name.filter", "unlink", [[flt_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.type", "unlink", [[type_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.category.property", "unlink", [[cp_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.property", "unlink", [[prop_id]]))
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.category", "unlink", [[cat_id]]))
        self.assertTrue(self.ctx.sys_admin.execute_kw("hp.settings", "unlink", [[set_id]]))

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_unauthenticated_wrong_db_and_bad_credentials_rejected(self) -> None:
        wrong_db = f"nonexistent_db_{unique_name('x')}"
        # Bad login credentials return False
        self.assertIs(
            self.ctx.client.login(self.ctx.vault.engineer.login, "WrongPassword!999"),
            False,
        )
        self.assertIs(
            self.ctx.client.login("no_such_e2e_user", "WrongPassword!999"),
            False,
        )

        # Wrong DB either returns False or raises OdooRpcFault (OperationalError/DB missing)
        try:
            res = self.ctx.client.login(self.ctx.vault.engineer.login, self.ctx.vault.engineer.password, db_override=wrong_db)
            self.assertFalse(res)
        except OdooRpcFault:
            pass

        # Unauthenticated / forged UID execute_kw probes must fail with OdooRpcFault
        for uid, pw, db_ov in (
            (0, "", None),
            (False, "", None),
            (99999999, "anything", None),
            (self.ctx.vault.engineer.uid, "WrongPassword!999", None),
            (self.ctx.vault.admin.uid if hasattr(self.ctx.vault, "admin") else self.ctx.admin.uid, "WrongAdminPw!", None),
            (self.ctx.vault.engineer.uid, self.ctx.vault.engineer.password, wrong_db),
        ):
            assert_rpc_fault(
                self,
                lambda u=uid, p=pw, d=db_ov: self.ctx.client.execute_kw(
                    u, p, "hp.entry", "search", [[]], {"limit": 1}, db_override=d
                ),
            )

        # Admin DB management RPCs require valid superadmin password
        assert_rpc_fault(
            self,
            lambda: self.ctx.client.raw_jsonrpc(
                "db",
                "create_database",
                ["wrong_master_secret", unique_name("evil_db"), False, "en_US", "admin"],
            ),
            expected_names="AccessDenied",
        )

    @tier(2)
    @feature("F2")
    def test_t2_private_methods_and_non_models_blocked_over_jsonrpc(self) -> None:
        # Private '_' methods must never be callable via /jsonrpc even by sys_admin.
        private_calls = (
            (self.ctx.engineer, "hp.upload", "_gc_uploads", []),
            (self.ctx.sys_admin, "hp.upload", "_gc_uploads", []),
            (self.ctx.sys_admin, "hp.upload", "_committable", [1]),
            (self.ctx.sys_admin, "hp.pdm.commit", "_rollback_records_staged", [[]]),
            (self.ctx.sys_admin, "hp.pdm.commit", "_create_all_records_atomically", []),
            (self.ctx.sys_admin, "hp.entry", "_check_field_path", ["name"]),
            (self.ctx.sys_admin, "hp.directory", "_recurse_directories_finding", [1, ["root"], 0, []]),
        )
        for sess, model, method, args in private_calls:
            assert_rpc_fault(
                self,
                lambda s=sess, m=model, fn=method, a=args: s.execute_kw(m, fn, a),
                expected_names=("AccessError", "Exception"),
            )

        # hp.test (test-only module) and hp.version.relationship (M2M join table) must not exist.
        for non_model in ("hp.test", "hp.version.relationship"):
            assert_rpc_fault(
                self,
                lambda nm=non_model: self.ctx.sys_admin.execute_kw(nm, "search", [[]]),
                expected_names=("KeyError", "UserError"),
                msg_substr="doesn't exist",
            )

    @tier(2)
    @feature("F2")
    def test_t2_node_create_blocks_node_latest_ids_for_non_admins(self) -> None:
        vid = self.ctx.vault.sample_versions["clean"]
        for role_sess in (self.ctx.viewer, self.ctx.engineer):
            assert_rpc_fault(
                self,
                lambda s=role_sess: s.execute_kw(
                    "hp.node",
                    "create",
                    [{"name": unique_name("bad_node"), "node_latest_ids": [(6, 0, [vid])]}],
                ),
                expected_names="AccessError",
            )

        adm_node_id = int(
            self.ctx.pdm_admin.execute_kw(
                "hp.node",
                "create",
                [{"name": unique_name("adm_node"), "node_latest_ids": [(6, 0, [vid])]}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.node", [adm_node_id])
        self.assertGreater(adm_node_id, 0)

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F2")
    def test_t3_pairwise_acl_boundary_with_server_rpc_entry_points(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.admin, self.ctx.vault.sub_dir_id, prefix="t3_acl_rpc")
        eid, vid = make_entry_and_version(
            self.ctx.admin,
            scratch_dir,
            unique_name("t3_part", ".txt"),
            self.ctx.vault.sample_types["txt"],
            content=b"t3 pairwise acl rpc check\n",
        )
        rev_id = int(
            self.ctx.admin.execute_kw(
                "hp.release.review",
                "create",
                [{"review_release_version_id": vid, "review_user_id": self.ctx.vault.engineer.uid}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])
        self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.release.review", [rev_id])

        # Viewer: allowed on read RPCs, denied on mutating & admin RPCs.
        entries_map = self.ctx.viewer.execute_kw("hp.directory", "get_entries", [[scratch_dir, False]])
        self.assertEqual(len(entries_map), 1)
        graph = self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [eid, "children"])
        self.assertEqual(graph["roots"], [eid])
        chunk = self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, 0, 1024])
        self.assertEqual(base64.b64decode(chunk["data"]), b"t3 pairwise acl rpc check\n")

        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.version", "checkout_entry", [vid, self.ctx.vault.sample_node_id]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.release.review", "reviewer_decision", [rev_id, True, "no"]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.version", "cleanup_filestore", []),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.viewer.execute_kw("hp.entry", "permanent_delete", [[eid]]),
            expected_names="AccessError",
        )

        # Engineer: allowed checkout_entry, denied admin RPCs.
        self.assertTrue(
            self.ctx.engineer.execute_kw("hp.version", "checkout_entry", [vid, self.ctx.vault.sample_node_id])
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.version", "cleanup_filestore", []),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.entry", "permanent_delete", [[eid]]),
            expected_names="AccessError",
        )
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.release.review", "reviewer_decision", [rev_id, True, "no"]),
            expected_names="AccessError",
        )

        # PDM Admin: allowed all admin RPCs.
        decision = self.ctx.pdm_admin.execute_kw(
            "hp.release.review", "reviewer_decision", [rev_id, True, "approved"]
        )
        self.assertTrue(decision["reviewed"])
        self.assertTrue(decision["accepted"])
        self.assertGreater(int(decision["release_id"]), 0)
        stats = self.ctx.pdm_admin.execute_kw("hp.version", "cleanup_filestore", [])
        self.assertIn("orphan_attachments_removed", stats)
        self.assertTrue(self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[eid]]))
