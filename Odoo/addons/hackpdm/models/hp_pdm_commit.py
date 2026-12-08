from __future__ import annotations

import logging

from psycopg2 import OperationalError

from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard
from .hp_upload import _remove_file_if_used

_SERIALIZATION_PGCODES = ("40001", "40P01", "55P03")
_COMMIT_READ_FIELDS = [
    "name", "committed", "committed_at", "commit_finished_at",
    "errored", "message_exception", "commit_summary", "node_by", "staged_ids",
]
_AUDIT_FIELDS = ("create_uid", "create_date", "write_uid", "write_date")
_VERSION_CHECKOUT_STRIP_FIELDS = (
    "checkout_user", "checkout_node", "checkout_date", "is_checked_out", "is_checkout_version",
)


def _like_literal(value):
    """Escape LIKE wildcards/backslashes so =ilike matches value literally (case-insensitively)."""
    return value.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")


class hp_pdm_commit(models.Model):
    _name = "hp.pdm.commit"
    _description = "PDM commit batch"
    _inherit = "hp.common.model"

    name = fields.Char()
    committed_at = fields.Datetime(string="time commit was initiated")
    commit_finished_at = fields.Datetime(string="when the commit finished")
    committed = fields.Boolean(string="have these files been committed?", default=False, readonly=True)
    errored = fields.Boolean(string="error when commiting files", default=False)
    message_exception = fields.Text(string="error message")
    commit_summary = fields.Text(string="commit summary")
    node_by = fields.Many2one(comodel_name="hp.node", string="computer node")
    staged_ids = fields.One2many(
        comodel_name="hp.record.staged", inverse_name="committing_id", string="list of records staged"
    )

    model_order = [
        "hp.settings", "hp.category", "hp.entry.name.filter", "hp.type",
        "hp.property", "hp.category.property", "hp.directory", "hp.entry",
        "hp.version", "hp.version.property", "hp.version.relationship",
        "hp.release.review", "hp.release",
    ]

    def write(self, vals):
        self._check_commit_owner()
        return super().write(vals)

    def _check_commit_owner(self):
        if hp_guard.is_pdm_admin(self.env):
            return
        for record in self:
            if record.create_uid.id != self.env.uid:
                raise AccessError(f"Commit {record.id} belongs to another user.")

    def _rollback_records_staged(self, staged_ids):
        self.env["hp.record.staged"].browse(staged_ids).sudo().unlink()

    @api.model
    def clear_commit(self, rec_id: int | list[int]):
        """Discard a commit's staged rows and reset its state (uncommitted commits only)."""
        commit_id = hp_guard.clean_id_list(
            rec_id, allow_empty=False, allow_none=False,
            error_msg=f"clear_commit expects a commit id or list of commit ids, got {rec_id!r}",
        )[0]
        record = self.browse([commit_id]).exists()
        if not record:
            raise UserError(f"Commit {commit_id} does not exist.")
        record._check_commit_owner()
        if record.committed:
            raise UserError(f"Commit {commit_id} is already committed; it cannot be cleared.")
        if record.staged_ids:
            record._rollback_records_staged(record.staged_ids.ids)
            record.write({
                "committed": False, "errored": False, "message_exception": False,
                "commit_summary": False, "committed_at": False, "commit_finished_at": False,
            })
        return True

    @api.model
    def start_commit(self, commit_ids: int | list[int]):
        """Execute each commit's staged records atomically in a savepoint; record errors on failure."""
        commit_ids = hp_guard.clean_id_list(
            commit_ids, allow_empty=False, allow_none=False,
            error_msg=f"start_commit expects commit id(s), got {commit_ids!r}",
        )
        records = self.browse(commit_ids).exists()
        records._check_commit_owner()

        for record in records:
            if record.committed or not record.staged_ids:
                continue
            spool_paths = []
            try:
                with self.env.cr.savepoint():
                    record.write({"committed_at": fields.Datetime.now()})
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
                if getattr(exc, "pgcode", None) in _SERIALIZATION_PGCODES:
                    raise
                logging.exception("Commit failed for record %s (uid=%s)", record.id, self.env.uid)
                record.handle_commit_failure(exc)
            except Exception as exc:
                logging.exception("Commit failed for record %s (uid=%s)", record.id, self.env.uid)
                record.handle_commit_failure(exc)

        return records.read(_COMMIT_READ_FIELDS)

    def run_commit_job(self):
        """Create this commit's staged records atomically and mark it committed."""
        self.ensure_one()
        self._create_all_records_atomically()
        self.write({"committed": True, "commit_finished_at": fields.Datetime.now()})

    def handle_commit_failure(self, exc):
        """Mark commit errored with exc's message and remove its staged rows."""
        self.write({
            "errored": True,
            "message_exception": str(exc),
            "committed": False,
            "commit_finished_at": fields.Datetime.now(),
        })
        self._rollback_records_staged(self.staged_ids.ids)

    @staticmethod
    def _write_summary(model_dict: dict):
        lines = ["models created:"]
        for model, ids in model_dict.items():
            lines.append(f"\t- {model}:")
            lines.extend(f"\t\t- {rec_id}" for rec_id in ids)
        return "\n".join(lines) + "\n"

    def _validate_entry_payload(self, payload: dict):
        """Validate directory, name filters, restricted type, and case-insensitive uniqueness for hp.entry."""
        entry_name = payload.get("name")
        dir_id = payload.get("dir_id")
        if not entry_name or not isinstance(entry_name, str):
            raise UserError("Cannot commit an entry without a valid file name.")
        bad_dir = f"Cannot commit '{entry_name}': invalid folder ID {dir_id!r}."
        dir_rec = self.env["hp.directory"]._validate_active_dir(
            dir_id, missing_msg=bad_dir, invalid_msg=bad_dir,
            not_found_msg=f"Directory with ID {dir_id} for entry '{entry_name}' does not exist.",
            deleted_msg=lambda dname: f"Directory '{dname}' for entry '{entry_name}' has been deleted.",
        )
        Entry = self.env["hp.entry"]
        Entry._check_name_filters(entry_name, action="committed")
        if not hp_guard.is_pdm_admin(self.env) and self.env["hp.settings"].get_bool("restrict_types"):
            Entry._check_restricted_type(entry_name, payload.get("type_id"))

        existing = Entry.search([("name", "=ilike", _like_literal(entry_name)), ("dir_id", "=", dir_id)], limit=1)
        if existing:
            dir_name = dir_rec.complete_name if dir_rec.exists() else str(dir_id)
            if existing.deleted:
                raise UserError(
                    f"Entry '{entry_name}' already exists in directory '{dir_name}' but is marked as deleted (Dt)."
                )
            raise UserError(
                f"Entry '{entry_name}' already exists in directory '{dir_name}'. "
                f"A version should be committed for the existing entry instead of creating a duplicate."
            )

    def _validate_version_payload(self, payload: dict, summary_model: dict):
        """Resolve entry_id and validate contents/upload, deletion, and checkout ownership for hp.version."""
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
        if payload.get("upload_id") is not None:
            if payload.get("file_contents") is not None:
                raise UserError(
                    f"Cannot commit version of '{entry_rec.name}': both file contents and an upload were sent."
                )
            self.env["hp.upload"]._committable(payload["upload_id"])
        elif payload.get("file_contents") is None:
            raise UserError(f"Cannot commit version of '{entry_rec.name}': the file's contents are missing.")

        entry_rec._check_accepts_new_version(self.env.uid, check_user_rules=True, commit_mode=True)
        for field in _VERSION_CHECKOUT_STRIP_FIELDS:
            payload.pop(field, None)
        if not payload.get("node_id") and self.node_by:
            payload["node_id"] = self.node_by.id
        return entry_rec

    def _validate_version_property_payload(self, payload: dict, summary_model: dict):
        staged_version_id = payload.get("version_id")
        resolved_version_id = summary_model.get("hp.version", {}).get(staged_version_id)
        if not resolved_version_id:
            raise UserError(
                f"Cannot create version property: version {staged_version_id} is not one this commit creates."
            )
        payload["version_id"] = resolved_version_id
        if self.env["hp.settings"].get_bool("restrict_properties"):
            prop_id = payload.get("prop_id")
            prop = hp_guard.require_record(
                self.env, "hp.property", prop_id,
                invalid_msg="Unknown or missing property (restrict_properties is enabled).",
                not_found_msg=f"Unknown or inactive property ID {prop_id} (restrict_properties is enabled).",
                sudo=True,
            )
            if not prop.active:
                raise UserError(f"Unknown or inactive property ID {prop_id} (restrict_properties is enabled).")

    def _resolve_dependency_entry(self, parent_version, dep_windows_name, dep_path):
        Entry = self.env["hp.entry"]
        if dep_windows_name:
            Entry.flush_model(["windows_complete_name", "deleted"])
            self.env.cr.execute(
                "SELECT id FROM hp_entry WHERE lower(windows_complete_name) = lower(%s) "
                "AND COALESCE(deleted, false) = false LIMIT 1",
                (dep_windows_name,),
            )
            hit = self.env.cr.fetchone()
            return Entry.browse(hit[0]) if hit else Entry
        dep_filename = (dep_path or "").replace("\\", "/").split("/")[-1]
        if not dep_filename:
            return Entry
        lit = _like_literal(dep_filename)
        if parent_version.entry_id.dir_id:
            same_dir = Entry.search(
                [("dir_id", "=", parent_version.entry_id.dir_id.id), ("name", "=ilike", lit), ("deleted", "=", False)],
                limit=1,
            )
            if same_dir:
                return same_dir
        matches = Entry.search([("name", "=ilike", lit), ("deleted", "=", False)], limit=2)
        return matches if len(matches) == 1 else Entry

    def _handle_version_relationship(self, row, payload: dict, summary_model: dict):
        """Link staged CAD parent/child versions without cross-folder fallback on explicit paths."""
        parent_staged_id = (payload.get("version") or {}).get("version_staged_id")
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
        child_entry = self._resolve_dependency_entry(parent_version, dep_windows_name, dep_path)
        if child_entry and child_entry.latest_version_id and child_entry.latest_version_id != parent_version:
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
        version_rec._clear_prior_checkouts()

    @staticmethod
    def _own_fields_only(model, payload: dict):
        """Drop unknown, related, and non-writable computed keys before create()."""
        own = {}
        for key, value in payload.items():
            field = model._fields.get(key)
            if field is None:
                logging.warning("commit: ignoring unknown field %s on %s", key, model._name)
            elif not (field.related or (field.compute and not field.inverse)):
                own[key] = value
        return own

    def _create_records(self, staged, summary_model):
        for row in staged:
            logging.info("record for commit %s. id: %s", row.target_model, self.id)
            payload = row.payload or {}
            target_model = row.target_model
            for field_name in _AUDIT_FIELDS:
                payload.pop(field_name, None)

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
            model = self.env[target_model].sudo() if target_model == "hp.version.property" else self.env[target_model]
            payload = self._own_fields_only(model, payload)
            payload["commit_id"] = self.id
            rec = model.create(payload)
            summary_model.setdefault(target_model, {}).setdefault(row.id, rec.id)
            row.write({"target_id": rec.id, "payload": {"complete": True}})
            if target_model == "hp.version":
                if upload_id is not None:
                    self.env["hp.upload"]._committable(upload_id)._attach_to(rec)
                self._post_create_version(rec)

    def _create_all_records_atomically(self):
        summary_model = {}
        logging.info("Starting atomic record creation for commit %s", self.id)
        staged = self.staged_ids
        for model_name in self.model_order:
            staged_for_model = staged.filtered(lambda r: r.target_model == model_name)
            if staged_for_model:
                self._create_records(staged_for_model, summary_model)
                logging.info("Created %d records for model %s in commit %s", len(staged_for_model), model_name, self.id)
        self.write({"commit_summary": self._write_summary(summary_model)})
