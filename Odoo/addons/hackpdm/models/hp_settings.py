from odoo import api, fields, models
from odoo.exceptions import UserError


class hp_settings(models.Model):
    _name = 'hp.settings'
    _description = 'hp settings'
    _inherit = 'hp.domain.guard'
    _sql_constraints = [
        ('name_uniq', 'unique (name)', 'Setting names must be unique')
    ]

    name = fields.Char(
        required=True,
        string='Name',
    )

    description = fields.Text(
        string="Description",
    )

    type = fields.Selection(
        selection=[
            ("bool", "Boolean"),
            ("int", "Integer"),
            ("char", "Char"),
            ("float", "Float"),
            ("date", "Datetime"),
        ],
        required=True,
    )

    bool_value = fields.Boolean(
        string='boolean value',
    )

    int_value = fields.Integer(
        string='integer value',
    )

    char_value = fields.Char(
        string='character value',
    )

    float_value = fields.Float(
        string='float value',
    )

    date_value = fields.Datetime(
        string='date value',
    )

    @api.model
    def get_bool(self, name, default=False):
        if not isinstance(name, str) or not name:
            raise UserError(f"Invalid setting name {name!r}.")
        rec = self.sudo().search([("name", "=", name)], limit=1)
        return bool(rec.bool_value) if rec else default
