from odoo import api, fields, models

from . import hp_guard


class hp_property(models.Model):
    _name = 'hp.property'
    _description = 'hp property'
    _inherit = 'hp.common.model'

    name = fields.Char(
        required=True,
        string='property name',
    )
    prop_type = fields.Char(
        string='property type',
    )

    active = fields.Boolean(
        default=True,
        string='active',
    )

    @api.model_create_multi
    def create(self, vals_list):
        hp_guard.require_admin(self.env, "create hp.property")
        return super().create(vals_list)

    def write(self, vals):
        hp_guard.require_admin(self.env, "write hp.property")
        return super().write(vals)

    def unlink(self):
        hp_guard.require_admin(self.env, "unlink hp.property")
        return super().unlink()
