import base64
import logging
import os
import re
import threading
import time

from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError, ValidationError

from . import hp_guard

_logger = logging.getLogger(__name__)

_IMMUTABLE_VERSION_FIELDS = frozenset((
    "entry_id", "file_contents", "attachment_id", "node_id",
    "child_ids", "parent_ids", "version_property_ids", "release_id", "node_latest_ids",
))
_CREATE_FORBIDDEN_VERSION_FIELDS = frozenset((
    "attachment_id", "child_ids", "parent_ids", "version_property_ids", "release_id", "node_latest_ids",
))
_CHECKOUT_VERSION_FIELDS = frozenset(("checkout_user", "checkout_date", "checkout_node"))
_MAX_PREVIEW_IMAGE_BYTES = 4 * 1024 * 1024
_IMAGE_PREFIXES = (b"\x89PNG\r\n\x1a\n", b"\xff\xd8\xff", b"GIF87a", b"GIF89a", b"BM")

_DEPENDENCY_RECURSION_SQL = """
    SELECT c.child_id
    FROM dependency_versions p
    JOIN hp_version_relationship c ON c.parent_id = p.version_id
    JOIN hp_version vc ON vc.id = c.child_id
    JOIN hp_entry ec ON ec.id = vc.entry_id
    WHERE COALESCE(ec.deleted, false) = false
"""


def _is_supported_preview_image(raw: bytes) -> bool:
    return raw.startswith(_IMAGE_PREFIXES) or (len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP")


def _validate_base64_contents(fc):
    if not isinstance(fc, (str, bytes)):
        raise UserError("file_contents must be base64-encoded data.")
    try:
        raw_fc = re.sub(r"\s+", "", fc).encode("ascii") if isinstance(fc, str) else re.sub(rb"\s+", b"", fc)
        base64.b64decode(raw_fc, validate=True)
    except (ValueError, TypeError):
        raise UserError("file_contents must be valid base64 data.")


class hp_version(models.Model):
    _name = "hp.version"
    _description = "hp version"
    _inherit = "hp.common.model"

    name = fields.Char(related="entry_id.name", string="file name")
    checksum = fields.Char(related="attachment_id.checksum", string="sha checksum")
    file_ext = fields.Char(related="entry_id.type_id.file_ext", string="file extension")
    directory_complete_name = fields.Char(related="entry_id.directory_complete_name", string="directory folder pathway")
    windows_complete_name = fields.Char(related="entry_id.windows_complete_name", string="windows directory path name")
    checkout_date = fields.Datetime(string="checkout date")
    file_modify_stamp = fields.Datetime(string="modified date", default=lambda self: fields.Datetime.now())
    file_size = fields.Integer(related="attachment_id.file_size", string="file size", store=True)
    preview_image = fields.Image("preview image")
    file_contents = fields.Binary(string="file contents", attachment=True)
    deleted = fields.Boolean(related="entry_id.deleted", string="entry deleted")
    is_checked_out = fields.Boolean(related="entry_id.is_checked_out", string="is checked out")
    is_checkout_version = fields.Boolean(
        compute="_compute_is_checkout_version",
        string="if entry is checked out, is this the checked out version?",
    )
    is_latest_version = fields.Boolean(compute="_compute_is_latest_version", string="is this the latest version?")
    dir_id = fields.Many2one(comodel_name="hp.directory", related="entry_id.dir_id", string="directory")
    entry_id = fields.Many2one(comodel_name="hp.entry", index=True, ondelete="cascade", string="entry")
    node_id = fields.Many2one(comodel_name="hp.node", ondelete="set null", string="node")
    checkout_user = fields.Many2one(
        comodel_name="res.users", index=True, ondelete="set null", string="user that checked out entry"
    )
    checkout_node = fields.Many2one(
        comodel_name="hp.node", ondelete="set null", string="node that has checked out entry"
    )
    attachment_id = fields.Many2one(
        comodel_name="ir.attachment", compute="_compute_attachment",
        ondelete="set null", store=True, string="attachment",
    )
    release_id = fields.Many2one(comodel_name="hp.release", ondelete="set null")
    attachment_ids = fields.One2many(
        comodel_name="ir.attachment", inverse_name="res_id",
        domain=[("res_model", "=", "hp.version"), ("type", "=", "binary")],
        auto_join=True, string="Documents",
    )
    parent_ids = fields.Many2many(
        comodel_name="hp.version", relation="hp_version_relationship",
        column1="child_id", column2="parent_id", string="parent versions",
    )
    child_ids = fields.Many2many(
        comodel_name="hp.version", relation="hp_version_relationship",
        column1="parent_id", column2="child_id", string="child versions",
    )
    version_property_ids = fields.One2many(
        comodel_name="hp.version.property", inverse_name="version_id", string="version properties"
    )
    node_latest_ids = fields.Many2many(comodel_name="hp.node")

    def init(self):
        """Ensure composite indexes on hp_version_relationship for fast recursive traversals."""
        self.env.cr.execute("SELECT to_regclass('hp_version_relationship')")
        if not self.env.cr.fetchone()[0]:
            return
        for idx_name, cols in (
            ("hp_version_rel_parent_child_idx", "parent_id, child_id"),
            ("hp_version_rel_child_parent_idx", "child_id, parent_id"),
        ):
            self.env.cr.execute(f"CREATE INDEX IF NOT EXISTS {idx_name} ON hp_version_relationship ({cols})")

    @staticmethod
    def _clean_int_ids(ids):
        return hp_guard.clean_id_list(ids, allow_set=True, error_msg=f"Expected positive integer IDs, got {ids!r}.")

    def _lock_entries_for_create(self, vals_list):
        """Serialize concurrent version creation per entry and refresh cached entry/version state."""
        lock_entry_ids = sorted({vals["entry_id"] for vals in vals_list if hp_guard.is_pos_int(vals.get("entry_id"))})
        if not lock_entry_ids:
            return
        self.env["hp.entry"].flush_model()
        self.env["hp.version"].flush_model()
        self.env.cr.execute("SELECT id FROM hp_entry WHERE id = ANY(%s) ORDER BY id FOR UPDATE", (lock_entry_ids,))
        # Touch locked rows in MVCC so waiting REPEATABLE READ transactions retry with a fresh snapshot.
        self.env.cr.execute("UPDATE hp_entry SET write_date = write_date WHERE id = ANY(%s)", (lock_entry_ids,))
        self.env["hp.entry"].browse(lock_entry_ids).invalidate_recordset()
        self.env["hp.version"].invalidate_model(["entry_id", "checkout_user", "checkout_date", "checkout_node"])

    def _validate_node_id(self, node_id, label="node"):
        hp_guard.require_record(
            self.env, "hp.node", node_id,
            invalid_msg=f"Invalid {label} ID {node_id!r}.",
            not_found_msg=f"Node with ID {node_id} does not exist.",
        )

    def _validate_create_payload(self, vals, is_admin, seen_entries):
        entry_id = vals.get("entry_id")
        self._check_entry_accepts_version(entry_id, check_user_rules=not is_admin)
        if not is_admin:
            if entry_id in seen_entries:
                raise UserError("Cannot create multiple versions for the same entry in a single batch.")
            seen_entries.add(entry_id)
        if "file_contents" in vals and vals["file_contents"] is not False and vals["file_contents"] is not None:
            _validate_base64_contents(vals["file_contents"])
        if "node_id" in vals and vals["node_id"] is not False and vals["node_id"] is not None:
            self._validate_node_id(vals["node_id"])
        if vals.get("preview_image"):
            self._validate_preview_image_payload(vals["preview_image"])

    @api.model_create_multi
    def create(self, vals_list):
        """Create versions while enforcing checkout rules, immutable-field restrictions, and locking."""
        is_admin = hp_guard.is_pdm_admin(self.env)
        for vals in vals_list:
            hp_guard.require_dict(vals, "Version")
            if not is_admin:
                if any(vals.get(f) for f in _CHECKOUT_VERSION_FIELDS):
                    raise AccessError("A new version cannot be created checked out; use checkout_entry.")
                forbidden = _CREATE_FORBIDDEN_VERSION_FIELDS.intersection(vals)
                if forbidden:
                    raise AccessError(
                        f"Non-administrators cannot set {', '.join(sorted(forbidden))} when creating a version."
                    )
        self._lock_entries_for_create(vals_list)
        seen_entries = set()
        for vals in vals_list:
            self._validate_create_payload(vals, is_admin, seen_entries)
        records = super().create(vals_list)
        records._clear_prior_checkouts()
        return records

    def _clear_prior_checkouts(self):
        for rec in self:
            if rec.entry_id:
                held = rec.entry_id.version_ids.filtered(lambda v: v.checkout_user and v != rec)
                if held:
                    held.sudo().write({"checkout_user": False, "checkout_date": False, "checkout_node": False})

    def _check_entry_accepts_version(self, entry_id, check_user_rules=True):
        """Require an existing active entry; enforce non-deleted and checkout rules for non-admins."""
        entry = hp_guard.require_record(
            self.env, "hp.entry", entry_id,
            invalid_msg="A version must belong to an existing entry (entry_id is required).",
            not_found_msg=f"Entry {entry_id} does not exist.",
        )
        entry._check_accepts_new_version(self.env.uid, check_user_rules=check_user_rules, commit_mode=False)

    def write(self, vals):
        """Write version fields, keeping committed version snapshots immutable for non-admins."""
        if not hp_guard.is_pdm_admin(self.env):
            locked = _IMMUTABLE_VERSION_FIELDS.intersection(vals)
            if locked:
                raise AccessError(
                    f"Committed versions cannot be changed ({', '.join(sorted(locked))}); commit a new version instead."
                )
            if _CHECKOUT_VERSION_FIELDS.intersection(vals):
                self._check_checkout_write(vals)
        if "preview_image" in vals:
            self._check_preview_image_write(vals)
        return super().write(vals)

    @staticmethod
    def _validate_preview_image_payload(payload):
        if not payload:
            return
        try:
            raw = base64.b64decode(payload, validate=True) if isinstance(payload, (str, bytes)) else None
        except (ValueError, TypeError):
            raw = None
        if not raw:
            raise ValidationError("Preview image must be valid base64 image data.")
        if len(raw) > _MAX_PREVIEW_IMAGE_BYTES:
            raise ValidationError("Preview image exceeds the 4 MiB maximum size.")
        if not _is_supported_preview_image(raw):
            raise ValidationError("Preview image must be a PNG, JPEG, BMP, GIF, or WebP image.")

    def _check_preview_image_write(self, vals):
        if not hp_guard.is_pdm_admin(self.env):
            uid = self.env.uid
            for rec in self:
                if rec.create_uid.id != uid and rec.entry_id.checkout_user.id != uid:
                    raise AccessError(
                        "Only an administrator, the checkout holder, or the version creator "
                        "can replace a preview image."
                    )
        self._validate_preview_image_payload(vals.get("preview_image"))

    def _check_checkout_write(self, vals):
        new_holder = hp_guard.check_checkout_target(self.env.uid, vals.get("checkout_user"))
        if "checkout_node" in vals and vals["checkout_node"] is not False and vals["checkout_node"] is not None:
            self._validate_node_id(vals["checkout_node"], "checkout node")
        for rec in self:
            if not rec.entry_id or rec != rec.entry_id.latest_version_id:
                raise UserError("Only the latest version of an entry can be checked out or checked in.")
            for holder in (rec.checkout_user, rec.entry_id.checkout_user):
                if holder and holder.id != self.env.uid:
                    raise UserError(
                        f"'{rec.entry_id.name}' is checked out to {holder.name}; "
                        f"only they or an administrator can change it."
                    )
            if new_holder and rec.entry_id.deleted:
                raise UserError(f"'{rec.entry_id.name}' is deleted and cannot be checked out.")
            if new_holder and rec.entry_id._has_deleted_directory():
                raise UserError(f"Directory of '{rec.entry_id.name}' has been deleted and cannot be checked out.")

    @api.constrains("child_ids", "parent_ids")
    def _check_not_own_dependency(self):
        for rec in self:
            if rec in rec.child_ids or rec in rec.parent_ids:
                raise ValidationError(f"Version {rec.id} cannot depend on itself.")

    @api.depends("checkout_user", "entry_id.version_ids")
    def _compute_is_checkout_version(self):
        for rec in self:
            rec.is_checkout_version = bool(rec.checkout_user) and rec.id == rec.entry_id.latest_version_id.id

    @api.depends("entry_id.latest_version_id")
    def _compute_is_latest_version(self):
        for record in self:
            record.is_latest_version = record.entry_id.latest_version_id.id == record.id

    @api.depends("file_contents")
    def _compute_attachment(self):
        for rec in self:
            rec.attachment_id = self.env["ir.attachment"].search([
                ("res_model", "=", rec._name),
                ("res_id", "=", rec.id),
                ("res_field", "=", "file_contents"),
            ], limit=1)

    def _run_dependency_cte(self, model_name, raw_ids, cte_prefix, *, select_entries=False):
        self.env["hp.version"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        clean_ids = self._clean_int_ids(raw_ids)
        if not clean_ids:
            return self.env[model_name], []
        records = self.env[model_name].browse(clean_ids).exists()
        if not records:
            return records, []
        records.check_access_rule("read")
        self.env.flush_all()
        select_tail = (
            "SELECT DISTINCT v.entry_id FROM dependency_versions d "
            "JOIN hp_version v ON v.id = d.version_id WHERE v.entry_id IS NOT NULL"
            if select_entries
            else "SELECT DISTINCT version_id FROM dependency_versions"
        )
        query = f"WITH RECURSIVE {cte_prefix} UNION {_DEPENDENCY_RECURSION_SQL}) {select_tail};"
        self.env.cr.execute(query, (records.ids,))
        return records, [row[0] for row in self.env.cr.fetchall()]

    @api.model
    def get_recursive_dependency(self, version_ids):
        """Return the given versions and all non-deleted versions they transitively reference."""
        _records, found = self._run_dependency_cte(
            "hp.version", version_ids,
            "dependency_versions (version_id) AS (SELECT id FROM hp_version WHERE id = ANY(%s)",
            select_entries=False,
        )
        return set(found) if found else []

    @api.model
    def get_recursive_dependency_versions(self, version_ids):
        """Same as get_recursive_dependency, returned as a list for RPC callers."""
        return list(self.get_recursive_dependency(version_ids))

    @api.model
    def get_recursive_dependency_entries(self, version_ids, node_id=False, update=False):
        """Return unique entry ids for the given versions and everything they depend on."""
        if update:
            raise UserError("The update=True option on get_recursive_dependency_entries is deprecated and unsupported.")
        _records, found = self._run_dependency_cte(
            "hp.version", version_ids,
            "dependency_versions (version_id) AS (SELECT id FROM hp_version WHERE id = ANY(%s)",
            select_entries=True,
        )
        return found

    @api.model
    def get_recursive_dependency_entries_by_entries(self, entry_ids):
        """Return the given entry ids plus every entry their latest versions depend on."""
        seed = (
            "latest_versions AS (SELECT MAX(id) AS version_id FROM hp_version "
            "WHERE entry_id = ANY(%s) GROUP BY entry_id), "
            "dependency_versions (version_id) AS (SELECT version_id FROM latest_versions"
        )
        entries, found = self._run_dependency_cte("hp.entry", entry_ids, seed, select_entries=True)
        if not entries:
            return []
        return list(set(found) | set(entries.ids))

    @api.model
    def read_contents(self, version_id, offset=0, length=None):
        """Read a chunk (up to 8 MiB) of a version's stored file as base64 with size and checksum."""
        from .hp_upload import MAX_CHUNK_BYTES
        hp_guard.require_int(version_id, f"read_contents expects a version id, got {version_id!r}")
        hp_guard.require_int(offset, f"read_contents: invalid offset {offset!r}", min_value=0)
        length = MAX_CHUNK_BYTES if length is None else hp_guard.require_int(
            length, f"read_contents: invalid length {length!r}"
        )
        length = min(length, MAX_CHUNK_BYTES)
        version = hp_guard.require_record(
            self.env, "hp.version", version_id, not_found_msg=f"read_contents: version {version_id} does not exist"
        )
        version.check_access_rights("read")
        version.check_access_rule("read")
        attachment = version.sudo().attachment_id
        if not attachment:
            return {"data": "", "size": 0, "checksum": ""}
        if attachment.store_fname:
            with open(attachment._full_path(attachment.store_fname), "rb") as stored:
                stored.seek(offset)
                piece = stored.read(length)
        else:
            piece = (attachment.raw or b"")[offset:offset + length]
        return {
            "data": base64.b64encode(piece).decode(),
            "size": attachment.file_size,
            "checksum": attachment.checksum or "",
        }

    @api.model
    def checkout_entry(self, version_id, node):
        """Check out a file's latest version to the caller on the given node id or name."""
        hp_guard.require_int(version_id, f"checkout_entry expects a version id, got {version_id!r}")
        Node = self.env["hp.node"]
        if hp_guard.is_pos_int(node):
            node_rec = Node.browse(node).exists()
        elif isinstance(node, str) and node:
            node_rec = Node.search([("name", "=", node)], limit=1)
        else:
            node_rec = Node
        if not node_rec:
            raise UserError(f"checkout_entry: node {node!r} not found")
        node_rec.ensure_one()
        v_rec = hp_guard.require_record(
            self.env, "hp.version", version_id, not_found_msg=f"checkout_entry: version {version_id} does not exist"
        )
        entry = v_rec.entry_id
        if entry.deleted:
            raise UserError(f"'{entry.name}' is deleted and cannot be checked out")
        if entry._has_deleted_directory():
            raise UserError(f"Directory of '{entry.name}' has been deleted and cannot be checked out")
        if entry.checkout_user and entry.checkout_user.id != self.env.uid:
            raise UserError(f"'{entry.name}' is already checked out to {entry.checkout_user.name}")
        (entry.latest_version_id or v_rec).write({
            "checkout_user": self.env.uid,
            "checkout_date": fields.Datetime.now(),
            "checkout_node": node_rec.id,
        })
        return True

    def _unlink_orphan_attachments(self, Attachment):
        self.env.cr.execute(
            """
            SELECT a.id FROM ir_attachment a LEFT JOIN hp_version v ON v.id = a.res_id
            WHERE a.res_model = 'hp.version' AND a.res_id IS NOT NULL AND a.res_id > 0 AND v.id IS NULL
            """
        )
        orphan_ids = [row[0] for row in self.env.cr.fetchall()]
        if orphan_ids:
            Attachment.browse(orphan_ids).unlink()
        return len(orphan_ids)

    def _remove_orphan_spools(self, upload_lifetime):
        from .hp_upload import _spool_dir
        spool_dir = _spool_dir(self.env.cr.dbname)
        if not os.path.isdir(spool_dir):
            return 0
        active_spools = {f"{u.id}-{u.token}" for u in self.env["hp.upload"].sudo().search([]) if u.token}
        cutoff_ts = time.time() - upload_lifetime.total_seconds()
        removed = 0
        for entry_name in os.listdir(spool_dir):
            if entry_name in active_spools:
                continue
            full_path = os.path.join(spool_dir, entry_name)
            try:
                if os.path.isfile(full_path) and os.path.getmtime(full_path) < cutoff_ts:
                    os.remove(full_path)
                    removed += 1
            except OSError as exc:
                _logger.warning("cleanup_filestore: failed to inspect/remove %s: %s", full_path, exc)
        return removed

    @api.model
    def cleanup_filestore(self):
        """Remove orphaned version attachments, stale uploads/spools, and unreferenced blobs (admin only)."""
        hp_guard.require_admin(self.env, "cleanup_filestore")
        from .hp_upload import UPLOAD_LIFETIME
        self.env.flush_all()
        Attachment = self.env["ir.attachment"].sudo()
        orphan_attachments = self._unlink_orphan_attachments(Attachment)
        uploads_removed = self.env["hp.upload"].sudo()._gc_uploads()
        orphan_spools = self._remove_orphan_spools(UPLOAD_LIFETIME)
        if Attachment._storage() == "file":
            if getattr(threading.current_thread(), "testing", False):
                Attachment._gc_file_store_unsafe()
            else:
                Attachment._gc_file_store()
        return {
            "orphan_attachments_removed": orphan_attachments,
            "uploads_removed": uploads_removed,
            "orphan_spools_removed": orphan_spools,
        }


class hp_version_property(models.Model):
    _name = "hp.version.property"
    _description = "hp version property"
    _inherit = "hp.common.model"

    sw_config_name = fields.Char(string="solidworks config name")
    text_value = fields.Text(string="text value")
    number_value = fields.Float(string="number value")
    yesno_value = fields.Boolean(string="yes or no")
    date_value = fields.Datetime(string="time stamp")
    prop_name = fields.Char(related="prop_id.name", string="property name")
    version_id = fields.Many2one(comodel_name="hp.version", ondelete="cascade", string="version id")
    prop_id = fields.Many2one(comodel_name="hp.property", ondelete="restrict", string="property")
    entry_id = fields.Many2one(comodel_name="hp.entry", related="version_id.entry_id", string="entry ID")

    @api.model_create_multi
    def create(self, vals_list):
        if not hp_guard.is_pdm_admin(self.env):
            raise AccessError("Version properties are set by committing a new version.")
        return super().create(vals_list)

    def write(self, vals):
        if not hp_guard.is_pdm_admin(self.env):
            raise AccessError("Committed version properties cannot be changed.")
        return super().write(vals)
