"""Server-side safeguards: run with
odoo -d <db> -i hackpdm --test-enable --test-tags /hackpdm --stop-after-init"""
from psycopg2 import IntegrityError

from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tests import tagged
from odoo.tools import mute_logger

from ..models import hp_guard
from .common import HackpdmCase, b64


@tagged("post_install", "-at_install")
class TestSafeguards(HackpdmCase):

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.alice = cls._create_user("Alice Safeguard", "hp_alice")
        cls.bob = cls._create_user("Bob Safeguard", "hp_bob")
        cls.node = cls.env["hp.node"].create({"name": "hp-safeguard-node"})
        cls.folder = cls._make_dir("hp_safeguard_tests")
        cls.entry, cls.version = cls._make_file("bracket.sldprt", data=None)

    def _setup_nested_dirs(self, prefix):
        if not self.env["hp.type"].search([("file_ext", "=ilike", "txt")]):
            self.env["hp.type"].create({"file_ext": "txt", "description": "Text"})
        parent_dir = self._make_dir(f"{prefix}_p", parent=self.folder)
        child_dir = self._make_dir(f"{prefix}_c", parent=parent_dir)
        return parent_dir, child_dir

    # --- names ------------------------------------------------------------

    def test_name_rules(self):
        for bad in ("", "   ", ".", "..", "a/b", "..\\..\\evil.dll", "x:y", "what?", "tab\there",
                    "trailing.", "trailing ", "CON", "nul.txt", "Com1.sldprt", "a" * 256):
            self.assertTrue(hp_guard.name_problem(bad), f"{bad!r} should be refused")
        for good in ("bracket.sldprt", "Plate (rev 2).SLDDRW", "COM10", ".hidden", "ünïcode.txt"):
            self.assertIsNone(hp_guard.name_problem(good), f"{good!r} should be accepted")

    def test_entry_and_folder_names_are_path_safe(self):
        self._assert_raises_all(ValidationError, ("..\\..\\escape.txt", "AUX.sldprt"), lambda n: self._make_entry(n))
        with self.assertRaises(ValidationError):
            self.entry.write({"name": "sub/dir.txt"})
        with self.assertRaises(ValidationError):
            self._make_dir("..", parent=self.folder)

    def test_folder_cannot_be_moved_into_itself(self):
        child = self._make_dir("child", parent=self.folder)
        with self.assertRaises(UserError):
            self.folder.write({"parent_id": child.id})

    # --- uniqueness -------------------------------------------------------

    @mute_logger("odoo.sql_db")
    def test_entry_names_unique_per_folder_ignoring_case(self):
        with self.assertRaises(IntegrityError):
            self._make_entry("BRACKET.SLDPRT")

    def test_same_name_in_another_folder_is_fine(self):
        other = self._make_dir("other", parent=self.folder)
        self._make_entry("bracket.sldprt", folder=other)

    @mute_logger("odoo.sql_db")
    def test_folder_names_unique_ignoring_case(self):
        self._make_dir("Parts", parent=self.folder)
        with self.assertRaises(IntegrityError):
            self._make_dir("PARTS", parent=self.folder)

    def test_commit_refuses_duplicate_name_ignoring_case(self):
        with self.assertRaises(UserError):
            self.env["hp.pdm.commit"]._validate_entry_payload({"name": "Bracket.SLDPRT", "dir_id": self.folder.id})

    def test_commit_name_check_treats_like_wildcards_literally(self):
        for name in ("bracket_sldprt", "%.sldprt"):
            self.env["hp.pdm.commit"]._validate_entry_payload({"name": name, "dir_id": self.folder.id})

    # --- checkout ---------------------------------------------------------

    def test_checkout_holder_keeps_control(self):
        self._checkout(self.alice, self.version)
        self.assertEqual(self.entry.checkout_user, self.alice)
        as_bob = self.entry.with_user(self.bob)
        self._assert_raises_all(
            UserError,
            ({"is_checked_out": False, "checkout_user": False}, {"deleted": True}, {"name": "renamed.sldprt"}),
            as_bob.write,
        )
        with self.assertRaises(UserError):
            self._checkout(self.bob, self.version)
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

    # --- versions ---------------------------------------------------------

    def test_no_new_version_on_entry_checked_out_to_another_user(self):
        self._checkout(self.alice, self.version)
        with self.assertRaises(UserError):
            self._make_version(self.entry, user=self.bob)
        self._make_version(self.entry, user=self.alice)

    def test_no_new_version_on_deleted_entry(self):
        self.entry.write({"deleted": True})
        with self.assertRaises(UserError):
            self._make_version(self.entry, user=self.alice)

    def test_committed_version_is_immutable_for_users(self):
        other = self._make_entry("plate.sldprt")
        as_bob = self.version.with_user(self.bob)
        self._assert_raises_all(
            AccessError,
            (
                {"entry_id": other.id},
                {"file_contents": b"aGVsbG8="},
                {"child_ids": [(5, 0, 0)], "parent_ids": [(5, 0, 0)]},
                {"node_id": self.node.id},
            ),
            as_bob.write,
        )
        self.version.write({"child_ids": [(5, 0, 0)], "parent_ids": [(5, 0, 0)]})

    def test_version_cannot_depend_on_itself(self):
        with self.assertRaises(ValidationError):
            self.version.write({"child_ids": [(4, self.version.id)]})

    # --- commits ----------------------------------------------------------

    def test_commit_belongs_to_its_creator(self):
        commit = self.env["hp.pdm.commit"].with_user(self.alice).create({"name": "alice's commit"})
        CommitBob = self.env["hp.pdm.commit"].with_user(self.bob)
        with self.assertRaises(AccessError):
            CommitBob.start_commit([commit.id])
        with self.assertRaises(AccessError):
            CommitBob.clear_commit(commit.id)
        CommitAlice = self.env["hp.pdm.commit"].with_user(self.alice)
        CommitAlice.start_commit([commit.id])
        CommitAlice.clear_commit(commit.id)

    def test_missing_commit_is_reported(self):
        with self.assertRaises(UserError):
            self.env["hp.pdm.commit"].clear_commit(987654321)
        self.assertEqual(self.env["hp.pdm.commit"].start_commit([987654321]), [])

    # --- reads & maintenance ----------------------------------------------

    def test_smart_read_without_fields_returns_ids(self):
        self.assertEqual(
            self.env["hp.entry"].smart_read([("id", "=", self.entry.id)], [], None), [{"id": self.entry.id}]
        )

    def test_smart_read_rejects_unknown_fields(self):
        with self.assertRaises(UserError):
            self.env["hp.entry"].smart_read([("id", "=", self.entry.id)], [], ["dir_id.no_such_field"])
        with self.assertRaises(UserError):
            self.env["hp.entry"].related_browse([self.entry.id], "no_such_field", ["id"])

    def test_fast_read_goes_through_the_orm(self):
        rows = self.env["hp.entry"].with_user(self.bob).fast_read([self.entry.id], ["name", "deleted", "bogus"])
        self.assertEqual(rows, {str(self.entry.id): {"name": "bracket.sldprt", "deleted": False}})

    def test_maintenance_jobs_are_admin_only(self):
        with self.assertRaises(AccessError, msg="cleanup_filestore"):
            self.env["hp.version"].with_user(self.bob).cleanup_filestore()

    # --- deleted directory invariants -------------------------------------

    def test_restore_entry_inside_deleted_directory_rejected(self):
        parent_dir, child_dir = self._setup_nested_dirs("hp_sg_del")
        ent = self._make_entry("orphan_restore.txt", folder=child_dir, user=self.alice)
        ent.with_user(self.alice).write({"deleted": True})
        parent_dir.write({"deleted": True})
        self._next_rpc()

        self.assertTrue(child_dir.deleted)
        with self.assertRaises(UserError):
            ent.with_user(self.alice).write({"deleted": False})
        with self.assertRaises(UserError):
            child_dir.write({"deleted": False})
        with self.assertRaises(UserError):
            ent.with_user(self.alice).write({"deleted": False, "dir_id": self.folder.id})
        self.assertTrue(ent.deleted)
        self.assertEqual(ent.dir_id, child_dir)

        ent.with_user(self.env.user).write({"deleted": False, "dir_id": self.folder.id})
        self.assertFalse(ent.deleted)
        self.assertEqual(ent.dir_id, self.folder)

    def test_checkout_and_version_create_rejected_inside_deleted_directory(self):
        parent_dir, child_dir = self._setup_nested_dirs("hp_sg_del_co")
        ent_free, ver_free = self._make_file("del_free.txt", b"v1", folder=child_dir, user=self.alice, node=self.node)
        ent_no_ver = self._make_entry("del_nover.txt", folder=child_dir, user=self.alice)
        ent_held, ver_held = self._make_file("del_held.txt", b"v1", folder=child_dir, user=self.alice, node=self.node)
        self._checkout(self.alice, ver_held)

        parent_dir.write({"deleted": True})
        self._next_rpc()
        self.assertTrue(child_dir.deleted)
        self.assertFalse(ent_free.deleted)
        self.assertTrue(ent_free._has_deleted_directory())

        co_vals = {"checkout_user": self.alice.id, "checkout_node": self.node.id}
        self._assert_raises_all(UserError, (
            lambda: self._model("hp.version", self.alice).checkout_entry(ver_free.id, self.node.id),
            lambda: ver_free.with_user(self.alice).write(co_vals),
            lambda: ent_free.with_user(self.alice).write(co_vals),
            lambda: self._make_version(ent_no_ver, b"v1", user=self.alice, node=self.node),
            lambda: self._make_version(ent_held, b"v2", user=self.alice, node=self.node),
        ))

        _, res = self._commit_staged(self.alice, ("hp.version", {
            "__internal__existing": True, "name": ent_held.name,
            "entry_id": ent_held.id, "node_id": self.node.id, "file_contents": b64(b"v2"),
        }))
        self.assertTrue(res["errored"])
        self.assertFalse(res["committed"])
        self.assertEqual(len(ent_held.version_ids), 1)

    def test_deleted_directory_blocks_release_and_entry_move(self):
        parent_dir, child_dir = self._setup_nested_dirs("hp_sg_rel_mv")
        ent, ver = self._make_file("del_rel_mv.txt", b"v1", folder=child_dir, user=self.alice, node=self.node)
        ent_held, ver_held = self._make_file(
            "del_held_rel.txt", b"v1", folder=child_dir, user=self.alice, node=self.node
        )
        self._checkout(self.alice, ver_held)
        review = self.env["hp.release.review"].create({"review_release_version_id": ver.id})

        parent_dir.write({"deleted": True})
        self._next_rpc()
        self.assertTrue(child_dir.deleted)
        self.assertTrue(ent._has_deleted_directory())

        with self.assertRaises(UserError):
            self.env["hp.release.review"].reviewer_decision(review.id, True, "approved in deleted dir")
        self.assertFalse(review.reviewed)
        self.assertFalse(review.release_id)
        self.assertFalse(ver.release_id)

        as_alice = ent.with_user(self.alice)
        self._assert_raises_all(UserError, (
            {"dir_id": self.folder.id},
            {"name": "escaped.txt"},
            {"deleted": True},
            {"deleted": False},
            {"deleted": False, "dir_id": self.folder.id},
        ), as_alice.write)
        self.assertEqual(ent.dir_id, child_dir)

        with self.assertRaises(UserError):
            ent_held.with_user(self.alice).write({"is_checked_out": False, "dir_id": self.folder.id})
        self.assertEqual(ent_held.dir_id, child_dir)

        ent_held.with_user(self.alice).write({"is_checked_out": False})
        self._next_rpc()
        self.assertFalse(ent_held.checkout_user)
