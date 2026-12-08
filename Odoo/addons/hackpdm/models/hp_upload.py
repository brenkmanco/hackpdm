"""Chunked file uploads spooled to the filestore so large files never bloat the database."""
import base64
import binascii
import hashlib
import logging
import os
import re
import secrets
import shutil
from datetime import timedelta

from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError
from odoo.tools import config

from . import hp_guard

_logger = logging.getLogger(__name__)

MAX_CHUNK_BYTES = 8 * 1024 * 1024
MAX_FILE_BYTES = 2**31 - 1
UPLOAD_LIFETIME = timedelta(days=1)
_SHA1 = re.compile(r"^[0-9a-f]{40}$")


def _spool_dir(dbname):
    return os.path.join(config.filestore(dbname), "hackpdm_uploads")


class hp_upload(models.Model):
    _name = "hp.upload"
    _description = "file being uploaded in pieces"
    _inherit = "hp.domain.guard"

    size = fields.Integer(string="file size", required=True, readonly=True)
    checksum = fields.Char(string="expected SHA-1", required=True, readonly=True)
    received = fields.Integer(string="bytes received", default=0, readonly=True)
    state = fields.Selection(
        [("open", "Receiving"), ("done", "Verified"), ("used", "Committed")],
        default="open", required=True, readonly=True,
    )
    token = fields.Char(readonly=True, copy=False, groups="hackpdm.group_pdm_admin")

    @api.model_create_multi
    def create(self, vals_list):
        if not hp_guard.is_pdm_admin(self.env):
            raise AccessError("Uploads must be started with upload_begin.")
        cleaned = []
        for vals in vals_list:
            hp_guard.require_dict(vals, "Upload")
            row = dict(vals)
            row["token"] = row.get("token") or secrets.token_hex(16)
            cleaned.append(row)
        return super().create(cleaned)

    @api.model
    def upload_begin(self, size, checksum):
        """Start a chunked upload and return its id and max chunk_size."""
        self.check_access_rights("create")
        hp_guard.require_int(size, f"upload_begin: invalid size {size!r}", min_value=0)
        if size > MAX_FILE_BYTES:
            raise UserError(f"Files larger than {MAX_FILE_BYTES} bytes cannot be stored.")
        if not isinstance(checksum, str) or not _SHA1.match(checksum.lower()):
            raise UserError("upload_begin: checksum must be a SHA-1 in hex")
        upload = self.sudo().create({"size": size, "checksum": checksum.lower(), "token": secrets.token_hex(16)})
        open(upload._spool_path(create_dir=True), "wb").close()
        return {"id": upload.id, "chunk_size": MAX_CHUNK_BYTES}

    @api.model
    def upload_chunk(self, upload_id, offset, data):
        """Append one sequential base64 chunk at offset; returns total bytes received."""
        upload = self._own_open_upload(upload_id)
        hp_guard.require_int(offset, f"upload_chunk: invalid offset {offset!r}", min_value=0)
        if not isinstance(data, str):
            raise UserError("upload_chunk: data is not base64")
        if offset != upload.received:
            return upload.received
        try:
            raw = base64.b64decode(data, validate=True)
        except (binascii.Error, ValueError, TypeError):
            raise UserError("upload_chunk: data is not base64")
        if len(raw) > MAX_CHUNK_BYTES:
            raise UserError(f"upload_chunk: a chunk may hold at most {MAX_CHUNK_BYTES} bytes")
        if offset + len(raw) > upload.size:
            raise UserError("upload_chunk: more data than the file's size")
        with open(upload._spool_path(), "r+b") as spool:
            spool.truncate(offset)
            spool.seek(offset)
            spool.write(raw)
        received = offset + len(raw)
        upload.sudo().write({"received": received})
        return received

    @api.model
    def upload_finish(self, upload_id):
        """Verify received length and SHA-1; reset to 0 and return False on mismatch."""
        upload = self._own_open_upload(upload_id)
        if upload.received != upload.size:
            raise UserError(f"upload_finish: received {upload.received} of {upload.size} bytes")
        if upload._spool_checksum() != upload.checksum:
            _logger.warning("upload %s arrived damaged; reset for a resend", upload.id)
            upload.sudo().write({"received": 0})
            return False
        upload.sudo().write({"state": "done"})
        return True

    def _attach_to(self, version):
        """Store this verified upload as version's binary attachment and schedule spool removal."""
        self.ensure_one()
        spool_path = self._spool_path()
        if not os.path.isfile(spool_path):
            raise UserError(f"Upload {self.id} spool file is missing.")
        Attachment = self.env["ir.attachment"].sudo()
        values = {
            "name": f"{version.id}.{version.name}",
            "type": "binary",
            "res_model": version._name,
            "res_field": "file_contents",
            "res_id": version.id,
            "mimetype": self._spool_mimetype(),
        }
        if Attachment._storage() == "file":
            fname = f"{self.checksum[:2]}/{self.checksum}"
            target = Attachment._full_path(fname)
            if not os.path.isfile(target):
                os.makedirs(os.path.dirname(target), exist_ok=True)
                Attachment._mark_for_gc(fname)
                _link_or_copy(spool_path, target)
            attachment = Attachment.create(values)
            self.env.cr.execute(
                "UPDATE ir_attachment SET store_fname = %s, checksum = %s, file_size = %s, "
                "index_content = NULL, db_datas = NULL WHERE id = %s",
                [fname, self.checksum, self.size, attachment.id],
            )
            attachment.invalidate_recordset()
        else:
            with open(spool_path, "rb") as spool:
                attachment = Attachment.create(dict(values, raw=spool.read()))
        version.sudo().write({"attachment_id": attachment.id})
        self.sudo().write({"state": "used"})
        spool_paths = self.env.context.get("_commit_spool_paths")
        if isinstance(spool_paths, list):
            spool_paths.append((self.id, spool_path))
        else:
            self.env.cr.postcommit.add(
                lambda uid=self.id, db=self.env.cr.dbname, p=spool_path: _remove_file_if_used(db, uid, p)
            )
        return attachment

    def _spool_mimetype(self):
        try:
            import magic
            with open(self._spool_path(), "rb") as spool:
                return magic.Magic(mime=True).from_buffer(spool.read(8192)) or "application/octet-stream"
        except Exception:  # noqa: BLE001
            return "application/octet-stream"

    def _lock_for_update(self, upload, invalidate_fields):
        self.env.cr.execute("SELECT id FROM hp_upload WHERE id = %s FOR UPDATE", [upload.id])
        upload.invalidate_recordset(invalidate_fields)

    @api.model
    def _committable(self, upload_id):
        """Return the locked, verified, unused upload owned by the current user (or admin)."""
        msg = f"Upload {upload_id!r} is not a finished upload."
        upload = hp_guard.require_record(self.env, "hp.upload", upload_id, not_found_msg=msg, sudo=True)
        self._lock_for_update(upload, ["state", "create_uid"])
        if upload.state != "done":
            raise UserError(msg)
        if upload.create_uid.id != self.env.uid and not hp_guard.is_pdm_admin(self.env):
            raise AccessError("You can only commit your own uploads.")
        return upload

    @api.model
    def _gc_uploads(self):
        """Remove committed uploads and stale uncommitted uploads older than UPLOAD_LIFETIME."""
        cutoff = fields.Datetime.now() - UPLOAD_LIFETIME
        self.env["hp.upload"].flush_model(["state", "create_date", "token"])
        self.env.cr.execute(
            "SELECT id FROM hp_upload WHERE state = 'used' OR create_date < %s ORDER BY id FOR UPDATE SKIP LOCKED",
            [cutoff],
        )
        locked_ids = [row[0] for row in self.env.cr.fetchall()]
        if not locked_ids:
            return 0
        stale = self.sudo().browse(locked_ids)
        stale.invalidate_recordset(["state", "create_date", "token"])
        stale = stale.filtered(lambda u: u.state == "used" or (u.create_date and u.create_date < cutoff))
        if not stale:
            return 0
        spool_paths = [upload._spool_path() for upload in stale if upload.token]
        count = len(stale)
        stale.unlink()
        for path in spool_paths:
            self.env.cr.postcommit.add(lambda p=path: _remove_file(p))
        return count

    def _own_open_upload(self, upload_id):
        upload = hp_guard.require_record(
            self.env, "hp.upload", upload_id, not_found_msg=f"Upload {upload_id!r} does not exist."
        )
        if upload.create_uid.id != self.env.uid and not self.env.su:
            raise AccessError("You can only add to your own uploads.")
        self._lock_for_update(upload, ["received", "state"])
        if upload.state != "open":
            raise UserError(f"Upload {upload_id} is already finished.")
        return upload

    def _spool_path(self, create_dir=False):
        self.ensure_one()
        directory = _spool_dir(self.env.cr.dbname)
        if create_dir:
            os.makedirs(directory, exist_ok=True)
        return os.path.join(directory, f"{self.id}-{self.sudo().token}")

    def _spool_checksum(self):
        sha1 = hashlib.sha1()
        with open(self._spool_path(), "rb") as spool:
            for block in iter(lambda: spool.read(1024 * 1024), b""):
                sha1.update(block)
        return sha1.hexdigest()

    def _remove_spool(self):
        _remove_file(self._spool_path())


def _link_or_copy(source, target):
    try:
        os.link(source, target)
    except OSError:
        shutil.copyfile(source, target)


def _remove_file(path):
    try:
        os.remove(path)
    except FileNotFoundError:
        pass
    except OSError as exc:
        _logger.warning("could not remove upload spool %s: %s", path, exc)


def _remove_file_if_used(dbname, upload_id, path):
    try:
        from odoo import registry
        with registry(dbname).cursor() as cr:
            cr.execute("SELECT state FROM hp_upload WHERE id = %s", [upload_id])
            row = cr.fetchone()
            if not row or row[0] != "used":
                return
    except Exception as exc:  # noqa: BLE001
        _logger.warning("could not verify upload %s state before removing spool %s: %s", upload_id, path, exc)
        return
    _remove_file(path)
