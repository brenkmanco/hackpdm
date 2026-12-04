from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard

# what a regular commit may create (vault data models and dependency links only)
_STAGEABLE = frozenset((
    "hp.directory",
    "hp.entry",
    "hp.version",
    "hp.version.property",
    "hp.version.relationship",
))

class hp_record_staged(models.TransientModel):
    _name = 'hp.record.staged'
    _description = 'PDM staged record'
    _inherit = 'hp.common.model'
    # The maximum number of hours a staged record can be kept in the database before 
    # it is automatically deleted. This is to prevent the database from being filled with stale records.
    _transient_max_hours = 24.0
    
    committing_id = fields.Many2one(
        comodel_name="hp.pdm.commit",
        required=True,
        string="associated commit",
    )
    target_model = fields.Char(
        required=True,
        string="Name of the record model"
    )
    target_id = fields.Integer(
        string="Id of the record",
    )
    payload = fields.Json(
        required=True,
    )
    

    
    @api.model_create_multi
    def create(self, vals_list):
        """Stages rows for a commit; a regular user may stage only into their own commit.

        A commit runs with its creator's rights, so rows planted in another user's commit would be
        created as that user. Only the vault's models can be staged.

        Args:
            vals_list (list[dict]): One dict per row: committing_id (int, the hp.pdm.commit),
                target_model (str), payload (dict, the record's field values), and commit_id.

        Returns:
            hp.record.staged: The new rows.

        Raises:
            UserError: The commit does not exist, or target_model is not a vault model.
            AccessError: The commit belongs to another user.
        """
        if not hp_guard.is_pdm_admin(self.env):
            for vals in vals_list:
                if not isinstance(vals, dict):
                    raise UserError("Staged record payload must be a dictionary.")
                committing_id = vals.get("committing_id")
                self._check_own_commit(committing_id)
                if "commit_id" in vals and vals["commit_id"] not in (False, None):
                    self._check_own_commit(vals["commit_id"])
                    if vals["commit_id"] != committing_id:
                        raise AccessError("Staged record commit_id must match committing_id.")
                target_model = vals.get("target_model")
                if not isinstance(target_model, str) or target_model not in _STAGEABLE:
                    raise UserError(f"A commit cannot create {target_model!r} records.")
                if not isinstance(vals.get("payload"), dict):
                    raise UserError("Staged record payload must be a dictionary.")
        return super().create(vals_list)

    def write(self, vals):
        """Changes staged rows; a regular user may change only rows of their own commit.

        Args:
            vals (dict): Field values to write (payload, target_id, ...). Moving rows to another
                commit (committing_id) is allowed only into one of the caller's own commits.

        Returns:
            bool: True.

        Raises:
            UserError: A commit does not exist, or target_model is not a vault model.
            AccessError: A row's commit, or the new commit, belongs to another user.
        """
        if not hp_guard.is_pdm_admin(self.env):
            for rec in self:
                self._check_own_commit(rec.committing_id.id)
            if "committing_id" in vals:
                self._check_own_commit(vals["committing_id"])
            if "commit_id" in vals and vals["commit_id"] not in (False, None):
                self._check_own_commit(vals["commit_id"])
                for rec in self:
                    eff_committing = vals.get("committing_id", rec.committing_id.id)
                    if vals["commit_id"] != eff_committing:
                        raise AccessError("Staged record commit_id must match committing_id.")
            elif "committing_id" in vals:
                for rec in self:
                    if rec.commit_id and rec.commit_id.id != vals["committing_id"]:
                        raise AccessError("Staged record commit_id must match committing_id.")
            if "target_model" in vals:
                target_model = vals["target_model"]
                if not isinstance(target_model, str) or target_model not in _STAGEABLE:
                    raise UserError(f"A commit cannot create {target_model!r} records.")
            if "payload" in vals and not isinstance(vals["payload"], dict):
                raise UserError("Staged record payload must be a dictionary.")
        return super().write(vals)

    def _check_own_commit(self, commit_id):
        """A commit runs with its creator's rights: rows staged into another user's commit would
        be created as that user."""
        if not commit_id or not isinstance(commit_id, int) or isinstance(commit_id, bool) or commit_id <= 0:
            raise UserError(f"Commit {commit_id!r} does not exist.")
        commit = self.env["hp.pdm.commit"].browse(commit_id).exists()
        if not commit:
            raise UserError(f"Commit {commit_id} does not exist.")
        if commit.create_uid.id != self.env.uid:
            raise AccessError(f"Commit {commit.id} belongs to another user.")
