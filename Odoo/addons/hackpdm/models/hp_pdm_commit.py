from __future__ import annotations

import logging
import re

from psycopg2 import OperationalError

from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard
from .hp_upload import _remove_file_if_used

def _like_literal(value):
    """value for an =ilike domain that matches only itself (case-insensitively, as Windows and
    SolidWorks treat file names): backslash, % and _ are LIKE wildcards/escapes."""
    return value.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")


class hp_pdm_commit(models.Model):
    _name = 'hp.pdm.commit'
    _description = 'PDM commit batch'
    _inherit = 'hp.common.model'

    name = fields.Char()

    committed_at = fields.Datetime(
        string="time commit was initiated",
    )
    commit_finished_at = fields.Datetime(
        string="when the commit finished",
    )

    committed = fields.Boolean(
        string="have these files been committed?",
        default=False,
        readonly=True,
    )
    errored = fields.Boolean(
        string="error when commiting files",
        default=False,
    )

    message_exception = fields.Text(
        string="error message",
    )
    commit_summary = fields.Text(
        string="commit summary",
    )

    node_by = fields.Many2one(
        comodel_name="hp.node",
        string="computer node",
    )

    staged_ids = fields.One2many(
        comodel_name="hp.record.staged",
        inverse_name="committing_id",
        string="list of records staged",
    )

    def write(self, vals):
        """Writes commit fields; only the commit's creator (or an administrator) may.

        Args:
            vals (dict): Field values to write.

        Returns:
            bool: True.

        Raises:
            AccessError: The commit belongs to another user.
        """
        self._check_commit_owner()
        return super().write(vals)

    def _check_commit_owner(self):
        """Only the user who created a commit (or an administrator) may run or reset it."""
        if hp_guard.is_pdm_admin(self.env):
            return
        for record in self:
            if record.create_uid.id != self.env.uid:
                raise AccessError(f"Commit {record.id} belongs to another user.")

    def _rollback_records_staged(self, staged_ids):
        # users may not delete hp.record.staged rows; the caller owns this commit (checked in
        # start_commit / clear_commit), so its own staged rows are removed with elevated rights
        self.env["hp.record.staged"].browse(staged_ids).sudo().unlink()

    # ------------------------------------------------------------ 
    # CLIENT CALLS THIS — resets commit records
    # ------------------------------------------------------------
    @api.model
    def clear_commit(self, rec_id: int | list[int]):
        """Throws away a commit's staged rows and resets it so it can be staged again.

        The client calls this when staging fails part-way.

        Args:
            rec_id (int | list[int]): The hp.pdm.commit id (a list uses its first id).

        Returns:
            bool: True.

        Raises:
            UserError: The commit does not exist, or it is already committed.
            AccessError: The commit belongs to another user.
        """
        if isinstance(rec_id, (list, tuple)):
            if not rec_id or not all(isinstance(x, int) and not isinstance(x, bool) and x > 0 for x in rec_id):
                raise UserError(f"clear_commit expects a commit id or list of commit ids, got {rec_id!r}")
            rec_id = rec_id[0]
        elif not isinstance(rec_id, int) or isinstance(rec_id, bool) or rec_id <= 0:
            raise UserError(f"clear_commit expects a commit id or list of commit ids, got {rec_id!r}")
        record = self.browse([rec_id]).exists()
        if not record:
            raise UserError(f"Commit {rec_id} does not exist.")
        record._check_commit_owner()
        if record.committed:
            raise UserError(f"Commit {rec_id} is already committed; it cannot be cleared.")
        records = record.staged_ids

        if records:
            record._rollback_records_staged(records.ids)
            record.write({
                "committed": False, 
                "errored": False, 
                "message_exception": False, 
                "commit_summary": False,
                "committed_at": False,
                "commit_finished_at": False,
            })
        return True


    @api.model
    def start_commit(self, commit_ids: int | list[int]):
        """Runs commits: creates every staged record of each commit in one all-or-nothing step.

        Records are created model by model (folders, entries, versions, properties, then dependency
        links). Before anything is created the payloads are checked: unsafe or duplicate names, deleted
        folders and files, entry name filters, versions of files not checked out to the committer or
        without contents. A new version checks its file back in. When any check or create fails, the
        commit's records are rolled back, it is marked errored with the reason, and its staged rows are
        removed; other commits in the same call still run. Commits already committed, or with nothing
        staged, are skipped.

        Args:
            commit_ids (int | list[int]): hp.pdm.commit ids.

        Returns:
            list[dict]: One row per commit with name, committed (bool), committed_at,
            commit_finished_at, errored (bool), message_exception (str, why it failed), commit_summary
            (str), node_by and staged_ids.

        Raises:
            AccessError: A commit belongs to another user.
        """
        if isinstance(commit_ids, int) and not isinstance(commit_ids, bool):
            if commit_ids <= 0:
                raise UserError(f"start_commit expects commit id(s), got {commit_ids!r}")
            commit_ids = [commit_ids]
        elif isinstance(commit_ids, (list, tuple)):
            if not commit_ids or not all(isinstance(x, int) and not isinstance(x, bool) and x > 0 for x in commit_ids):
                raise UserError(f"start_commit expects commit id(s), got {commit_ids!r}")
            commit_ids = list(commit_ids)
        else:
            raise UserError(f"start_commit expects commit id(s), got {commit_ids!r}")
        records = self.browse(commit_ids).exists()
        records._check_commit_owner()

        for record in records:
            if record.committed or not record.staged_ids:
                continue

            spool_paths = []
            try:
                # Savepoint isolates this record and rolls back all its children if it fails
                with self.env.cr.savepoint():
                    record.write({
                        "committed_at": fields.Datetime.now(),
                    })
                    record.with_context(_commit_spool_paths=spool_paths).run_commit_job()
                dbname = self.env.cr.dbname
                for upload_id, path in spool_paths:
                    self.env.cr.postcommit.add(
                        lambda uid=upload_id, db=dbname, p=path: _remove_file_if_used(db, uid, p)
                    )
                logging.info(
                    "PDM commit finalized: commit_id=%s uid=%s node_id=%s",
                    record.id, self.env.uid, record.node_by.id or 0,
                )
            except OperationalError as exc:
                if getattr(exc, "pgcode", None) in ("40001", "40P01", "55P03"):
                    raise
                logging.exception("Commit failed for record %s (uid=%s)", record.id, self.env.uid)
                record.handle_commit_failure(exc)
            except Exception as exc:
                logging.exception("Commit failed for record %s (uid=%s)", record.id, self.env.uid)
                record.handle_commit_failure(exc)

        return records.read([
            "name", 
            "committed", 
            "committed_at", 
            "commit_finished_at",
            "errored",
            "message_exception",
            "commit_summary",
            "node_by",
            "staged_ids",
        ])

    def run_commit_job(self):
        """Creates this commit's staged records and marks it committed.

        Called by :meth:`start_commit` inside a savepoint; call that instead, since it also checks
        ownership and records failures.

        Args:
            None.

        Returns:
            None: nothing.

        Raises:
            UserError: A staged payload fails its checks.
            AccessError: The caller may not create one of the records.
        """
        self.ensure_one()

        # ATOMIC BLOCK — all or nothing
        self._create_all_records_atomically()

        # Mark success
        self.write({
            "committed": True,
            "commit_finished_at": fields.Datetime.now(),
        })


    def handle_commit_failure(self, exc):
        """Marks this commit errored with the failure's message and removes its staged rows.

        Called by :meth:`start_commit` after a failed run.

        Args:
            exc (Exception): What made the commit fail; its text is stored in message_exception.

        Returns:
            None: nothing.

        Raises:
            AccessError: The commit belongs to another user.
        """
        self.write({
            "errored": True,
            "message_exception": str(exc),
            "committed": False,
            "commit_finished_at": fields.Datetime.now(),
        })

        self._rollback_records_staged(self.staged_ids.ids)


    def _write_summary(self, model_dict:dict):
        summary_text = "models created:\n"
        for model, ids in model_dict.items():
            summary_text += f"\t- {model}:\n"
            for id in ids:
                summary_text += f"\t\t- {id}\n"
        return summary_text

    model_order = [
        "hp.settings",
        "hp.category",
        "hp.entry.name.filter",
        "hp.type",
        "hp.property",
        "hp.category.property",
        "hp.directory",
        "hp.entry",
        "hp.version",
        "hp.version.property",
        "hp.version.relationship",
        "hp.release.review",
        "hp.release",
    ]
    # ------------------------------------------------------------
    # MODEL VALIDATION & PREPARATION HELPERS
    # ------------------------------------------------------------
    def _validate_entry_payload(self, payload: dict):
        """Validates payload before creating an hp.entry record."""
        entry_name = payload.get("name")
        dir_id = payload.get("dir_id")

        if not entry_name or not isinstance(entry_name, str):
            raise UserError("Cannot commit an entry without a valid file name.")
        if not dir_id or not isinstance(dir_id, int) or isinstance(dir_id, bool) or dir_id <= 0:
            raise UserError(f"Cannot commit '{entry_name}': invalid folder ID {dir_id!r}.")

        # Check: Directory existence and status
        if dir_id:
            dir_rec = self.env["hp.directory"].browse(dir_id).exists()
            if not dir_rec:
                raise UserError(f"Directory with ID {dir_id} for entry '{entry_name}' does not exist.")
            cur = dir_rec
            seen = set()
            while cur and cur.id not in seen:
                seen.add(cur.id)
                if cur.deleted:
                    raise UserError(f"Directory '{cur.complete_name}' for entry '{entry_name}' has been deleted.")
                cur = cur.parent_id

        # Check: Entry name filter check (If / Ft)
        filters = self.env["hp.entry.name.filter"].search([])
        for flt in filters:
            if flt.name_regex:
                try:
                    if re.search(flt.name_regex, entry_name, re.IGNORECASE):
                        desc = flt.description or flt.name_regex
                        raise UserError(f"Entry '{entry_name}' matches filter pattern '{desc}' and cannot be committed.")
                except re.error as e:
                    logging.warning("Invalid regex filter ID %s (%s): %s", flt.id, flt.name_regex, e)

        if not hp_guard.is_pdm_admin(self.env) and self.env["hp.settings"].get_bool("restrict_types"):
            self.env["hp.entry"]._check_restricted_type(entry_name, payload.get("type_id"))

        # Check: Collision check (Lo vs existing)
        if dir_id and entry_name:
            # case-insensitive: "Part.SLDPRT" and "part.sldprt" are the same file on Windows
            existing_entry = self.env["hp.entry"].search([
                ("name", "=ilike", _like_literal(entry_name)),
                ("dir_id", "=", dir_id),
            ], limit=1)
            if existing_entry:
                dir_name = dir_rec.complete_name if dir_id and dir_rec.exists() else str(dir_id)
                if existing_entry.deleted:
                    raise UserError(
                        f"Entry '{entry_name}' already exists in directory '{dir_name}' "
                        f"but is marked as deleted (Dt)."
                    )
                else:
                    raise UserError(
                        f"Entry '{entry_name}' already exists in directory '{dir_name}'. "
                        f"A version should be committed for the existing entry instead of creating a duplicate."
                    )

    def _validate_version_payload(self, payload: dict, summary_model: dict):
        """Validates and resolves references for an hp.version payload."""
        # Resolve entry_id (from summary_model if new entry, or from existing entry)
        if not payload.get("__internal__existing"):
            staged_entry_id = payload.get("entry_id")
            resolved_entry_id = summary_model.get("hp.entry", {}).get(staged_entry_id)
            if not resolved_entry_id:
                raise UserError(
                    f"Cannot commit version '{payload.get('name')}': Associated staged entry ID "
                    f"{staged_entry_id} was not created."
                )
            payload["entry_id"] = resolved_entry_id
        else:
            del payload["__internal__existing"]

        entry_id = payload.get("entry_id")
        entry_rec = self.env["hp.entry"].browse(entry_id)
        if not entry_rec.exists():
            raise UserError(f"Target entry ID {entry_id} does not exist.")
        # a version is a file: one sent without contents (the client could not read the file) would
        # be a version nobody can get back ("" is an empty file, which is fine)
        # a large file arrives as a finished hp.upload (upload_id) instead of inline file_contents
        if payload.get("upload_id") is not None:
            if payload.get("file_contents") is not None:
                raise UserError(f"Cannot commit version of '{entry_rec.name}': both file contents and an upload were sent.")
            self.env["hp.upload"]._committable(payload["upload_id"])
        elif payload.get("file_contents") is None:
            raise UserError(f"Cannot commit version of '{entry_rec.name}': the file's contents are missing.")

        # Check: Deleted check (Dt)
        if entry_rec.deleted:
            raise UserError(f"Cannot commit version: entry '{entry_rec.name}' is marked as deleted (Dt).")
        if entry_rec._has_deleted_directory():
            raise UserError(f"Cannot commit version: directory of '{entry_rec.name}' has been deleted.")

        # Check: Checkout check (Co vs Cm vs No checkout)
        if entry_rec.checkout_user and entry_rec.checkout_user.id != self.env.uid:
            raise UserError(
                f"Cannot commit version for '{entry_rec.name}': "
                f"The file is checked out to another user '{entry_rec.checkout_user.name}' ({entry_rec.checkout_user.login}) [Co]."
            )
        # a new version of a file the vault already has needs the file checked out to the committer
        # (the first version of a new file does not)
        if entry_rec.version_ids and not entry_rec.checkout_user:
            raise UserError(
                f"Cannot commit version for '{entry_rec.name}': the file is not checked out to you. Check it out first.")

        # a new version is never created checked out (the commit checks the file in)
        for field in ("checkout_user", "checkout_node", "checkout_date", "is_checked_out", "is_checkout_version"):
            payload.pop(field, None)
        if not payload.get("node_id") and self.node_by:
            payload["node_id"] = self.node_by.id

        return entry_rec

    def _validate_version_property_payload(self, payload: dict, summary_model: dict):
        """Validates and resolves references for an hp.version.property payload."""
        staged_version_id = payload.get("version_id")
        resolved_version_id = summary_model.get("hp.version", {}).get(staged_version_id)
        # only a version this commit created: a committed version's properties are fixed
        if not resolved_version_id:
            raise UserError(
                f"Cannot create version property: version {staged_version_id} is not one this commit creates."
            )
        payload["version_id"] = resolved_version_id
        if self.env["hp.settings"].get_bool("restrict_properties"):
            prop_id = payload.get("prop_id")
            if not prop_id or not isinstance(prop_id, int) or isinstance(prop_id, bool) or prop_id <= 0:
                raise UserError("Unknown or missing property (restrict_properties is enabled).")
            prop = self.env["hp.property"].sudo().browse(prop_id).exists()
            if not prop or not prop.active:
                raise UserError(f"Unknown or inactive property ID {prop_id} (restrict_properties is enabled).")

    def _handle_version_relationship(self, row, payload: dict, summary_model: dict):
        """Handles staged CAD relationships by linking parent and child versions."""
        version_info = payload.get("version") or {}
        parent_staged_id = version_info.get("version_staged_id")
        parent_version_id = summary_model.get("hp.version", {}).get(parent_staged_id)
        dep_path = payload.get("path")
        dep_windows_name = payload.get("windows_complete_name")

        if not parent_version_id:
            raise UserError(
                f"Cannot link dependency '{dep_path or ''}': parent version {parent_staged_id!r} was not created."
            )
        if not dep_path and not dep_windows_name:
            logging.warning("commit %s: relationship row %s has no dependency path", self.id, row.id)
            row.write({"payload": {"complete": False, "skipped": True, "reason": "missing dependency path"}})
            return

        parent_version = self.env["hp.version"].browse(parent_version_id)
        child_entry = self.env["hp.entry"]
        # Exact vault path lookup using the functional lower(windows_complete_name) index;
        # never fall back to cross-folder basename matching when an explicit vault path was given.
        if dep_windows_name:
            self.env["hp.entry"].flush_model(["windows_complete_name", "deleted"])
            self.env.cr.execute(
                """
                SELECT id
                FROM hp_entry
                WHERE lower(windows_complete_name) = lower(%s)
                  AND COALESCE(deleted, false) = false
                LIMIT 1
                """,
                (dep_windows_name,),
            )
            hit = self.env.cr.fetchone()
            if hit:
                child_entry = self.env["hp.entry"].browse(hit[0])
        elif dep_path:
            dep_filename = dep_path.replace("\\", "/").split("/")[-1]
            if dep_filename:
                if parent_version.entry_id.dir_id:
                    child_entry = self.env["hp.entry"].search(
                        [
                            ("dir_id", "=", parent_version.entry_id.dir_id.id),
                            ("name", "=ilike", _like_literal(dep_filename)),
                            ("deleted", "=", False),
                        ],
                        limit=1,
                    )
                if not child_entry:
                    matches = self.env["hp.entry"].search(
                        [("name", "=ilike", _like_literal(dep_filename)), ("deleted", "=", False)],
                        limit=2,
                    )
                    if len(matches) == 1:
                        child_entry = matches

        # a file that references itself (its latest version is the one just created) is no dependency
        if child_entry and child_entry.latest_version_id and child_entry.latest_version_id != parent_version:
            # links are fixed for users once committed; this version is the one this commit just created
            parent_version.sudo().write({"child_ids": [(4, child_entry.latest_version_id.id)]})
            row.write({"payload": {"complete": True}})
        else:
            reason = (
                "self-reference skipped"
                if (child_entry and child_entry.latest_version_id == parent_version)
                else "target entry or version not found"
            )
            logging.warning(
                "commit %s: unresolved relationship row %s (parent_version=%s, windows_complete_name=%r, path=%r): %s",
                self.id, row.id, parent_version_id, dep_windows_name, dep_path, reason,
            )
            row.write({"payload": {"complete": False, "skipped": True, "reason": reason}})

    def _post_create_version(self, version_rec):
        """Checks the entry in after a new version: the checkout is kept on the version that was
        checked out (the previous latest), and the new latest version has none, so that one is cleared."""
        entry_rec = version_rec.entry_id
        if entry_rec:
            held = entry_rec.version_ids.filtered(lambda v: v.checkout_user and v != version_rec)
            if held:
                held.sudo().write({"checkout_user": False, "checkout_date": False, "checkout_node": False})

    @staticmethod
    def _own_fields_only(model, payload: dict):
        """The payload without the fields create() would write somewhere else: a related field
        (a version's file_ext is its entry's type's file_ext, an entry's cat_id its type's category)
        writes through to that shared record, and a computed field without an inverse (an entry's
        windows_complete_name) would overwrite the server's own value. Unknown keys are dropped too."""
        own = {}
        for key, value in payload.items():
            field = model._fields.get(key)
            if field is None:
                logging.warning("commit: ignoring unknown field %s on %s", key, model._name)
            elif field.related or (field.compute and not field.inverse):
                continue
            else:
                own[key] = value
        return own

    def _create_records(self, staged, summary_model):
        for index, row in enumerate(staged, start=1):
            logging.info("record for commit %s. id: %s", row.target_model, self.id)
            payload = row.payload or {}
            target_model = row.target_model

            # Clean audit fields from payload if present
            for f in ("create_uid", "create_date", "write_uid", "write_date"):
                payload.pop(f, None)

            # Dispatch model-specific validations and reference resolution
            if target_model == "hp.entry":
                self._validate_entry_payload(payload)
            elif target_model == "hp.version":
                self._validate_version_payload(payload, summary_model)
            elif target_model == "hp.version.property":
                self._validate_version_property_payload(payload, summary_model)
            elif target_model == "hp.version.relationship" and target_model not in self.env:
                self._handle_version_relationship(row, payload, summary_model)
                continue

            upload_id = payload.pop("upload_id", None) if target_model == "hp.version" else None
            model = self.env[target_model]
            if target_model == "hp.version.property":
                # validated above (a version this commit created); users cannot create them directly
                model = model.sudo()
            payload = self._own_fields_only(model, payload)
            payload["commit_id"] = self.id
            rec = model.create(payload)
            summary_model.setdefault(target_model, {}).setdefault(row.id, rec.id)
            logging.info("\nCreated record for model %s :: summary: %s\n", target_model, summary_model)
            row.write({"target_id": rec.id, "payload": {"complete": True}})

            # Dispatch post-creation actions
            if target_model == "hp.version":
                if upload_id is not None:
                    self.env["hp.upload"]._committable(upload_id)._attach_to(rec)
                self._post_create_version(rec)
        
    # ------------------------------------------------------------
    # ATOMIC CREATION — ONE BIG TRANSACTION
    # ------------------------------------------------------------
    def _create_all_records_atomically(self):
        """
        If ANY record creation fails, the entire transaction rolls back.
        """
        summary_model = {}
        logging.info("Starting atomic record creation for commit %s", self.id)
        staged = self.staged_ids

        for model_name in self.model_order:
            logging.info("Processing model %s for commit %s", model_name, self.id)
            staged_for_model = staged.filtered(lambda r: r.target_model == model_name)
            if staged_for_model and len(staged_for_model) > 0:
                self._create_records(staged_for_model, summary_model)
                logging.info("Created %d records for model %s in commit %s", len(staged_for_model), model_name, self.id)
            else:
                logging.info("No records to create for model %s in commit %s", model_name, self.id)

        # wipe payloads only if everything succeeded
        self.write({"commit_summary": self._write_summary(summary_model)})
        #staged.write({"payload": "{}"})  # Clear payloads after successful commit