from odoo import api, fields, models

from . import hp_guard


class hp_category(models.Model):
    _name = 'hp.category'
    _description = 'category'
    _inherit = 'hp.common.model'

    name = fields.Char(
        string='category name',
        index='trigram',
        required=True,
    )
    cat_description = fields.Char(
        default='CAD files are versioned and have dependencies.',
        string='category description',
    )
    #parent_path = fields.Char(index=True, unaccent=False)

    track_version = fields.Boolean(
        default=True,
        string='track version',
    )
    track_depends = fields.Boolean(
        default=True,
        string='track depends',
    )

    @api.model_create_multi
    def create(self, vals_list):
        hp_guard.require_admin(self.env, "create hp.category")
        return super().create(vals_list)

    def write(self, vals):
        hp_guard.require_admin(self.env, "write hp.category")
        return super().write(vals)

    def unlink(self):
        hp_guard.require_admin(self.env, "unlink hp.category")
        return super().unlink()


class hp_category_property(models.Model):
    _name = 'hp.category.property'
    _description = 'hp category property'
    _inherit = 'hp.common.model'

    cat_id = fields.Many2one(
        comodel_name='hp.category',
        string='category id',
    )
    prop_id = fields.Many2one(
        comodel_name='hp.property',
        string='property',
    )

    @api.model_create_multi
    def create(self, vals_list):
        hp_guard.require_admin(self.env, "create hp.category.property")
        return super().create(vals_list)

    def write(self, vals):
        hp_guard.require_admin(self.env, "write hp.category.property")
        return super().write(vals)

    def unlink(self):
        hp_guard.require_admin(self.env, "unlink hp.category.property")
        return super().unlink()
