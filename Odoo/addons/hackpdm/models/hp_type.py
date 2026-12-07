from odoo import api, fields, models

from . import hp_guard


class hp_type(models.Model):
    #base fields
    _name = 'hp.type'
    _description = 'file type'
    _inherit = 'hp.common.model'

    #fields
    description = fields.Char(
        string='description',
    )
    file_ext = fields.Char(
        string='file extension',
    )
    type_regex = fields.Char(
        string='regex type',
    )

    icon = fields.Image(
        string='icon image',
        attachment=True,
    )

    cat_id = fields.Many2one(
        comodel_name='hp.category',
        string='default category',
    )

    @api.model_create_multi
    def create(self, vals_list):
        hp_guard.require_admin(self.env, "create hp.type")
        return super().create(vals_list)

    def write(self, vals):
        hp_guard.require_admin(self.env, "write hp.type")
        return super().write(vals)

    def unlink(self):
        hp_guard.require_admin(self.env, "unlink hp.type")
        return super().unlink()