from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard

_STAGEABLE = frozenset((
    "hp.directory",
    "hp.entry",
    "hp.version",
    "hp.version.property",
    "hp.version.relationship",
))


class hp_record_staged(models.TransientModel):
    _name = "hp.record.staged"
    _description = "PDM staged record"
    _inherit = "hp.common.model"
    _transient_max_hours = 24.0

    committing_id = fields.Many2one(comodel_name="hp.pdm.commit", required=True, string="associated commit")
    target_model = fields.Char(required=True, string="Name of the record model")
    target_id = fields.Integer(string="Id of the record")
    payload = fields.Json(required=True)

    def _validate_staged_vals(self, vals, *, creating=False):
        if creating:
            hp_guard.require_dict(vals, "Staged record")
        if creating or "committing_id" in vals:
            self._check_own_commit(vals.get("committing_id"))
        if hp_guard.has_val(vals, "commit_id"):
            self._check_own_commit(vals["commit_id"])
            expected_ids = [vals.get("committing_id")] if creating else [
                vals.get("committing_id", rec.committing_id.id) for rec in self
            ]
            if any(vals["commit_id"] != cid for cid in expected_ids):
                raise AccessError("Staged record commit_id must match committing_id.")
        elif not creating and "committing_id" in vals:
            if any(rec.commit_id and rec.commit_id.id != vals["committing_id"] for rec in self):
                raise AccessError("Staged record commit_id must match committing_id.")
        if creating or "target_model" in vals:
            target_model = vals.get("target_model")
            if not isinstance(target_model, str) or target_model not in _STAGEABLE:
                raise UserError(f"A commit cannot create {target_model!r} records.")
        if (creating or "payload" in vals) and not isinstance(vals.get("payload"), dict):
            raise UserError("Staged record payload must be a dictionary.")

    @api.model_create_multi
    def create(self, vals_list):
        if not hp_guard.is_pdm_admin(self.env):
            for vals in vals_list:
                self._validate_staged_vals(vals, creating=True)
        return super().create(vals_list)

    def write(self, vals):
        if not hp_guard.is_pdm_admin(self.env):
            for rec in self:
                self._check_own_commit(rec.committing_id.id)
            self._validate_staged_vals(vals, creating=False)
        return super().write(vals)

    def _check_own_commit(self, commit_id):
        commit = hp_guard.require_record(
            self.env, "hp.pdm.commit", commit_id,
            invalid_msg=f"Commit {commit_id!r} does not exist.",
            not_found_msg=f"Commit {commit_id} does not exist.",
        )
        if commit.create_uid.id != self.env.uid:
            raise AccessError(f"Commit {commit.id} belongs to another user.")
