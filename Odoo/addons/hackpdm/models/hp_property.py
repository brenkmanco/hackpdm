from odoo import fields, models


class hp_property(models.Model):
    _name = "hp.property"
    _description = "hp property"
    _inherit = ["hp.common.model", "hp.admin.only"]

    name = fields.Char(required=True, string="property name")
    prop_type = fields.Char(string="property type")
    active = fields.Boolean(default=True, string="active")
