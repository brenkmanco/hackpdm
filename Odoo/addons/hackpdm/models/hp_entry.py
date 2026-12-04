import logging
import re
from odoo import models, fields, api
from odoo.exceptions import AccessError, UserError
from odoo.tools import sql

from . import hp_guard

# checkout state: kept on the entry's latest version (hp.version.checkout_*), shown here through
# latest_version_id; set by hp.version.checkout_entry, cleared by un-checkout and by a commit
_CHECKOUT_FIELDS = ("is_checked_out", "checkout_user", "checkout_node", "checkout_date")
# what only the user holding the checkout (or an administrator) may change
_HOLDER_ONLY_FIELDS = frozenset(_CHECKOUT_FIELDS + ("deleted", "name", "dir_id", "type_id"))

class hp_entry_name_filter(models.Model):
    #base fields
    _name = 'hp.entry.name.filter'
    _description = 'hp entry name filter'
    _inherit = 'hp.common.model'

    #fields
    name_proto = fields.Char(string='name prototype')
    name_regex = fields.Char(string='name regex')
    description = fields.Char(string='description')

class hp_entry(models.Model):
    _name = 'hp.entry'
    _description = 'hp entry'
    _inherit = 'hp.common.model'

    name = fields.Char(
        required=True,
        string='file name',
    )
    directory_complete_name = fields.Char(
        related='dir_id.complete_name',
        string='directory folder path',
    )
    windows_complete_name = fields.Char(
        compute='_compute_windows_path',
        compute_sudo=True,
        store=True,
        string='windows directory path name',
    )
    windows_complete_path = fields.Char(
        compute='_compute_windows_path',
        compute_sudo=True,
        string='windows directory path',
    )

    # the checkout lives on the latest version; these read and write it there. A commit makes a new
    # (not checked out) latest version, so committing checks the entry in by itself.
    checkout_date = fields.Datetime(
        related='latest_version_id.checkout_date',
        readonly=False,
        string='checkout date',
    )
    latest_date = fields.Datetime(
        related='latest_version_id.file_modify_stamp',
        string='latest date',
    )

    deleted = fields.Boolean(
        default=False,
        store=True,
    )
    is_checked_out = fields.Boolean(
        compute='_compute_is_checked_out',
        inverse='_inverse_is_checked_out',
        search='_search_is_checked_out',
        string='is checked out',
        help='Whether the latest version is checked out (has a checkout user); setting it to False releases it',
    )
    latest_file_size = fields.Integer(
        related='latest_version_id.file_size',
        string='latest file size',
    )

    latest_version_id = fields.Many2one(
        comodel_name='hp.version',
        index=True,
        search='_search_latest_version',
        compute='_compute_latest_version',
        string='latest version',
    )
    latest_release_id = fields.Many2one(
        comodel_name='hp.release',
        index=True,
        search='_search_latest_release',
        compute='_compute_latest_release',
        string='latest release'
    )
    dir_id = fields.Many2one(
        comodel_name='hp.directory',
        index=True,
        ondelete='restrict',
        string='directory id',
    )
    type_id = fields.Many2one(
        comodel_name='hp.type',
        ondelete='set null',
        string='type',
    )
    cat_id = fields.Many2one(
        comodel_name='hp.category',
        related='type_id.cat_id',
        string='category id',
    )
    checkout_user = fields.Many2one(
        related='latest_version_id.checkout_user',
        readonly=False,
        string='checkout user',
    )
    checkout_node = fields.Many2one(
        related='latest_version_id.checkout_node',
        readonly=False,
        string='checkout node',
    )

    version_ids = fields.One2many(
        comodel_name='hp.version',
        inverse_name='entry_id',
        string='versions',
    )
    release_ids = fields.One2many(
        comodel_name='hp.release',
        inverse_name='entry_id',
        string='releases',
    )
    version_property_ids = fields.One2many(
        comodel_name='hp.version.property',
        compute='_compute_all_properties',
        string='version properties',
    )
    
    def init(self):
        """Creates the case-insensitive unique index on (dir_id, lower(name)) at install/upgrade.

        Odoo calls this when the module is installed or updated; it is not meant for clients. The index
        is skipped (with a warning) while existing files in one folder still differ only by case.

        Args:
            None.

        Returns:
            None: nothing.
        """
        hp_guard.create_case_insensitive_unique_index(
            self.env.cr, self._table, "hp_entry_dir_name_ci_uniq", "dir_id")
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
        if not dir_id or not isinstance(dir_id, int) or isinstance(dir_id, bool) or dir_id <= 0:
            raise UserError("An entry must belong to a folder (dir_id is required).")
        dir_rec = self.env["hp.directory"].browse(dir_id).exists()
        if not dir_rec:
            raise UserError(f"Directory with ID {dir_id} does not exist.")
        cur = dir_rec
        seen = set()
        while cur and cur.id not in seen:
            seen.add(cur.id)
            if cur.deleted:
                raise UserError(f"Directory '{cur.complete_name}' has been deleted.")
            cur = cur.parent_id
        return dir_rec

    def _has_deleted_directory(self):
        """Returns True if self.dir_id or any ancestor hp.directory is marked deleted."""
        self.ensure_one()
        cur = self.dir_id
        seen = set()
        while cur and cur.id not in seen:
            seen.add(cur.id)
            if cur.deleted:
                return True
            cur = cur.parent_id
        return False

    def _validate_type_id(self, type_id):
        if not isinstance(type_id, int) or isinstance(type_id, bool) or type_id <= 0:
            raise UserError(f"File type ID {type_id!r} does not exist.")
        if not self.env["hp.type"].sudo().browse(type_id).exists():
            raise UserError(f"File type ID {type_id!r} does not exist.")

    def _check_name_filters(self, name):
        if not name:
            return
        if not isinstance(name, str):
            raise UserError(f"Invalid file name {name!r}: expected a string.")
        filters = self.env["hp.entry.name.filter"].sudo().search([])
        for flt in filters:
            if flt.name_regex:
                try:
                    if re.search(flt.name_regex, name, re.IGNORECASE):
                        desc = flt.description or flt.name_regex
                        raise UserError(f"Entry '{name}' matches filter pattern '{desc}' and cannot be used.")
                except re.error as e:
                    logging.warning("Invalid regex filter ID %s (%s): %s", flt.id, flt.name_regex, e)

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
        if type_id not in (False, None):
            self._validate_type_id(type_id)

    @api.model_create_multi
    def create(self, vals_list):
        is_admin = hp_guard.is_pdm_admin(self.env)
        restrict_types = (not is_admin) and self.env["hp.settings"].get_bool("restrict_types")
        for vals in vals_list:
            if not isinstance(vals, dict):
                raise UserError("Entry payload must be a dictionary.")
            if not is_admin and any(vals.get(f) for f in _CHECKOUT_FIELDS):
                raise AccessError("Entries cannot be created checked out.")
            if not isinstance(vals.get("name"), str):
                raise UserError(f"Invalid file name {vals.get('name')!r}: expected a string.")
            self._validate_dir_id(vals.get("dir_id"))
            if "type_id" in vals and vals["type_id"] not in (False, None):
                self._validate_type_id(vals["type_id"])
            if vals["name"]:
                self._check_name_filters(vals["name"])
            if restrict_types:
                self._check_restricted_type(vals.get("name"), vals.get("type_id"))
        return super().create(vals_list)

    def write(self, vals):
        """Writes entry fields, guarding checkouts for users who are not administrators.

        A regular user may not change the checkout, name, folder, type or deleted flag of a file another
        user has checked out, may not check a file out in someone else's name, and may not check out a
        deleted file. Writing ``is_checked_out=False`` also clears checkout_user, checkout_node and
        checkout_date. The checkout fields are stored on the latest version (these are related fields),
        so that version's own guards apply as well.

        Args:
            vals (dict): Field values to write.

        Returns:
            bool: True.

        Raises:
            AccessError: Checking out in someone else's name.
            UserError: The file is checked out to another user, or is deleted and being checked out,
                or directory/filter/type validation fails.
            ValidationError: The new name is not a safe file name.
        """
        is_admin = hp_guard.is_pdm_admin(self.env)
        if not is_admin:
            self._check_user_write(vals)
        if "dir_id" in vals:
            self._validate_dir_id(vals["dir_id"])
        elif "deleted" in vals and not vals["deleted"]:
            for rec in self:
                self._validate_dir_id(rec.dir_id.id)
        if "name" in vals:
            if not isinstance(vals["name"], str):
                raise UserError(f"Invalid file name {vals['name']!r}: expected a string.")
            if vals["name"]:
                self._check_name_filters(vals["name"])
        if "type_id" in vals and vals["type_id"] not in (False, None):
            self._validate_type_id(vals["type_id"])
        if not is_admin and ("name" in vals or "type_id" in vals) and self.env["hp.settings"].get_bool("restrict_types"):
            for rec in self:
                eff_name = vals["name"] if "name" in vals else rec.name
                eff_type = vals["type_id"] if "type_id" in vals else rec.type_id.id
                self._check_restricted_type(eff_name, eff_type)
        if "is_checked_out" in vals and not vals["is_checked_out"]:
            # releasing a checkout clears who/where/when held it
            vals = dict(vals, checkout_user=False, checkout_node=False, checkout_date=False)
        return super().write(vals)

    @staticmethod
    def _is_checkout_release_only(vals):
        return bool(vals) and set(vals).issubset(_CHECKOUT_FIELDS) and not any(vals.values())

    def _check_user_write(self, vals):
        """A user may not take over, clear, delete, rename or move an entry another user has
        checked out, nor check an entry out in someone else's name, nor mutate an entry inside
        a deleted directory (except releasing an existing checkout)."""
        uid = self.env.uid
        if vals and not self._is_checkout_release_only(vals):
            for rec in self:
                if rec._has_deleted_directory():
                    raise UserError(
                        f"Directory of '{rec.name}' has been deleted and '{rec.name}' cannot be modified.")
        if not _HOLDER_ONLY_FIELDS.intersection(vals):
            return
        new_holder = vals.get("checkout_user")
        if isinstance(new_holder, (list, tuple)):
            new_holder = new_holder[0] if new_holder else False
        if new_holder and (isinstance(new_holder, bool) or new_holder != uid):
            raise AccessError("You can only check entries out to yourself.")
        for rec in self:
            holder = rec.checkout_user
            if holder and holder.id != uid:
                raise UserError(
                    f"'{rec.name}' is checked out to {holder.name}; only they or an administrator can change it.")
            if (vals.get("is_checked_out") or new_holder) and rec.deleted and vals.get("deleted", True):
                raise UserError(f"'{rec.name}' is deleted and cannot be checked out.")
            if (vals.get("is_checked_out") or new_holder) and rec._has_deleted_directory():
                raise UserError(f"Directory of '{rec.name}' has been deleted and cannot be checked out.")

    @api.depends('version_ids.checkout_user')
    def _compute_is_checked_out(self):
        for rec in self:
            rec.is_checked_out = bool(rec.checkout_user)

    def _inverse_is_checked_out(self):
        # only releasing is done this way; checking out goes through hp.version.checkout_entry
        for rec in self:
            if not rec.is_checked_out and rec.latest_version_id:
                rec.latest_version_id.write({"checkout_user": False, "checkout_date": False, "checkout_node": False})

    def _search_is_checked_out(self, operator, value):
        if operator not in ("=", "!="):
            raise UserError(f"Unsupported search on is_checked_out: {operator} {value!r}")
        checked_out = bool(value) == (operator == "=")
        return [("checkout_user", "!=" if checked_out else "=", False)]

    @api.depends('directory_complete_name', 'name')
    def _compute_windows_path(self):
        for rec in self:
            if rec.directory_complete_name:
                paths = str(rec.directory_complete_name).split(" / ")
                windows_path = "\\".join(paths)
                windows_path_name = "\\".join([windows_path, rec.name]) if rec.name else windows_path
                rec.windows_complete_path = windows_path
                rec.windows_complete_name = windows_path_name
            else:
                rec.windows_complete_path = False
                rec.windows_complete_name = False

    def _compute_all_properties(self):
        for record in self:
            if record.version_ids:
                recordmap = record.version_ids.mapped('version_property_ids')
                record.version_property_ids = recordmap
            else:
                record.version_property_ids = False


    def _search_latest_version(self, operator, value):
        """Search on the computed latest_version_id (the highest version id of each entry).

        Odoo also calls this when a version's checkout fields change, to find the entries whose
        computed checkout info depends on it; without it every commit failed on the server."""
        self.env["hp.version"].flush_model(["entry_id"])
        self.env.cr.execute(
            "SELECT entry_id, MAX(id) FROM hp_version WHERE entry_id IS NOT NULL GROUP BY entry_id"
        )
        latest_by_entry = dict(self.env.cr.fetchall())

        if value is False or value is None:
            if operator in ("=", "!="):
                # "= False": entries without any version
                return [("id", "not in" if operator == "=" else "in", list(latest_by_entry))]
            raise UserError(f"Unsupported search on latest version: {operator} {value!r}")

        if isinstance(value, str) or (isinstance(value, (list, tuple)) and value and isinstance(value[0], str)):
            version_domain = [("name", operator, value)]
        else:
            version_domain = [("id", operator, value)]
        matching = set(self.env["hp.version"].search(version_domain).ids)
        return [("id", "in", [entry for entry, latest in latest_by_entry.items() if latest in matching])]

    # not stored, but its cached value must follow new versions: the checkout fields are read through
    # it, so a commit that reads them before adding a version would otherwise keep seeing the old latest
    @api.depends('version_ids')
    def _compute_latest_version(self):
        real_ids = [rec.id for rec in self if isinstance(rec.id, int)]
        latest_by_entry = {}
        if real_ids:
            self.env['hp.version'].flush_model(['entry_id'])
            self.env.cr.execute(
                "SELECT entry_id, MAX(id) FROM hp_version WHERE entry_id = ANY(%s) GROUP BY entry_id",
                (real_ids,),
            )
            latest_by_entry = dict(self.env.cr.fetchall())
        for record in self:
            if isinstance(record.id, int):
                latest_id = latest_by_entry.get(record.id)
                record.latest_version_id = latest_id if latest_id else False
            elif record.version_ids:
                record.latest_version_id = record.version_ids.sorted(
                    key=lambda x: x.id, reverse=True
                )[0]
            else:
                record.latest_version_id = False

    def _compute_latest_release(self):
        for record in self:
            releases = record.release_ids
            if releases:
                # Newest released version wins; ties on the same version go to the latest release.
                record.latest_release_id = releases.sorted(
                    key=lambda r: (r.release_version_id.id or 0, r.release_stamp or fields.Datetime.from_string('1970-01-01'), r.id),
                    reverse=True,
                )[0]
            else:
                record.latest_release_id = False

    @api.model
    def permanent_delete(self, entry_ids):
        """Permanently deletes files with all their versions, releases, and reviews in one transaction; administrators only.

        Removes each entry's release links/reviews/releases, version properties, its versions
        (Odoo's unlink also drops the versions' stored files and dependency links) and the entries
        themselves. Any failure rolls back the whole call, so a file is never left half deleted.
        Ids that no longer exist are ignored.

        Args:
            entry_ids (int | list[int]): hp.entry ids.

        Returns:
            bool: True.

        Raises:
            AccessError: The caller is not a HackPDM administrator.
            UserError: ``entry_ids`` is invalid.
        """
        hp_guard.require_admin(self.env, "permanent_delete")
        if isinstance(entry_ids, int) and not isinstance(entry_ids, bool):
            if entry_ids <= 0:
                raise UserError(f"permanent_delete expects positive integer entry ids, got {entry_ids!r}")
            entry_ids = [entry_ids]
        elif isinstance(entry_ids, (list, tuple)):
            if not all(isinstance(x, int) and not isinstance(x, bool) and x > 0 for x in entry_ids):
                raise UserError(f"permanent_delete expects positive integer entry ids, got {entry_ids!r}")
            entry_ids = list(entry_ids)
        else:
            raise UserError(f"permanent_delete expects entry ids, got {entry_ids!r}")

        if not entry_ids:
            return True
        entries = self.sudo().with_context(active_test=False).browse(entry_ids).exists()
        if not entries:
            return True
        versions = entries.version_ids
        releases = self.env['hp.release'].sudo().search(
            ['|', ('release_version_id', 'in', versions.ids), ('entry_id', 'in', entries.ids)]
        ) if versions else self.env['hp.release'].sudo().search([('entry_id', 'in', entries.ids)])
        if versions or releases:
            rel_domain = []
            if versions and releases:
                rel_domain = ['|', ('release_version', 'in', versions.ids), ('release_id', 'in', releases.ids)]
            elif versions:
                rel_domain = [('release_version', 'in', versions.ids)]
            else:
                rel_domain = [('release_id', 'in', releases.ids)]
            self.env['hp.release.version.rel'].sudo().search(rel_domain).unlink()

            rev_domain = []
            if versions and releases:
                rev_domain = ['|', ('review_release_version_id', 'in', versions.ids), ('release_id', 'in', releases.ids)]
            elif versions:
                rev_domain = [('review_release_version_id', 'in', versions.ids)]
            else:
                rev_domain = [('release_id', 'in', releases.ids)]
            self.env['hp.release.review'].sudo().search(rev_domain).unlink()
        if releases:
            releases.unlink()
        if versions:
            self.env['hp.version.property'].sudo().search([('version_id', 'in', versions.ids)]).unlink()
            versions.unlink()
        logging.getLogger(__name__).info(
            "PDM permanent delete: uid=%s entries=%s versions=%s", self.env.uid, entries.ids, versions.ids)
        entries.unlink()
        return True
