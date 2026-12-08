"""Adversarial RPC attack tests as regular users and viewers (with legitimate control calls)."""
from unittest.mock import patch

from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tests import tagged
from odoo.tools import mute_logger

from .common import TINY_PNG_B64, HackpdmCase, b64

REFUSED = (AccessError, UserError, ValidationError)


@tagged("post_install", "-at_install")
class TestAttacks(HackpdmCase):

    commit_name = "attack"

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.alice = cls._create_user("Alice Attack", "hp_atk_alice")
        cls.bob = cls._create_user("Bob Attack", "hp_atk_bob")
        cls.node = cls.env["hp.node"].create({"name": "hp-atk-node"})
        cls.other_node = cls.env["hp.node"].create({"name": "hp-atk-other-node"})
        for ext, desc in (("txt", "Text"), ("sldprt", "Part"), ("sldasm", "Assembly")):
            cls.env["hp.type"].create({"file_ext": ext, "description": desc})
        cls.prop = cls.env["hp.property"].create({"name": "AtkMaterial", "prop_type": "text"})
        cls.folder = cls._make_dir("hp_atk_tests")
        cls.part, cls.part_v1 = cls._make_file("part.sldprt", b"part v1", node=cls.node)
        cls.asm, cls.asm_v1 = cls._make_file("asm.sldasm", b"asm v1")
        cls.asm_v1.write({"child_ids": [(4, cls.part_v1.id)]})
        cls.env["hp.version.property"].create(
            {"version_id": cls.part_v1.id, "prop_id": cls.prop.id, "text_value": "steel"}
        )

    def _run(self, user, commit):
        return self._run_commit(user, commit, mute=True)

    def _assert_refused(self, attempt):
        try:
            with self.env.cr.savepoint():
                attempt()
        except REFUSED:
            return
        self.fail("the attempt was not refused")

    def _new_version_payload(self, entry, data=b"changed", **extra):
        return {
            "__internal__existing": True, "name": entry.name, "entry_id": entry.id,
            "node_id": self.node.id, "file_contents": b64(data), **extra,
        }

    # ------------------------------------------------------------ commits

    def test_commit_new_version_of_a_file_nobody_checked_out(self):
        _, result = self._commit_staged(self.bob, ("hp.version", self._new_version_payload(self.part)), mute=True)
        self.assertTrue(result["errored"], "a version was committed to a file Bob never checked out")
        self.assertIn("not checked out", result["message_exception"])
        self.assertEqual(self.part.version_ids, self.part_v1)

    def test_commit_refuses_a_version_without_contents(self):
        commit = self._commit(self.bob)
        self._stage_new_file(self.bob, commit, "empty-handed.txt", ver_extra={"file_contents": None})
        result = self._run(self.bob, commit)
        self.assertTrue(result["errored"])
        self.assertIn("contents are missing", result["message_exception"])
        self.assertFalse(self.env["hp.entry"].search([("name", "=", "empty-handed.txt")]))

        commit = self._commit(self.bob)
        self._stage_new_file(self.bob, commit, "empty.txt", data="")
        self.assertTrue(self._run(self.bob, commit)["committed"])

    def test_create_version_directly_on_a_file_nobody_checked_out(self):
        with self.assertRaises(UserError):
            self._make_version(self.part, b"x", user=self.bob)

    def test_first_version_of_a_new_file_needs_no_checkout(self):
        entry, _ = self._make_file("new.txt", b"new", user=self.bob)
        with self.assertRaises(UserError):
            self._make_version(entry, b"2", user=self.alice)

    def test_new_version_cannot_carry_someone_elses_checkout(self):
        self._checkout(self.bob, self.part_v1)
        payload = self._new_version_payload(self.part, checkout_user=self.alice.id, checkout_node=self.other_node.id)
        _, result = self._commit_staged(self.bob, ("hp.version", payload), mute=True)
        if not result["errored"]:
            self.assertFalse(self.part.checkout_user, "the commit left the file checked out to Alice")
        new = self._make_entry("locked.txt", user=self.bob)
        with self.assertRaises(AccessError):
            self._make_version(new, b"x", user=self.bob, checkout_user=self.alice.id)

    def test_cannot_stage_rows_into_someone_elses_commit(self):
        alices = self._commit(self.alice)
        bobs = self._commit(self.bob)
        with self.assertRaises(AccessError):
            self._stage(
                self.bob, bobs, "hp.entry", {"name": "planted.txt", "dir_id": self.folder.id}, committing=alices
            )
        row = self._stage(self.alice, alices, "hp.entry", {"name": "honest.txt", "dir_id": self.folder.id})
        self._next_rpc()
        self._assert_raises_all(
            AccessError,
            ({"payload": {"name": "swapped.txt", "dir_id": self.folder.id}}, {"committing_id": bobs.id}),
            row.with_user(self.bob).write,
        )

    def test_cannot_change_someone_elses_commit(self):
        alices = self._commit(self.alice)
        self._next_rpc()
        with self.assertRaises(AccessError):
            alices.with_user(self.bob).write({"committed": True, "errored": True, "message_exception": "nope"})

    def test_committed_commit_cannot_be_cleared(self):
        commit, res = self._commit_staged(
            self.alice, ("hp.entry", {"name": "done.txt", "dir_id": self.folder.id}), mute=True
        )
        self.assertTrue(res["committed"])
        with self.assertRaises(UserError):
            self._model("hp.pdm.commit", self.alice).clear_commit(commit.id)
        self._next_rpc()
        self.assertTrue(commit.committed)

    def test_commit_cannot_attach_properties_to_an_existing_version(self):
        payload = {"version_id": self.part_v1.id, "prop_id": self.prop.id, "text_value": "unobtainium"}
        _, result = self._commit_staged(self.bob, ("hp.version.property", payload), mute=True)
        self.assertNotIn("unobtainium", self.part_v1.version_property_ids.mapped("text_value"))
        self.assertTrue(result["errored"])

    def test_properties_of_a_committed_version_are_fixed(self):
        with self.assertRaises(AccessError):
            self._model("hp.version.property", self.bob).create(
                {"version_id": self.part_v1.id, "prop_id": self.prop.id, "text_value": "x"}
            )
        with self.assertRaises(AccessError):
            self.part_v1.version_property_ids.with_user(self.bob).write({"text_value": "x"})

    @mute_logger("root")
    def test_commit_cannot_create_records_of_other_models(self):
        commit = self._commit(self.bob)
        self._assert_raises_all(
            UserError,
            (("res.users", {"name": "Mallory", "login": "hp_atk_mallory"}), ("hp.settings", {"name": "pwned"})),
            lambda pair: self._stage(self.bob, commit, pair[0], pair[1]),
        )
        self.assertFalse(self.env["res.users"].search([("login", "=", "hp_atk_mallory")]))
        self.assertFalse(self.env["hp.settings"].search([("name", "=", "pwned")]))

    def test_commit_refuses_a_file_outside_any_folder(self):
        _, res = self._commit_staged(self.bob, ("hp.entry", {"name": "floating.txt"}), mute=True)
        self.assertTrue(res["errored"])
        self.assertFalse(self.env["hp.entry"].search([("name", "=", "floating.txt")]))

    def test_commit_refuses_unsafe_names(self):
        for bad in ("..\\..\\evil.dll", "con.txt", "a:b.txt", "trailing.", ""):
            _, res = self._commit_staged(self.bob, ("hp.entry", {"name": bad, "dir_id": self.folder.id}), mute=True)
            self.assertTrue(res["errored"], f"{bad!r} was committed")

    # ------------------------------------------------------------ checkouts & immutability

    def test_cannot_take_or_release_someone_elses_checkout(self):
        self._checkout(self.alice, self.part_v1)
        as_bob_e = self.part.with_user(self.bob)
        as_bob_v = self.part_v1.with_user(self.bob)
        attempts = (
            lambda: self._model("hp.version", self.bob).checkout_entry(self.part_v1.id, self.node.id),
            lambda: as_bob_e.write({"checkout_user": self.bob.id}),
            lambda: as_bob_e.write({"checkout_user": False}),
            lambda: as_bob_e.write({"is_checked_out": False}),
            lambda: as_bob_e.write({"checkout_node": self.other_node.id}),
            lambda: as_bob_e.write({"deleted": True}),
            lambda: as_bob_e.write({"name": "renamed.sldprt"}),
            lambda: as_bob_v.write({"checkout_user": False}),
            lambda: as_bob_v.write({"checkout_date": False}),
        )
        for attempt in attempts:
            self._assert_refused(attempt)
            self._next_rpc()
            self.assertEqual(self.part.checkout_user, self.alice)

    def test_cannot_check_out_in_someone_elses_name(self):
        self._assert_raises_all(
            AccessError, (self.part, self.part_v1),
            lambda rec: rec.with_user(self.bob).write({"checkout_user": self.alice.id}),
        )

    def test_deleted_file_cannot_be_checked_out_by_writing_the_fields(self):
        self.part.write({"deleted": True})
        self._next_rpc()
        self._assert_raises_all(
            UserError, (self.part, self.part_v1),
            lambda rec: rec.with_user(self.bob).write({"checkout_user": self.bob.id}),
        )
        self._next_rpc()
        self.assertFalse(self.part.checkout_user)

    def test_checkout_of_an_old_version_locks_the_latest(self):
        self._checkout(self.alice, self.part_v1)
        v2 = self._make_version(self.part, b"v2", user=self.alice)
        self._next_rpc()
        self.assertFalse(self.part.checkout_user, "a new version checks the file in")
        self._checkout(self.alice, self.part_v1)
        self.assertEqual(v2.checkout_user, self.alice)
        with self.assertRaises(UserError):
            self._model("hp.version", self.bob).checkout_entry(self.part_v1.id, self.node.id)

    def test_dependency_links_of_committed_versions_are_fixed(self):
        as_bob = self.asm_v1.with_user(self.bob)
        self._assert_raises_all(AccessError, (
            lambda: as_bob.write({"child_ids": [(5, 0, 0)]}),
            lambda: self.part_v1.with_user(self.bob).write({"parent_ids": [(3, self.asm_v1.id)]}),
            lambda: as_bob.write({"child_ids": [(4, self.asm_v1.id)]}),
        ))
        self._next_rpc()
        self.assertEqual(self.asm_v1.child_ids, self.part_v1)

    def test_committing_node_is_fixed(self):
        with self.assertRaises(AccessError):
            self.part_v1.with_user(self.bob).write({"node_id": self.other_node.id})

    def test_users_cannot_delete_vault_records(self):
        self._assert_raises_all(
            AccessError,
            (self.part, self.part_v1, self.part_v1.version_property_ids, self.folder),
            lambda rec: rec.with_user(self.bob).unlink(),
        )

    def test_permanent_delete_by_a_user_leaves_everything_intact(self):
        bob = self.bob
        for step in (
            lambda: self.part_v1.version_property_ids.with_user(bob).unlink(),
            lambda: self.part.version_ids.with_user(bob).write({"parent_ids": [(5, 0, 0)], "child_ids": [(5, 0, 0)]}),
            lambda: self.part.version_ids.with_user(bob).unlink(),
            lambda: self.part.with_user(bob).unlink(),
        ):
            with self.assertRaises(AccessError):
                step()
            self._next_rpc()
        self.assertTrue(self.part.exists())
        self.assertEqual(self.part_v1.parent_ids, self.asm_v1)
        self.assertTrue(self.part_v1.version_property_ids)

    # ------------------------------------------------------------ server functions & domain guards

    def test_dependency_walk_cannot_rewrite_another_nodes_list(self):
        with self.assertRaises(UserError):
            self._model("hp.version", self.bob).get_recursive_dependency_entries(
                [self.asm_v1.id], self.other_node.id, True
            )
        self._next_rpc()
        self.assertFalse(self.other_node.node_latest_ids)

    def _assert_read_group_denied(self, Model, bad_aggs, groupby):
        for bad_agg in bad_aggs:
            with self.assertRaises(AccessError, msg=f"{Model._name}.read_group {bad_agg!r}"):
                Model.read_group([], bad_agg, groupby)
            if hasattr(Model, "web_read_group"):
                with self.assertRaises(AccessError, msg=f"{Model._name}.web_read_group {bad_agg!r}"):
                    Model.web_read_group(domain=[], fields=bad_agg, groupby=groupby)

    def _assert_domain_rpcs_denied(self, Model, domains, groupby, *, include_extra=False):
        for dom in domains:
            calls = [
                lambda d=dom: Model.search(d),
                lambda d=dom: Model.search_read(d, ["id"]),
                lambda d=dom: Model.name_search("", args=d),
                lambda d=dom: Model.read_group(d, ["id"], [groupby]),
            ]
            if include_extra:
                calls.extend((
                    lambda d=dom: Model.search_count(d),
                    lambda d=dom: Model.smart_read(d, None, ["name"]),
                ))
            self._assert_raises_all(AccessError, calls)

    def _assert_cross_user_reads_denied(self, Users, target):
        self._assert_raises_all(
            AccessError,
            (["login", "groups_id", "login_date", "partner_id", "signature"], [], None),
            Users.browse(target.id).read,
        )

    def test_domain_search_secret_oracle_blocked_for_users_and_viewers(self):
        viewer = self._create_viewer("hp_atk_viewer_dom")
        pdm_admin = self._create_pdm_admin("hp_atk_admin_dom")
        admin_entry, admin_ver = self._make_file("admin_owned.txt", b"adm", user=pdm_admin)
        self._model("hp.version", pdm_admin).checkout_entry(admin_ver.id, self.node.id)
        self._next_rpc()

        forbidden_domains = (
            [("create_uid.password", "!=", "")], [("write_uid.password", "!=", "")],
            [("checkout_user.password", "!=", "")], [("create_uid.new_password", "!=", "")],
            [("create_uid.totp_secret", "!=", False)], [("create_uid.totp_enabled", "=", True)],
            [("create_uid.totp_trusted_device_ids", "!=", False)], [("create_uid.api_key_ids", "!=", False)],
            [("create_uid.api_key_ids.name", "ilike", "")], [("create_uid.oauth_access_token", "!=", False)],
            [("create_uid.groups_id.users.password", "!=", "")],
            [("create_uid.partner_id.user_ids.password", "!=", "")],
            [("create_uid.log_ids", "!=", False)], [("latest_version_id.checkout_user.password", "!=", "")],
            ["|", ("id", "=", 0), ("create_uid.password", "!=", "")],
            ["&", (0, "=", 1), ("create_uid.password", "!=", "")],
            ["!", ("create_uid.totp_secret", "!=", False)],
        )
        user_secret_domains = (
            [("password", "!=", "")], [("totp_secret", "!=", False)],
            [("api_key_ids", "!=", False)], [("partner_id.user_ids.password", "!=", "")],
        )
        bad_user_aggs = (
            ["x:max(oauth_access_token) "], ["x:array_agg(oauth_access_token)foo"],
            ["x:max(signature) "], [" x:max(oauth_access_token)"],
        )
        bad_paths = (
            "create_uid.password", "write_uid.groups_id.users.password",
            "create_uid.totp_secret", "create_uid.api_key_ids",
        )

        for actor in (self.bob, viewer):
            Entry = self._model("hp.entry", actor)
            Settings = self._model("hp.settings", actor)
            Version = self._model("hp.version", actor)
            Users = self._model("res.users", actor)

            self._assert_domain_rpcs_denied(Entry, forbidden_domains, "dir_id", include_extra=True)
            self._assert_domain_rpcs_denied(Users, user_secret_domains, "active")
            self._assert_cross_user_reads_denied(Users, pdm_admin)
            self._assert_raises_all(AccessError, (
                lambda: Settings.search([("create_uid.password", "!=", "")]),
                lambda: Settings.read_group([("write_uid.totp_secret", "!=", False)], ["id"], ["type"]),
                lambda: Version.search([("attachment_id.create_uid.password", "!=", "")]),
                lambda: Version.search([("attachment_ids.access_token", "!=", False)]),
                lambda: Users.read_group([], ["id"], ["password"]),
                lambda: Users.search_read([], ["name", "login"]),
                lambda: Users.search([("login", "=", pdm_admin.login)]),
            ))
            self._assert_read_group_denied(Users, bad_user_aggs, ["active"])
            self._assert_raises_all(UserError, (
                lambda: Users.read_group([], ["x:max(id) "], ["active"]),
                lambda: Users.read_group([], ["bad spec!"], ["active"]),
                lambda: Users.read_group([], [123], ["active"]),
                lambda: Users.read_group([], "id", ["active"]),
                lambda: Users.read_group([], ["id"], 123),
                lambda: Users.read_group([], ["id"], ["active"], orderby=True),
            ))
            self._assert_raises_all(
                AccessError, bad_paths, lambda p: Entry.smart_read([("id", "=", admin_entry.id)], None, ["name", p])
            )
            self._assert_raises_all(
                AccessError, (["password"], ["login"], None, []),
                lambda flds: Entry.related_browse([admin_entry.id], "create_uid", flds),
            )

            self.assertTrue(Entry.search([("create_uid", "=", pdm_admin.id), ("id", "=", admin_entry.id)]))
            self.assertTrue(Entry.search([("create_uid.name", "=", pdm_admin.name), ("id", "=", admin_entry.id)]))
            self.assertTrue(Entry.search([("checkout_user", "=", pdm_admin.id), ("id", "=", admin_entry.id)]))
            self.assertTrue(Entry.smart_read([("id", "=", admin_entry.id)], None, ["name", "create_uid.name"]))
            self.assertTrue(Users.search_read([], ["name", "active"]))
            own_fields = ["name", "login", "email", "signature", "login_date", "active", "company_id"]
            self.assertTrue(Users.browse(actor.id).read(own_fields))
            self.assertTrue(Users.search([("name", "=", pdm_admin.name)]))

        UploadBob = self._model("hp.upload", self.bob)
        up = UploadBob.upload_begin(3, "a" * 40)
        self._assert_raises_all(AccessError, (
            lambda: UploadBob.search([("create_uid.password", "!=", "")]),
            lambda: UploadBob.search([("token", "!=", "")]),
            lambda: UploadBob.browse(up["id"]).read(["token"]),
        ))
        self._assert_read_group_denied(UploadBob, (["x:max(token) "], ["x:array_agg(token)anything"]), ["state"])
        self.assertTrue(self._model("hp.entry", pdm_admin).search([("create_uid.name", "=", pdm_admin.name)]))

    # ------------------------------------------------------------ access groups

    def test_cannot_read_someone_elses_staged_rows(self):
        row = self._stage(
            self.alice, self._commit(self.alice), "hp.entry", {"name": "secret.txt", "dir_id": self.folder.id}
        )
        self._next_rpc()
        Staged = self._model("hp.record.staged", self.bob)
        self.assertFalse(Staged.search([("id", "=", row.id)]))
        with self.assertRaises(AccessError):
            Staged.browse(row.id).read(["payload"])
        self.assertTrue(self._model("hp.record.staged", self.alice).search([("id", "=", row.id)]))

    def test_administrator_reads_every_staged_row(self):
        admin = self._create_user("Admin Attack", "hp_atk_admin", "hackpdm.group_pdm_admin")
        row = self._stage(self.alice, self._commit(self.alice), "hp.entry", {"name": "a.txt", "dir_id": self.folder.id})
        self._next_rpc()
        self.assertTrue(self._model("hp.record.staged", admin).search([("id", "=", row.id)]))

    def test_viewer_reads_but_cannot_check_out_or_commit(self):
        viewer = self._create_viewer("hp_atk_viewer", "Viewer Attack")
        self.assertEqual(self._model("hp.entry", viewer).browse(self.part.id).name, "part.sldprt")
        self._model("hp.node", viewer).create({"name": "hp-atk-viewer-node"})
        self._assert_raises_all(AccessError, (
            lambda: self._checkout(viewer, self.part_v1),
            lambda: self._commit(viewer),
            lambda: self._make_entry("v.txt", user=viewer),
        ))

    def test_regular_user_cannot_modify_settings_and_test_model_excluded(self):
        self.assertFalse(self.alice.has_group("hackpdm.group_pdm_admin"))
        self.assertNotIn("hp.test", self.env)
        with self.assertRaises(AccessError):
            self._model("hp.settings", self.alice).create({"name": "rogue", "type": "char"})

    def test_settings_administrators_are_pdm_administrators(self):
        self.assertTrue(self.env.ref("base.user_admin").has_group("hackpdm.group_pdm_admin"))

    def test_new_internal_users_start_as_engineers(self):
        user = self.env["res.users"].with_context(no_reset_password=True).create(
            {"name": "Fresh", "login": "hp_atk_fresh"}
        )
        self.assertTrue(user.has_group("hackpdm.group_pdm_user"))
        self.assertFalse(user.has_group("hackpdm.group_pdm_admin"))

    # ------------------------------------------------------------ M1 security hardening tests

    def test_version_create_requires_valid_entry_and_blocks_immutable_fields(self):
        VersionBob = self._model("hp.version", self.bob)
        self._assert_raises_all(
            UserError, (False, None, True, "1", 0, -5, 999999999),
            lambda bad_e: VersionBob.create({"entry_id": bad_e, "file_contents": b64(b"x")}),
        )
        new_entry = self._make_entry("forbid.txt", user=self.bob)
        self._assert_raises_all(AccessError, (
            {"parent_ids": [(4, self.asm_v1.id)]}, {"child_ids": [(4, self.part_v1.id)]},
            {"node_latest_ids": [(4, self.node.id)]}, {"release_id": 1}, {"attachment_id": 1},
            {"version_property_ids": [(0, 0, {"prop_id": self.prop.id, "text_value": "bad"})]},
        ), lambda fv: VersionBob.create({"entry_id": new_entry.id, "file_contents": b64(b"data"), **fv}))
        self._next_rpc()
        self.assertEqual(self.asm_v1.child_ids, self.part_v1)

        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_ver")
        admin_entry = self._make_entry("adm_ver.txt", user=pdm_admin)
        adm_ver = self._make_version(admin_entry, b"admin", user=pdm_admin, child_ids=[(4, self.part_v1.id)])
        self.assertEqual(adm_ver.child_ids, self.part_v1)

    def test_version_create_validates_preview_image_and_clears_prior_checkout(self):
        entry = self._make_entry("prev_create.txt", user=self.alice)
        oversized = b"\x89PNG\r\n\x1a\n" + (b"\x00" * (4 * 1024 * 1024))
        self._assert_raises_all(
            ValidationError, (b64(b"not an image"), b64(oversized)),
            lambda img: self._make_version(entry, b"x", user=self.alice, preview_image=img),
        )
        v1 = self._make_version(entry, b"v1", user=self.alice, preview_image=TINY_PNG_B64)
        self.assertTrue(v1.preview_image)
        self._checkout(self.alice, v1)
        v2 = self._make_version(entry, b"v2", user=self.alice)
        self._next_rpc()
        self.assertFalse(v1.checkout_user)
        self.assertFalse(v1.checkout_date)
        self.assertFalse(v1.checkout_node)
        self.assertFalse(v2.checkout_user)

    def test_version_write_blocks_release_and_node_latest(self):
        rel = self.env["hp.release"].create({"release_version_id": self.part_v1.id})
        self._assert_raises_all(
            AccessError, ({"release_id": rel.id}, {"node_latest_ids": [(6, 0, [self.node.id])]}),
            self.part_v1.with_user(self.bob).write,
        )
        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_relw")
        self.part_v1.with_user(pdm_admin).write({"release_id": rel.id, "node_latest_ids": [(6, 0, [self.node.id])]})
        self.assertEqual(self.part_v1.release_id, rel)
        self.assertIn(self.node, self.part_v1.node_latest_ids)

    def test_upload_create_cannot_forge_done_state_or_token(self):
        viewer = self._create_viewer("hp_atk_viewer_up")
        forged = {"size": 10, "checksum": "a" * 40, "received": 10, "state": "done", "token": "forged"}
        self._assert_raises_all(AccessError, (
            lambda: self._model("hp.upload", self.bob).create(forged),
            lambda: self._model("hp.upload", viewer).create(forged),
            lambda: self._model("hp.upload", viewer).upload_begin(10, "a" * 40),
        ))
        self.assertTrue(self._model("hp.upload", self.bob).upload_begin(10, "a" * 40)["id"])

    def test_configuration_and_review_models_admin_only(self):
        viewer = self._create_viewer("hp_atk_viewer_cfg")
        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_cfg")
        self.assertFalse(pdm_admin.has_group("base.group_system"))

        admin_type = self.env["hp.type"].create({"file_ext": "step", "description": "STEP"})
        admin_prop = self.env["hp.property"].create({"name": "Weight", "prop_type": "number"})
        admin_cat = self.env["hp.category"].create({"name": "CatSec"})
        admin_cat_prop = self.env["hp.category.property"].create({"cat_id": admin_cat.id, "prop_id": admin_prop.id})
        admin_rev = self.env["hp.release.review"].create({"review_release_version_id": self.part_v1.id})
        admin_rel = self.env["hp.release"].create({"release_version_id": self.part_v1.id})
        admin_vprop = self.env["hp.version.property"].create({"version_id": self.part_v1.id, "prop_id": admin_prop.id})

        matrix = (
            ("hp.type", {"file_ext": "iges"}, admin_type, {"description": "hacked"}),
            ("hp.property", {"name": "RogueProp"}, admin_prop, {"name": "Hacked"}),
            ("hp.category", {"name": "RogueCat"}, admin_cat, {"name": "Hacked"}),
            ("hp.category.property", {"cat_id": admin_cat.id, "prop_id": admin_prop.id}, admin_cat_prop, None),
            ("hp.release.review", {"review_release_version_id": self.part_v1.id, "reviewed": True, "accepted": True},
             admin_rev, {"accepted": True}),
            ("hp.release", {"release_version_id": self.part_v1.id}, admin_rel, None),
            ("hp.version.property", {"version_id": self.part_v1.id, "prop_id": admin_prop.id, "text_value": "bad"},
             admin_vprop, {"text_value": "hacked"}),
        )
        for actor in (viewer, self.bob):
            for model_name, create_vals, rec, write_vals in matrix:
                with self.assertRaises(AccessError):
                    self._model(model_name, actor).create(create_vals)
                if write_vals is not None:
                    with self.assertRaises(AccessError):
                        rec.with_user(actor).write(write_vals)
                with self.assertRaises(AccessError):
                    rec.with_user(actor).unlink()
            with self.assertRaises(AccessError):
                self._model("hp.node", actor).create(
                    {"name": f"bad-node-{actor.id}", "node_latest_ids": [(6, 0, [self.part_v1.id])]}
                )
            self.assertTrue(self._model("hp.node", actor).create({"name": f"ok-node-{actor.id}"}).exists())

        t2 = self._model("hp.type", pdm_admin).create({"file_ext": "dxf"})
        t2.with_user(pdm_admin).write({"description": "DXF"})
        t2.with_user(pdm_admin).unlink()

    def test_stageable_blocks_admin_and_review_models(self):
        commit = self._commit(self.bob)
        self._assert_raises_all(
            UserError,
            ("hp.settings", "hp.release.review", "hp.release", "hp.type",
             "hp.property", "hp.category", "hp.category.property", "hp.entry.name.filter"),
            lambda m: self._stage(self.bob, commit, m, {"name": "blocked"}),
        )

    def test_entry_create_and_write_enforce_dir_and_name_filters(self):
        self.env["hp.entry.name.filter"].create({"name_proto": "~$*", "name_regex": r"^~\$", "description": "Lock"})
        deleted_dir = self._make_dir("hp_atk_deleted_dir", deleted=True)
        EntryBob = self._model("hp.entry", self.bob)

        self._assert_raises_all(
            UserError, (False, None, True, 999999999, deleted_dir.id),
            lambda d: EntryBob.create({"name": "ok.txt", "dir_id": d}),
        )
        with self.assertRaises(UserError):
            EntryBob.create({"name": "~$lock.sldprt", "dir_id": self.folder.id})
        good = EntryBob.create({"name": "rename_me.txt", "dir_id": self.folder.id})
        self._assert_raises_all(
            UserError, ({"name": "~$rename_me.txt"}, {"dir_id": deleted_dir.id}, {"dir_id": 999999999}), good.write
        )
        good.write({"deleted": True})
        self.assertTrue(good.deleted)

    def test_pdm_commit_isolation_rule(self):
        viewer = self._create_viewer("hp_atk_viewer_commit")
        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_commit")
        alices = self._commit(self.alice)
        self._next_rpc()

        self.assertFalse(self._model("hp.pdm.commit", self.bob).search([("id", "=", alices.id)]))
        self.assertFalse(self._model("hp.pdm.commit", viewer).search([("id", "=", alices.id)]))
        CommitBob = self._model("hp.pdm.commit", self.bob)
        self._assert_raises_all(AccessError, (
            lambda: CommitBob.browse(alices.id).read(["name"]),
            lambda: CommitBob.start_commit([alices.id]),
            lambda: CommitBob.clear_commit(alices.id),
        ))
        self.assertTrue(self._model("hp.pdm.commit", pdm_admin).search([("id", "=", alices.id)]))

    def test_settings_restrict_types_and_properties_server_enforcement(self):
        restrict_types = self.env.ref("hackpdm.hp_settings_restrict_types")
        restrict_props = self.env.ref("hackpdm.hp_settings_restrict_properties")
        restrict_types.write({"bool_value": True})
        restrict_props.write({"bool_value": True})

        self._assert_raises_all(UserError, ("malware.exe", "noext"), lambda n: self._make_entry(n, user=self.bob))
        _, res_exe = self._commit_staged(
            self.bob, ("hp.entry", {"name": "bad.exe", "dir_id": self.folder.id}), mute=True
        )
        self.assertTrue(res_exe["errored"])

        inactive_prop = self.env["hp.property"].create({"name": "ArchivedProp", "prop_type": "text", "active": False})
        for bad_prop in (999999999, inactive_prop.id):
            c2 = self._commit(self.bob)
            _, vrow = self._stage_new_file(self.bob, c2, f"prop_{bad_prop}.txt", data=b"x")
            self._stage(
                self.bob, c2, "hp.version.property",
                {"version_id": vrow.id, "prop_id": bad_prop, "text_value": "v"},
            )
            res = self._run(self.bob, c2)
            self.assertTrue(res["errored"])
            self.assertIn("restrict_properties", res["message_exception"])

        restrict_types.write({"bool_value": False})
        self.assertTrue(self._make_entry("allowed_now.exe", user=self.bob).exists())
        restrict_types.write({"bool_value": True})

    def test_rpc_input_validation_on_read_and_directory_and_permanent_delete(self):
        EntryBob = self._model("hp.entry", self.bob)
        DirBob = self._model("hp.directory", self.bob)
        self._assert_raises_all(UserError, (
            lambda: EntryBob.related_browse([self.part.id], "name", ["id"]),
            lambda: EntryBob.smart_read([("id", "=", self.part.id)], None, ["name.id"]),
            lambda: EntryBob.smart_read([("id", "=", self.part.id)], None, "name"),
            lambda: EntryBob.fast_read([True], ["name"]),
            lambda: DirBob.get_entries("bad"),
            lambda: DirBob.get_children_directories_by_id("bad", False),
            lambda: self.env["hp.entry"].permanent_delete("bad"),
            lambda: self.env["hp.entry"].permanent_delete([True]),
        ))
        self.assertEqual(DirBob.get_children_directories_by_id(999999999, False), {})

    def test_cannot_checkout_historical_version_to_dos_commits(self):
        VersionAlice = self._model("hp.version", self.alice)
        dos_entry, v1 = self._make_file("dos.txt", b"v1", user=self.alice, node=self.node)
        self._checkout(self.alice, v1)
        v2 = self._make_version(dos_entry, b"v2", user=self.alice, node=self.node)
        self._next_rpc()
        self.assertFalse(v1.checkout_user)

        self._assert_raises_all(UserError, (
            lambda: v1.with_user(self.bob).write({"checkout_user": self.bob.id, "checkout_node": self.other_node.id}),
            lambda: v1.with_user(self.bob).write({"checkout_date": "2030-01-01 00:00:00"}),
            lambda: v1.with_user(self.alice).write({"checkout_user": self.alice.id}),
        ))
        self.assertTrue(VersionAlice.checkout_entry(v2.id, self.node.id))
        self._next_rpc()
        with self.assertRaises(UserError):
            v2.with_user(self.bob).write({"checkout_user": self.bob.id})
        v3 = self._make_version(dos_entry, b"v3", user=self.alice, node=self.node)
        self._next_rpc()
        self.assertFalse(v2.checkout_user)

        self.assertTrue(VersionAlice.checkout_entry(v3.id, self.node.id))
        self._next_rpc()
        _, res = self._commit_staged(self.alice, ("hp.version", self._new_version_payload(dos_entry, b"v4")), mute=True)
        self.assertTrue(res["committed"], res["message_exception"])
        self.assertFalse(v3.checkout_user)

        batch_entry = self._make_entry("batch_dos.txt", user=self.alice)
        with self.assertRaises(UserError):
            VersionAlice.create([
                {"entry_id": batch_entry.id, "file_contents": b64(b"1")},
                {"entry_id": batch_entry.id, "file_contents": b64(b"2")},
            ])

    def test_malformed_rpc_args_reject_bools_and_bad_types(self):
        CommitAlice = self._model("hp.pdm.commit", self.alice)
        VersionAlice = self._model("hp.version", self.alice)
        EntryAlice = self._model("hp.entry", self.alice)
        UploadAlice = self._model("hp.upload", self.alice)
        StagedAlice = self._model("hp.record.staged", self.alice)

        bad_commit_args = ([], "bad", True, False, [True], 0, -1, ["bad"])
        self._assert_raises_all(UserError, bad_commit_args, CommitAlice.clear_commit)
        self._assert_raises_all(UserError, bad_commit_args, CommitAlice.start_commit)
        with self.assertRaises(UserError):
            UploadAlice.upload_begin(True, "a" * 40)
        up_id = UploadAlice.upload_begin(10, "a" * 40)["id"]
        for fn, arg_sets in (
            (VersionAlice.checkout_entry, (
                (True, True), (self.part_v1.id, True), (False, self.node.id),
                (0, self.node.id), (self.part_v1.id, 0), (self.part_v1.id, ""),
            )),
            (VersionAlice.read_contents, (
                (self.part_v1.id, True, 10), (self.part_v1.id, 0, True), (True, 0, 10), (self.part_v1.id, 0, 0),
            )),
            (EntryAlice.dependency_graph, (
                ([self.part.id], "both", True, 10), ([self.part.id], "both", 10, True),
                ([self.part.id], "both", True, True),
            )),
            (UploadAlice.upload_chunk, (
                (up_id, True, ""), (up_id, False, ""), (True, 0, ""), (0, 0, ""), (up_id, 999, True),
            )),
        ):
            self._assert_raises_all(UserError, arg_sets, lambda a, f=fn: f(*a))
        self._assert_raises_all(UserError, (True, False, 0, -1, "bad"), UploadAlice.upload_finish)
        self._assert_raises_all(UserError, (True, 123, ["abc"], False, None), lambda c: UploadAlice.upload_begin(10, c))
        self._assert_raises_all(
            UserError, (True, False, None, 123, ["abc"]), lambda d: UploadAlice.upload_chunk(up_id, 0, d)
        )

        valid_commit = self._commit(self.alice)
        staged_base = {"committing_id": valid_commit.id, "target_model": "hp.version", "payload": {}}
        staged_ok = StagedAlice.create([{**staged_base, "payload": {"entry_id": self.part.id}}])
        self._assert_raises_all(
            UserError, (True, False, 0, -1, "bad"),
            lambda cid: StagedAlice.create([{**staged_base, "committing_id": cid}]),
        )
        self._assert_raises_all(UserError, (True, "bad"), lambda cid: staged_ok.write({"committing_id": cid}))
        self._assert_create_write_rejected(
            UserError, StagedAlice, staged_ok, staged_base, "target_model", (["hp.entry"], {"m": 1}, True, 123)
        )
        self._assert_create_write_rejected(
            UserError, StagedAlice, staged_ok, staged_base, "payload", (True, 123, ["x"])
        )

        self.env["hp.entry.name.filter"].create({"name_proto": "~$*", "name_regex": r"^~\$", "description": "Lock"})
        restrict_types = self.env.ref("hackpdm.hp_settings_restrict_types")
        part_alice = self.part.with_user(self.alice)
        for rt_val in (True, False):
            restrict_types.write({"bool_value": rt_val})
            self._assert_create_write_rejected(
                UserError, EntryAlice, part_alice, {"dir_id": self.folder.id}, "name", (True, 123, False, None, ["x"])
            )
            self._assert_create_write_rejected(
                UserError, EntryAlice, part_alice, {"name": "badtype.txt", "dir_id": self.folder.id},
                "type_id", (True, "bad", 999999999),
            )

        self._assert_raises_all(
            UserError,
            ([123], [True], ["bad"], ["&"], [("name",)], [("no_such_field", "=", 1)], [("id", "=", "not_an_int")]),
            lambda d: EntryAlice.smart_read(d, None, ["name"]),
        )
        type_test_entry = self._make_entry("ver_bad_types.txt", user=self.alice)
        self._assert_raises_all(UserError, (
            lambda: VersionAlice.create([123]),
            lambda: self._model("hp.node", self.alice).create([123]),
            lambda: VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": True}),
            lambda: VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": "not-base64!"}),
            lambda: VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": b64(b"ok"), "node_id": True}),
            lambda: VersionAlice.create(
                {"entry_id": type_test_entry.id, "file_contents": b64(b"ok"), "node_id": 999999999}
            ),
            lambda: self._model("hp.settings", self.alice).get_bool(True),
            lambda: self._model("hp.settings", self.alice).get_bool([1]),
        ))
        ver_ok = self._make_version(type_test_entry, b"ok", user=self.alice)
        self._assert_raises_all(
            UserError, (True, 999999999),
            lambda cn: ver_ok.write({"checkout_user": self.alice.id, "checkout_node": cn}),
        )

    def test_directory_create_and_write_enforce_parent_and_deleted_invariants(self):
        deleted_dir = self._make_dir("hp_atk_del_parent", deleted=True)
        DirBob = self._model("hp.directory", self.bob)

        self._assert_raises_all(
            UserError, (False, None, True, 0, -1, "bad", 999999999, deleted_dir.id),
            lambda bp: DirBob.create({"name": f"bad_{type(bp).__name__}", "parent_id": bp}),
        )
        with self.assertRaises(UserError):
            DirBob.create({"name": "pre_deleted", "parent_id": self.folder.id, "deleted": True})
        self._assert_raises_all(
            UserError, (True, 123, False, None), lambda bn: DirBob.create({"name": bn, "parent_id": self.folder.id})
        )
        for payload in (
            {"name": "staged_rootless"},
            {"name": "staged_del_parent", "parent_id": deleted_dir.id},
            {"name": "staged_pre_deleted", "parent_id": self.folder.id, "deleted": True},
            {"name": True, "parent_id": self.folder.id},
        ):
            _, res = self._commit_staged(self.bob, ("hp.directory", payload), mute=True)
            self.assertTrue(res["errored"], f"staged hp.directory {payload!r} not refused")

        legit = DirBob.create({"name": "legit_sub", "parent_id": self.folder.id, "deleted": False})
        self.assertTrue(legit.exists())
        self._next_rpc()
        with self.assertRaises(AccessError):
            legit.with_user(self.bob).write({"name": "renamed"})
        self._assert_raises_all(
            UserError, ({"parent_id": deleted_dir.id}, {"parent_id": True}, {"name": True}), legit.write
        )

    def test_related_browse_empty_fields_list_blocked_on_res_users(self):
        viewer = self._create_viewer("hp_atk_viewer_rb_empty")
        admin_entry, _ = self._make_file("rb_empty_target.txt", b"rb")
        self._next_rpc()
        for actor in (viewer, self.bob):
            EntryActor = self._model("hp.entry", actor)
            with self.assertRaises(AccessError):
                EntryActor.related_browse([admin_entry.id], "create_uid", [])
            with self.assertRaises(AccessError):
                self._model("hp.version", actor).related_browse(
                    [admin_entry.latest_version_id.id], "attachment_id", []
                )
            rows = EntryActor.related_browse([admin_entry.id], "create_uid", ["id", "name"])
            self.assertEqual(len(rows), 1)
            self.assertEqual(set(rows[0].keys()), {"id", "name"})

    def test_res_users_direct_read_other_user_blocked(self):
        viewer = self._create_viewer("hp_atk_viewer_read_user")
        pdm_admin = self._create_pdm_admin("hp_atk_adm_read_target")
        self._next_rpc()
        for actor in (viewer, self.bob):
            Users = self._model("res.users", actor)
            self._assert_cross_user_reads_denied(Users, pdm_admin)
            safe_rows = Users.browse(pdm_admin.id).read(["name", "active"])
            self.assertEqual(len(safe_rows), 1)
            self.assertEqual(safe_rows[0]["name"], pdm_admin.name)
            self.assertEqual(Users.browse(actor.id).read(["name", "login", "active"])[0]["login"], actor.login)

    def test_version_create_refreshes_entry_cache_after_lock(self):
        entry = self._make_entry("race_cache.txt", user=self.alice)
        self.assertFalse(self._model("hp.entry", self.bob).browse(entry.id).version_ids)
        self.env.flush_all()
        self.env.cr.execute(
            "INSERT INTO hp_version (entry_id, create_uid, write_uid, create_date, write_date) "
            "VALUES (%s, %s, %s, now(), now())",
            (entry.id, self.alice.id, self.alice.id),
        )
        with self.assertRaises(UserError):
            self._make_version(entry, b"competing", user=self.bob)

    def test_staged_foreign_commit_id_rejected_and_cannot_spoof_attribution(self):
        alice_commit = self._commit(self.alice)
        bob_commit = self._commit(self.bob)
        self._next_rpc()
        with self.assertRaises(AccessError):
            self._stage(
                self.alice, bob_commit, "hp.entry",
                {"name": "spoofed_create.txt", "dir_id": self.folder.id}, committing=alice_commit,
            )
        own_row = self._stage(
            self.alice, alice_commit, "hp.entry",
            {"name": "honest_attr.txt", "dir_id": self.folder.id, "commit_id": bob_commit.id},
        )
        with self.assertRaises(AccessError):
            own_row.write({"commit_id": bob_commit.id})
        own_row.sudo().write({"commit_id": bob_commit.id})
        v_row = self._stage(
            self.alice, alice_commit, "hp.version",
            {"entry_id": own_row.id, "file_contents": b64(b"attr"), "commit_id": bob_commit.id},
        )
        self.assertTrue(v_row.exists())
        res = self._run(self.alice, alice_commit)
        self.assertTrue(res["committed"], res.get("message_exception"))
        created = self.env["hp.entry"].search([("name", "=", "honest_attr.txt"), ("dir_id", "=", self.folder.id)])
        self.assertEqual(len(created), 1)
        self.assertEqual(created.commit_id, alice_commit)
        self.assertEqual(created.latest_version_id.commit_id, alice_commit)

    def test_res_users_read_group_and_search_login_blocked(self):
        viewer = self._create_viewer("hp_atk_viewer_enum")
        target = self._create_user("Distinct Target Name", "hp_atk_secret_login_xyz")
        self._next_rpc()

        domains = (
            [("login", "=", target.login)], [("login", "ilike", "hp_atk_secret")],
            [("email", "ilike", "")], [("partner_id", "!=", False)],
            [("login_date", "!=", False)], [("signature", "!=", False)],
        )
        for actor in (viewer, self.bob):
            Users = self._model("res.users", actor)
            self._assert_domain_rpcs_denied(Users, domains, "active")
            for grp in ("login", "email", "partner_id", "login_date", "signature"):
                self._assert_raises_all(AccessError, (
                    lambda g=grp: Users.read_group([], ["id"], [g]),
                    lambda g=grp: Users.read_group([], [g], ["active"]),
                    lambda g=grp: Users.search([], order=g),
                    lambda g=grp: Users.read_group([], ["id"], ["active"], orderby=g),
                ))
                if hasattr(Users, "web_read_group"):
                    with self.assertRaises(AccessError, msg=f"web_read_group groupby={grp}"):
                        Users.web_read_group(domain=[], fields=["id"], groupby=[grp])
            self.assertEqual(Users.name_search(target.login), [])
            self.assertIn(target.id, Users.search([("name", "=", target.name)]).ids)
            self.assertTrue(Users.read_group([], ["id"], ["active"]))
            self.assertTrue(any(uid == target.id for uid, _ in Users.name_search(target.name)))

    def test_res_users_auto_init_skips_ddl_for_hackpdm_module(self):
        Users = self.env["res.users"]
        with patch.object(
            type(Users), "_check_removed_columns", side_effect=AssertionError("DDL should not run")
        ) as check_mock:
            Users.with_context(module="hackpdm")._auto_init()
            check_mock.assert_not_called()
        with patch("odoo.models.Model._auto_init", return_value="delegated") as super_auto_init:
            self.assertEqual(Users.with_context(module="base")._auto_init(), "delegated")
            super_auto_init.assert_called_once()
