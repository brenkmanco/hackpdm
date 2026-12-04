from odoo import models, fields, api
from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tools import config
import base64
import logging
import os
import re
import threading
import time

from . import hp_guard

_logger = logging.getLogger(__name__)

# a version is a snapshot: once created only an administrator may swap its file or its entry
# what a commit fixed: the file, which entry it belongs to, the computer that committed it, what it
# references and its properties. Only an administrator changes these (a permanent delete clears the links).
_IMMUTABLE_VERSION_FIELDS = frozenset((
    "entry_id",
    "file_contents",
    "attachment_id",
    "node_id",
    "child_ids",
    "parent_ids",
    "version_property_ids",
    "release_id",
    "node_latest_ids",
))
_CREATE_FORBIDDEN_VERSION_FIELDS = frozenset((
    "attachment_id",
    "child_ids",
    "parent_ids",
    "version_property_ids",
    "release_id",
    "node_latest_ids",
))
_CHECKOUT_VERSION_FIELDS = frozenset(("checkout_user", "checkout_date", "checkout_node"))
_MAX_PREVIEW_IMAGE_BYTES = 4 * 1024 * 1024  # 4 MiB cap for version preview thumbnails


def _is_supported_preview_image(raw: bytes) -> bool:
    if raw.startswith(b"\x89PNG\r\n\x1a\n"):
        return True
    if raw.startswith(b"\xff\xd8\xff"):
        return True
    if raw.startswith((b"GIF87a", b"GIF89a")):
        return True
    if raw.startswith(b"BM"):
        return True
    if len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP":
        return True
    return False


class hp_version(models.Model):

    _name = 'hp.version'
    _description = 'hp version'
    _inherit = 'hp.common.model'

    name = fields.Char(
        related='entry_id.name',
        string='file name',
    )
    checksum = fields.Char(
        related='attachment_id.checksum',
        string='sha checksum',
    )
    file_ext = fields.Char(
        related='entry_id.type_id.file_ext',
        string='file extension',
    )
    directory_complete_name = fields.Char(
        related='entry_id.directory_complete_name',
        string='directory folder pathway',
    )
    windows_complete_name = fields.Char(
        related='entry_id.windows_complete_name',
        string='windows directory path name',
    )

    # the checkout is kept on the version (the entry shows its latest version's); set by checkout_entry
    checkout_date = fields.Datetime(
        string='checkout date',
    )
    file_modify_stamp = fields.Datetime(
        string='modified date',
        default=lambda self:fields.Datetime.now(),
        #required=True,
    )

    file_size = fields.Integer(
        related='attachment_id.file_size',
        string='file size',
        store=True,
    )

    preview_image = fields.Image('preview image')

    file_contents = fields.Binary(
        string='file contents',
        attachment=True,
    )

    deleted = fields.Boolean(
        related='entry_id.deleted',
        string='entry deleted',
    )
    is_checked_out = fields.Boolean(
        related='entry_id.is_checked_out',
        string='is checked out',
    )
    is_checkout_version = fields.Boolean(
        compute='_compute_is_checkout_version',
        string='if entry is checked out, is this the checked out version?',
    )
    is_latest_version = fields.Boolean(
        compute='_compute_is_latest_version',
        string='is this the latest version?',
    )

    dir_id = fields.Many2one(
        comodel_name='hp.directory',
        related='entry_id.dir_id',
        string='directory',
    )
    entry_id = fields.Many2one(
        comodel_name='hp.entry',
        index=True,
        ondelete='cascade',
        string='entry'
    )
    node_id = fields.Many2one(
        comodel_name='hp.node',
        ondelete='set null',
        string='node'
    )
    checkout_user = fields.Many2one(
        comodel_name='res.users',
        index=True,
        ondelete='set null',
        string='user that checked out entry'
    )
    checkout_node = fields.Many2one(
        comodel_name='hp.node',
        ondelete='set null',
        string='node that has checked out entry'
    )
    attachment_id = fields.Many2one(
        comodel_name='ir.attachment',
        compute='_compute_attachment',
        ondelete='set null',
        store=True,
        string='attachment',
    )
    release_id = fields.Many2one(
        comodel_name='hp.release',
        ondelete='set null',
    )

    attachment_ids = fields.One2many(
        comodel_name='ir.attachment',
        inverse_name='res_id',
        domain=[('res_model', '=', 'hp.version'), ('type', '=', 'binary')],
        auto_join=True,
        string="Documents",
    )
    parent_ids = fields.Many2many(
        comodel_name='hp.version',
        relation='hp_version_relationship',
        column1='child_id',
        column2='parent_id',
        string='parent versions',
    )
    child_ids = fields.Many2many(
        comodel_name='hp.version',
        relation='hp_version_relationship',
        column1='parent_id',
        column2='child_id',
        string='child versions',
    )
    version_property_ids = fields.One2many(
        comodel_name='hp.version.property',
        inverse_name='version_id',
        string='version properties',
    )

    node_latest_ids = fields.Many2many(
        comodel_name='hp.node',
    )

    def init(self):
        """Ensures composite indexes on the version dependency join table for fast recursive traversals."""
        self.env.cr.execute("SELECT to_regclass('hp_version_relationship')")
        if not self.env.cr.fetchone()[0]:
            return
        self.env.cr.execute(
            "CREATE INDEX IF NOT EXISTS hp_version_rel_parent_child_idx "
            "ON hp_version_relationship (parent_id, child_id)"
        )
        self.env.cr.execute(
            "CREATE INDEX IF NOT EXISTS hp_version_rel_child_parent_idx "
            "ON hp_version_relationship (child_id, parent_id)"
        )

    @staticmethod
    def _clean_int_ids(ids):
        if not ids:
            return []
        if isinstance(ids, int) and not isinstance(ids, bool):
            if ids <= 0:
                raise UserError(f"Expected positive integer IDs, got {ids!r}.")
            return [ids]
        if isinstance(ids, (list, tuple, set)):
            cleaned = []
            for x in ids:
                if not isinstance(x, int) or isinstance(x, bool) or x <= 0:
                    raise UserError(f"Expected positive integer IDs, got {x!r}.")
                cleaned.append(x)
            return cleaned
        raise UserError(f"Expected integer or list of integer IDs, got {ids!r}.")

    @api.model_create_multi
    def create(self, vals_list):
        """Creates versions; for regular users, only of files they may add a version to.

        The first version of a new file needs no checkout; every later one needs the file checked out
        to the caller. A version cannot be created already checked out (use :meth:`checkout_entry`) or
        with immutable/relational links set by non-admins. Commits go through here too.

        Args:
            vals_list (list[dict]): One dict per version: entry_id (int), file_contents (str, base64),
                node_id (int, the committing computer), and other version fields.

        Returns:
            hp.version: The new versions.

        Raises:
            UserError: The file does not exist, is deleted, is checked out to another user, or is not
                checked out to the caller.
            AccessError: Checkout or forbidden immutable fields were given by a non-admin.
            ValidationError: ``preview_image`` is invalid.
        """
        is_admin = hp_guard.is_pdm_admin(self.env)
        seen_entries = set()
        for vals in vals_list:
            if not isinstance(vals, dict):
                raise UserError("Version payload must be a dictionary.")
            if not is_admin:
                if any(vals.get(f) for f in _CHECKOUT_VERSION_FIELDS):
                    raise AccessError("A new version cannot be created checked out; use checkout_entry.")
                forbidden = _CREATE_FORBIDDEN_VERSION_FIELDS.intersection(vals)
                if forbidden:
                    raise AccessError(
                        f"Non-administrators cannot set {', '.join(sorted(forbidden))} when creating a version."
                    )

        # Serialize concurrent version creation per entry (sorted by ID to prevent deadlocks)
        # and invalidate cached entry/version state before checking version existence/checkout.
        lock_entry_ids = sorted({
            vals["entry_id"]
            for vals in vals_list
            if isinstance(vals.get("entry_id"), int)
            and not isinstance(vals.get("entry_id"), bool)
            and vals.get("entry_id") > 0
        })
        if lock_entry_ids:
            self.env["hp.entry"].flush_model()
            self.env["hp.version"].flush_model()
            self.env.cr.execute(
                "SELECT id FROM hp_entry WHERE id = ANY(%s) ORDER BY id FOR UPDATE",
                (lock_entry_ids,),
            )
            # Mark locked hp_entry tuples in MVCC so concurrent REPEATABLE READ transactions
            # waiting on FOR UPDATE receive 40001 and retry with a fresh snapshot via Odoo's retrying().
            self.env.cr.execute(
                "UPDATE hp_entry SET write_date = write_date WHERE id = ANY(%s)",
                (lock_entry_ids,),
            )
            self.env["hp.entry"].browse(lock_entry_ids).invalidate_recordset()
            self.env["hp.version"].invalidate_model(["entry_id", "checkout_user", "checkout_date", "checkout_node"])

        for vals in vals_list:
            self._check_entry_accepts_version(vals.get("entry_id"), check_user_rules=not is_admin)
            if not is_admin:
                entry_id = vals.get("entry_id")
                if entry_id in seen_entries:
                    raise UserError("Cannot create multiple versions for the same entry in a single batch.")
                seen_entries.add(entry_id)
            if "file_contents" in vals and vals["file_contents"] not in (False, None):
                fc = vals["file_contents"]
                if not isinstance(fc, (str, bytes)):
                    raise UserError("file_contents must be base64-encoded data.")
                try:
                    raw_fc = (
                        re.sub(r"\s+", "", fc).encode("ascii")
                        if isinstance(fc, str)
                        else re.sub(rb"\s+", b"", fc)
                    )
                    base64.b64decode(raw_fc, validate=True)
                except (ValueError, TypeError):
                    raise UserError("file_contents must be valid base64 data.")
            if "node_id" in vals and vals["node_id"] not in (False, None):
                node_id = vals["node_id"]
                if not isinstance(node_id, int) or isinstance(node_id, bool) or node_id <= 0:
                    raise UserError(f"Invalid node ID {node_id!r}.")
                if not self.env["hp.node"].browse(node_id).exists():
                    raise UserError(f"Node with ID {node_id} does not exist.")
            if vals.get("preview_image"):
                self._validate_preview_image_payload(vals["preview_image"])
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
        """Requires a valid existing entry; for non-admins, enforces non-deleted and checkout rules."""
        if not entry_id or not isinstance(entry_id, int) or isinstance(entry_id, bool) or entry_id <= 0:
            raise UserError("A version must belong to an existing entry (entry_id is required).")
        entry = self.env["hp.entry"].browse(entry_id).exists()
        if not entry:
            raise UserError(f"Entry {entry_id} does not exist.")
        if entry._has_deleted_directory():
            raise UserError(f"Cannot add a version: directory of '{entry.name}' has been deleted.")
        if not check_user_rules:
            return
        if entry.deleted:
            raise UserError(f"Cannot add a version: '{entry.name}' is deleted.")
        if entry.checkout_user and entry.checkout_user.id != self.env.uid:
            raise UserError(
                f"Cannot add a version: '{entry.name}' is checked out to {entry.checkout_user.name}.")
        # the first version comes with the new file; every later one needs the file checked out
        if entry.version_ids and not entry.checkout_user:
            raise UserError(f"Cannot add a version: '{entry.name}' is not checked out to you.")

    def write(self, vals):
        """Writes version fields, keeping committed versions fixed for regular users.

        A regular user may not change a version's file, entry, committing node, dependency links,
        release, node latest links, or properties (only an administrator can, e.g. for a permanent
        delete). Checkout fields follow the checkout rules: check out only in your own name, only the
        holder changes or releases a checkout, and a deleted file cannot be checked out.

        Args:
            vals (dict): Field values to write.

        Returns:
            bool: True.

        Raises:
            AccessError: A fixed field was written, or a checkout in someone else's name.
            UserError: The checkout belongs to another user, or the file is deleted.
        """
        if not hp_guard.is_pdm_admin(self.env):
            locked = _IMMUTABLE_VERSION_FIELDS.intersection(vals)
            if locked:
                raise AccessError(
                    f"Committed versions cannot be changed ({', '.join(sorted(locked))}); commit a new version instead.")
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
        """Restricts replacing preview_image to admins, the checkout holder, or the version creator,
        and validates the uploaded image format and size."""
        if not hp_guard.is_pdm_admin(self.env):
            uid = self.env.uid
            for rec in self:
                is_creator = rec.create_uid.id == uid
                is_checkout_holder = rec.entry_id.checkout_user.id == uid
                if not (is_creator or is_checkout_holder):
                    raise AccessError(
                        "Only an administrator, the checkout holder, or the version creator can replace a preview image.")

        self._validate_preview_image_payload(vals.get("preview_image"))

    def _check_checkout_write(self, vals):
        """The checkout (now kept here) follows the entry's rules: a user checks out only in their own
        name, and only the holder (or an administrator) changes or releases a checkout."""
        new_holder = vals.get("checkout_user")
        if isinstance(new_holder, (list, tuple)):
            new_holder = new_holder[0] if new_holder else False
        if new_holder and (isinstance(new_holder, bool) or new_holder != self.env.uid):
            raise AccessError("You can only check entries out to yourself.")
        if "checkout_node" in vals and vals["checkout_node"] not in (False, None):
            cnode = vals["checkout_node"]
            if not isinstance(cnode, int) or isinstance(cnode, bool) or cnode <= 0:
                raise UserError(f"Invalid checkout node ID {cnode!r}.")
            if not self.env["hp.node"].browse(cnode).exists():
                raise UserError(f"Node with ID {cnode} does not exist.")
        for rec in self:
            if not rec.entry_id or rec != rec.entry_id.latest_version_id:
                raise UserError("Only the latest version of an entry can be checked out or checked in.")
            if rec.checkout_user and rec.checkout_user.id != self.env.uid:
                raise UserError(
                    f"'{rec.entry_id.name}' is checked out to {rec.checkout_user.name}; only they or an administrator can change it.")
            if rec.entry_id.checkout_user and rec.entry_id.checkout_user != self.env.user:
                raise UserError(
                    f"'{rec.entry_id.name}' is checked out to {rec.entry_id.checkout_user.name}; only they or an administrator can change it.")
            if new_holder and rec.entry_id.deleted:
                raise UserError(f"'{rec.entry_id.name}' is deleted and cannot be checked out.")
            if new_holder and rec.entry_id._has_deleted_directory():
                raise UserError(f"Directory of '{rec.entry_id.name}' has been deleted and cannot be checked out.")

    @api.constrains("child_ids", "parent_ids")
    def _check_not_own_dependency(self):
        for rec in self:
            if rec in rec.child_ids or rec in rec.parent_ids:
                raise ValidationError(f"Version {rec.id} cannot depend on itself.")

    @api.depends('checkout_user', 'entry_id.version_ids')
    def _compute_is_checkout_version(self):
        for record in self:
            record.is_checkout_version = bool(record.checkout_user) and record.id == record.entry_id.latest_version_id.id

    @api.depends('entry_id.latest_version_id')
    def _compute_is_latest_version(self):
        for record in self:
            record.is_latest_version = record.entry_id.latest_version_id.id == record.id

    @api.depends('file_contents')
    def _compute_attachment(self):
        for rec in self:
            rec.attachment_id = self.env['ir.attachment'].search([
                ('res_model', '=', rec._name),
                ('res_id', '=', rec.id),
                ('res_field', '=', 'file_contents')
            ], limit=1)

    @api.model
    def get_recursive_dependency(self, version_ids):
        """Returns the given versions and every version they reference, recursively.

        Follows the parent→child dependency links in SQL, skipping children whose file is deleted, and
        stops on cycles. Pending ORM changes are written first so links made in the same transaction
        count.

        Args:
            version_ids (int | list[int] | Iterable[int]): Starting hp.version ids.

        Returns:
            set[int] | list: The starting ids plus all dependency version ids; ``[]`` when none were
            given.

        Raises:
            AccessError: The caller may not read versions or entries.
            UserError: ``version_ids`` is invalid.
        """
        self.env["hp.version"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        version_ids = self._clean_int_ids(version_ids)
        if not version_ids:
            return []
        versions = self.browse(version_ids).exists()
        if not versions:
            return []
        versions.check_access_rule("read")

        # using raw sql for efficient recursive dependency traversal
        # this query finds all version IDs (initial + children + grandchildren, etc.)
        query_versions = """
            WITH RECURSIVE dependency_versions (version_id) AS (
                SELECT id FROM hp_version WHERE id = ANY(%s) -- start with initial versions
            UNION -- Use UNION ALL if cycles are impossible or handled; UNION removes duplicates earlier
                SELECT c.child_id
                FROM dependency_versions p, hp_version_relationship c
                JOIN hp_version vc ON vc.id = c.child_id
                JOIN hp_entry ec ON ec.id = vc.entry_id
                WHERE c.parent_id = p.version_id AND COALESCE(ec.deleted, false) = false -- Recursively find children of non-deleted entries
            )
            SELECT DISTINCT version_id FROM dependency_versions;
        """
        # the query reads the tables directly: write pending ORM changes (links, deleted flags) first
        self.env.flush_all()
        self.env.cr.execute(query_versions, (versions.ids,))
        version_results = self.env.cr.fetchall()
        all_dep_version_ids = {row[0] for row in version_results}
        if not all_dep_version_ids:
            return []
        return all_dep_version_ids

    @api.model
    def get_recursive_dependency_versions(self, version_ids):
        """Same as :meth:`get_recursive_dependency`, as a list (for RPC callers).

        Args:
            version_ids (int | list[int] | Iterable[int]): Starting hp.version ids.

        Returns:
            list[int]: The starting ids plus all dependency version ids; ``[]`` on empty input.
        """
        return list(self.get_recursive_dependency(version_ids))

    @api.model
    def get_recursive_dependency_entries(self, version_ids, node_id=False, update=False):
        """Returns the files (entries) of the given versions and everything they depend on.

        The client uses this to widen Get Latest, checkout and undo checkout to an assembly's parts.

        Args:
            version_ids (int | list[int]): Starting hp.version ids (usually the files' latest versions).
            node_id (int | bool, optional): Deprecated.
            update (bool, optional): Deprecated and rejected with ``UserError`` when true.

        Returns:
            list[int]: Unique hp.entry ids; ``[]`` when nothing was found.

        Raises:
            AccessError: The caller may not read versions or entries.
            UserError: ``update`` is true or ``version_ids`` is invalid.
        """
        if update:
            raise UserError("The update=True option on get_recursive_dependency_entries is deprecated and unsupported.")
        self.env["hp.version"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        version_ids = self._clean_int_ids(version_ids)
        if not version_ids:
            return []
        versions = self.browse(version_ids).exists()
        if not versions:
            return []
        versions.check_access_rule("read")

        # Fast path: resolve recursive version dependencies AND distinct entry_ids in one SQL query
        # without instantiating thousands of ORM records via browse().mapped('entry_id').
        self.env.flush_all()
        query_entries = """
            WITH RECURSIVE dependency_versions (version_id) AS (
                SELECT id FROM hp_version WHERE id = ANY(%s)
            UNION
                SELECT c.child_id
                FROM dependency_versions p
                JOIN hp_version_relationship c ON c.parent_id = p.version_id
                JOIN hp_version vc ON vc.id = c.child_id
                JOIN hp_entry ec ON ec.id = vc.entry_id
                WHERE COALESCE(ec.deleted, false) = false
            )
            SELECT DISTINCT v.entry_id
            FROM dependency_versions d
            JOIN hp_version v ON v.id = d.version_id
            WHERE v.entry_id IS NOT NULL;
        """
        self.env.cr.execute(query_entries, (versions.ids,))
        return [row[0] for row in self.env.cr.fetchall()]

    @api.model
    def get_recursive_dependency_entries_by_entries(self, entry_ids):
        """Returns the given entry ids plus every entry their latest versions depend on, in one SQL query.

        Avoids the client round-trip of first resolving each entry's latest_version_id and then
        passing those version ids back to :meth:`get_recursive_dependency_entries`.
        """
        self.env["hp.version"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        entry_ids = self._clean_int_ids(entry_ids)
        if not entry_ids:
            return []
        entries = self.env["hp.entry"].browse(entry_ids).exists()
        if not entries:
            return []
        entries.check_access_rule("read")

        self.env.flush_all()
        query = """
            WITH RECURSIVE latest_versions AS (
                SELECT MAX(id) AS version_id
                FROM hp_version
                WHERE entry_id = ANY(%s)
                GROUP BY entry_id
            ),
            dependency_versions (version_id) AS (
                SELECT version_id FROM latest_versions
            UNION
                SELECT c.child_id
                FROM dependency_versions p
                JOIN hp_version_relationship c ON c.parent_id = p.version_id
                JOIN hp_version vc ON vc.id = c.child_id
                JOIN hp_entry ec ON ec.id = vc.entry_id
                WHERE COALESCE(ec.deleted, false) = false
            )
            SELECT DISTINCT v.entry_id
            FROM dependency_versions d
            JOIN hp_version v ON v.id = d.version_id
            WHERE v.entry_id IS NOT NULL;
        """
        self.env.cr.execute(query, (entries.ids,))
        found = {row[0] for row in self.env.cr.fetchall()}
        found.update(entries.ids)
        return list(found)

    @api.model
    def read_contents(self, version_id, offset=0, length=None):
        """Reads part of a version's file, so a large file can be downloaded in pieces.

        Args:
            version_id (int): The hp.version id.
            offset (int): Where to start reading, in bytes.
            length (int | None): How many bytes to read; at most 8 MiB (also when None).

        Returns:
            dict: data (str, the bytes base64-encoded; shorter than length at the end of the file),
            size (int, the whole file's size) and checksum (str, its SHA-1).

        Raises:
            AccessError: The caller may not read the version.
            UserError: The version does not exist, or offset / length are invalid.
        """
        from .hp_upload import MAX_CHUNK_BYTES
        if not isinstance(version_id, int) or isinstance(version_id, bool) or version_id <= 0:
            raise UserError(f"read_contents expects a version id, got {version_id!r}")
        if not isinstance(offset, int) or isinstance(offset, bool) or offset < 0:
            raise UserError(f"read_contents: invalid offset {offset!r}")
        if length is None:
            length = MAX_CHUNK_BYTES
        if not isinstance(length, int) or isinstance(length, bool) or length <= 0:
            raise UserError(f"read_contents: invalid length {length!r}")
        length = min(length, MAX_CHUNK_BYTES)
        version = self.browse(version_id).exists()
        if not version:
            raise UserError(f"read_contents: version {version_id} does not exist")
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
        """Checks a file out to the caller on the given computer.

        The checkout (user, date, node) is written to the file's latest version, whichever of its
        versions was passed. The version's node_id (the computer that committed it) is left alone.
        Checking out a file you already hold refreshes the date and node.

        Args:
            version_id (int): Any hp.version id of the file to check out.
            node (int | str): The caller's computer, as an hp.node id or name.

        Returns:
            bool: True.

        Raises:
            UserError: ``version_id`` is not an int or does not exist, the node is not found, the file
                is deleted, or it is checked out to another user.
        """
        if not isinstance(version_id, int) or isinstance(version_id, bool) or version_id <= 0:
            raise UserError(f"checkout_entry expects a version id, got {version_id!r}")
        node_rec = self.env["hp.node"]
        if isinstance(node, int) and not isinstance(node, bool) and node > 0:
            node_rec = self.env["hp.node"].browse(node).exists()
        elif isinstance(node, str) and node:
            node_rec = self.env["hp.node"].search([("name", "=", node)], limit=1)
        if not node_rec:
            raise UserError(f"checkout_entry: node {node!r} not found")
        node_rec.ensure_one()
        v_model = self.env["hp.version"]
        v_rec = v_model.browse(version_id).exists()
        if not v_rec:
            raise UserError(f"checkout_entry: version {version_id} does not exist")
        
        entry = v_rec.entry_id
        if entry.deleted:
            raise UserError(f"'{entry.name}' is deleted and cannot be checked out")
        if entry._has_deleted_directory():
            raise UserError(f"Directory of '{entry.name}' has been deleted and cannot be checked out")
        date = fields.Datetime.now()

        # check out only if it isn't checked out or if same user
        if not entry.checkout_user or entry.checkout_user.id == self.env.uid:
            # kept on the latest version (the one the entry shows), whichever version was asked for
            latest = entry.latest_version_id or v_rec
            latest.write({
                "checkout_user": self.env.uid,
                "checkout_date": date,
                "checkout_node": node_rec.id,
            })
            # node_id is the computer that committed the version; a checkout does not change it
        else:
            raise UserError(f"'{entry.name}' is already checked out to {entry.checkout_user.name}")
        return True

    @api.model
    def cleanup_filestore(self):
        """Removes orphaned version attachments, stale/orphaned upload spools, and unreferenced filestore blobs.

        Administrators only.

        Returns:
            dict: Counts of removed orphan attachments, stale uploads, and orphan spool files.

        Raises:
            AccessError: The caller is not an administrator.
        """
        hp_guard.require_admin(self.env, "cleanup_filestore")
        from .hp_upload import UPLOAD_LIFETIME

        self.env.flush_all()
        Attachment = self.env["ir.attachment"].sudo()
        self.env.cr.execute(
            """
            SELECT a.id
            FROM ir_attachment a
            LEFT JOIN hp_version v ON v.id = a.res_id
            WHERE a.res_model = 'hp.version'
              AND a.res_id IS NOT NULL
              AND a.res_id > 0
              AND v.id IS NULL
            """
        )
        orphan_att_ids = [row[0] for row in self.env.cr.fetchall()]
        if orphan_att_ids:
            Attachment.browse(orphan_att_ids).unlink()

        uploads_removed = self.env["hp.upload"].sudo()._gc_uploads()

        spool_dir = os.path.join(config.filestore(self.env.cr.dbname), "hackpdm_uploads")
        orphan_spools_removed = 0
        if os.path.isdir(spool_dir):
            active_spools = {
                f"{u.id}-{u.token}"
                for u in self.env["hp.upload"].sudo().search([])
                if u.token
            }
            cutoff_ts = time.time() - UPLOAD_LIFETIME.total_seconds()
            for entry_name in os.listdir(spool_dir):
                if entry_name in active_spools:
                    continue
                full_path = os.path.join(spool_dir, entry_name)
                try:
                    if os.path.isfile(full_path) and os.path.getmtime(full_path) < cutoff_ts:
                        os.remove(full_path)
                        orphan_spools_removed += 1
                except OSError as exc:
                    _logger.warning("cleanup_filestore: failed to inspect/remove %s: %s", full_path, exc)

        if Attachment._storage() == "file":
            if getattr(threading.current_thread(), "testing", False):
                Attachment._gc_file_store_unsafe()
            else:
                Attachment._gc_file_store()

        return {
            "orphan_attachments_removed": len(orphan_att_ids),
            "uploads_removed": uploads_removed,
            "orphan_spools_removed": orphan_spools_removed,
        }

class hp_version_property(models.Model):
    #base fields
    _name = 'hp.version.property'
    _description = 'hp version property'
    _inherit = 'hp.common.model'

    # a version's properties are part of what was committed: a commit creates them (with elevated
    # rights, after checking the version is one it just created); users cannot add, change or remove them
    @api.model_create_multi
    def create(self, vals_list):
        """Creates version properties; administrators only (a commit creates them with elevated rights).

        A version's properties are part of what was committed, so users cannot add them directly.

        Args:
            vals_list (list[dict]): One dict per property: version_id (int), prop_id (int),
                sw_config_name (str) and one of text_value, number_value, yesno_value, date_value.

        Returns:
            hp.version.property: The new properties.

        Raises:
            AccessError: The caller is not an administrator.
        """
        if not hp_guard.is_pdm_admin(self.env):
            raise AccessError("Version properties are set by committing a new version.")
        return super().create(vals_list)

    def write(self, vals):
        """Changes version properties; administrators only.

        Args:
            vals (dict): Field values to write.

        Returns:
            bool: True.

        Raises:
            AccessError: The caller is not an administrator.
        """
        if not hp_guard.is_pdm_admin(self.env):
            raise AccessError("Committed version properties cannot be changed.")
        return super().write(vals)

    #fields
    sw_config_name = fields.Char(string='solidworks config name')
    text_value = fields.Text(string='text value')
    number_value = fields.Float(string='number value')
    yesno_value = fields.Boolean(string='yes or no')
    date_value = fields.Datetime(
        string='time stamp',
    )
    prop_name = fields.Char(
        related='prop_id.name',
        string='property name'
    )

    #relational fields
    version_id = fields.Many2one(
        comodel_name='hp.version',
        ondelete='cascade',
        string='version id',
    )
    prop_id = fields.Many2one(
        comodel_name='hp.property',
        ondelete='restrict',
        string='property',
    )
    entry_id = fields.Many2one(
        comodel_name='hp.entry',
        related='version_id.entry_id',
        string='entry ID',
    )
