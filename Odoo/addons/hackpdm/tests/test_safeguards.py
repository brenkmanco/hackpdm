"""Server-side safeguards: run with
odoo -d <db> -i hackpdm --test-enable --test-tags /hackpdm --stop-after-init"""
from psycopg2 import IntegrityError

from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tests import tagged
from odoo.tools import mute_logger

from ..models import hp_guard
from .common import HackpdmCase


@tagged("post_install", "-at_install")
class TestSafeguards(HackpdmCase):

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.alice = cls._create_user("Alice Safeguard", "hp_alice")
        cls.bob = cls._create_user("Bob Safeguard", "hp_bob")
        cls.node = cls.env["hp.node"].create({"name": "hp-safeguard-node"})
        cls.folder = cls.env["hp.directory"].create({"name": "hp_safeguard_tests"})
        cls.entry = cls.env["hp.entry"].create({"name": "bracket.sldprt", "dir_id": cls.folder.id})
        cls.version = cls.env["hp.version"].create({"entry_id": cls.entry.id})

    # --- names ------------------------------------------------------------

    def test_name_rules(self):
        for bad in ["", "   ", ".", "..", "a/b", "..\\..\\evil.dll", "x:y", "what?", "tab\there",
                    "trailing.", "trailing ", "CON", "nul.txt", "Com1.sldprt", "a" * 256]:
            self.assertTrue(hp_guard.name_problem(bad), f"{bad!r} should be refused")
        for good in ["bracket.sldprt", "Plate (rev 2).SLDDRW", "COM10", ".hidden", "ünïcode.txt"]:
            self.assertIsNone(hp_guard.name_problem(good), f"{good!r} should be accepted")

    def test_entry_and_folder_names_are_path_safe(self):
        Entry = self.env["hp.entry"]
        with self.assertRaises(ValidationError):
            Entry.create({"name": "..\\..\\escape.txt", "dir_id": self.folder.id})
        with self.assertRaises(ValidationError):
            Entry.create({"name": "AUX.sldprt", "dir_id": self.folder.id})
        with self.assertRaises(ValidationError):
            self.entry.write({"name": "sub/dir.txt"})
        with self.assertRaises(ValidationError):
            self.env["hp.directory"].create({"name": "..", "parent_id": self.folder.id})

    def test_folder_cannot_be_moved_into_itself(self):
        child = self.env["hp.directory"].create({"name": "child", "parent_id": self.folder.id})
        # Odoo's parent store refuses the loop (UserError "Recursion Detected.")
        with self.assertRaises(UserError):
            self.folder.write({"parent_id": child.id})

    # --- uniqueness -----------------------------------------------------------

    @mute_logger("odoo.sql_db")
    def test_entry_names_unique_per_folder_ignoring_case(self):
        with self.assertRaises(IntegrityError):
            self.env["hp.entry"].create({"name": "BRACKET.SLDPRT", "dir_id": self.folder.id})

    def test_same_name_in_another_folder_is_fine(self):
        other = self.env["hp.directory"].create({"name": "other", "parent_id": self.folder.id})
        self.env["hp.entry"].create({"name": "bracket.sldprt", "dir_id": other.id})

    @mute_logger("odoo.sql_db")
    def test_folder_names_unique_ignoring_case(self):
        self.env["hp.directory"].create({"name": "Parts", "parent_id": self.folder.id})
        with self.assertRaises(IntegrityError):
            self.env["hp.directory"].create({"name": "PARTS", "parent_id": self.folder.id})

    def test_commit_refuses_duplicate_name_ignoring_case(self):
        with self.assertRaises(UserError):
            self.env["hp.pdm.commit"]._validate_entry_payload({"name": "Bracket.SLDPRT", "dir_id": self.folder.id})

    def test_commit_name_check_treats_like_wildcards_literally(self):
        # "_" and "%" are LIKE wildcards: "bracket_sldprt" must not collide with "bracket.sldprt"
        self.env["hp.pdm.commit"]._validate_entry_payload({"name": "bracket_sldprt", "dir_id": self.folder.id})
        self.env["hp.pdm.commit"]._validate_entry_payload({"name": "%.sldprt", "dir_id": self.folder.id})

    # --- checkout -------------------------------------------------------------

    def test_checkout_holder_keeps_control(self):
        self._checkout(self.alice, self.version)
        self.assertEqual(self.entry.checkout_user, self.alice)
        as_bob = self.entry.with_user(self.bob)
        for vals in ({"is_checked_out": False, "checkout_user": False},
                     {"deleted": True},
                     {"name": "renamed.sldprt"}):
            with self.assertRaises(UserError):
                as_bob.write(vals)
        with self.assertRaises(UserError):
            self._checkout(self.bob, self.version)
        # the holder can release it, and an administrator can always step in
        self.entry.with_user(self.alice).write({"is_checked_out": False, "checkout_user": False})
        self._next_rpc()
        self._checkout(self.bob, self.version)
        self.entry.write({"is_checked_out": False, "checkout_user": False})
        self._next_rpc()
        self.assertFalse(self.entry.checkout_user)

    def test_cannot_check_out_in_someone_elses_name(self):
        with self.assertRaises(AccessError):
            self.entry.with_user(self.bob).write({"is_checked_out": True, "checkout_user": self.alice.id})

    def test_deleted_entry_cannot_be_checked_out(self):
        self.entry.write({"deleted": True})
        with self.assertRaises(UserError):
            self._checkout(self.alice, self.version)
        with self.assertRaises(UserError):
            self.entry.with_user(self.alice).write({"is_checked_out": True, "checkout_user": self.alice.id})

    # --- versions -------------------------------------------------------------

    def test_no_new_version_on_entry_checked_out_to_another_user(self):
        self._checkout(self.alice, self.version)
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.bob).create({"entry_id": self.entry.id})
        self.env["hp.version"].with_user(self.alice).create({"entry_id": self.entry.id})

    def test_no_new_version_on_deleted_entry(self):
        self.entry.write({"deleted": True})
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.alice).create({"entry_id": self.entry.id})

    def test_committed_version_is_immutable_for_users(self):
        other = self.env["hp.entry"].create({"name": "plate.sldprt", "dir_id": self.folder.id})
        as_bob = self.version.with_user(self.bob)
        with self.assertRaises(AccessError):
            as_bob.write({"entry_id": other.id})
        with self.assertRaises(AccessError):
            as_bob.write({"file_contents": b"aGVsbG8="})
        # so do its dependency links and the computer that committed it; only an administrator
        # clears the links (the first step of a permanent delete)
        with self.assertRaises(AccessError):
            as_bob.write({"child_ids": [(5, 0, 0)], "parent_ids": [(5, 0, 0)]})
        with self.assertRaises(AccessError):
            as_bob.write({"node_id": self.node.id})
        self.version.write({"child_ids": [(5, 0, 0)], "parent_ids": [(5, 0, 0)]})

    def test_version_cannot_depend_on_itself(self):
        with self.assertRaises(ValidationError):
            self.version.write({"child_ids": [(4, self.version.id)]})

    # --- commits --------------------------------------------------------------

    def test_commit_belongs_to_its_creator(self):
        commit = self.env["hp.pdm.commit"].with_user(self.alice).create({"name": "alice's commit"})
        Commit = self.env["hp.pdm.commit"].with_user(self.bob)
        with self.assertRaises(AccessError):
            Commit.start_commit([commit.id])
        with self.assertRaises(AccessError):
            Commit.clear_commit(commit.id)
        self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])
        self.env["hp.pdm.commit"].with_user(self.alice).clear_commit(commit.id)

    def test_missing_commit_is_reported(self):
        with self.assertRaises(UserError):
            self.env["hp.pdm.commit"].clear_commit(987654321)
        self.assertEqual(self.env["hp.pdm.commit"].start_commit([987654321]), [])

    # --- reads ----------------------------------------------------------------

    def test_smart_read_without_fields_returns_ids(self):
        rows = self.env["hp.entry"].smart_read([("id", "=", self.entry.id)], [], None)
        self.assertEqual(rows, [{"id": self.entry.id}])

    def test_smart_read_rejects_unknown_fields(self):
        with self.assertRaises(UserError):
            self.env["hp.entry"].smart_read([("id", "=", self.entry.id)], [], ["dir_id.no_such_field"])
        with self.assertRaises(UserError):
            self.env["hp.entry"].related_browse([self.entry.id], "no_such_field", ["id"])

    def test_fast_read_goes_through_the_orm(self):
        rows = self.env["hp.entry"].with_user(self.bob).fast_read([self.entry.id], ["name", "deleted", "bogus"])
        self.assertEqual(rows, {str(self.entry.id): {"name": "bracket.sldprt", "deleted": False}})

    # --- maintenance ----------------------------------------------------------

    def test_maintenance_jobs_are_admin_only(self):
        Version = self.env["hp.version"].with_user(self.bob)
        with self.assertRaises(AccessError, msg="cleanup_filestore"):
            Version.cleanup_filestore()

    def test_restore_entry_inside_deleted_directory_rejected(self):
        if not self.env["hp.type"].search([("file_ext", "=ilike", "txt")]):
            self.env["hp.type"].create({"file_ext": "txt", "description": "Text"})
        parent_dir = self.env["hp.directory"].create({"name": "hp_sg_del_parent", "parent_id": self.folder.id})
        child_dir = self.env["hp.directory"].create({"name": "hp_sg_del_child", "parent_id": parent_dir.id})
        ent = self.env["hp.entry"].with_user(self.alice).create({"name": "orphan_restore.txt", "dir_id": child_dir.id})
        ent.with_user(self.alice).write({"deleted": True})
        parent_dir.write({"deleted": True})
        self._next_rpc()

        # Cascading directory soft-delete marks child_dir deleted without forcing ent.deleted on active entries
        self.assertTrue(child_dir.deleted)
        with self.assertRaises(UserError):
            ent.with_user(self.alice).write({"deleted": False})
        with self.assertRaises(UserError):
            child_dir.write({"deleted": False})

        # Non-admin cannot move or restore an entry inside a deleted directory
        with self.assertRaises(UserError):
            ent.with_user(self.alice).write({"deleted": False, "dir_id": self.folder.id})
        self.assertTrue(ent.deleted)
        self.assertEqual(ent.dir_id, child_dir)

        # Administrator restoring while moving to an active directory succeeds
        ent.with_user(self.env.user).write({"deleted": False, "dir_id": self.folder.id})
        self.assertFalse(ent.deleted)
        self.assertEqual(ent.dir_id, self.folder)

    def test_checkout_and_version_create_rejected_inside_deleted_directory(self):
        from .common import b64

        if not self.env["hp.type"].search([("file_ext", "=ilike", "txt")]):
            self.env["hp.type"].create({"file_ext": "txt", "description": "Text"})
        parent_dir = self.env["hp.directory"].create({"name": "hp_sg_del_co_p", "parent_id": self.folder.id})
        child_dir = self.env["hp.directory"].create({"name": "hp_sg_del_co_c", "parent_id": parent_dir.id})
        ent_free = self.env["hp.entry"].with_user(self.alice).create({"name": "del_free.txt", "dir_id": child_dir.id})
        ver_free = self.env["hp.version"].with_user(self.alice).create(
            {"entry_id": ent_free.id, "file_contents": b64(b"v1"), "node_id": self.node.id}
        )
        # Also test an entry that has no versions yet AND an entry already checked out before deletion
        ent_no_ver = self.env["hp.entry"].with_user(self.alice).create({"name": "del_nover.txt", "dir_id": child_dir.id})
        ent_held = self.env["hp.entry"].with_user(self.alice).create({"name": "del_held.txt", "dir_id": child_dir.id})
        ver_held = self.env["hp.version"].with_user(self.alice).create(
            {"entry_id": ent_held.id, "file_contents": b64(b"v1"), "node_id": self.node.id}
        )
        self._checkout(self.alice, ver_held)

        # Soft-delete ancestor directory
        parent_dir.write({"deleted": True})
        self._next_rpc()
        self.assertTrue(child_dir.deleted)
        self.assertFalse(ent_free.deleted)
        self.assertTrue(ent_free._has_deleted_directory())

        # checkout_entry and direct checkout writes rejected
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.alice).checkout_entry(ver_free.id, self.node.id)
        with self.assertRaises(UserError):
            ver_free.with_user(self.alice).write({"checkout_user": self.alice.id, "checkout_node": self.node.id})
        with self.assertRaises(UserError):
            ent_free.with_user(self.alice).write({"checkout_user": self.alice.id, "checkout_node": self.node.id})

        # Direct hp.version.create rejected on both no-version entry and held entry
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.alice).create(
                {"entry_id": ent_no_ver.id, "file_contents": b64(b"v1"), "node_id": self.node.id}
            )
        with self.assertRaises(UserError):
            self.env["hp.version"].with_user(self.alice).create(
                {"entry_id": ent_held.id, "file_contents": b64(b"v2"), "node_id": self.node.id}
            )

        # Staged commit into entry inside deleted directory rejected cleanly
        commit = self._commit(self.alice)
        self._stage(
            self.alice,
            commit,
            "hp.version",
            {
                "__internal__existing": True,
                "name": ent_held.name,
                "entry_id": ent_held.id,
                "node_id": self.node.id,
                "file_contents": b64(b"v2"),
            },
        )
        self._next_rpc()
        res = self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])[0]
        self.assertTrue(res["errored"])
        self.assertFalse(res["committed"])
        self.assertEqual(len(ent_held.version_ids), 1)

    def test_deleted_directory_blocks_release_and_entry_move(self):
        from .common import b64

        if not self.env["hp.type"].search([("file_ext", "=ilike", "txt")]):
            self.env["hp.type"].create({"file_ext": "txt", "description": "Text"})
        parent_dir = self.env["hp.directory"].create({"name": "hp_sg_rel_mv_p", "parent_id": self.folder.id})
        child_dir = self.env["hp.directory"].create({"name": "hp_sg_rel_mv_c", "parent_id": parent_dir.id})

        ent = self.env["hp.entry"].with_user(self.alice).create({"name": "del_rel_mv.txt", "dir_id": child_dir.id})
        ver = self.env["hp.version"].with_user(self.alice).create(
            {"entry_id": ent.id, "file_contents": b64(b"v1"), "node_id": self.node.id}
        )
        ent_held = self.env["hp.entry"].with_user(self.alice).create({"name": "del_held_rel.txt", "dir_id": child_dir.id})
        ver_held = self.env["hp.version"].with_user(self.alice).create(
            {"entry_id": ent_held.id, "file_contents": b64(b"v1"), "node_id": self.node.id}
        )
        self._checkout(self.alice, ver_held)
        review = self.env["hp.release.review"].create({"review_release_version_id": ver.id})

        # Soft-delete ancestor directory
        parent_dir.write({"deleted": True})
        self._next_rpc()
        self.assertTrue(child_dir.deleted)
        self.assertTrue(ent._has_deleted_directory())

        # Release approval inside deleted directory must be rejected even for admin
        with self.assertRaises(UserError):
            self.env["hp.release.review"].reviewer_decision(review.id, True, "approved in deleted dir")
        self.assertFalse(review.reviewed)
        self.assertFalse(review.release_id)
        self.assertFalse(ver.release_id)

        # Non-admin moves/renames/deletes/mutations on entries inside deleted directory must be rejected
        as_alice = ent.with_user(self.alice)
        for vals in (
            {"dir_id": self.folder.id},
            {"name": "escaped.txt"},
            {"deleted": True},
            {"deleted": False},
            {"deleted": False, "dir_id": self.folder.id},
        ):
            with self.assertRaises(UserError, msg=f"entry write {vals!r}"):
                as_alice.write(vals)
        self.assertEqual(ent.dir_id, child_dir)

        # Combining checkout release with dir_id move is also blocked
        with self.assertRaises(UserError):
            ent_held.with_user(self.alice).write({"is_checked_out": False, "dir_id": self.folder.id})
        self.assertEqual(ent_held.dir_id, child_dir)

        # Releasing an existing checkout by the holder remains allowed
        ent_held.with_user(self.alice).write({"is_checked_out": False})
        self._next_rpc()
        self.assertFalse(ent_held.checkout_user)
