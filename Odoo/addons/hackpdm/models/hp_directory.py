from __future__ import annotations

from odoo import api, fields, models
from odoo.exceptions import UserError

from . import hp_guard


class hp_directory(models.Model):
    _name = "hp.directory"
    _description = "directory"
    _parent_name = "parent_id"
    _parent_store = True
    _rec_name = "complete_name"
    _order = "complete_name"
    _inherit = "hp.common.model"
    _sql_constraints = [
        ("child_name_uniq", "unique (parent_id, name)", "Child directory names must be unique")
    ]

    name = fields.Char(required=True, string="directory name")
    parent_path = fields.Char(index=True, unaccent=False)
    complete_name = fields.Char(string="complete name", compute="_compute_complete_name", recursive=True, store=True)
    full_path = fields.Char(string="full path", compute="_compute_complete_name", recursive=True, store=True)
    sandboxed = fields.Boolean(string="sandboxed")
    deleted = fields.Boolean(default=False, string="deleted")
    parent_id = fields.Many2one(comodel_name="hp.directory", string="parent directory")
    default_cat = fields.Many2one(comodel_name="hp.category", string="default category")
    child_ids = fields.One2many(comodel_name="hp.directory", inverse_name="parent_id", string="child directories")
    entry_ids = fields.One2many(comodel_name="hp.entry", inverse_name="dir_id", string="entries")

    def init(self):
        hp_guard.create_case_insensitive_unique_index(
            self.env.cr, self._table, "hp_directory_parent_name_ci_uniq", "parent_id"
        )

    @api.constrains("name")
    def _check_name_path_safe(self):
        for directory in self:
            hp_guard.check_name(directory.name, "folder")

    def _deleted_ancestor(self):
        """Return the first deleted directory among self and its ancestors, or empty recordset."""
        cur = self
        seen = set()
        while cur and cur.id not in seen:
            seen.add(cur.id)
            if cur.deleted:
                return cur
            cur = cur.parent_id
        return self.browse()

    def _validate_active_dir(
        self, dir_id, *, required=True, label="Directory",
        missing_msg=None, invalid_msg=None, not_found_msg=None, deleted_msg=None,
    ):
        if dir_id is False or dir_id is None:
            if required:
                raise UserError(missing_msg or f"{label} is required.")
            return self.browse()
        dir_rec = hp_guard.require_record(
            self.env, "hp.directory", dir_id,
            invalid_msg=invalid_msg or f"Invalid {label.lower()} ID {dir_id!r}.",
            not_found_msg=not_found_msg or f"{label} with ID {dir_id} does not exist.",
        )
        deleted = dir_rec._deleted_ancestor()
        if deleted:
            msg = (
                deleted_msg(deleted.complete_name)
                if deleted_msg
                else f"{label} '{deleted.complete_name}' has been deleted."
            )
            raise UserError(msg)
        return dir_rec

    def _validate_parent_id(self, parent_id, required=True):
        return self._validate_active_dir(
            parent_id, required=required, label="Parent directory",
            missing_msg="A directory must belong to an existing parent directory (parent_id is required).",
        )

    @api.model_create_multi
    def create(self, vals_list):
        is_admin = hp_guard.is_pdm_admin(self.env)
        for vals in vals_list:
            hp_guard.require_dict(vals, "Directory")
            hp_guard.require_str(vals.get("name"), "folder")
            if is_admin:
                if hp_guard.has_val(vals, "parent_id"):
                    self._validate_parent_id(vals["parent_id"], required=False)
            else:
                self._validate_parent_id(vals.get("parent_id"), required=True)
                if vals.get("deleted"):
                    raise UserError("Directories cannot be created already deleted.")
        return super().create(vals_list)

    def _cascade_soft_delete_subdirs(self):
        self.env["hp.directory"].flush_model(["parent_id", "deleted"])
        self.env.cr.execute(
            """
            WITH RECURSIVE subdirs (id) AS (
                SELECT id FROM hp_directory WHERE id = ANY(%s)
            UNION
                SELECT d.id FROM hp_directory d JOIN subdirs s ON d.parent_id = s.id
            )
            SELECT s.id FROM subdirs s JOIN hp_directory d ON d.id = s.id
            WHERE s.id <> ALL(%s) AND COALESCE(d.deleted, false) = false
            """,
            (self.ids, self.ids),
        )
        child_ids = [row[0] for row in self.env.cr.fetchall()]
        if child_ids:
            self.env["hp.directory"].sudo().with_context(_cascading_dir_delete=True).browse(child_ids).write(
                {"deleted": True}
            )

    def write(self, vals):
        is_admin = hp_guard.is_pdm_admin(self.env)
        if "name" in vals:
            hp_guard.require_str(vals["name"], "folder")
        if "parent_id" in vals:
            self._validate_parent_id(vals["parent_id"], required=not is_admin)
        elif "deleted" in vals and not vals["deleted"]:
            for rec in self:
                if rec.parent_id:
                    self._validate_parent_id(rec.parent_id.id, required=False)
        res = super().write(vals)
        if vals.get("deleted") and self.ids and not self.env.context.get("_cascading_dir_delete"):
            self._cascade_soft_delete_subdirs()
        return res

    @api.depends("name", "parent_id", "parent_id.complete_name")
    def _compute_complete_name(self):
        for directory in self:
            if directory.parent_id:
                directory.complete_name = f"{directory.parent_id.complete_name} / {directory.name}"
                directory.full_path = f'{directory.parent_id.complete_name}/"{directory.name}"'
            else:
                directory.complete_name = directory.name
                directory.full_path = directory.name

    @api.model
    def _get_entry_dict(self, directory, withDetails, showInactive=False):
        child_entries = {}
        for entry in directory.entry_ids:
            if not showInactive and entry.deleted:
                continue
            latest = entry.latest_version_id
            info = {
                "id": entry.id,
                "checkout": entry.checkout_user.id or 0,
                "category": entry.cat_id.name,
                "fullname": f"{directory.complete_name} / {entry.name}",
                "size": entry.latest_file_size,
                "latest": latest.id,
                "release": entry.latest_release_id.id,
                "latest_checksum": latest.checksum,
                "latest_date": latest.file_modify_stamp,
                "deleted": entry.deleted,
            }
            if withDetails:
                info["type"] = entry.type_id.file_ext
            child_entries[entry.name] = info
        return child_entries

    @api.model
    def _recurse_directories(self, directory, withEntries: bool):
        return {
            "id": directory.id,
            "name": directory.name,
            "directories": {
                child.name: self._recurse_directories(child, withEntries)
                for child in directory.child_ids
                if not child.deleted
            },
            "entries": self._get_entry_dict(directory, False) if withEntries else {},
        }

    def _browse_readable_dir(self, dir_id, *, allow_deleted=False, check_entries=False):
        self.env["hp.directory"].check_access_rights("read")
        if check_entries:
            self.env["hp.entry"].check_access_rights("read")
        record = self.env["hp.directory"].browse(dir_id).exists()
        if not record:
            return self.browse()
        record.check_access_rule("read")
        return record if (allow_deleted or not record.deleted) else self.browse()

    @api.model
    def get_children_directories_by_id(self, value, withEntries):
        """Return a folder and its active subtree as a nested dictionary."""
        hp_guard.require_int(value, f"get_children_directories_by_id expects a directory id, got {value!r}")
        record = self._browse_readable_dir(value)
        return self._recurse_directories(record, bool(withEntries)) if record else {}

    @api.model
    def get_entries(self, value):
        """List files directly in [directory_id, show_deleted], keyed by file name."""
        if not isinstance(value, (list, tuple)) or len(value) < 2 or not hp_guard.is_pos_int(value[0]):
            raise UserError(f"get_entries expects [directory_id, show_deleted], got {value!r}")
        show_inactive = bool(value[1])
        record = self._browse_readable_dir(value[0], allow_deleted=show_inactive, check_entries=True)
        return self._get_entry_dict(record, True, show_inactive) if record else {}

    @api.model
    def get_all_entry_ids(self, value, withDeleted=False, withSubEntries=True):
        """Return entry ids in a folder, optionally walking sub-folders via parent_id SQL."""
        self.env["hp.directory"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        if value is False or value is None or (isinstance(value, int) and not isinstance(value, bool) and value == 0):
            return []
        hp_guard.require_int(value, f"get_all_entry_ids expects a directory id, got {value!r}")
        if not self._browse_readable_dir(value, allow_deleted=bool(withDeleted), check_entries=True):
            return []

        self.env.flush_all()
        if withSubEntries:
            root_live = "" if withDeleted else " AND COALESCE(deleted, false) = false"
            sub_live = "" if withDeleted else " WHERE COALESCE(d.deleted, false) = false"
            entry_live = "" if withDeleted else " WHERE COALESCE(e.deleted, false) = false"
            query = f"""
                WITH RECURSIVE subdirs (id) AS (
                    SELECT id FROM hp_directory WHERE id = %s{root_live}
                UNION
                    SELECT d.id FROM hp_directory d JOIN subdirs s ON d.parent_id = s.id{sub_live}
                )
                SELECT e.id FROM hp_entry e JOIN subdirs s ON e.dir_id = s.id{entry_live}
            """
        else:
            entry_live = "" if withDeleted else " AND COALESCE(deleted, false) = false"
            query = f"SELECT id FROM hp_entry WHERE dir_id = %s{entry_live}"
        self.env.cr.execute(query, (value,))
        return [row[0] for row in self.env.cr.fetchall()]

    @api.model
    def _recurse_directories_finding(self, directory, paths: list[str], index: int, directories: list):
        directories.append(directory.id)
        if index < len(paths) - 1:
            wanted = paths[index + 1]
            children = directory.child_ids.filtered(lambda d: not d.deleted)
            match = (
                children.filtered(lambda d: d.name == wanted)[:1]
                or children.filtered(lambda d: (d.name or "").casefold() == (wanted or "").casefold())[:1]
            )
            if match:
                return self._recurse_directories_finding(match, paths, index + 1, directories)
        return {"index": index, "dir_id": directory.id, "known": directories}

    @api.model
    def last_available_directory(self, paths):
        """Walk a folder path from root and report the deepest existing folder and path ids."""
        self.env["hp.directory"].check_access_rights("read")
        if paths and isinstance(paths, (list, tuple)) and isinstance(paths[0], (list, tuple)):
            paths = list(paths[0])
        elif isinstance(paths, (list, tuple)):
            paths = list(paths)
        else:
            raise UserError("Expected a path of folder names.")
        if not paths or not all(isinstance(p, str) and p for p in paths):
            raise UserError("Expected a path of folder names, got an empty one.")
        paths[0] = "root"

        Directory = self.env["hp.directory"]
        id1 = Directory.browse(1).exists()
        if id1 and not id1.deleted and not id1.parent_id and (id1.name or "").lower() == "root":
            root = id1
        else:
            root = Directory.search(
                [("parent_id", "=", False), ("name", "=ilike", "root"), ("deleted", "=", False)],
                limit=1,
            )
        if not root or root.deleted:
            raise UserError("Vault root directory is missing or deleted.")
        root.check_access_rule("read")
        return self._recurse_directories_finding(root, paths, 0, [])
