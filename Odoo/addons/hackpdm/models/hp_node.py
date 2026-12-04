from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard


class hp_node(models.Model):
    _name = 'hp.node'
    _description = 'node'
    _inherit = 'hp.common.model'

    name = fields.Char(
        required=True,
        string='name',
    )

    node_latest_ids = fields.Many2many(
        comodel_name='hp.version',
    )

    @api.model_create_multi
    def create(self, vals_list):
        is_admin = hp_guard.is_pdm_admin(self.env)
        for vals in vals_list:
            if not isinstance(vals, dict):
                raise UserError("Node payload must be a dictionary.")
            if not is_admin and "node_latest_ids" in vals and vals.get("node_latest_ids"):
                raise AccessError("Non-administrators cannot set node_latest_ids when creating a node.")
        return super().create(vals_list)
