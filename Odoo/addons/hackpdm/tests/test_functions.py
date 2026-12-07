"""The server functions the HackPDM client calls, driven the way the client drives them (same RPC
methods, same staged payload shapes) by a regular user, so a change that breaks them fails here."""
import base64
import hashlib
import importlib.util
import os

from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tests import tagged

from .common import HackpdmCase, b64


@tagged("post_install", "-at_install")
class TestServerFunctions(HackpdmCase):

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.alice = cls._create_user("Alice Functions", "hp_fn_alice")
        cls.node = cls.env["hp.node"].create({"name": "hp-fn-node"})
        cls.parts_cat = cls.env["hp.category"].create({"name": "hp-fn parts"})
        cls.other_cat = cls.env["hp.category"].create({"name": "hp-fn other"})
        cls.asm_type = cls.env["hp.type"].create({"file_ext": "SLDASM", "cat_id": cls.parts_cat.id})
        cls.part_type = cls.env["hp.type"].create({"file_ext": "sldprt", "cat_id": cls.parts_cat.id})
        cls.txt_type = cls.env["hp.type"].create({"file_ext": "txt", "cat_id": cls.other_cat.id})
        cls.prop = cls.env["hp.property"].create({"name": "Material", "prop_type": "text"})

        Dir = cls.env["hp.directory"]
        cls.folder = Dir.create({"name": "hp_fn_tests"})
        cls.sub = Dir.create({"name": "Sub", "parent_id": cls.folder.id})
        cls.deep = Dir.create({"name": "Deep", "parent_id": cls.sub.id})

        cls.bracket_v1_data = b"bracket v1"
        cls.bracket = cls.env["hp.entry"].create({"name": "bracket.sldprt", "dir_id": cls.folder.id})
        cls.bracket_v1 = cls.env["hp.version"].create(
            {"entry_id": cls.bracket.id, "file_contents": b64(cls.bracket_v1_data)})
        cls.gone = cls.env["hp.entry"].create({"name": "gone.txt", "dir_id": cls.folder.id, "deleted": True})
        cls.nested = cls.env["hp.entry"].create({"name": "nested.txt", "dir_id": cls.sub.id})
        cls.env["hp.version"].create({"entry_id": cls.nested.id, "file_contents": b64(b"nested")})

    # ------------------------------------------------------------ helpers

    # ------------------------------------------------------------ commit

    def test_commit_creates_entries_versions_links_and_properties(self):
        self._checkout(self.alice, self.bracket_v1)
        commit = self._commit(self.alice)
        frame_data = b"frame assembly"
        bracket_v2_data = b"bracket v2"

        # a new file: its entry, then its first version referring to the staged entry row
        frame_entry_row = self._stage(self.alice, commit, "hp.entry", {
            "name": "frame.sldasm", "deleted": False, "dir_id": self.folder.id,
            "type_id": self.asm_type.id, "cat_id": self.other_cat.id, "commit_id": commit.id})
        frame_version_row = self._stage(self.alice, commit, "hp.version", {
            "name": "frame.sldasm", "dir_id": self.folder.id, "entry_id": frame_entry_row.id,
            "file_ext": "sldasm", "node_id": self.node.id, "file_contents": b64(frame_data), "commit_id": commit.id})
        # a new version of a file checked out to the committer
        self._stage(self.alice, commit, "hp.version", {
            "__internal__existing": True, "name": "bracket.sldprt", "dir_id": self.folder.id,
            "entry_id": self.bracket.id, "file_ext": "sldprt", "node_id": self.node.id,
            "file_contents": b64(bracket_v2_data), "commit_id": commit.id})
        # the assembly references the part, and has a custom property
        self._stage(self.alice, commit, "hp.version.relationship", {
            "path": "C:\\vault\\hp_fn_tests\\bracket.sldprt",
            "windows_complete_name": self.bracket.windows_complete_name,
            "version": {"name": "frame.sldasm", "entry_id": frame_entry_row.id, "version_staged_id": frame_version_row.id}})
        self._stage(self.alice, commit, "hp.version.property", {
            "version_id": frame_version_row.id, "prop_id": self.prop.id, "sw_config_name": "Default",
            "text_value": "steel", "commit_id": commit.id})
        self._next_rpc()

        result = self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])
        self._next_rpc()

        self.assertEqual(len(result), 1)
        self.assertTrue(result[0]["committed"], result[0]["message_exception"])
        self.assertFalse(result[0]["errored"])
        self.assertIn("hp.entry", commit.commit_summary)

        frame = self.env["hp.entry"].search([("name", "=", "frame.sldasm"), ("dir_id", "=", self.folder.id)])
        self.assertEqual(len(frame), 1)
        self.assertEqual(frame.type_id, self.asm_type)
        self.assertEqual(frame.commit_id, commit)
        frame_version = frame.latest_version_id
        self.assertEqual(frame_version.checksum, hashlib.sha1(frame_data).hexdigest())
        self.assertEqual(frame_version.file_size, len(frame_data))
        self.assertEqual(base64.b64decode(frame_version.file_contents), frame_data)
        self.assertEqual(frame_version.node_id, self.node)

        # committing checks the file back in
        self.assertEqual(len(self.bracket.version_ids), 2)
        bracket_v2 = self.bracket.latest_version_id
        self.assertNotEqual(bracket_v2, self.bracket_v1)
        self.assertEqual(base64.b64decode(bracket_v2.file_contents), bracket_v2_data)
        self.assertFalse(self.bracket.is_checked_out)
        self.assertFalse(self.bracket.checkout_user)
        # the checkout was kept on version 1, and the commit cleared it there too
        self.assertFalse(self.bracket_v1.checkout_user or self.bracket_v1.checkout_node or self.bracket_v1.checkout_date)
        self.assertFalse(bracket_v2.checkout_user)

        self.assertEqual(frame_version.child_ids, bracket_v2)
        self.assertEqual(bracket_v2.parent_ids, frame_version)
        self.assertEqual(frame_version.version_property_ids.mapped("text_value"), ["steel"])

        # related fields in the payloads did not write through to the shared type record
        self.assertEqual(self.asm_type.file_ext, "SLDASM")
        self.assertEqual(self.asm_type.cat_id, self.parts_cat)

    def test_failed_commit_creates_nothing_and_reports_why(self):
        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.entry", {"name": "good.txt", "dir_id": self.folder.id})
        self._stage(self.alice, commit, "hp.entry", {"name": "BRACKET.SLDPRT", "dir_id": self.folder.id})
        self._next_rpc()

        result = self.env["hp.pdm.commit"].with_user(self.alice).start_commit(commit.id)
        self._next_rpc()

        self.assertTrue(result[0]["errored"])
        self.assertFalse(result[0]["committed"])
        self.assertIn("already exists", result[0]["message_exception"])
        self.assertFalse(self.env["hp.entry"].search([("name", "=", "good.txt")]))
        self.assertFalse(commit.staged_ids)

    def test_commit_refuses_a_version_of_a_file_checked_out_to_someone_else(self):
        self._checkout(self.env.user, self.bracket_v1)
        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.version", {
            "__internal__existing": True, "entry_id": self.bracket.id, "file_contents": b64(b"sneaky")})
        self._next_rpc()

        result = self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])
        self._next_rpc()

        self.assertTrue(result[0]["errored"])
        self.assertIn("checked out", result[0]["message_exception"])
        self.assertEqual(len(self.bracket.version_ids), 1)

    def test_clear_commit_resets_it(self):
        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.entry", {"name": "later.txt", "dir_id": self.folder.id})
        self._next_rpc()

        self.assertTrue(self.env["hp.pdm.commit"].with_user(self.alice).clear_commit([commit.id]))
        self._next_rpc()
        self.assertFalse(commit.staged_ids)
        self.assertFalse(commit.committed or commit.errored)

    def test_committed_commit_is_not_run_again(self):
        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.entry", {"name": "once.txt", "dir_id": self.folder.id})
        self._next_rpc()
        Commit = self.env["hp.pdm.commit"].with_user(self.alice)
        Commit.start_commit([commit.id])
        self._next_rpc()
        again = Commit.start_commit([commit.id])
        self.assertTrue(again[0]["committed"])
        self.assertEqual(self.env["hp.entry"].search_count([("name", "=", "once.txt")]), 1)

    # ------------------------------------------------------------ checkout

    def test_checkout_by_node_id_or_name_and_release(self):
        Version = self.env["hp.version"].with_user(self.alice)
        self.assertTrue(Version.checkout_entry(self.bracket_v1.id, self.node.name))
        self._next_rpc()
        self.assertTrue(self.bracket.is_checked_out)
        self.assertEqual(self.bracket.checkout_user, self.alice)
        self.assertEqual(self.bracket.checkout_node, self.node)
        self.assertTrue(self.bracket.checkout_date)
        self.assertTrue(self.bracket_v1.is_checkout_version)
        # kept on the latest version; the entry shows it through latest_version_id
        self.assertEqual(self.bracket.latest_version_id, self.bracket_v1)
        self.assertEqual(self.bracket_v1.checkout_user, self.alice)
        self.assertEqual(self.bracket_v1.checkout_node, self.node)
        self.assertEqual(self.bracket_v1.checkout_date, self.bracket.checkout_date)
        # entries can be searched by who holds them (the client lists "checked out to me" this way)
        mine = self.env["hp.entry"].search([("checkout_user", "=", self.alice.id), ("id", "=", self.bracket.id)])
        self.assertEqual(mine, self.bracket)
        self.assertIn(self.bracket, self.env["hp.entry"].search([("is_checked_out", "=", True)]))
        # checking out again is harmless
        self.assertTrue(Version.checkout_entry(self.bracket_v1.id, self.node.id))

        # the client's un-checkout: PdmCheckoutOperations.UnCheckOutEntryAsync
        self.bracket.with_user(self.alice).write(
            {"checkout_user": False, "checkout_date": False, "checkout_node": False, "is_checked_out": False})
        self._next_rpc()
        self.assertFalse(self.bracket.is_checked_out or self.bracket.checkout_user or self.bracket.checkout_node)
        self.assertFalse(self.bracket_v1.checkout_user or self.bracket_v1.checkout_node or self.bracket_v1.checkout_date)
        self.assertNotIn(self.bracket, self.env["hp.entry"].search([("is_checked_out", "=", True)]))

    def test_upgrade_moves_entry_checkouts_onto_the_latest_version(self):
        """migrations/16.0.1.1.0: before it, the checkout was stored in hp_entry columns."""
        path = os.path.join(os.path.dirname(__file__), "..", "migrations", "16.0.1.1.0", "post-migrate.py")
        spec = importlib.util.spec_from_file_location("hp_post_migrate_16_0_1_1_0", path)
        migration = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(migration)

        cr = self.env.cr
        self.env.flush_all()
        # the columns an older database still has (rolled back with the test)
        cr.execute("""ALTER TABLE hp_entry ADD COLUMN IF NOT EXISTS checkout_user integer,
                                           ADD COLUMN IF NOT EXISTS checkout_date timestamp,
                                           ADD COLUMN IF NOT EXISTS checkout_node integer,
                                           ADD COLUMN IF NOT EXISTS is_checked_out boolean""")
        cr.execute("UPDATE hp_entry SET checkout_user = %s, checkout_date = now(), checkout_node = %s, is_checked_out = true WHERE id = %s",
                   (self.alice.id, self.node.id, self.bracket.id))

        migration.migrate(cr, "16.0.1.0.0")
        self.env.invalidate_all()

        self.assertEqual(self.bracket_v1.checkout_user, self.alice)
        self.assertEqual(self.bracket_v1.checkout_node, self.node)
        self.assertTrue(self.bracket_v1.checkout_date)
        self.assertTrue(self.bracket.is_checked_out)
        self.assertEqual(self.bracket.checkout_user, self.alice)

    def test_checkout_refuses_bad_arguments(self):
        Version = self.env["hp.version"].with_user(self.alice)
        with self.assertRaises(UserError):
            Version.checkout_entry(self.bracket_v1.id, "no-such-node")
        with self.assertRaises(UserError):
            Version.checkout_entry(987654321, self.node.id)
        with self.assertRaises(UserError):
            Version.checkout_entry("1", self.node.id)

    def test_mark_deleted_and_restore(self):
        Entry = self.bracket.with_user(self.alice)
        Entry.write({"deleted": True})
        self._next_rpc()
        self.assertNotIn("bracket.sldprt", self.env["hp.directory"].get_entries([self.folder.id, False]))
        Entry.write({"deleted": False})
        self._next_rpc()
        self.assertIn("bracket.sldprt", self.env["hp.directory"].get_entries([self.folder.id, False]))

    # ------------------------------------------------------------ directories

    def test_get_entries(self):
        Dir = self.env["hp.directory"].with_user(self.alice)
        live = Dir.get_entries([self.folder.id, False])
        self.assertEqual(set(live), {"bracket.sldprt"})
        row = live["bracket.sldprt"]
        self.assertEqual(row["id"], self.bracket.id)
        self.assertEqual(row["latest"], self.bracket_v1.id)
        self.assertEqual(row["latest_checksum"], hashlib.sha1(self.bracket_v1_data).hexdigest())
        self.assertEqual(row["size"], len(self.bracket_v1_data))
        self.assertEqual(row["checkout"], 0)
        self.assertFalse(row["deleted"])
        self.assertEqual(set(Dir.get_entries([self.folder.id, True])), {"bracket.sldprt", "gone.txt"})

    def test_get_all_entry_ids(self):
        Dir = self.env["hp.directory"].with_user(self.alice)
        self.assertEqual(set(Dir.get_all_entry_ids(self.folder.id)), {self.bracket.id, self.nested.id})
        self.assertEqual(set(Dir.get_all_entry_ids(self.folder.id, True)), {self.bracket.id, self.nested.id, self.gone.id})
        self.assertEqual(set(Dir.get_all_entry_ids(self.folder.id, False, False)), {self.bracket.id})

    def test_get_all_entry_ids_survives_null_parent_path(self):
        """Legacy-migrated directories can lack parent_path; get_all_entry_ids must still traverse parent_id."""
        self.env.flush_all()
        self.env.cr.execute(
            "UPDATE hp_directory SET parent_path = NULL WHERE id = ANY(%s)",
            ([self.folder.id, self.sub.id, self.deep.id],),
        )
        self.env.invalidate_all()
        Dir = self.env["hp.directory"].with_user(self.alice)
        self.assertEqual(set(Dir.get_all_entry_ids(self.folder.id)), {self.bracket.id, self.nested.id})
        self.assertEqual(set(Dir.get_all_entry_ids(self.folder.id, True)), {self.bracket.id, self.nested.id, self.gone.id})
        self.assertEqual(set(Dir.get_all_entry_ids(self.folder.id, False, False)), {self.bracket.id})

    def test_get_children_directories_by_id(self):
        tree = self.env["hp.directory"].with_user(self.alice).get_children_directories_by_id(self.folder.id, True)
        self.assertEqual(tree["id"], self.folder.id)
        self.assertEqual(set(tree["directories"]), {"Sub"})
        sub = tree["directories"]["Sub"]
        self.assertEqual(sub["id"], self.sub.id)
        self.assertEqual(set(sub["entries"]), {"nested.txt"})
        self.assertEqual(sub["directories"]["Deep"]["id"], self.deep.id)
        self.assertEqual(set(tree["entries"]), {"bracket.sldprt"})
        bare = self.env["hp.directory"].get_children_directories_by_id(self.folder.id, False)
        self.assertEqual(bare["entries"], {})

    def test_path_lookup_walks_as_far_as_the_folders_exist(self):
        Dir = self.env["hp.directory"].with_user(self.alice)
        found = Dir._recurse_directories_finding(self.folder, ["root", "Sub", "Deep", "Missing", "More"], 0, [])
        self.assertEqual(found, {"index": 2, "dir_id": self.deep.id, "known": [self.folder.id, self.sub.id, self.deep.id]})
        # "sub" is the same folder as "Sub" on Windows: found, not created again
        found = Dir._recurse_directories_finding(self.folder, ["root", "sub", "deep"], 0, [])
        self.assertEqual(found["dir_id"], self.deep.id)
        with self.assertRaises(UserError):
            Dir.last_available_directory([])

    def test_folder_creation_like_the_client(self):
        # HpDirectory.CreateNew: one create per missing folder, parent first
        Dir = self.env["hp.directory"].with_user(self.alice)
        a = Dir.create({"name": "New", "parent_id": self.deep.id, "sandboxed": False, "deleted": False})
        b = Dir.create({"name": "Newer", "parent_id": a.id, "sandboxed": False, "deleted": False})
        self._next_rpc()
        self.assertEqual(b.complete_name, "hp_fn_tests / Sub / Deep / New / Newer")
        self.assertTrue(b.parent_path.startswith(self.folder.parent_path))

        # Admin top-level directory creation without parent_id and entry type_id=False when restrict_types=False
        admin_top = self.env["hp.directory"].create({"name": "admin_top"})
        self.assertTrue(admin_top.exists())
        self.assertFalse(admin_top.parent_id)
        self.env.ref("hackpdm.hp_settings_restrict_types").write({"bool_value": False})
        ent = self.env["hp.entry"].with_user(self.alice).create({
            "name": "clear_type.txt", "dir_id": a.id, "type_id": self.txt_type.id,
        })
        ent.write({"type_id": False})
        self.assertFalse(ent.type_id)

    # ------------------------------------------------------------ dependencies

    def _chain(self):
        """a -> b -> c -> a (a cycle, which SolidWorks files can have)."""
        Entry, Version = self.env["hp.entry"], self.env["hp.version"]
        entries = [Entry.create({"name": f"{n}.sldasm", "dir_id": self.sub.id}) for n in "abc"]
        versions = [Version.create({"entry_id": e.id}) for e in entries]
        for parent, child in zip(versions, versions[1:] + versions[:1]):
            parent.write({"child_ids": [(4, child.id)]})
        self._next_rpc()
        return entries, versions

    def test_recursive_dependencies_follow_children_and_stop_on_cycles(self):
        entries, versions = self._chain()
        Version = self.env["hp.version"].with_user(self.alice)
        self.assertEqual(set(Version.get_recursive_dependency_versions([versions[0].id])), {v.id for v in versions})
        self.assertEqual(set(Version.get_recursive_dependency_entries([versions[0].id])), {e.id for e in entries})
        self.assertEqual(set(Version.get_recursive_dependency_entries_by_entries([entries[0].id])), {e.id for e in entries})
        self.assertEqual(Version.get_recursive_dependency_versions([]), [])
        self.assertEqual(Version.get_recursive_dependency_entries_by_entries([]), [])

    def test_recursive_dependencies_skip_deleted_entries(self):
        entries, versions = self._chain()
        entries[1].write({"deleted": True})
        self._next_rpc()
        Version = self.env["hp.version"].with_user(self.alice)
        found = set(Version.get_recursive_dependency_versions([versions[0].id]))
        self.assertEqual(found, {versions[0].id})
        self.assertEqual(set(Version.get_recursive_dependency_entries_by_entries([entries[0].id])), {entries[0].id})

    def test_recursive_dependencies_see_links_made_in_the_same_transaction(self):
        Version = self.env["hp.version"]
        child = Version.create({"entry_id": self.nested.id})
        self.bracket_v1.write({"child_ids": [(4, child.id)]})
        # no flush: the raw SQL query must still see the new link
        self.assertIn(child.id, Version.get_recursive_dependency_versions([self.bracket_v1.id]))

    # ------------------------------------------------------------ generic reads

    def test_related_browse(self):
        rows = self.env["hp.entry"].with_user(self.alice).related_browse([self.bracket.id], "version_ids", ["entry_id"])
        self.assertEqual([r["id"] for r in rows], [self.bracket_v1.id])
        self.assertEqual(rows[0]["entry_id"][0], self.bracket.id)

    def test_smart_read_resolves_dotted_fields(self):
        rows = self.env["hp.entry"].with_user(self.alice).smart_read(
            [("id", "=", self.bracket.id)], [], ["name", "dir_id", "dir_id.name"])
        self.assertEqual(len(rows), 1)
        row = rows[0]
        self.assertEqual(row["id"], self.bracket.id)
        self.assertEqual(row["name"], "bracket.sldprt")
        self.assertEqual(row["dir_id"], {"id": self.folder.id, "name": "hp_fn_tests", "model": "hp.directory"})
        self.assertEqual(row["dir_id.name"], [{"value": "hp_fn_tests",
                                               "path": [{"id": self.folder.id, "name": "hp_fn_tests", "model": "hp.directory"}]}])

    # ------------------------------------------------------------ permanent delete (admin)

    def test_permanent_delete_like_the_client(self):
        """PdmDeleteOperations.PermanentDeleteEntry, run by an administrator."""
        entries, versions = self._chain()
        target = entries[1]
        version_ids = target.version_ids.ids
        self.env["hp.version"].browse(version_ids).write({"parent_ids": [(5, 0, 0)], "child_ids": [(5, 0, 0)]})
        self.env["ir.attachment"].search([
            ("res_id", "in", version_ids), ("res_model", "=", "hp.version"), ("res_field", "=", "file_contents")]).unlink()
        self.env["hp.version"].browse(version_ids).unlink()
        target.unlink()
        self._next_rpc()
        self.assertFalse(target.exists())
        self.assertFalse(versions[0].child_ids)
        self.assertFalse(versions[2].parent_ids)

    # ------------------------------------------------------------ release review

    def _create_release_review(self):
        return self.env["hp.release.review"].create({
            "review_release_version_id": self.bracket_v1.id,
            "review_user_id": self.alice.id,
            "review_deadline": "2030-01-01 00:00:00",
            "release_note": "Ready for production",
        })

    def test_release_review_admin_approve_persists_and_creates_release(self):
        review = self._create_release_review()
        self._next_rpc()

        result = self.env["hp.release.review"].reviewer_decision(review.id, True, "Approved by admin")
        self._next_rpc()

        self.assertEqual(result["review_id"], review.id)
        self.assertTrue(result["reviewed"])
        self.assertTrue(result["accepted"])
        self.assertTrue(result["release_id"])

        self.assertTrue(review.reviewed)
        self.assertTrue(review.accepted)
        self.assertEqual(review.review_note, "Approved by admin")
        self.assertTrue(review.release_reviewed)
        self.assertFalse(review.review_deadline)
        self.assertEqual(review.release_id.id, result["release_id"])
        self.assertEqual(review.release_id.release_version_id, self.bracket_v1)
        self.assertEqual(review.release_id.release_user_id, self.alice)
        self.assertEqual(review.release_id.reviewer_user_id, self.env.user)

        # Audit S7-01: a released file must still list in its folder and report its latest release.
        entry = self.bracket_v1.entry_id
        entry.invalidate_recordset()
        self.assertEqual(entry.latest_release_id, review.release_id)
        listing = self.env["hp.directory"].get_entries([entry.dir_id.id, False])
        self.assertIn(entry.name, listing)
        self.assertEqual(listing[entry.name]["release"], review.release_id.id)

    def test_release_review_admin_reject_persists_without_release(self):
        review = self._create_release_review()
        self._next_rpc()

        result = self.env["hp.release.review"].reviewer_decision(review.id, False, "Missing drawing")
        self._next_rpc()

        self.assertEqual(result["review_id"], review.id)
        self.assertTrue(result["reviewed"])
        self.assertFalse(result["accepted"])
        self.assertFalse(result["release_id"])

        self.assertTrue(review.reviewed)
        self.assertFalse(review.accepted)
        self.assertEqual(review.review_note, "Missing drawing")
        self.assertTrue(review.release_reviewed)
        self.assertFalse(review.review_deadline)
        self.assertFalse(review.release_id)
        self.assertFalse(self.env["hp.release"].search([("release_review_id", "=", review.id)]))

    def test_release_review_denies_engineer_and_viewer(self):
        review = self._create_release_review()
        group_viewer = self.env.ref("hackpdm.group_pdm_viewer")
        viewer = self.env["res.users"].with_context(no_reset_password=True).create({
            "name": "Viewer Review",
            "login": "hp_fn_viewer_rev",
            "groups_id": [(6, 0, group_viewer.ids)],
        })
        self._next_rpc()

        with self.assertRaises(AccessError):
            self.env["hp.release.review"].with_user(self.alice).reviewer_decision(review.id, True)
        with self.assertRaises(AccessError):
            self.env["hp.release.review"].with_user(viewer).reviewer_decision(review.id, True)

    def test_release_review_rejects_invalid_missing_or_already_reviewed(self):
        review = self._create_release_review()
        self._next_rpc()

        with self.assertRaises(ValidationError):
            self.env["hp.release.review"].reviewer_decision(review.id, None)
        with self.assertRaises(UserError):
            self.env["hp.release.review"].reviewer_decision(987654321, True)

        self.env["hp.release.review"].reviewer_decision(review.id, True, "First approval")
        self._next_rpc()
        with self.assertRaises(UserError):
            self.env["hp.release.review"].reviewer_decision(review.id, True, "Duplicate approval")

    # ------------------------------------------------------------ preview image replacement

    def test_preview_image_replacement_permissions_and_validation(self):
        # Minimal valid 1x1 PNG
        tiny_png = base64.b64decode(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2f8AAAAASUVORK5CYII=")
        tiny_png_b64 = b64(tiny_png)

        group_user = self.env.ref("hackpdm.group_pdm_user")
        bob = self.env["res.users"].with_context(no_reset_password=True).create({
            "name": "Bob Preview",
            "login": "hp_fn_bob_preview",
            "groups_id": [(6, 0, group_user.ids)],
        })

        # Alice creates a new entry + version via commit so create_uid == alice
        commit = self._commit(self.alice)
        entry_row = self._stage(self.alice, commit, "hp.entry", {
            "name": "custom_preview.txt", "deleted": False, "dir_id": self.folder.id, "commit_id": commit.id})
        self._stage(self.alice, commit, "hp.version", {
            "name": "custom_preview.txt", "dir_id": self.folder.id, "entry_id": entry_row.id,
            "file_ext": "txt", "node_id": self.node.id, "file_contents": b64(b"hello"), "commit_id": commit.id})
        self._next_rpc()
        self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])
        self._next_rpc()

        entry = self.env["hp.entry"].search([("name", "=", "custom_preview.txt"), ("dir_id", "=", self.folder.id)], limit=1)
        version = entry.latest_version_id
        self.assertEqual(version.create_uid, self.alice)

        # 1. Version creator (alice) can replace preview_image
        version.with_user(self.alice).write({"preview_image": tiny_png_b64})
        self._next_rpc()
        self.assertTrue(version.preview_image)

        # 2. Unrelated engineer (bob) cannot replace preview_image without checkout
        with self.assertRaises(AccessError):
            version.with_user(bob).write({"preview_image": tiny_png_b64})

        # 3. Once bob checks out the entry, checkout holder (bob) can replace preview_image
        self._checkout(bob, version)
        version.with_user(bob).write({"preview_image": tiny_png_b64})
        self._next_rpc()
        self.assertTrue(version.preview_image)

        # 4. Admin can replace preview_image even while bob holds checkout
        version.with_user(self.env.user).write({"preview_image": tiny_png_b64})
        self._next_rpc()
        self.assertTrue(version.preview_image)

        # 5. Non-image payload and oversized payload are rejected
        with self.assertRaises(ValidationError):
            version.with_user(self.alice).write({"preview_image": b64(b"not an image payload")})
        with self.assertRaises(ValidationError):
            oversized = b"\x89PNG\r\n\x1a\n" + (b"\x00" * (4 * 1024 * 1024))
            version.with_user(self.alice).write({"preview_image": b64(oversized)})

    # ------------------------------------------------------------ permanent delete (audit S1-04)

    def _entry_with_property(self, name):
        entry = self.env["hp.entry"].create({"name": name, "dir_id": self.folder.id})
        version = self.env["hp.version"].create({"entry_id": entry.id, "file_contents": b64(name.encode())})
        self.env["hp.version.property"].create(
            {"version_id": version.id, "prop_id": self.prop.id, "text_value": "steel"})
        version.write({"child_ids": [(4, self.bracket_v1.id)]})
        self._next_rpc()
        return entry, version

    def test_permanent_delete_by_pdm_admin_without_system_rights_removes_everything(self):
        pdm_admin = self.env["res.users"].with_context(no_reset_password=True).create({
            "name": "PDM Admin Only", "login": "hp_fn_pdm_admin",
            "groups_id": [(6, 0, [self.env.ref("base.group_user").id, self.env.ref("hackpdm.group_pdm_admin").id])]})
        self.assertFalse(pdm_admin.has_group("base.group_system"))
        entry, version = self._entry_with_property("doomed.sldprt")
        attachments = self.env["ir.attachment"].sudo().search(
            [("res_model", "=", "hp.version"), ("res_id", "=", version.id), ("res_field", "=", "file_contents")])
        self.assertTrue(attachments)

        self.assertTrue(self.env["hp.entry"].with_user(pdm_admin).permanent_delete([entry.id]))
        self._next_rpc()

        self.assertFalse(entry.exists())
        self.assertFalse(version.exists())
        self.assertFalse(attachments.exists())
        self.assertFalse(self.env["hp.version.property"].sudo().search([("version_id", "=", version.id)]))
        self.assertTrue(self.bracket_v1.exists())

    def test_permanent_delete_by_engineer_is_refused_and_changes_nothing(self):
        entry, version = self._entry_with_property("kept.sldprt")
        with self.assertRaises(AccessError):
            self.env["hp.entry"].with_user(self.alice).permanent_delete([entry.id])
        self._next_rpc()
        self.assertTrue(entry.exists())
        self.assertTrue(version.exists())
        self.assertEqual(version.child_ids, self.bracket_v1)

    # ------------------------------------------------------------ M1 bug fix & feature tests

    def test_fresh_install_seeds_root_directory_and_last_available_directory(self):
        root = self.env["hp.directory"].browse(1).exists()
        self.assertTrue(root)
        self.assertEqual(root.name.casefold(), "root")
        self.assertFalse(root.parent_id)

        sub = self.env["hp.directory"].create({"name": "FreshProj", "parent_id": root.id})
        found = self.env["hp.directory"].with_user(self.alice).last_available_directory(["pwa", "FreshProj", "Missing"])
        self.assertEqual(found["dir_id"], sub.id)
        self.assertEqual(found["index"], 1)
        self.assertEqual(found["known"], [root.id, sub.id])

    def test_deleted_folders_excluded_from_tree_path_lookup_and_entry_ids(self):
        Dir = self.env["hp.directory"].with_user(self.alice)
        deleted_sub = self.env["hp.directory"].create({"name": "DeletedSub", "parent_id": self.folder.id})
        hidden_entry = self.env["hp.entry"].create({"name": "hidden.txt", "dir_id": deleted_sub.id})
        deleted_sub.write({"deleted": True})
        self._next_rpc()

        tree = Dir.get_children_directories_by_id(self.folder.id, True)
        self.assertNotIn("DeletedSub", tree["directories"])
        self.assertEqual(Dir.get_children_directories_by_id(deleted_sub.id, True), {})

        self.assertEqual(Dir.get_entries([deleted_sub.id, False]), {})
        self.assertIn("hidden.txt", Dir.get_entries([deleted_sub.id, True]))

        self.assertNotIn(hidden_entry.id, Dir.get_all_entry_ids(self.folder.id, withDeleted=False, withSubEntries=True))
        self.assertIn(hidden_entry.id, Dir.get_all_entry_ids(self.folder.id, withDeleted=True, withSubEntries=True))

        found = Dir._recurse_directories_finding(self.folder, ["root", "DeletedSub"], 0, [])
        self.assertEqual(found["dir_id"], self.folder.id)
        self.assertEqual(found["index"], 0)

    def test_read_rpcs_surface_errors_instead_of_swallowing(self):
        Dir = self.env["hp.directory"].with_user(self.alice)
        Version = self.env["hp.version"].with_user(self.alice)
        with self.assertRaises(UserError):
            Dir.get_entries("bad")
        with self.assertRaises(UserError):
            Dir.get_all_entry_ids("bad")
        with self.assertRaises(UserError):
            Version.get_recursive_dependency("bad")
        with self.assertRaises(UserError):
            Version.get_recursive_dependency_versions("bad")
        with self.assertRaises(UserError):
            Version.get_recursive_dependency_entries("bad")
        with self.assertRaises(UserError):
            Version.get_recursive_dependency_entries_by_entries("bad")

        # Unprivileged user without read ACL on hp.directory/hp.entry gets AccessError, not []/{}
        no_pdm_user = self.env["res.users"].with_context(no_reset_password=True).create({
            "name": "NoPDM",
            "login": "hp_fn_nopdm",
            "groups_id": [(6, 0, [self.env.ref("base.group_portal").id])],
        })
        with self.assertRaises(AccessError):
            self.env["hp.directory"].with_user(no_pdm_user).get_entries([self.folder.id, False])
        with self.assertRaises(AccessError):
            self.env["hp.directory"].with_user(no_pdm_user).get_all_entry_ids(self.folder.id)
        with self.assertRaises(AccessError):
            self.env["hp.version"].with_user(no_pdm_user).get_recursive_dependency_entries([self.bracket_v1.id])

    def test_folderless_entry_computes_windows_path_without_error(self):
        orphan = self.env["hp.entry"].new({"name": "floating.txt", "dir_id": False})
        orphan._compute_windows_path()
        self.assertFalse(orphan.windows_complete_path)
        self.assertFalse(orphan.windows_complete_name)

    def test_settings_restrict_flags_have_noupdate(self):
        for xmlid in ("hackpdm.hp_settings_restrict_properties", "hackpdm.hp_settings_restrict_types"):
            imd = self.env["ir.model.data"].sudo().search([
                ("module", "=", "hackpdm"),
                ("name", "=", xmlid.split(".", 1)[1]),
            ], limit=1)
            self.assertTrue(imd, f"Missing ir.model.data for {xmlid}")
            self.assertTrue(imd.noupdate, f"{xmlid} must have noupdate=True")

    def test_permanent_delete_cleans_releases_and_reviews(self):
        entry, version = self._entry_with_property("released_doomed.sldprt")
        review = self.env["hp.release.review"].create({
            "review_release_version_id": version.id,
            "review_user_id": self.alice.id,
            "release_note": "Release then delete",
        })
        res = self.env["hp.release.review"].reviewer_decision(review.id, True, "Approved")
        release = self.env["hp.release"].browse(res["release_id"])
        rel_link = self.env["hp.release.version.rel"].create({
            "release_id": release.id,
            "release_version": version.id,
        })
        self._next_rpc()

        self.assertTrue(self.env["hp.entry"].permanent_delete([entry.id]))
        self._next_rpc()
        self.assertFalse(entry.exists())
        self.assertFalse(version.exists())
        self.assertFalse(release.exists())
        self.assertFalse(review.exists())
        self.assertFalse(rel_link.exists())

    def test_release_review_sets_version_release_id(self):
        entry = self.env["hp.entry"].create({"name": "rel_target.sldprt", "dir_id": self.folder.id})
        version = self.env["hp.version"].create({"entry_id": entry.id, "file_contents": b64(b"rel")})
        bob = self._create_user("Bob Release", "hp_fn_bob_rel")
        review = self.env["hp.release.review"].create({
            "review_release_version_id": version.id,
            "review_user_id": self.alice.id,
            "release_user_id": bob.id,
            "release_note": "Prod release",
        })
        res = self.env["hp.release.review"].reviewer_decision(review.id, True, "OK")
        self._next_rpc()
        self.assertEqual(version.release_id.id, res["release_id"])
        self.assertEqual(review.release_id.release_user_id, bob)

    def test_relationship_does_not_fallback_across_folders_when_path_given(self):
        # decoy.sldprt exists in self.sub, NOT in self.folder
        decoy = self.env["hp.entry"].create({"name": "decoy.sldprt", "dir_id": self.sub.id})
        self.env["hp.version"].create({"entry_id": decoy.id, "file_contents": b64(b"decoy")})

        commit = self._commit(self.alice)
        asm_entry_row = self._stage(self.alice, commit, "hp.entry", {
            "name": "no_decoy_asm.sldasm", "dir_id": self.folder.id, "type_id": self.asm_type.id})
        asm_ver_row = self._stage(self.alice, commit, "hp.version", {
            "entry_id": asm_entry_row.id, "node_id": self.node.id, "file_contents": b64(b"asm")})
        rel_row = self._stage(self.alice, commit, "hp.version.relationship", {
            "path": "C:\\vault\\hp_fn_tests\\decoy.sldprt",
            "windows_complete_name": f"{self.folder.complete_name}\\decoy.sldprt",
            "version": {"name": "no_decoy_asm.sldasm", "entry_id": asm_entry_row.id, "version_staged_id": asm_ver_row.id},
        })
        self._next_rpc()

        res = self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])
        self._next_rpc()
        self.assertTrue(res[0]["committed"])
        asm_entry = self.env["hp.entry"].search([("name", "=", "no_decoy_asm.sldasm"), ("dir_id", "=", self.folder.id)])
        self.assertFalse(asm_entry.latest_version_id.child_ids)
        self.assertFalse(rel_row.payload.get("complete"))
        self.assertTrue(rel_row.payload.get("skipped"))

    def test_start_commit_reraises_serialization_failure(self):
        from unittest.mock import patch
        from psycopg2 import OperationalError

        class _FakeSerializationError(OperationalError):
            pgcode = "40001"

        commit = self._commit(self.alice)
        self._stage(self.alice, commit, "hp.entry", {"name": "ser.txt", "dir_id": self.folder.id})
        self._next_rpc()

        with patch.object(type(commit), "run_commit_job", side_effect=_FakeSerializationError("could not serialize")):
            with self.assertRaises(OperationalError):
                self.env["hp.pdm.commit"].with_user(self.alice).start_commit([commit.id])
        self.assertFalse(commit.errored)

    def test_cleanup_filestore_removes_orphans_only(self):
        import time
        from odoo.tools import config

        # 1. Orphan ir.attachment pointing to a non-existent hp.version id
        orphan_att = self.env["ir.attachment"].sudo().create({
            "name": "orphan.bin",
            "res_model": "hp.version",
            "res_id": 999999998,
            "res_field": "file_contents",
            "raw": b"orphan",
        })
        # 2. Live upload + spool (must be preserved)
        live_up = self.env["hp.upload"].with_user(self.alice).upload_begin(3, hashlib.sha1(b"abc").hexdigest())["id"]
        live_spool = self.env["hp.upload"].sudo().browse(live_up)._spool_path()

        # 3. Orphan spool file older than UPLOAD_LIFETIME (must be removed) and fresh unknown spool (must be kept)
        spool_dir = os.path.dirname(live_spool)
        old_orphan_spool = os.path.join(spool_dir, "999999998-deadbeef")
        fresh_unknown_spool = os.path.join(spool_dir, "999999997-freshbeef")
        with open(old_orphan_spool, "wb") as f:
            f.write(b"old")
        with open(fresh_unknown_spool, "wb") as f:
            f.write(b"new")
        old_ts = time.time() - (48 * 3600)
        os.utime(old_orphan_spool, (old_ts, old_ts))

        try:
            stats = self.env["hp.version"].cleanup_filestore()
            self.assertGreaterEqual(stats["orphan_attachments_removed"], 1)
            self.assertGreaterEqual(stats["orphan_spools_removed"], 1)
            self.assertFalse(orphan_att.exists())
            self.assertTrue(os.path.isfile(live_spool))
            self.assertFalse(os.path.exists(old_orphan_spool))
            self.assertTrue(os.path.isfile(fresh_unknown_spool))
            self.assertTrue(self.bracket_v1.sudo().attachment_id.exists())
        finally:
            for p in (old_orphan_spool, fresh_unknown_spool, live_spool):
                if os.path.exists(p):
                    os.remove(p)
