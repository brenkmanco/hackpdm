import logging
import re

from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError
from odoo.tools import sql

from . import hp_guard

_CHECKOUT_FIELDS = ("is_checked_out", "checkout_user", "checkout_node", "checkout_date")
_HOLDER_ONLY_FIELDS = frozenset(_CHECKOUT_FIELDS + ("deleted", "name", "dir_id", "type_id"))


def _or_domain(*clauses):
    active = [clause for clause in clauses if clause[2]]
    return (["|"] * (len(active) - 1)) + active if active else []


class hp_entry_name_filter(models.Model):
    _name = "hp.entry.name.filter"
    _description = "hp entry name filter"
    _inherit = "hp.common.model"

    name_proto = fields.Char(string="name prototype")
    name_regex = fields.Char(string="name regex")
    description = fields.Char(string="description")


class hp_entry(models.Model):
    _name = "hp.entry"
    _description = "hp entry"
    _inherit = "hp.common.model"

    name = fields.Char(required=True, string="file name")
    directory_complete_name = fields.Char(related="dir_id.complete_name", string="directory folder path")
    windows_complete_name = fields.Char(
        compute="_compute_windows_path", compute_sudo=True, store=True, string="windows directory path name"
    )
    windows_complete_path = fields.Char(
        compute="_compute_windows_path", compute_sudo=True, string="windows directory path"
    )
    checkout_date = fields.Datetime(related="latest_version_id.checkout_date", readonly=False, string="checkout date")
    latest_date = fields.Datetime(related="latest_version_id.file_modify_stamp", string="latest date")
    deleted = fields.Boolean(default=False, store=True)
    is_checked_out = fields.Boolean(
        compute="_compute_is_checked_out",
        inverse="_inverse_is_checked_out",
        search="_search_is_checked_out",
        string="is checked out",
        help="Whether the latest version is checked out (has a checkout user); setting it to False releases it",
    )
    latest_file_size = fields.Integer(related="latest_version_id.file_size", string="latest file size")
    latest_version_id = fields.Many2one(
        comodel_name="hp.version", index=True, search="_search_latest_version",
        compute="_compute_latest_version", string="latest version",
    )
    latest_release_id = fields.Many2one(
        comodel_name="hp.release", index=True, search="_search_latest_release",
        compute="_compute_latest_release", string="latest release",
    )
    dir_id = fields.Many2one(comodel_name="hp.directory", index=True, ondelete="restrict", string="directory id")
    type_id = fields.Many2one(comodel_name="hp.type", ondelete="set null", string="type")
    cat_id = fields.Many2one(comodel_name="hp.category", related="type_id.cat_id", string="category id")
    checkout_user = fields.Many2one(related="latest_version_id.checkout_user", readonly=False, string="checkout user")
    checkout_node = fields.Many2one(related="latest_version_id.checkout_node", readonly=False, string="checkout node")
    version_ids = fields.One2many(comodel_name="hp.version", inverse_name="entry_id", string="versions")
    release_ids = fields.One2many(comodel_name="hp.release", inverse_name="entry_id", string="releases")
    version_property_ids = fields.One2many(
        comodel_name="hp.version.property", compute="_compute_all_properties", string="version properties"
    )

    def init(self):
        hp_guard.create_case_insensitive_unique_index(
            self.env.cr, self._table, "hp_entry_dir_name_ci_uniq", "dir_id"
        )
        if not sql.index_exists(self.env.cr, "hp_entry_windows_complete_name_ci_idx"):
            self.env.cr.execute(
                "CREATE INDEX hp_entry_windows_complete_name_ci_idx "
                "ON hp_entry (lower(windows_complete_name)) "
                "WHERE windows_complete_name IS NOT NULL"
            )

    @api.constrains("name")
    def _check_name_path_safe(self):
        for rec in self:
            hp_guard.check_name(rec.name, "file")

    def _validate_dir_id(self, dir_id):
        missing = "An entry must belong to a folder (dir_id is required)."
        return self.env["hp.directory"]._validate_active_dir(dir_id, missing_msg=missing, invalid_msg=missing)

    def _has_deleted_directory(self):
        """Return True if self.dir_id or any ancestor directory is marked deleted."""
        self.ensure_one()
        return bool(self.dir_id._deleted_ancestor())

    def _validate_type_id(self, type_id):
        hp_guard.require_record(
            self.env, "hp.type", type_id, not_found_msg=f"File type ID {type_id!r} does not exist.", sudo=True
        )

    def _check_name_filters(self, name, action="used"):
        if not name:
            return
        hp_guard.require_str(name, "file")
        for flt in self.env["hp.entry.name.filter"].sudo().search([]):
            if not flt.name_regex:
                continue
            try:
                if re.search(flt.name_regex, name, re.IGNORECASE):
                    desc = flt.description or flt.name_regex
                    raise UserError(f"Entry '{name}' matches filter pattern '{desc}' and cannot be {action}.")
            except re.error as exc:
                logging.warning("Invalid regex filter ID %s (%s): %s", flt.id, flt.name_regex, exc)

    def _check_restricted_type(self, name, type_id=None):
        if not isinstance(name, str):
            raise UserError(f"File {name!r} has no extension and cannot be added while restrict_types is enabled.")
        ext = name.rsplit(".", 1)[1].lstrip(".").lower() if "." in name else ""
        if not ext:
            raise UserError(f"File '{name}' has no extension and cannot be added while restrict_types is enabled.")
        allowed = {
            (t.file_ext or "").strip().lstrip(".").lower()
            for t in self.env["hp.type"].sudo().search([])
            if t.file_ext
        }
        if ext not in allowed:
            raise UserError(f"File type '.{ext}' for '{name}' is not allowed while restrict_types is enabled.")
        if type_id is not False and type_id is not None:
            self._validate_type_id(type_id)

    def _check_accepts_new_version(self, uid, *, check_user_rules=True, commit_mode=False):
        """Validate that a new version may be added to this entry (active dir/entry and checkout rules)."""
        self.ensure_one()
        verb = "commit version" if commit_mode else "add a version"
        if self._has_deleted_directory():
            raise UserError(f"Cannot {verb}: directory of '{self.name}' has been deleted.")
        if not check_user_rules:
            return
        if self.deleted:
            detail = f"entry '{self.name}' is marked as deleted (Dt)." if commit_mode else f"'{self.name}' is deleted."
            raise UserError(f"Cannot {verb}: {detail}")
        if self.checkout_user and self.checkout_user.id != uid:
            holder = (
                f"another user '{self.checkout_user.name}' ({self.checkout_user.login}) [Co]."
                if commit_mode else f"{self.checkout_user.name}."
            )
            raise UserError(f"Cannot {verb}: '{self.name}' is checked out to {holder}")
        if self.version_ids and not self.checkout_user:
            tail = " Check it out first." if commit_mode else ""
            raise UserError(f"Cannot {verb}: '{self.name}' is not checked out to you.{tail}")

    def _validate_name_and_type(self, vals, *, require_name=False):
        if require_name or "name" in vals:
            hp_guard.require_str(vals.get("name"), "file")
            if vals.get("name"):
                self._check_name_filters(vals["name"])
        if "type_id" in vals and vals["type_id"] is not False and vals["type_id"] is not None:
            self._validate_type_id(vals["type_id"])

    @api.model_create_multi
    def create(self, vals_list):
        is_admin = hp_guard.is_pdm_admin(self.env)
        restrict_types = (not is_admin) and self.env["hp.settings"].get_bool("restrict_types")
        for vals in vals_list:
            hp_guard.require_dict(vals, "Entry")
            if not is_admin and any(vals.get(f) for f in _CHECKOUT_FIELDS):
                raise AccessError("Entries cannot be created checked out.")
            self._validate_dir_id(vals.get("dir_id"))
            self._validate_name_and_type(vals, require_name=True)
            if restrict_types:
                self._check_restricted_type(vals.get("name"), vals.get("type_id"))
        return super().create(vals_list)

    def write(self, vals):
        """Write entry fields while enforcing checkout ownership, filters, and folder/type rules."""
        is_admin = hp_guard.is_pdm_admin(self.env)
        if not is_admin:
            self._check_user_write(vals)
        if "dir_id" in vals:
            self._validate_dir_id(vals["dir_id"])
        elif "deleted" in vals and not vals["deleted"]:
            for rec in self:
                self._validate_dir_id(rec.dir_id.id)
        self._validate_name_and_type(vals)
        if (
            not is_admin
            and ("name" in vals or "type_id" in vals)
            and self.env["hp.settings"].get_bool("restrict_types")
        ):
            for rec in self:
                eff_name = vals["name"] if "name" in vals else rec.name
                eff_type = vals["type_id"] if "type_id" in vals else rec.type_id.id
                self._check_restricted_type(eff_name, eff_type)
        if "is_checked_out" in vals and not vals["is_checked_out"]:
            vals = dict(vals, checkout_user=False, checkout_node=False, checkout_date=False)
        return super().write(vals)

    @staticmethod
    def _is_checkout_release_only(vals):
        return bool(vals) and set(vals).issubset(_CHECKOUT_FIELDS) and not any(vals.values())

    def _check_user_write(self, vals):
        uid = self.env.uid
        if vals and not self._is_checkout_release_only(vals):
            for rec in self:
                if rec._has_deleted_directory():
                    raise UserError(
                        f"Directory of '{rec.name}' has been deleted and '{rec.name}' cannot be modified."
                    )
        if not _HOLDER_ONLY_FIELDS.intersection(vals):
            return
        new_holder = hp_guard.check_checkout_target(uid, vals.get("checkout_user"))
        checking_out = bool(vals.get("is_checked_out") or new_holder)
        for rec in self:
            holder = rec.checkout_user
            if holder and holder.id != uid:
                raise UserError(
                    f"'{rec.name}' is checked out to {holder.name}; only they or an administrator can change it."
                )
            if checking_out and rec.deleted and vals.get("deleted", True):
                raise UserError(f"'{rec.name}' is deleted and cannot be checked out.")
            if checking_out and rec._has_deleted_directory():
                raise UserError(f"Directory of '{rec.name}' has been deleted and cannot be checked out.")

    @api.depends("version_ids.checkout_user")
    def _compute_is_checked_out(self):
        for rec in self:
            rec.is_checked_out = bool(rec.checkout_user)

    def _inverse_is_checked_out(self):
        for rec in self:
            if not rec.is_checked_out and rec.latest_version_id:
                rec.latest_version_id.write({"checkout_user": False, "checkout_date": False, "checkout_node": False})

    def _search_is_checked_out(self, operator, value):
        if operator not in ("=", "!="):
            raise UserError(f"Unsupported search on is_checked_out: {operator} {value!r}")
        checked_out = bool(value) == (operator == "=")
        return [("checkout_user", "!=" if checked_out else "=", False)]

    @api.depends("directory_complete_name", "name")
    def _compute_windows_path(self):
        for rec in self:
            if rec.directory_complete_name:
                windows_path = "\\".join(str(rec.directory_complete_name).split(" / "))
                rec.windows_complete_path = windows_path
                rec.windows_complete_name = f"{windows_path}\\{rec.name}" if rec.name else windows_path
            else:
                rec.windows_complete_path = False
                rec.windows_complete_name = False

    def _compute_all_properties(self):
        for record in self:
            props = record.version_ids.mapped("version_property_ids") if record.version_ids else False
            record.version_property_ids = props

    def _search_latest_version(self, operator, value):
        self.env["hp.version"].flush_model(["entry_id"])
        self.env.cr.execute(
            "SELECT entry_id, MAX(id) FROM hp_version WHERE entry_id IS NOT NULL GROUP BY entry_id"
        )
        latest_by_entry = dict(self.env.cr.fetchall())
        if value is False or value is None:
            if operator in ("=", "!="):
                return [("id", "not in" if operator == "=" else "in", list(latest_by_entry))]
            raise UserError(f"Unsupported search on latest version: {operator} {value!r}")
        is_name = isinstance(value, str) or (isinstance(value, (list, tuple)) and value and isinstance(value[0], str))
        version_domain = [("name" if is_name else "id", operator, value)]
        matching = set(self.env["hp.version"].search(version_domain).ids)
        return [("id", "in", [entry for entry, latest in latest_by_entry.items() if latest in matching])]

    @api.depends("version_ids")
    def _compute_latest_version(self):
        real_ids = [rec.id for rec in self if isinstance(rec.id, int)]
        latest_by_entry = {}
        if real_ids:
            self.env["hp.version"].flush_model(["entry_id"])
            self.env.cr.execute(
                "SELECT entry_id, MAX(id) FROM hp_version WHERE entry_id = ANY(%s) GROUP BY entry_id",
                (real_ids,),
            )
            latest_by_entry = dict(self.env.cr.fetchall())
        for record in self:
            if isinstance(record.id, int):
                record.latest_version_id = latest_by_entry.get(record.id) or False
            elif record.version_ids:
                record.latest_version_id = record.version_ids.sorted(key=lambda x: x.id, reverse=True)[0]
            else:
                record.latest_version_id = False

    def _compute_latest_release(self):
        epoch = fields.Datetime.from_string("1970-01-01")
        for record in self:
            if record.release_ids:
                record.latest_release_id = record.release_ids.sorted(
                    key=lambda r: (r.release_version_id.id or 0, r.release_stamp or epoch, r.id),
                    reverse=True,
                )[0]
            else:
                record.latest_release_id = False

    @api.model
    def permanent_delete(self, entry_ids):
        """Permanently delete entries with all versions, properties, releases, and reviews (admin only)."""
        hp_guard.require_admin(self.env, "permanent_delete")
        entry_ids = hp_guard.clean_id_list(
            entry_ids,
            allow_none=False,
            error_msg=f"permanent_delete expects positive integer entry ids, got {entry_ids!r}",
        )
        if not entry_ids:
            return True
        entries = self.sudo().with_context(active_test=False).browse(entry_ids).exists()
        if not entries:
            return True
        versions = entries.version_ids
        releases = self.env["hp.release"].sudo().search(
            _or_domain(("release_version_id", "in", versions.ids), ("entry_id", "in", entries.ids))
        )
        if versions or releases:
            self.env["hp.release.version.rel"].sudo().search(
                _or_domain(("release_version", "in", versions.ids), ("release_id", "in", releases.ids))
            ).unlink()
            self.env["hp.release.review"].sudo().search(
                _or_domain(("review_release_version_id", "in", versions.ids), ("release_id", "in", releases.ids))
            ).unlink()
        if releases:
            releases.unlink()
        if versions:
            self.env["hp.version.property"].sudo().search([("version_id", "in", versions.ids)]).unlink()
            versions.unlink()
        logging.getLogger(__name__).info(
            "PDM permanent delete: uid=%s entries=%s versions=%s", self.env.uid, entries.ids, versions.ids
        )
        entries.unlink()
        return True
