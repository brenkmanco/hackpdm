from odoo import fields, models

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
