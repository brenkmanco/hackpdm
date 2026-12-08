"""Large-file transfer: chunked uploads (hp.upload), committing uploads, and chunked read_contents."""
import base64
import hashlib
import os
import secrets
from datetime import timedelta

from odoo import SUPERUSER_ID, api, fields
from odoo.exceptions import AccessError, UserError
from odoo.tests import tagged

from ..models.hp_upload import MAX_CHUNK_BYTES
from .common import HackpdmCase, b64


@tagged("post_install", "-at_install")
class TestTransfer(HackpdmCase):

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.alice = cls._create_user("Alice Transfer", "hp_tr_alice")
        cls.bob = cls._create_user("Bob Transfer", "hp_tr_bob")
        cls.viewer = cls._create_viewer("hp_tr_viewer", "Viewer Transfer")
        cls.node = cls.env["hp.node"].create({"name": "hp-tr-node"})
        cls.env["hp.type"].create({"file_ext": "bin", "description": "Binary"})
        cls.env["hp.type"].create({"file_ext": "txt", "description": "Text"})
        cls.folder = cls._make_dir("hp_tr_tests")
        cls.big = os.urandom(MAX_CHUNK_BYTES + 12345)

    def _upload(self, user, data, finish=True):
        Upload = self.env["hp.upload"].with_user(user)
        started = Upload.upload_begin(len(data), hashlib.sha1(data).hexdigest())
        offset = 0
        while offset < len(data):
            piece = data[offset:offset + started["chunk_size"]]
            offset = Upload.upload_chunk(started["id"], offset, b64(piece))
            self._next_rpc()
        if finish:
            Upload.upload_finish(started["id"])
            self._next_rpc()
        return started["id"]

    def _commit_new_file(self, user, name, upload_id):
        commit = self._commit(user, name="transfer")
        self._stage_new_file(user, commit, name, upload_id=upload_id)
        return self._run_commit(user, commit)

    def _read_all(self, user, version_id, length):
        out, offset = b"", 0
        while True:
            piece = self.env["hp.version"].with_user(user).read_contents(version_id, offset, length)
            data = base64.b64decode(piece["data"])
            if not data:
                return out, piece
            out += data
            offset += len(data)

    # ------------------------------------------------------------ upload and commit

    def test_large_file_round_trip(self):
        upload_id = self._upload(self.alice, self.big)
        result = self._commit_new_file(self.alice, "big.bin", upload_id)
        self.assertTrue(result["committed"], result["message_exception"])

        entry = self.env["hp.entry"].search([("name", "=", "big.bin"), ("dir_id", "=", self.folder.id)])
        version = entry.latest_version_id
        self.assertEqual(version.file_size, len(self.big))
        self.assertEqual(version.checksum, hashlib.sha1(self.big).hexdigest())
        self.assertEqual(base64.b64decode(version.file_contents), self.big)
        self.assertEqual(self.env["hp.upload"].sudo().browse(upload_id).state, "used")

        attachment = version.sudo().attachment_id
        self.assertEqual(attachment.store_fname, f"{version.checksum[:2]}/{version.checksum}")
        self.assertTrue(os.path.isfile(attachment._full_path(attachment.store_fname)))
        self.assertFalse(attachment.index_content)

        got, last = self._read_all(self.viewer, version.id, 3 * 1024 * 1024)
        self.assertEqual(got, self.big)
        self.assertEqual(last["size"], len(self.big))
        self.assertEqual(last["checksum"], version.checksum)

    def test_text_file_upload_is_not_indexed(self):
        data = b"plain text words " * 1000
        result = self._commit_new_file(self.alice, "notes.txt", self._upload(self.alice, data))
        self.assertTrue(result["committed"], result["message_exception"])
        entry = self.env["hp.entry"].search([("name", "=", "notes.txt"), ("dir_id", "=", self.folder.id)])
        version = entry.latest_version_id
        self.assertFalse(version.sudo().attachment_id.index_content)
        self.assertEqual(base64.b64decode(version.file_contents), data)

    def test_same_file_twice_shares_the_stored_copy(self):
        data = b"identical contents"
        for name in ("one.bin", "two.bin"):
            self.assertTrue(self._commit_new_file(self.alice, name, self._upload(self.alice, data))["committed"])
        versions = self.env["hp.entry"].search([("name", "in", ["one.bin", "two.bin"])]).latest_version_id
        self.assertEqual(len(set(versions.sudo().attachment_id.mapped("store_fname"))), 1)
        for version in versions:
            self.assertEqual(base64.b64decode(version.file_contents), data)

    def test_empty_file_upload(self):
        result = self._commit_new_file(self.alice, "empty.bin", self._upload(self.alice, b""))
        self.assertTrue(result["committed"], result["message_exception"])

    def test_retried_or_out_of_order_chunk_is_ignored(self):
        data = b"0123456789" * 10
        Upload = self.env["hp.upload"].with_user(self.alice)
        upload_id = Upload.upload_begin(len(data), hashlib.sha1(data).hexdigest())["id"]
        self.assertEqual(Upload.upload_chunk(upload_id, 0, b64(data[:40])), 40)
        self.assertEqual(Upload.upload_chunk(upload_id, 0, b64(data[:40])), 40)
        self.assertEqual(Upload.upload_chunk(upload_id, 60, b64(data[60:])), 40)
        with self.assertRaises(UserError):
            Upload.upload_finish(upload_id)
        self.assertEqual(Upload.upload_chunk(upload_id, 40, b64(data[40:])), len(data))
        with self.assertRaises(UserError):
            Upload.upload_chunk(upload_id, len(data), b64(b"x"))
        self.assertTrue(Upload.upload_finish(upload_id))
        with self.assertRaises(UserError):
            Upload.upload_chunk(upload_id, 0, b64(data[:1]))

    def test_damaged_upload_is_refused(self):
        data = b"what was sent"
        Upload = self.env["hp.upload"].with_user(self.alice)
        upload_id = Upload.upload_begin(len(data), hashlib.sha1(b"something else!").hexdigest())["id"]
        Upload.upload_chunk(upload_id, 0, b64(data))
        self.assertFalse(Upload.upload_finish(upload_id))
        upload = self.env["hp.upload"].sudo().browse(upload_id)
        self.assertEqual((upload.state, upload.received), ("open", 0))
        self.assertEqual(Upload.upload_chunk(upload_id, 0, b64(data)), len(data))
        self.assertFalse(self._commit_new_file(self.alice, "damaged.bin", upload_id)["committed"])

    def test_bad_arguments_are_refused(self):
        Upload = self.env["hp.upload"].with_user(self.alice)
        self._assert_raises_all(
            UserError,
            ((-1, "a" * 40), (2**31, "a" * 40), (10, "nothex"), ("10", "a" * 40)),
            lambda args: Upload.upload_begin(*args),
        )
        upload_id = Upload.upload_begin(10, "a" * 40)["id"]
        self._assert_raises_all(
            UserError,
            ("not base64!", b64(b"x" * (MAX_CHUNK_BYTES + 1))),
            lambda payload: Upload.upload_chunk(upload_id, 0, payload),
        )

    def test_unfinished_upload_cannot_be_committed(self):
        result = self._commit_new_file(self.alice, "half.bin", self._upload(self.alice, b"half", finish=False))
        self.assertFalse(result["committed"])
        self.assertIn("not a finished upload", result["message_exception"])

    def test_upload_can_be_committed_once(self):
        upload_id = self._upload(self.alice, b"once")
        self.assertTrue(self._commit_new_file(self.alice, "once.bin", upload_id)["committed"])
        self.assertFalse(self._commit_new_file(self.alice, "twice.bin", upload_id)["committed"])

    # ------------------------------------------------------------ other users

    def test_cannot_use_someone_elses_upload(self):
        upload_id = self._upload(self.alice, b"alice's file", finish=False)
        Bob = self.env["hp.upload"].with_user(self.bob)
        with self.assertRaises(AccessError):
            Bob.upload_chunk(upload_id, 0, b64(b"bob"))
        with self.assertRaises(AccessError):
            Bob.upload_finish(upload_id)
        self.assertFalse(Bob.search([("id", "=", upload_id)]))
        self.env["hp.upload"].with_user(self.alice).upload_finish(upload_id)
        self._next_rpc()
        self.assertFalse(self._commit_new_file(self.bob, "stolen.bin", upload_id)["committed"])

    def test_viewer_cannot_upload(self):
        with self.assertRaises(AccessError):
            self.env["hp.upload"].with_user(self.viewer).upload_begin(1, "a" * 40)

    def test_cannot_swap_a_versions_file(self):
        _, version = self._make_file("fixed.txt", b"original")
        other = self.env["ir.attachment"].create({"name": "other", "raw": b"other"})
        with self.assertRaises(AccessError):
            version.with_user(self.alice).write({"attachment_id": other.id})

    # ------------------------------------------------------------ reading & GC

    def test_read_contents_bounds(self):
        _, version = self._make_file("small.txt", b"small file")
        Version = self.env["hp.version"].with_user(self.alice)
        self.assertEqual(base64.b64decode(Version.read_contents(version.id, 6, 100)["data"]), b"file")
        self.assertEqual(Version.read_contents(version.id, 1000, 10)["data"], "")
        self._assert_raises_all(
            UserError,
            ((version.id, -1, 10), (version.id, 0, -5), ("1", 0, 10), (999999999, 0, 10)),
            lambda bad: Version.read_contents(*bad),
        )

    def test_old_uploads_are_removed(self):
        stale = self._upload(self.alice, b"forgotten", finish=False)
        fresh = self._upload(self.alice, b"in progress", finish=False)
        Upload = self.env["hp.upload"].sudo()
        path = Upload.browse(stale)._spool_path()
        self.env.cr.execute(
            "UPDATE hp_upload SET create_date = %s WHERE id = %s",
            [fields.Datetime.now() - timedelta(days=2), stale],
        )
        self._next_rpc()
        Upload._gc_uploads()
        self.assertFalse(Upload.browse(stale).exists())
        self.assertTrue(os.path.exists(path))
        self.env.cr.postcommit.run()
        self.assertFalse(os.path.exists(path))
        self.assertTrue(Upload.browse(fresh).exists())

    def test_gc_uploads_skips_locked_upload_during_commit(self):
        Upload = self.env["hp.upload"].sudo()
        dummy = Upload.browse(self._upload(self.alice, b"dir-init", finish=False))
        spool_dir = os.path.dirname(dummy._spool_path())
        os.makedirs(spool_dir, exist_ok=True)
        old_dt = fields.Datetime.now() - timedelta(days=2)
        created_ids = []
        spools = []

        def seed_stale_upload(cr, payload):
            token = secrets.token_hex(16)
            cr.execute(
                "INSERT INTO hp_upload "
                "(size, checksum, received, state, token, create_uid, write_uid, create_date, write_date) "
                "VALUES (%s, %s, %s, 'done', %s, %s, %s, %s, %s) RETURNING id",
                [
                    len(payload), hashlib.sha1(payload).hexdigest(), len(payload),
                    token, SUPERUSER_ID, SUPERUSER_ID, old_dt, old_dt,
                ],
            )
            uid = cr.fetchone()[0]
            spool = os.path.join(spool_dir, f"{uid}-{token}")
            with open(spool, "wb") as f:
                f.write(payload)
            created_ids.append(uid)
            spools.append(spool)
            return uid, spool

        with self.registry.cursor() as cr_setup:
            locked_id, locked_spool = seed_stale_upload(cr_setup, b"lock")
            unlocked_id, unlocked_spool = seed_stale_upload(cr_setup, b"free")
            cr_setup.commit()

        try:
            with self.registry.cursor() as cr_commit, self.registry.cursor() as cr_gc:
                env_commit = api.Environment(cr_commit, SUPERUSER_ID, {})
                self.assertEqual(env_commit["hp.upload"]._committable(locked_id).id, locked_id)

                env_gc = api.Environment(cr_gc, SUPERUSER_ID, {})
                removed = env_gc["hp.upload"].sudo()._gc_uploads()
                cr_gc.commit()

                self.assertGreaterEqual(removed, 1)
                cr_gc.execute("SELECT id FROM hp_upload WHERE id = %s", [unlocked_id])
                self.assertIsNone(cr_gc.fetchone())
                cr_gc.execute("SELECT id FROM hp_upload WHERE id = %s", [locked_id])
                self.assertIsNotNone(cr_gc.fetchone())
                self.assertTrue(os.path.isfile(locked_spool), "GC deleted spool of locked upload!")
                self.assertFalse(os.path.exists(unlocked_spool), "GC did not remove unlocked stale spool")

                cr_commit.execute("SELECT state FROM hp_upload WHERE id = %s", [locked_id])
                self.assertEqual(cr_commit.fetchone()[0], "done")
                cr_commit.rollback()
        finally:
            if created_ids:
                with self.registry.cursor() as cr_clean:
                    cr_clean.execute("DELETE FROM hp_upload WHERE id = ANY(%s)", [created_ids])
                    cr_clean.commit()
            for p in spools:
                if os.path.exists(p):
                    os.remove(p)

    def test_failed_commit_savepoint_rollback_preserves_upload_spool(self):
        locked_entry, _ = self._make_file("locked_for_rollback.txt", b"v1", user=self.alice, node=self.node)
        self._next_rpc()

        upload_id = self._upload(self.bob, b"preserve-my-spool-across-savepoint-rollback")
        upload = self.env["hp.upload"].sudo().browse(upload_id)
        spool_path = upload._spool_path()
        self.assertTrue(os.path.isfile(spool_path))
        postcommit_before = len(self.env.cr.postcommit._funcs)

        commit = self._commit(self.bob, name="rb_spool")
        self._stage_new_file(self.bob, commit, "will_rollback.txt", upload_id=upload_id)
        self._stage(self.bob, commit, "hp.version", {
            "__internal__existing": True, "name": "locked_for_rollback.txt",
            "dir_id": self.folder.id, "entry_id": locked_entry.id,
            "node_id": self.node.id, "file_contents": b64(b"hijack"),
        })

        result = self._run_commit(self.bob, commit)
        self.assertTrue(result["errored"])
        self.assertFalse(result["committed"])
        upload.invalidate_recordset(["state"])
        self.assertEqual(upload.state, "done")
        self.assertTrue(os.path.isfile(spool_path))
        self.assertEqual(len(self.env.cr.postcommit._funcs), postcommit_before)

        retry = self._commit_new_file(self.bob, "retried_clean.bin", upload_id)
        self.assertTrue(retry["committed"], retry["message_exception"])
        upload.invalidate_recordset(["state"])
        self.assertEqual(upload.state, "used")
