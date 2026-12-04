from odoo import models, fields, api
from odoo.exceptions import UserError
import logging

from . import hp_guard

class hp_directory(models.Model):
    _name = 'hp.directory'
    _description = 'directory'
    _parent_name = 'parent_id'
    _parent_store = True
    _rec_name = 'complete_name'
    _order = 'complete_name'
    _inherit = 'hp.common.model'
    _sql_constraints = [
        ('child_name_uniq', 'unique (parent_id, name)', 'Child directory names must be unique')
    ]

    name = fields.Char(
        required=True,
        string='directory name',
    )
    parent_path = fields.Char(
        index=True,
        unaccent=False,
    )
    complete_name = fields.Char(
        string='complete name',
        compute='_compute_complete_name',
        recursive=True,
        store=True,
    )
    full_path = fields.Char(
        string='full path',
        compute='_compute_complete_name',
        recursive=True,
        store=True,
    )

    sandboxed = fields.Boolean(
        string='sandboxed',
    )
    deleted = fields.Boolean(
        default=False,
        string='deleted',
    )

    parent_id = fields.Many2one(
        comodel_name='hp.directory',
        string='parent directory',
    )
    default_cat = fields.Many2one(
        comodel_name='hp.category',
        string='default category',
    )

    child_ids = fields.One2many(
        comodel_name='hp.directory',
        inverse_name='parent_id',
        string='child directories',
    )
    entry_ids = fields.One2many(
        comodel_name="hp.entry",
        inverse_name='dir_id',
        string='entries',
    )

    def init(self):
        """Creates the case-insensitive unique index on (parent_id, lower(name)) at install/upgrade.

        Odoo calls this when the module is installed or updated; it is not meant for clients. The index
        is skipped (with a warning) while existing folders still differ only by case.

        Args:
            None.

        Returns:
            None: nothing.
        """
        hp_guard.create_case_insensitive_unique_index(
            self.env.cr, self._table, "hp_directory_parent_name_ci_uniq", "parent_id")

    @api.constrains("name")
    def _check_name_path_safe(self):
        for directory in self:
            hp_guard.check_name(directory.name, "folder")

    def _validate_parent_id(self, parent_id, required=True):
        if parent_id in (False, None):
            if required:
                raise UserError("A directory must belong to an existing parent directory (parent_id is required).")
            return self.browse()
        if not isinstance(parent_id, int) or isinstance(parent_id, bool) or parent_id <= 0:
            raise UserError(f"Invalid parent directory ID {parent_id!r}.")
        parent = self.env["hp.directory"].browse(parent_id).exists()
        if not parent:
            raise UserError(f"Parent directory with ID {parent_id} does not exist.")
        cur = parent
        seen = set()
        while cur and cur.id not in seen:
            seen.add(cur.id)
            if cur.deleted:
                raise UserError(f"Parent directory '{cur.complete_name}' has been deleted.")
            cur = cur.parent_id
        return parent

    @api.model_create_multi
    def create(self, vals_list):
        is_admin = hp_guard.is_pdm_admin(self.env)
        for vals in vals_list:
            if not isinstance(vals, dict):
                raise UserError("Directory payload must be a dictionary.")
            if not isinstance(vals.get("name"), str):
                raise UserError(f"Invalid folder name {vals.get('name')!r}: expected a string.")
            if is_admin:
                if "parent_id" in vals and vals["parent_id"] not in (False, None):
                    self._validate_parent_id(vals["parent_id"], required=False)
            else:
                self._validate_parent_id(vals.get("parent_id"), required=True)
                if vals.get("deleted"):
                    raise UserError("Directories cannot be created already deleted.")
        return super().create(vals_list)

    def write(self, vals):
        is_admin = hp_guard.is_pdm_admin(self.env)
        if "name" in vals and not isinstance(vals["name"], str):
            raise UserError(f"Invalid folder name {vals['name']!r}: expected a string.")
        if "parent_id" in vals:
            self._validate_parent_id(vals["parent_id"], required=not is_admin)
        elif "deleted" in vals and not vals["deleted"]:
            for rec in self:
                if rec.parent_id:
                    self._validate_parent_id(rec.parent_id.id, required=False)
        res = super().write(vals)
        if "deleted" in vals and vals["deleted"] and self.ids and not self.env.context.get("_cascading_dir_delete"):
            self.env["hp.directory"].flush_model(["parent_id", "deleted"])
            self.env.cr.execute(
                """
                WITH RECURSIVE subdirs (id) AS (
                    SELECT id FROM hp_directory WHERE id = ANY(%s)
                UNION
                    SELECT d.id
                    FROM hp_directory d
                    JOIN subdirs s ON d.parent_id = s.id
                )
                SELECT s.id
                FROM subdirs s
                JOIN hp_directory d ON d.id = s.id
                WHERE s.id <> ALL(%s) AND COALESCE(d.deleted, false) = false
                """,
                (self.ids, self.ids),
            )
            child_ids = [row[0] for row in self.env.cr.fetchall()]
            if child_ids:
                self.env["hp.directory"].sudo().with_context(_cascading_dir_delete=True).browse(child_ids).write({"deleted": True})
        return res

    @api.depends('name', 'parent_id', 'parent_id.complete_name')
    def _compute_complete_name(self):
        for directory in self:
            if directory.parent_id:
                directory.complete_name = f'{directory.parent_id.complete_name} / {directory.name}'
                directory.full_path = f'{directory.parent_id.complete_name}/"{directory.name}"'
            else:
                directory.complete_name = directory.name
                directory.full_path = directory.name


    @api.model
    def _get_entry_dict(self, directory, withDetails, showInactive=False):
        child_entries = {}
        for entry in directory.entry_ids:
            if not(showInactive) and entry["deleted"] == True:
                continue

            entry_dict = {}
            entry_dict["id"] = entry.id
            if withDetails:
                entry_dict["type"] = entry.type_id.file_ext

            myId:int = 0
            if entry.checkout_user.id:
                myId = entry.checkout_user.id

            entry_dict["checkout"] = myId
            entry_dict["category"] = entry.cat_id.name
            entry_dict["fullname"] = f'{directory.complete_name} / {entry.name}'
            #entry_dict["latest"] = entry.latest_version_id
            entry_dict["size"] = entry.latest_file_size
            latest_version = entry.latest_version_id
            entry_dict["latest"] = latest_version.id
            latest_release = entry.latest_release_id
            entry_dict["release"] = latest_release.id
            entry_dict["latest_checksum"] = latest_version.checksum
            entry_dict["latest_date"] = latest_version.file_modify_stamp
            entry_dict["deleted"] = entry.deleted

            child_entries[entry.name] = entry_dict
        return child_entries

    @api.model
    def _recurse_directories(self, directory, withEntries: bool):
        directory_dict = {}
        # get id and name for directory
        directory_dict["id"] = directory.id
        directory_dict["name"] = directory.name

        # get all active children directories within directory
        child_directories = {}
        for child_id in directory.child_ids:
            if child_id.deleted:
                continue
            child_directories[child_id.name] = self._recurse_directories(child_id, withEntries)

        directory_dict["directories"] = child_directories

        # get all entries within directory
        directory_dict["entries"] = {}
        if withEntries:
            directory_dict["entries"] = self._get_entry_dict(directory, False)

        return directory_dict

    @api.model
    def get_children_directories_by_id(self, value, withEntries):
        """Returns a folder and everything below it as a nested dictionary.

        Each level is ``{"id": int, "name": str, "directories": {name: <level>}, "entries": {name: info}}``.
        Entries (the same fields as :meth:`get_entries`, without "type") are filled in only when
        ``withEntries`` is true; deleted folders and deleted entries are left out.

        Args:
            value (int): The hp.directory id of the top folder.
            withEntries (bool): Whether to list each folder's entries as well as its sub-folders.

        Returns:
            dict: The nested tree, or ``{}`` when the folder does not exist or is deleted.

        Raises:
            UserError: ``value`` is not a positive integer.
            AccessError: The caller may not read directories.
        """
        if not isinstance(value, int) or isinstance(value, bool) or value <= 0:
            raise UserError(f"get_children_directories_by_id expects a directory id, got {value!r}")
        self.check_access_rights("read")
        record = self.env["hp.directory"].browse(value).exists()
        if not record or record.deleted:
            return {}
        record.check_access_rule("read")
        return self._recurse_directories(record, bool(withEntries))

    @api.model
    def get_entries(self, value):
        """Lists the files directly in one folder, keyed by file name, for the file manager.

        Each value is a dict with: id (int), type (str, the file extension), checkout (int, the user id
        holding it or 0), category (str), fullname (str, "<folder complete_name> / <name>"), size (int),
        latest (int, latest version id), release (int, latest release id or 0), latest_checksum (str),
        latest_date (datetime) and deleted (bool).

        Args:
            value (list): A two-item list ``[directory_id (int), show_deleted (bool)]``; deleted files
                are included only when show_deleted is true.

        Returns:
            dict[str, dict]: File name to entry info; ``{}`` when the folder does not exist or is
            deleted (unless ``show_deleted`` is true).

        Raises:
            UserError: ``value`` is not a valid ``[directory_id, show_deleted]`` list.
            AccessError: The caller may not read directories or entries.
        """
        if (
            not isinstance(value, (list, tuple))
            or len(value) < 2
            or not isinstance(value[0], int)
            or isinstance(value[0], bool)
            or value[0] <= 0
        ):
            raise UserError(f"get_entries expects [directory_id, show_deleted], got {value!r}")

        dir_id = value[0]
        showInactive = bool(value[1])

        self.env["hp.directory"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        record = self.env["hp.directory"].browse(dir_id).exists()
        if not record or (record.deleted and not showInactive):
            return {}
        record.check_access_rule("read")
        return self._get_entry_dict(record, True, showInactive)

    @api.model
    def get_all_entry_ids(self, value, withDeleted=False, withSubEntries=True):
        """Returns the ids of the files in a folder, optionally with every sub-folder's files.

        This is what the client's folder ("tree") actions use to find the files they apply to.

        Args:
            value (int): The hp.directory id.
            withDeleted (bool, optional): Include files and sub-folders marked deleted. Defaults to False.
            withSubEntries (bool, optional): Include the files of all sub-folders, recursively.
                Defaults to True.

        Returns:
            list[int]: hp.entry ids; ``[]`` when the folder does not exist or is deleted (when
            ``withDeleted`` is False).

        Raises:
            UserError: ``value`` is invalid.
            AccessError: The caller may not read directories or entries.
        """
        self.env["hp.directory"].check_access_rights("read")
        self.env["hp.entry"].check_access_rights("read")
        if value is False or value is None or value == 0:
            return []
        if not isinstance(value, int) or isinstance(value, bool) or value < 0:
            raise UserError(f"get_all_entry_ids expects a directory id, got {value!r}")

        record = self.env["hp.directory"].browse(value).exists()
        if not record:
            return []
        record.check_access_rule("read")
        if not withDeleted and record.deleted:
            return []

        # Walk parent_id recursively in SQL instead of relying on parent_path ("child_of"):
        # legacy-migrated hp_directory rows can have NULL/stale parent_path, which makes
        # child_of return [] and breaks recursive Get Latest.
        self.env.flush_all()
        if withSubEntries:
            if withDeleted:
                self.env.cr.execute(
                    """
                    WITH RECURSIVE subdirs (id) AS (
                        SELECT id FROM hp_directory WHERE id = %s
                    UNION
                        SELECT d.id
                        FROM hp_directory d
                        JOIN subdirs s ON d.parent_id = s.id
                    )
                    SELECT e.id
                    FROM hp_entry e
                    JOIN subdirs s ON e.dir_id = s.id
                    """,
                    (value,),
                )
            else:
                self.env.cr.execute(
                    """
                    WITH RECURSIVE subdirs (id) AS (
                        SELECT id FROM hp_directory WHERE id = %s AND COALESCE(deleted, false) = false
                    UNION
                        SELECT d.id
                        FROM hp_directory d
                        JOIN subdirs s ON d.parent_id = s.id
                        WHERE COALESCE(d.deleted, false) = false
                    )
                    SELECT e.id
                    FROM hp_entry e
                    JOIN subdirs s ON e.dir_id = s.id
                    WHERE COALESCE(e.deleted, false) = false
                    """,
                    (value,),
                )
        else:
            if withDeleted:
                self.env.cr.execute(
                    "SELECT id FROM hp_entry WHERE dir_id = %s",
                    (value,),
                )
            else:
                self.env.cr.execute(
                    "SELECT id FROM hp_entry WHERE dir_id = %s AND COALESCE(deleted, false) = false",
                    (value,),
                )
        return [row[0] for row in self.env.cr.fetchall()]

    @api.model
    def _recurse_directories_finding(self, directory, paths: list[str], index: int, directories: list):
        directories.append(directory.id)
        if index < len(paths) - 1:
            wanted = paths[index + 1]
            children = directory.child_ids.filtered(lambda d: not d.deleted)
            # the exact name first; otherwise the same name in another case, which is the same
            # folder on Windows (and creating it again would break the case-insensitive unique index)
            match = children.filtered(lambda d: d.name == wanted)[:1] \
                or children.filtered(lambda d: (d.name or "").casefold() == (wanted or "").casefold())[:1]
            if match:
                return self._recurse_directories_finding(match, paths, index + 1, directories)

        return {
            'index': index,
            'dir_id': directory.id,
            'known': directories,
        }

    # pathway will have a path that needs to be parsed to find the last available directory
    # and then return a dictionary with the index of the path where it was last available
    # and the ID of the last available dir_id
    @api.model
    def last_available_directory(self, paths):
        """Walks a folder path from the root and reports how far it already exists in the vault.

        The client calls this before a commit to learn which folders it still has to create. Names
        are matched exactly first, then ignoring case (the same folder on Windows).

        Args:
            paths (list[str] | list[list[str]]): Folder names from the vault root down, e.g.
                ``["pwa", "Projects", "Parts"]``; the first name is replaced by "root". A list wrapped
                in another list (how some RPC callers send it) is unwrapped.

        Returns:
            dict: ``{"index": int, "dir_id": int, "known": list[int]}`` — the index in ``paths`` of
            the deepest folder that exists, that folder's id, and the ids of every folder found
            along the way (root first).

        Raises:
            UserError: ``paths`` is empty/invalid or the vault root directory is missing/deleted.
            AccessError: The caller may not read directories.
        """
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
