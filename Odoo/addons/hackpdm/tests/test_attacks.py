"""Attempts to break the vault through the same RPC methods the client uses, as a regular user
(not an administrator: those bypass the user-level guards). Each test is an attack that must be
refused, plus, where it matters, the legitimate call next to it that must still work."""
from unittest.mock import patch

from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tests import tagged
from odoo.tools import mute_logger

from .common import HackpdmCase, b64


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
        cls.env["hp.type"].create({"file_ext": "txt", "description": "Text"})
        cls.env["hp.type"].create({"file_ext": "sldprt", "description": "Part"})
        cls.env["hp.type"].create({"file_ext": "sldasm", "description": "Assembly"})
        cls.prop = cls.env["hp.property"].create({"name": "AtkMaterial", "prop_type": "text"})
        cls.folder = cls.env["hp.directory"].create({"name": "hp_atk_tests"})
        cls.part = cls.env["hp.entry"].create({"name": "part.sldprt", "dir_id": cls.folder.id})
        cls.part_v1 = cls.env["hp.version"].create(
            {"entry_id": cls.part.id, "file_contents": b64(b"part v1"), "node_id": cls.node.id})
        cls.asm = cls.env["hp.entry"].create({"name": "asm.sldasm", "dir_id": cls.folder.id})
        cls.asm_v1 = cls.env["hp.version"].create({"entry_id": cls.asm.id, "file_contents": b64(b"asm v1")})
        cls.asm_v1.write({"child_ids": [(4, cls.part_v1.id)]})
        cls.env["hp.version.property"].create(
            {"version_id": cls.part_v1.id, "prop_id": cls.prop.id, "text_value": "steel"})

    # ------------------------------------------------------------ helpers

    @mute_logger("root")
    def _run(self, user, commit):
        self._next_rpc()
        result = self.env["hp.pdm.commit"].with_user(user).start_commit([commit.id])
        self._next_rpc()
        return result[0]

    def _assert_refused(self, attempt):
        try:
            with self.env.cr.savepoint():
                attempt()
        except REFUSED:
            return
        self.fail("the attempt was not refused")

    def _new_version_payload(self, entry, data=b"changed", **extra):
        return dict({"__internal__existing": True, "name": entry.name, "entry_id": entry.id,
                     "node_id": self.node.id, "file_contents": b64(data)}, **extra)

    # ------------------------------------------------------------ commits

    def test_commit_new_version_of_a_file_nobody_checked_out(self):
        """The client refuses this (\"not checked out to current user\"); the server must too."""
        commit = self._commit(self.bob)
        self._stage(self.bob, commit, "hp.version", self._new_version_payload(self.part))
        result = self._run(self.bob, commit)
        self.assertTrue(result["errored"], "a version was committed to a file Bob never checked out")
        self.assertIn("not checked out", result["message_exception"])
        self.assertEqual(self.part.version_ids, self.part_v1)

    def test_commit_refuses_a_version_without_contents(self):
        commit = self._commit(self.bob)
        row = self._stage(self.bob, commit, "hp.entry", {"name": "empty-handed.txt", "dir_id": self.folder.id})
        self._stage(self.bob, commit, "hp.version", {"name": "empty-handed.txt", "entry_id": row.id, "file_contents": None})
        result = self._run(self.bob, commit)
        self.assertTrue(result["errored"])
        self.assertIn("contents are missing", result["message_exception"])
        self.assertFalse(self.env["hp.entry"].search([("name", "=", "empty-handed.txt")]))
        # an empty file is a file
        commit = self._commit(self.bob)
        row = self._stage(self.bob, commit, "hp.entry", {"name": "empty.txt", "dir_id": self.folder.id})
        self._stage(self.bob, commit, "hp.version", {"name": "empty.txt", "entry_id": row.id, "file_contents": ""})
        self.assertTrue(self._run(self.bob, commit)["committed"])

    def test_create_version_directly_on_a_file_nobody_checked_out(self):
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.bob).create({"entry_id": self.part.id, "file_contents": b64(b"x")})

    def test_first_version_of_a_new_file_needs_no_checkout(self):
        entry = self.env["hp.entry"].with_user(self.bob).create({"name": "new.txt", "dir_id": self.folder.id})
        self.env["hp.version"].with_user(self.bob).create({"entry_id": entry.id, "file_contents": b64(b"new")})
        # but a second one does
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.alice).create({"entry_id": entry.id, "file_contents": b64(b"2")})

    def test_new_version_cannot_carry_someone_elses_checkout(self):
        """A version created with checkout fields would make the file look checked out to anyone."""
        self._checkout(self.bob, self.part_v1)
        commit = self._commit(self.bob)
        self._stage(self.bob, commit, "hp.version",
                    self._new_version_payload(self.part, checkout_user=self.alice.id, checkout_node=self.other_node.id))
        result = self._run(self.bob, commit)
        if not result["errored"]:
            self.assertFalse(self.part.checkout_user, "the commit left the file checked out to Alice")
        new = self.env["hp.entry"].with_user(self.bob).create({"name": "locked.txt", "dir_id": self.folder.id})
        with self.assertRaises(AccessError):
            self.env["hp.version"].with_user(self.bob).create(
                {"entry_id": new.id, "file_contents": b64(b"x"), "checkout_user": self.alice.id})

    def test_cannot_stage_rows_into_someone_elses_commit(self):
        """Alice's commit runs with Alice's rights: rows Bob slips into it would be created as her."""
        alices = self._commit(self.alice)
        bobs = self._commit(self.bob)
        with self.assertRaises(AccessError):
            self._stage(self.bob, bobs, "hp.entry", {"name": "planted.txt", "dir_id": self.folder.id}, committing=alices)
        row = self._stage(self.alice, alices, "hp.entry", {"name": "honest.txt", "dir_id": self.folder.id})
        self._next_rpc()
        with self.assertRaises(AccessError):
            row.with_user(self.bob).write({"payload": {"name": "swapped.txt", "dir_id": self.folder.id}})
        with self.assertRaises(AccessError):
            row.with_user(self.bob).write({"committing_id": bobs.id})

    def test_cannot_change_someone_elses_commit(self):
        alices = self._commit(self.alice)
        self._next_rpc()
        with self.assertRaises(AccessError):
            alices.with_user(self.bob).write({"committed": True, "errored": True, "message_exception": "nope"})

    def test_committed_commit_cannot_be_cleared(self):
        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.entry", {"name": "done.txt", "dir_id": self.folder.id})
        self.assertTrue(self._run(self.alice, commit)["committed"])
        with self.assertRaises(UserError):
            self.env["hp.pdm.commit"].with_user(self.alice).clear_commit(commit.id)
        self._next_rpc()
        self.assertTrue(commit.committed)

    def test_commit_cannot_attach_properties_to_an_existing_version(self):
        commit = self._commit(self.bob)
        self._stage(self.bob, commit, "hp.version.property",
                    {"version_id": self.part_v1.id, "prop_id": self.prop.id, "text_value": "unobtainium"})
        result = self._run(self.bob, commit)
        self.assertNotIn("unobtainium", self.part_v1.version_property_ids.mapped("text_value"))
        self.assertTrue(result["errored"])

    def test_properties_of_a_committed_version_are_fixed(self):
        Prop = self.env["hp.version.property"].with_user(self.bob)
        with self.assertRaises(AccessError):
            Prop.create({"version_id": self.part_v1.id, "prop_id": self.prop.id, "text_value": "x"})
        with self.assertRaises(AccessError):
            self.part_v1.version_property_ids.with_user(self.bob).write({"text_value": "x"})

    @mute_logger("root")
    def test_commit_cannot_create_records_of_other_models(self):
        commit = self._commit(self.bob)
        with self.assertRaises(UserError):
            self._stage(self.bob, commit, "res.users", {"name": "Mallory", "login": "hp_atk_mallory"})
        with self.assertRaises(UserError):
            self._stage(self.bob, commit, "hp.settings", {"name": "pwned"})
        self.assertFalse(self.env["res.users"].search([("login", "=", "hp_atk_mallory")]))
        self.assertFalse(self.env["hp.settings"].search([("name", "=", "pwned")]))

    def test_commit_refuses_a_file_outside_any_folder(self):
        commit = self._commit(self.bob)
        self._stage(self.bob, commit, "hp.entry", {"name": "floating.txt"})
        result = self._run(self.bob, commit)
        self.assertTrue(result["errored"])
        self.assertFalse(self.env["hp.entry"].search([("name", "=", "floating.txt")]))

    def test_commit_refuses_unsafe_names(self):
        for bad in ["..\\..\\evil.dll", "con.txt", "a:b.txt", "trailing.", ""]:
            commit = self._commit(self.bob)
            self._stage(self.bob, commit, "hp.entry", {"name": bad, "dir_id": self.folder.id})
            result = self._run(self.bob, commit)
            self.assertTrue(result["errored"], f"{bad!r} was committed")

    # ------------------------------------------------------------ checkouts

    def test_cannot_take_or_release_someone_elses_checkout(self):
        self._checkout(self.alice, self.part_v1)
        as_bob_entry = self.part.with_user(self.bob)
        as_bob_version = self.part_v1.with_user(self.bob)
        attempts = [
            lambda: self.env["hp.version"].with_user(self.bob).checkout_entry(self.part_v1.id, self.node.id),
            lambda: as_bob_entry.write({"checkout_user": self.bob.id}),
            lambda: as_bob_entry.write({"checkout_user": False}),
            lambda: as_bob_entry.write({"is_checked_out": False}),
            lambda: as_bob_entry.write({"checkout_node": self.other_node.id}),
            lambda: as_bob_entry.write({"deleted": True}),
            lambda: as_bob_entry.write({"name": "renamed.sldprt"}),
            lambda: as_bob_version.write({"checkout_user": False}),
            lambda: as_bob_version.write({"checkout_date": False}),
        ]
        for attempt in attempts:
            self._assert_refused(attempt)
            self._next_rpc()
            self.assertEqual(self.part.checkout_user, self.alice)

    def test_cannot_check_out_in_someone_elses_name(self):
        with self.assertRaises(AccessError):
            self.part.with_user(self.bob).write({"checkout_user": self.alice.id})
        with self.assertRaises(AccessError):
            self.part_v1.with_user(self.bob).write({"checkout_user": self.alice.id})

    def test_deleted_file_cannot_be_checked_out_by_writing_the_fields(self):
        self.part.write({"deleted": True})
        self._next_rpc()
        with self.assertRaises(UserError):
            self.part.with_user(self.bob).write({"checkout_user": self.bob.id})
        with self.assertRaises(UserError):
            self.part_v1.with_user(self.bob).write({"checkout_user": self.bob.id})
        self._next_rpc()
        self.assertFalse(self.part.checkout_user)

    def test_checkout_of_an_old_version_locks_the_latest(self):
        self._checkout(self.alice, self.part_v1)
        v2 = self.env["hp.version"].with_user(self.alice).create({"entry_id": self.part.id, "file_contents": b64(b"v2")})
        self._next_rpc()
        self.assertFalse(self.part.checkout_user, "a new version checks the file in")
        self._checkout(self.alice, self.part_v1)  # the old version id
        self.assertEqual(v2.checkout_user, self.alice)
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.bob).checkout_entry(self.part_v1.id, self.node.id)

    # ------------------------------------------------------------ committed versions

    def test_dependency_links_of_committed_versions_are_fixed(self):
        """Clearing them is how the (admin) permanent delete starts; a user doing it loses the
        assembly's references even though the delete itself is then refused."""
        as_bob = self.asm_v1.with_user(self.bob)
        with self.assertRaises(AccessError):
            as_bob.write({"child_ids": [(5, 0, 0)]})
        with self.assertRaises(AccessError):
            self.part_v1.with_user(self.bob).write({"parent_ids": [(3, self.asm_v1.id)]})
        with self.assertRaises(AccessError):
            as_bob.write({"child_ids": [(4, self.asm_v1.id)]})
        self._next_rpc()
        self.assertEqual(self.asm_v1.child_ids, self.part_v1)

    def test_committing_node_is_fixed(self):
        with self.assertRaises(AccessError):
            self.part_v1.with_user(self.bob).write({"node_id": self.other_node.id})

    def test_users_cannot_delete_vault_records(self):
        for record in (self.part, self.part_v1, self.part_v1.version_property_ids, self.folder):
            with self.assertRaises(AccessError):
                record.with_user(self.bob).unlink()

    def test_permanent_delete_by_a_user_leaves_everything_intact(self):
        """The client's PermanentDeleteEntry steps, in its order, by a regular user."""
        bob = self.bob
        steps = [
            lambda: self.part_v1.version_property_ids.with_user(bob).unlink(),
            lambda: self.part.version_ids.with_user(bob).write({"parent_ids": [(5, 0, 0)], "child_ids": [(5, 0, 0)]}),
            lambda: self.part.version_ids.with_user(bob).unlink(),
            lambda: self.part.with_user(bob).unlink(),
        ]
        for step in steps:
            with self.assertRaises(AccessError):
                step()
            self._next_rpc()
        self.assertTrue(self.part.exists())
        self.assertEqual(self.part_v1.parent_ids, self.asm_v1)
        self.assertTrue(self.part_v1.version_property_ids)

    # ------------------------------------------------------------ server functions

    def test_dependency_walk_cannot_rewrite_another_nodes_list(self):
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.bob).get_recursive_dependency_entries(
                [self.asm_v1.id], self.other_node.id, True)
        self._next_rpc()
        self.assertFalse(self.other_node.node_latest_ids)

    def test_domain_search_secret_oracle_blocked_for_users_and_viewers(self):
        viewer = self._create_viewer("hp_atk_viewer_dom")
        pdm_admin = self._create_pdm_admin("hp_atk_admin_dom")
        admin_entry = self.env["hp.entry"].with_user(pdm_admin).create(
            {"name": "admin_owned.txt", "dir_id": self.folder.id}
        )
        admin_ver = self.env["hp.version"].with_user(pdm_admin).create(
            {"entry_id": admin_entry.id, "file_contents": b64(b"adm")}
        )
        self.env["hp.version"].with_user(pdm_admin).checkout_entry(admin_ver.id, self.node.id)
        self._next_rpc()

        forbidden_domains = [
            [("create_uid.password", "!=", "")],
            [("write_uid.password", "!=", "")],
            [("checkout_user.password", "!=", "")],
            [("create_uid.new_password", "!=", "")],
            [("create_uid.totp_secret", "!=", False)],
            [("create_uid.totp_enabled", "=", True)],
            [("create_uid.totp_trusted_device_ids", "!=", False)],
            [("create_uid.api_key_ids", "!=", False)],
            [("create_uid.api_key_ids.name", "ilike", "")],
            [("create_uid.oauth_access_token", "!=", False)],
            [("create_uid.groups_id.users.password", "!=", "")],
            [("create_uid.partner_id.user_ids.password", "!=", "")],
            [("create_uid.log_ids", "!=", False)],
            [("latest_version_id.checkout_user.password", "!=", "")],
            ["|", ("id", "=", 0), ("create_uid.password", "!=", "")],
            ["&", (0, "=", 1), ("create_uid.password", "!=", "")],
            ["!", ("create_uid.totp_secret", "!=", False)],
        ]

        for actor in (self.bob, viewer):
            Entry = self.env["hp.entry"].with_user(actor)
            Settings = self.env["hp.settings"].with_user(actor)
            Version = self.env["hp.version"].with_user(actor)
            Users = self.env["res.users"].with_user(actor)

            for dom in forbidden_domains:
                with self.assertRaises(AccessError, msg=f"search {dom!r}"):
                    Entry.search(dom)
                with self.assertRaises(AccessError, msg=f"search_read {dom!r}"):
                    Entry.search_read(dom, ["id"])
                with self.assertRaises(AccessError, msg=f"search_count {dom!r}"):
                    Entry.search_count(dom)
                with self.assertRaises(AccessError, msg=f"read_group {dom!r}"):
                    Entry.read_group(dom, ["id"], ["dir_id"])
                with self.assertRaises(AccessError, msg=f"name_search {dom!r}"):
                    Entry.name_search("", args=dom)
                with self.assertRaises(AccessError, msg=f"smart_read {dom!r}"):
                    Entry.smart_read(dom, None, ["name"])

            # Non-hp.common.model models (hp.settings, hp.upload) and ir.attachment traversal
            with self.assertRaises(AccessError):
                Settings.search([("create_uid.password", "!=", "")])
            with self.assertRaises(AccessError):
                Settings.read_group([("write_uid.totp_secret", "!=", False)], ["id"], ["type"])
            with self.assertRaises(AccessError):
                Version.search([("attachment_id.create_uid.password", "!=", "")])
            with self.assertRaises(AccessError):
                Version.search([("attachment_ids.access_token", "!=", False)])

            # Direct res.users search & read_group oracle vectors
            for udom in (
                [("password", "!=", "")],
                [("totp_secret", "!=", False)],
                [("api_key_ids", "!=", False)],
                [("partner_id.user_ids.password", "!=", "")],
            ):
                with self.assertRaises(AccessError):
                    Users.search(udom)
                with self.assertRaises(AccessError):
                    Users.read_group(udom, ["id"], ["active"])
            with self.assertRaises(AccessError):
                Users.read_group([], ["id"], ["password"])
            for bad_agg in (
                ["x:max(oauth_access_token) "],
                ["x:array_agg(oauth_access_token)foo"],
                ["x:max(signature) "],
                [" x:max(oauth_access_token)"],
            ):
                with self.assertRaises(AccessError, msg=f"Users.read_group {bad_agg!r}"):
                    Users.read_group([], bad_agg, ["active"])
                if hasattr(Users, "web_read_group"):
                    with self.assertRaises(AccessError, msg=f"Users.web_read_group {bad_agg!r}"):
                        Users.web_read_group(domain=[], fields=bad_agg, groupby=["active"])
            for malformed_fields in (["x:max(id) "], ["bad spec!"], [123], "id"):
                with self.assertRaises(UserError, msg=f"Users.read_group malformed fields={malformed_fields!r}"):
                    Users.read_group([], malformed_fields, ["active"])
            with self.assertRaises(UserError):
                Users.read_group([], ["id"], 123)
            with self.assertRaises(UserError):
                Users.read_group([], ["id"], ["active"], orderby=True)

            # smart_read / related_browse field-path traversal
            for path in (
                "create_uid.password",
                "write_uid.groups_id.users.password",
                "create_uid.totp_secret",
                "create_uid.api_key_ids",
            ):
                with self.assertRaises(AccessError, msg=f"smart_read field {path}"):
                    Entry.smart_read([("id", "=", admin_entry.id)], None, ["name", path])
            with self.assertRaises(AccessError):
                Entry.related_browse([admin_entry.id], "create_uid", ["password"])
            with self.assertRaises(AccessError):
                Entry.related_browse([admin_entry.id], "create_uid", ["login"])
            with self.assertRaises(AccessError):
                Entry.related_browse([admin_entry.id], "create_uid", None)
            with self.assertRaises(AccessError):
                Entry.related_browse([admin_entry.id], "create_uid", [])

            # Direct res.users cross-user reads and login enumeration are blocked
            with self.assertRaises(AccessError):
                Users.browse(pdm_admin.id).read(["login", "groups_id", "login_date", "partner_id", "signature"])
            with self.assertRaises(AccessError):
                Users.browse(pdm_admin.id).read([])
            with self.assertRaises(AccessError):
                Users.search_read([], ["name", "login"])
            with self.assertRaises(AccessError):
                Users.search([("login", "=", pdm_admin.login)])

            # Legitimate safe queries MUST still succeed
            self.assertTrue(Entry.search([("create_uid", "=", pdm_admin.id), ("id", "=", admin_entry.id)]))
            self.assertTrue(Entry.search([("create_uid.name", "=", pdm_admin.name), ("id", "=", admin_entry.id)]))
            self.assertTrue(Entry.search([("checkout_user", "=", pdm_admin.id), ("id", "=", admin_entry.id)]))
            self.assertTrue(Entry.smart_read([("id", "=", admin_entry.id)], None, ["name", "create_uid.name"]))
            self.assertTrue(Users.search_read([], ["name", "active"]))
            self.assertTrue(Users.browse(actor.id).read(["name", "login", "email", "signature", "login_date", "active", "company_id"]))
            self.assertTrue(Users.search([("name", "=", pdm_admin.name)]))

        # hp.upload (group_pdm_user has ACL; viewer does not)
        UploadBob = self.env["hp.upload"].with_user(self.bob)
        up = UploadBob.upload_begin(3, "a" * 40)
        with self.assertRaises(AccessError):
            UploadBob.search([("create_uid.password", "!=", "")])
        with self.assertRaises(AccessError):
            UploadBob.search([("token", "!=", "")])
        with self.assertRaises(AccessError):
            UploadBob.browse(up["id"]).read(["token"])
        for bad_up_agg in (["x:max(token) "], ["x:array_agg(token)anything"]):
            with self.assertRaises(AccessError, msg=f"UploadBob.read_group {bad_up_agg!r}"):
                UploadBob.read_group([], bad_up_agg, ["state"])
            if hasattr(UploadBob, "web_read_group"):
                with self.assertRaises(AccessError, msg=f"UploadBob.web_read_group {bad_up_agg!r}"):
                    UploadBob.web_read_group(domain=[], fields=bad_up_agg, groupby=["state"])

        # Admins still succeed
        self.assertTrue(self.env["hp.entry"].with_user(pdm_admin).search([("create_uid.name", "=", pdm_admin.name)]))

    # ------------------------------------------------------------ access groups

    def test_cannot_read_someone_elses_staged_rows(self):
        alices = self._commit(self.alice)
        row = self._stage(self.alice, alices, "hp.entry", {"name": "secret.txt", "dir_id": self.folder.id})
        self._next_rpc()
        Staged = self.env["hp.record.staged"].with_user(self.bob)
        self.assertFalse(Staged.search([("id", "=", row.id)]))
        with self.assertRaises(AccessError):
            Staged.browse(row.id).read(["payload"])
        self.assertTrue(self.env["hp.record.staged"].with_user(self.alice).search([("id", "=", row.id)]))

    def test_administrator_reads_every_staged_row(self):
        admin = self.env["res.users"].with_context(no_reset_password=True).create(
            {"name": "Admin Attack", "login": "hp_atk_admin", "groups_id": [(6, 0, self.env.ref("hackpdm.group_pdm_admin").ids)]})
        row = self._stage(self.alice, self._commit(self.alice), "hp.entry", {"name": "a.txt", "dir_id": self.folder.id})
        self._next_rpc()
        self.assertTrue(self.env["hp.record.staged"].with_user(admin).search([("id", "=", row.id)]))

    def test_viewer_reads_but_cannot_check_out_or_commit(self):
        viewer = self.env["res.users"].with_context(no_reset_password=True).create(
            {"name": "Viewer Attack", "login": "hp_atk_viewer", "groups_id": [(6, 0, self.env.ref("hackpdm.group_pdm_viewer").ids)]})
        self.assertEqual(self.env["hp.entry"].with_user(viewer).browse(self.part.id).name, "part.sldprt")
        self.env["hp.node"].with_user(viewer).create({"name": "hp-atk-viewer-node"})
        with self.assertRaises(AccessError):
            self._checkout(viewer, self.part_v1)
        with self.assertRaises(AccessError):
            self._commit(viewer)
        with self.assertRaises(AccessError):
            self.env["hp.entry"].with_user(viewer).create({"name": "v.txt", "dir_id": self.folder.id})

    def test_regular_user_cannot_modify_settings_and_test_model_excluded(self):
        self.assertFalse(self.alice.has_group("hackpdm.group_pdm_admin"))
        self.assertNotIn("hp.test", self.env)
        with self.assertRaises(AccessError):
            self.env["hp.settings"].with_user(self.alice).create({"name": "rogue", "type": "char"})

    def test_settings_administrators_are_pdm_administrators(self):
        self.assertTrue(self.env.ref("base.user_admin").has_group("hackpdm.group_pdm_admin"))

    def test_new_internal_users_start_as_engineers(self):
        user = self.env["res.users"].with_context(no_reset_password=True).create({"name": "Fresh", "login": "hp_atk_fresh"})
        self.assertTrue(user.has_group("hackpdm.group_pdm_user"))
        self.assertFalse(user.has_group("hackpdm.group_pdm_admin"))

    # ------------------------------------------------------------ M1 security hardening tests

    def _create_pdm_admin(self, login="hp_atk_pdm_admin_only"):
        return self.env["res.users"].with_context(no_reset_password=True).create({
            "name": "PDM Admin Attack",
            "login": login,
            "groups_id": [(6, 0, [self.env.ref("base.group_user").id, self.env.ref("hackpdm.group_pdm_admin").id])],
        })

    def _create_viewer(self, login="hp_atk_viewer_sec"):
        return self.env["res.users"].with_context(no_reset_password=True).create({
            "name": "Viewer Security",
            "login": login,
            "groups_id": [(6, 0, self.env.ref("hackpdm.group_pdm_viewer").ids)],
        })

    def test_version_create_requires_valid_entry_and_blocks_immutable_fields(self):
        VersionBob = self.env["hp.version"].with_user(self.bob)
        for bad_entry in (False, None, True, "1", 0, -5, 999999999):
            with self.assertRaises(UserError):
                VersionBob.create({"entry_id": bad_entry, "file_contents": b64(b"x")})

        new_entry = self.env["hp.entry"].with_user(self.bob).create({"name": "forbid.txt", "dir_id": self.folder.id})
        for field_vals in (
            {"parent_ids": [(4, self.asm_v1.id)]},
            {"child_ids": [(4, self.part_v1.id)]},
            {"node_latest_ids": [(4, self.node.id)]},
            {"release_id": 1},
            {"attachment_id": 1},
            {"version_property_ids": [(0, 0, {"prop_id": self.prop.id, "text_value": "bad"})]},
        ):
            payload = {"entry_id": new_entry.id, "file_contents": b64(b"data")}
            payload.update(field_vals)
            with self.assertRaises(AccessError):
                VersionBob.create(payload)

        self._next_rpc()
        self.assertEqual(self.asm_v1.child_ids, self.part_v1)

        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_ver")
        admin_entry = self.env["hp.entry"].with_user(pdm_admin).create({"name": "adm_ver.txt", "dir_id": self.folder.id})
        adm_ver = self.env["hp.version"].with_user(pdm_admin).create({
            "entry_id": admin_entry.id,
            "file_contents": b64(b"admin"),
            "child_ids": [(4, self.part_v1.id)],
        })
        self.assertEqual(adm_ver.child_ids, self.part_v1)

    def test_version_create_validates_preview_image_and_clears_prior_checkout(self):
        import base64 as _b64
        tiny_png = _b64.b64decode(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2f8AAAAASUVORK5CYII="
        )
        entry = self.env["hp.entry"].with_user(self.alice).create({"name": "prev_create.txt", "dir_id": self.folder.id})
        VersionAlice = self.env["hp.version"].with_user(self.alice)
        with self.assertRaises(ValidationError):
            VersionAlice.create({"entry_id": entry.id, "file_contents": b64(b"x"), "preview_image": b64(b"not an image")})
        with self.assertRaises(ValidationError):
            oversized = b"\x89PNG\r\n\x1a\n" + (b"\x00" * (4 * 1024 * 1024))
            VersionAlice.create({"entry_id": entry.id, "file_contents": b64(b"x"), "preview_image": b64(oversized)})

        v1 = VersionAlice.create({"entry_id": entry.id, "file_contents": b64(b"v1"), "preview_image": b64(tiny_png)})
        self.assertTrue(v1.preview_image)
        self._checkout(self.alice, v1)
        v2 = VersionAlice.create({"entry_id": entry.id, "file_contents": b64(b"v2")})
        self._next_rpc()
        self.assertFalse(v1.checkout_user or v1.checkout_date or v1.checkout_node)
        self.assertFalse(v2.checkout_user)

    def test_version_write_blocks_release_and_node_latest(self):
        rel = self.env["hp.release"].create({"release_version_id": self.part_v1.id})
        with self.assertRaises(AccessError):
            self.part_v1.with_user(self.bob).write({"release_id": rel.id})
        with self.assertRaises(AccessError):
            self.part_v1.with_user(self.bob).write({"node_latest_ids": [(6, 0, [self.node.id])]})

        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_relw")
        self.part_v1.with_user(pdm_admin).write({"release_id": rel.id, "node_latest_ids": [(6, 0, [self.node.id])]})
        self.assertEqual(self.part_v1.release_id, rel)
        self.assertIn(self.node, self.part_v1.node_latest_ids)

    def test_upload_create_cannot_forge_done_state_or_token(self):
        viewer = self._create_viewer("hp_atk_viewer_up")
        forged = {"size": 10, "checksum": "a" * 40, "received": 10, "state": "done", "token": "forged"}
        with self.assertRaises(AccessError):
            self.env["hp.upload"].with_user(self.bob).create(forged)
        with self.assertRaises(AccessError):
            self.env["hp.upload"].with_user(viewer).create(forged)
        with self.assertRaises(AccessError):
            self.env["hp.upload"].with_user(viewer).upload_begin(10, "a" * 40)
        started = self.env["hp.upload"].with_user(self.bob).upload_begin(10, "a" * 40)
        self.assertTrue(started["id"])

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

        for actor in (viewer, self.bob):
            with self.assertRaises(AccessError):
                self.env["hp.type"].with_user(actor).create({"file_ext": "iges"})
            with self.assertRaises(AccessError):
                admin_type.with_user(actor).write({"description": "hacked"})
            with self.assertRaises(AccessError):
                admin_type.with_user(actor).unlink()

            with self.assertRaises(AccessError):
                self.env["hp.property"].with_user(actor).create({"name": "RogueProp"})
            with self.assertRaises(AccessError):
                admin_prop.with_user(actor).write({"name": "Hacked"})
            with self.assertRaises(AccessError):
                admin_prop.with_user(actor).unlink()

            with self.assertRaises(AccessError):
                self.env["hp.category"].with_user(actor).create({"name": "RogueCat"})
            with self.assertRaises(AccessError):
                admin_cat.with_user(actor).write({"name": "Hacked"})
            with self.assertRaises(AccessError):
                admin_cat.with_user(actor).unlink()

            with self.assertRaises(AccessError):
                self.env["hp.category.property"].with_user(actor).create({"cat_id": admin_cat.id, "prop_id": admin_prop.id})
            with self.assertRaises(AccessError):
                admin_cat_prop.with_user(actor).unlink()

            with self.assertRaises(AccessError):
                self.env["hp.release.review"].with_user(actor).create({
                    "review_release_version_id": self.part_v1.id, "reviewed": True, "accepted": True,
                })
            with self.assertRaises(AccessError):
                admin_rev.with_user(actor).write({"accepted": True})
            with self.assertRaises(AccessError):
                admin_rev.with_user(actor).unlink()

            with self.assertRaises(AccessError):
                self.env["hp.release"].with_user(actor).create({"release_version_id": self.part_v1.id})
            with self.assertRaises(AccessError):
                admin_rel.with_user(actor).unlink()

            with self.assertRaises(AccessError):
                self.env["hp.version.property"].with_user(actor).create({
                    "version_id": self.part_v1.id, "prop_id": admin_prop.id, "text_value": "bad",
                })
            with self.assertRaises(AccessError):
                admin_vprop.with_user(actor).write({"text_value": "hacked"})
            with self.assertRaises(AccessError):
                admin_vprop.with_user(actor).unlink()

            # hp.node create rejects node_latest_ids for non-admins, while plain create works
            with self.assertRaises(AccessError):
                self.env["hp.node"].with_user(actor).create({
                    "name": f"bad-node-{actor.id}", "node_latest_ids": [(6, 0, [self.part_v1.id])],
                })
            ok_node = self.env["hp.node"].with_user(actor).create({"name": f"ok-node-{actor.id}"})
            self.assertTrue(ok_node.exists())

        # PDM admin without base.group_system succeeds
        t2 = self.env["hp.type"].with_user(pdm_admin).create({"file_ext": "dxf"})
        t2.with_user(pdm_admin).write({"description": "DXF"})
        t2.with_user(pdm_admin).unlink()

    def test_stageable_blocks_admin_and_review_models(self):
        commit = self._commit(self.bob)
        for model_name in (
            "hp.settings",
            "hp.release.review",
            "hp.release",
            "hp.type",
            "hp.property",
            "hp.category",
            "hp.category.property",
            "hp.entry.name.filter",
        ):
            with self.assertRaises(UserError, msg=model_name):
                self._stage(self.bob, commit, model_name, {"name": "blocked"})

    def test_entry_create_and_write_enforce_dir_and_name_filters(self):
        self.env["hp.entry.name.filter"].create({"name_proto": "~$*", "name_regex": r"^~\$", "description": "Lock"})
        deleted_dir = self.env["hp.directory"].create({"name": "hp_atk_deleted_dir", "deleted": True})
        EntryBob = self.env["hp.entry"].with_user(self.bob)

        for bad_dir in (False, None, True, 999999999, deleted_dir.id):
            with self.assertRaises(UserError):
                EntryBob.create({"name": "ok.txt", "dir_id": bad_dir})

        with self.assertRaises(UserError):
            EntryBob.create({"name": "~$lock.sldprt", "dir_id": self.folder.id})

        good = EntryBob.create({"name": "rename_me.txt", "dir_id": self.folder.id})
        with self.assertRaises(UserError):
            good.write({"name": "~$rename_me.txt"})
        with self.assertRaises(UserError):
            good.write({"dir_id": deleted_dir.id})
        with self.assertRaises(UserError):
            good.write({"dir_id": 999999999})
        good.write({"deleted": True})
        self.assertTrue(good.deleted)

    def test_pdm_commit_isolation_rule(self):
        viewer = self._create_viewer("hp_atk_viewer_commit")
        pdm_admin = self._create_pdm_admin("hp_atk_pdm_admin_commit")
        alices = self._commit(self.alice)
        self._next_rpc()

        self.assertFalse(self.env["hp.pdm.commit"].with_user(self.bob).search([("id", "=", alices.id)]))
        self.assertFalse(self.env["hp.pdm.commit"].with_user(viewer).search([("id", "=", alices.id)]))
        with self.assertRaises(AccessError):
            self.env["hp.pdm.commit"].with_user(self.bob).browse(alices.id).read(["name"])
        with self.assertRaises(AccessError):
            self.env["hp.pdm.commit"].with_user(self.bob).start_commit([alices.id])
        with self.assertRaises(AccessError):
            self.env["hp.pdm.commit"].with_user(self.bob).clear_commit(alices.id)
        self.assertTrue(self.env["hp.pdm.commit"].with_user(pdm_admin).search([("id", "=", alices.id)]))

    def test_settings_restrict_types_and_properties_server_enforcement(self):
        restrict_types = self.env.ref("hackpdm.hp_settings_restrict_types")
        restrict_props = self.env.ref("hackpdm.hp_settings_restrict_properties")
        restrict_types.write({"bool_value": True})
        restrict_props.write({"bool_value": True})

        with self.assertRaises(UserError):
            self.env["hp.entry"].with_user(self.bob).create({"name": "malware.exe", "dir_id": self.folder.id})
        with self.assertRaises(UserError):
            self.env["hp.entry"].with_user(self.bob).create({"name": "noext", "dir_id": self.folder.id})

        commit = self._commit(self.bob)
        self._stage(self.bob, commit, "hp.entry", {"name": "bad.exe", "dir_id": self.folder.id})
        self.assertTrue(self._run(self.bob, commit)["errored"])

        # Inactive or missing property rejected when restrict_properties=True
        inactive_prop = self.env["hp.property"].create({"name": "ArchivedProp", "prop_type": "text", "active": False})
        for bad_prop in (999999999, inactive_prop.id):
            c2 = self._commit(self.bob)
            erow = self._stage(self.bob, c2, "hp.entry", {"name": f"prop_{bad_prop}.txt", "dir_id": self.folder.id})
            vrow = self._stage(self.bob, c2, "hp.version", {"entry_id": erow.id, "file_contents": b64(b"x")})
            self._stage(self.bob, c2, "hp.version.property", {"version_id": vrow.id, "prop_id": bad_prop, "text_value": "v"})
            res = self._run(self.bob, c2)
            self.assertTrue(res["errored"])
            self.assertIn("restrict_properties", res["message_exception"])

        # Disabling restrict_types allows .exe
        restrict_types.write({"bool_value": False})
        exe_entry = self.env["hp.entry"].with_user(self.bob).create({"name": "allowed_now.exe", "dir_id": self.folder.id})
        self.assertTrue(exe_entry.exists())
        restrict_types.write({"bool_value": True})

    def test_rpc_input_validation_on_read_and_directory_and_permanent_delete(self):
        EntryBob = self.env["hp.entry"].with_user(self.bob)
        with self.assertRaises(UserError):
            EntryBob.related_browse([self.part.id], "name", ["id"])
        with self.assertRaises(UserError):
            EntryBob.smart_read([("id", "=", self.part.id)], None, ["name.id"])
        with self.assertRaises(UserError):
            EntryBob.smart_read([("id", "=", self.part.id)], None, "name")
        with self.assertRaises(UserError):
            EntryBob.fast_read([True], ["name"])

        DirBob = self.env["hp.directory"].with_user(self.bob)
        with self.assertRaises(UserError):
            DirBob.get_entries("bad")
        with self.assertRaises(UserError):
            DirBob.get_children_directories_by_id("bad", False)
        self.assertEqual(DirBob.get_children_directories_by_id(999999999, False), {})

        with self.assertRaises(UserError):
            self.env["hp.entry"].permanent_delete("bad")
        with self.assertRaises(UserError):
            self.env["hp.entry"].permanent_delete([True])

    def test_cannot_checkout_historical_version_to_dos_commits(self):
        EntryAlice = self.env["hp.entry"].with_user(self.alice)
        VersionAlice = self.env["hp.version"].with_user(self.alice)
        dos_entry = EntryAlice.create({"name": "dos.txt", "dir_id": self.folder.id})
        v1 = VersionAlice.create({"entry_id": dos_entry.id, "file_contents": b64(b"v1"), "node_id": self.node.id})
        self._checkout(self.alice, v1)
        v2 = VersionAlice.create({"entry_id": dos_entry.id, "file_contents": b64(b"v2"), "node_id": self.node.id})
        self._next_rpc()
        self.assertFalse(v1.checkout_user)

        # Neither bob nor alice may directly write checkout fields onto historical version v1
        with self.assertRaises(UserError):
            v1.with_user(self.bob).write({"checkout_user": self.bob.id, "checkout_node": self.other_node.id})
        with self.assertRaises(UserError):
            v1.with_user(self.bob).write({"checkout_date": "2030-01-01 00:00:00"})
        with self.assertRaises(UserError):
            v1.with_user(self.alice).write({"checkout_user": self.alice.id})

        # Alice checks out v2, bob cannot hijack v2, and alice can commit v3 and v4 cleanly
        self.assertTrue(VersionAlice.checkout_entry(v2.id, self.node.id))
        self._next_rpc()
        with self.assertRaises(UserError):
            v2.with_user(self.bob).write({"checkout_user": self.bob.id})
        v3 = VersionAlice.create({"entry_id": dos_entry.id, "file_contents": b64(b"v3"), "node_id": self.node.id})
        self._next_rpc()
        self.assertFalse(v2.checkout_user)

        self.assertTrue(VersionAlice.checkout_entry(v3.id, self.node.id))
        self._next_rpc()
        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.version", self._new_version_payload(dos_entry, b"v4"))
        res = self._run(self.alice, commit)
        self.assertTrue(res["committed"], res["message_exception"])
        self.assertFalse(v3.checkout_user)

        # Non-admins cannot batch multiple versions for the same entry in one create() call
        batch_entry = EntryAlice.create({"name": "batch_dos.txt", "dir_id": self.folder.id})
        with self.assertRaises(UserError):
            VersionAlice.create([
                {"entry_id": batch_entry.id, "file_contents": b64(b"1")},
                {"entry_id": batch_entry.id, "file_contents": b64(b"2")},
            ])

    def test_malformed_rpc_args_reject_bools_and_bad_types(self):
        CommitAlice = self.env["hp.pdm.commit"].with_user(self.alice)
        for bad in ([], "bad", True, False, [True], 0, -1, ["bad"]):
            with self.assertRaises(UserError, msg=f"clear_commit({bad!r})"):
                CommitAlice.clear_commit(bad)
            with self.assertRaises(UserError, msg=f"start_commit({bad!r})"):
                CommitAlice.start_commit(bad)

        VersionAlice = self.env["hp.version"].with_user(self.alice)
        for args in (
            (True, True),
            (self.part_v1.id, True),
            (False, self.node.id),
            (0, self.node.id),
            (self.part_v1.id, 0),
            (self.part_v1.id, ""),
        ):
            with self.assertRaises(UserError, msg=f"checkout_entry{args!r}"):
                VersionAlice.checkout_entry(*args)

        for args in (
            (self.part_v1.id, True, 10),
            (self.part_v1.id, 0, True),
            (True, 0, 10),
            (self.part_v1.id, 0, 0),
        ):
            with self.assertRaises(UserError, msg=f"read_contents{args!r}"):
                VersionAlice.read_contents(*args)

        EntryAlice = self.env["hp.entry"].with_user(self.alice)
        for args in (
            ([self.part.id], "both", True, 10),
            ([self.part.id], "both", 10, True),
            ([self.part.id], "both", True, True),
        ):
            with self.assertRaises(UserError, msg=f"dependency_graph{args!r}"):
                EntryAlice.dependency_graph(*args)

        UploadAlice = self.env["hp.upload"].with_user(self.alice)
        with self.assertRaises(UserError):
            UploadAlice.upload_begin(True, "a" * 40)
        up_id = UploadAlice.upload_begin(10, "a" * 40)["id"]
        for args in ((up_id, True, ""), (up_id, False, ""), (True, 0, ""), (0, 0, "")):
            with self.assertRaises(UserError, msg=f"upload_chunk{args!r}"):
                UploadAlice.upload_chunk(*args)
        for bad_up in (True, False, 0, -1, "bad"):
            with self.assertRaises(UserError, msg=f"upload_finish({bad_up!r})"):
                UploadAlice.upload_finish(bad_up)

        StagedAlice = self.env["hp.record.staged"].with_user(self.alice)
        for bad_commit in (True, False, 0, -1, "bad"):
            with self.assertRaises(UserError, msg=f"staged committing_id={bad_commit!r}"):
                StagedAlice.create([{"committing_id": bad_commit, "target_model": "hp.version", "payload": {}}])
        valid_commit = self._commit(self.alice)
        staged_ok = StagedAlice.create([{"committing_id": valid_commit.id, "target_model": "hp.version", "payload": {"entry_id": self.part.id}}])
        for bad_commit in (True, "bad"):
            with self.assertRaises(UserError, msg=f"staged write committing_id={bad_commit!r}"):
                staged_ok.write({"committing_id": bad_commit})

        # Explorer 2 bad-type/bool guards across hp.upload, hp.entry, hp.record.staged, smart_read, hp.version, hp.settings
        for bad_csum in (True, 123, ["abc"], False, None):
            with self.assertRaises(UserError, msg=f"upload_begin checksum={bad_csum!r}"):
                UploadAlice.upload_begin(10, bad_csum)
        for bad_data in (True, False, None, 123, ["abc"]):
            with self.assertRaises(UserError, msg=f"upload_chunk data={bad_data!r}"):
                UploadAlice.upload_chunk(up_id, 0, bad_data)
        with self.assertRaises(UserError):
            UploadAlice.upload_chunk(up_id, 999, True)

        self.env["hp.entry.name.filter"].create({"name_proto": "~$*", "name_regex": r"^~\$", "description": "Lock"})
        restrict_types = self.env.ref("hackpdm.hp_settings_restrict_types")
        for rt_val in (True, False):
            restrict_types.write({"bool_value": rt_val})
            for bad_name in (True, 123, False, None, ["x"]):
                with self.assertRaises(UserError, msg=f"entry create name={bad_name!r} rt={rt_val}"):
                    EntryAlice.create({"name": bad_name, "dir_id": self.folder.id})
                with self.assertRaises(UserError, msg=f"entry write name={bad_name!r} rt={rt_val}"):
                    self.part.with_user(self.alice).write({"name": bad_name})
            for bad_type in (True, "bad", 999999999):
                with self.assertRaises(UserError, msg=f"entry create type_id={bad_type!r} rt={rt_val}"):
                    EntryAlice.create({"name": "badtype.txt", "dir_id": self.folder.id, "type_id": bad_type})
                with self.assertRaises(UserError, msg=f"entry write type_id={bad_type!r} rt={rt_val}"):
                    self.part.with_user(self.alice).write({"type_id": bad_type})

        for bad_model in (["hp.entry"], {"m": 1}, True, 123):
            with self.assertRaises(UserError, msg=f"staged create target_model={bad_model!r}"):
                StagedAlice.create([{"committing_id": valid_commit.id, "target_model": bad_model, "payload": {}}])
            with self.assertRaises(UserError, msg=f"staged write target_model={bad_model!r}"):
                staged_ok.write({"target_model": bad_model})
        for bad_payload in (True, 123, ["x"]):
            with self.assertRaises(UserError, msg=f"staged create payload={bad_payload!r}"):
                StagedAlice.create([{"committing_id": valid_commit.id, "target_model": "hp.version", "payload": bad_payload}])
            with self.assertRaises(UserError, msg=f"staged write payload={bad_payload!r}"):
                staged_ok.write({"payload": bad_payload})

        for bad_dom in ([123], [True], ["bad"], ["&"], [("name",)], [("no_such_field", "=", 1)], [("id", "=", "not_an_int")]):
            with self.assertRaises(UserError, msg=f"smart_read domain={bad_dom!r}"):
                EntryAlice.smart_read(bad_dom, None, ["name"])

        with self.assertRaises(UserError):
            VersionAlice.create([123])
        with self.assertRaises(UserError):
            self.env["hp.node"].with_user(self.alice).create([123])

        type_test_entry = EntryAlice.create({"name": "ver_bad_types.txt", "dir_id": self.folder.id})
        with self.assertRaises(UserError):
            VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": True})
        with self.assertRaises(UserError):
            VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": "not-base64!"})
        with self.assertRaises(UserError):
            VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": b64(b"ok"), "node_id": True})
        with self.assertRaises(UserError):
            VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": b64(b"ok"), "node_id": 999999999})
        ver_ok = VersionAlice.create({"entry_id": type_test_entry.id, "file_contents": b64(b"ok")})
        with self.assertRaises(UserError):
            ver_ok.write({"checkout_user": self.alice.id, "checkout_node": True})
        with self.assertRaises(UserError):
            ver_ok.write({"checkout_user": self.alice.id, "checkout_node": 999999999})

        with self.assertRaises(UserError):
            self.env["hp.settings"].with_user(self.alice).get_bool(True)
        with self.assertRaises(UserError):
            self.env["hp.settings"].with_user(self.alice).get_bool([1])

    def test_directory_create_and_write_enforce_parent_and_deleted_invariants(self):
        deleted_dir = self.env["hp.directory"].create({"name": "hp_atk_del_parent", "deleted": True})
        DirBob = self.env["hp.directory"].with_user(self.bob)

        for bad_parent in (False, None, True, 0, -1, "bad", 999999999, deleted_dir.id):
            with self.assertRaises(UserError, msg=f"dir create parent_id={bad_parent!r}"):
                DirBob.create({"name": f"bad_{type(bad_parent).__name__}", "parent_id": bad_parent})
        with self.assertRaises(UserError):
            DirBob.create({"name": "pre_deleted", "parent_id": self.folder.id, "deleted": True})
        for bad_name in (True, 123, False, None):
            with self.assertRaises(UserError, msg=f"dir create name={bad_name!r}"):
                DirBob.create({"name": bad_name, "parent_id": self.folder.id})

        # Same invariants enforced through hp.pdm.commit
        for idx, payload in enumerate([
            {"name": "staged_rootless"},
            {"name": "staged_del_parent", "parent_id": deleted_dir.id},
            {"name": "staged_pre_deleted", "parent_id": self.folder.id, "deleted": True},
            {"name": True, "parent_id": self.folder.id},
        ]):
            commit = self._commit(self.bob)
            self._stage(self.bob, commit, "hp.directory", payload)
            res = self._run(self.bob, commit)
            self.assertTrue(res["errored"], f"staged hp.directory payload {payload!r} was not refused")

        # Write ACL blocks non-admins; admin write validates parent_id and name
        legit = DirBob.create({"name": "legit_sub", "parent_id": self.folder.id, "deleted": False})
        self.assertTrue(legit.exists())
        self._next_rpc()
        with self.assertRaises(AccessError):
            legit.with_user(self.bob).write({"name": "renamed"})
        with self.assertRaises(UserError):
            legit.write({"parent_id": deleted_dir.id})
        with self.assertRaises(UserError):
            legit.write({"parent_id": True})
        with self.assertRaises(UserError):
            legit.write({"name": True})

    def test_related_browse_empty_fields_list_blocked_on_res_users(self):
        viewer = self._create_viewer("hp_atk_viewer_rb_empty")
        admin_entry = self.env["hp.entry"].create({"name": "rb_empty_target.txt", "dir_id": self.folder.id})
        self.env["hp.version"].create({"entry_id": admin_entry.id, "file_contents": b64(b"rb")})
        self._next_rpc()
        for actor in (viewer, self.bob):
            EntryActor = self.env["hp.entry"].with_user(actor)
            with self.assertRaises(AccessError):
                EntryActor.related_browse([admin_entry.id], "create_uid", [])
            with self.assertRaises(AccessError):
                self.env["hp.version"].with_user(actor).related_browse(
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
            Users = self.env["res.users"].with_user(actor)
            with self.assertRaises(AccessError):
                Users.browse(pdm_admin.id).read(["login", "groups_id", "login_date", "partner_id", "signature"])
            with self.assertRaises(AccessError):
                Users.browse(pdm_admin.id).read([])
            with self.assertRaises(AccessError):
                Users.browse(pdm_admin.id).read(None)
            safe_rows = Users.browse(pdm_admin.id).read(["name", "active"])
            self.assertEqual(len(safe_rows), 1)
            self.assertEqual(safe_rows[0]["name"], pdm_admin.name)
            own_rows = Users.browse(actor.id).read(["name", "login", "active"])
            self.assertEqual(own_rows[0]["login"], actor.login)

    def test_version_create_refreshes_entry_cache_after_lock(self):
        entry = self.env["hp.entry"].with_user(self.alice).create({"name": "race_cache.txt", "dir_id": self.folder.id})
        # Warm ORM cache on entry.version_ids as empty before a racing transaction commits v1
        entry_bob = self.env["hp.entry"].with_user(self.bob).browse(entry.id)
        self.assertFalse(entry_bob.version_ids)
        self.env.flush_all()
        self.env.cr.execute(
            "INSERT INTO hp_version (entry_id, create_uid, write_uid, create_date, write_date) "
            "VALUES (%s, %s, %s, now(), now())",
            (entry.id, self.alice.id, self.alice.id),
        )
        # Without cache invalidation after FOR UPDATE, Bob's create() would see stale empty version_ids
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.bob).create(
                {"entry_id": entry.id, "file_contents": b64(b"competing")}
            )

    def test_staged_foreign_commit_id_rejected_and_cannot_spoof_attribution(self):
        alice_commit = self._commit(self.alice)
        bob_commit = self._commit(self.bob)
        self._next_rpc()

        StagedAlice = self.env["hp.record.staged"].with_user(self.alice)
        # Non-admin cannot create a staged row pointing commit_id at another user's commit
        with self.assertRaises(AccessError):
            StagedAlice.create({
                "committing_id": alice_commit.id,
                "commit_id": bob_commit.id,
                "target_model": "hp.entry",
                "payload": {"name": "spoofed_create.txt", "dir_id": self.folder.id},
            })

        # Non-admin cannot write commit_id to another user's commit after creation
        own_row = StagedAlice.create({
            "committing_id": alice_commit.id,
            "commit_id": alice_commit.id,
            "target_model": "hp.entry",
            "payload": {"name": "honest_attr.txt", "dir_id": self.folder.id, "commit_id": bob_commit.id},
        })
        with self.assertRaises(AccessError):
            own_row.write({"commit_id": bob_commit.id})

        # Even if payload carried a foreign commit_id (or an admin staged mismatched commit_id),
        # start_commit always forces commit_id = self.id on created records.
        own_row.sudo().write({"commit_id": bob_commit.id})
        v_row = StagedAlice.create({
            "committing_id": alice_commit.id,
            "commit_id": alice_commit.id,
            "target_model": "hp.version",
            "payload": {"entry_id": own_row.id, "file_contents": b64(b"attr"), "commit_id": bob_commit.id},
        })
        self.assertTrue(v_row.exists())
        res = self._run(self.alice, alice_commit)
        self.assertTrue(res["committed"], res.get("message_exception"))

        created_entry = self.env["hp.entry"].search([("name", "=", "honest_attr.txt"), ("dir_id", "=", self.folder.id)])
        self.assertEqual(len(created_entry), 1)
        self.assertEqual(created_entry.commit_id, alice_commit)
        self.assertEqual(created_entry.latest_version_id.commit_id, alice_commit)

    def test_res_users_read_group_and_search_login_blocked(self):
        viewer = self._create_viewer("hp_atk_viewer_enum")
        target = self._create_user("Distinct Target Name", "hp_atk_secret_login_xyz")
        self._next_rpc()

        for actor in (viewer, self.bob):
            Users = self.env["res.users"].with_user(actor)
            for domain in (
                [("login", "=", target.login)],
                [("login", "ilike", "hp_atk_secret")],
                [("email", "ilike", "")],
                [("partner_id", "!=", False)],
                [("login_date", "!=", False)],
                [("signature", "!=", False)],
            ):
                with self.assertRaises(AccessError, msg=f"search {domain!r}"):
                    Users.search(domain)
                with self.assertRaises(AccessError, msg=f"search_read {domain!r}"):
                    Users.search_read(domain, ["id", "name"])
                with self.assertRaises(AccessError, msg=f"name_search args={domain!r}"):
                    Users.name_search("", args=domain)
                with self.assertRaises(AccessError, msg=f"read_group {domain!r}"):
                    Users.read_group(domain, ["id"], ["active"])

            for grp in ("login", "email", "partner_id", "login_date", "signature"):
                with self.assertRaises(AccessError, msg=f"read_group groupby={grp}"):
                    Users.read_group([], ["id"], [grp])
                if hasattr(Users, "web_read_group"):
                    with self.assertRaises(AccessError, msg=f"web_read_group groupby={grp}"):
                        Users.web_read_group(domain=[], fields=["id"], groupby=[grp])
                with self.assertRaises(AccessError, msg=f"read_group fields={grp}"):
                    Users.read_group([], [grp], ["active"])
                with self.assertRaises(AccessError, msg=f"search order={grp}"):
                    Users.search([], order=grp)
                with self.assertRaises(AccessError, msg=f"read_group orderby={grp}"):
                    Users.read_group([], ["id"], ["active"], orderby=grp)

            # name_search must not match by login
            self.assertEqual(Users.name_search(target.login), [])
            # Safe name / active queries continue to work
            self.assertIn(target.id, Users.search([("name", "=", target.name)]).ids)
            self.assertTrue(Users.read_group([], ["id"], ["active"]))
            self.assertTrue(any(uid == target.id for uid, _ in Users.name_search(target.name)))

    def test_res_users_auto_init_skips_ddl_for_hackpdm_module(self):
        Users = self.env["res.users"]
        with patch.object(type(Users), "_check_removed_columns", side_effect=AssertionError("DDL should not run")) as check_mock:
            Users.with_context(module="hackpdm")._auto_init()
            check_mock.assert_not_called()
        with patch("odoo.models.Model._auto_init", return_value="delegated") as super_auto_init:
            result = Users.with_context(module="base")._auto_init()
            self.assertEqual(result, "delegated")
            super_auto_init.assert_called_once()
