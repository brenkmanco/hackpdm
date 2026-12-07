from odoo import api, models
from odoo.exceptions import AccessError, UserError
from odoo.osv import expression

from . import hp_guard


class ResUsersDomainGuard(models.Model):
    _inherit = "res.users"

    def _auto_init(self):
        # ResUsersDomainGuard adds no columns, indexes, or SQL constraints to res.users —
        # only Python read/search/read_group access guards. Skipping schema auto-init while
        # initializing/upgrading 'hackpdm' prevents _check_removed_columns() from issuing
        # ALTER TABLE "res_users" ... DROP NOT NULL for columns defined by downstream
        # modules that have not loaded yet (such as 'mail.notification_type'), which would
        # otherwise require an ACCESS EXCLUSIVE lock on res_users and time out across workers.
        if self.env.context.get("module") == "hackpdm":
            return
        return super()._auto_init()

    def read(self, fields=None, load="_classic_read"):
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if any(uid != self.env.uid for uid in self.ids):
                if not fields:
                    raise AccessError("Access denied to unrestricted fields on 'res.users'.")
                if not isinstance(fields, (list, tuple, set)):
                    raise UserError(f"fields must be a list of field names, got {fields!r}.")
                for f in fields:
                    if not isinstance(f, str) or f not in hp_guard._SAFE_RES_USERS_TRAVERSAL_FIELDS:
                        raise AccessError(f"Access denied to user field '{f}' on 'res.users'.")
        return super().read(fields=fields, load=load)

    @api.model
    def _search(self, args, offset=0, limit=None, order=None, count=False, access_rights_uid=None):
        hp_guard.check_domain(self, args)
        hp_guard.check_order_spec(self, order)
        return super()._search(
            args, offset=offset, limit=limit, order=order,
            count=count, access_rights_uid=access_rights_uid,
        )

    @api.model
    def read_group(self, domain, fields, groupby, offset=0, limit=None, orderby=False, lazy=True):
        hp_guard.check_domain(self, domain)
        hp_guard.check_read_group_args(self, fields, groupby, orderby=orderby)
        return super().read_group(
            domain, fields, groupby, offset=offset, limit=limit, orderby=orderby, lazy=lazy,
        )

    @api.model
    def _read_group_raw(self, domain, fields, groupby, offset=0, limit=None, orderby=False, lazy=True):
        hp_guard.check_domain(self, domain)
        hp_guard.check_read_group_args(self, fields, groupby, orderby=orderby)
        return super()._read_group_raw(
            domain, fields, groupby, offset=offset, limit=limit, orderby=orderby, lazy=lazy,
        )

    @api.model
    def _name_search(self, name="", args=None, operator="ilike", limit=100, name_get_uid=None):
        hp_guard.check_domain(self, args)
        if not self.env.su and not hp_guard.is_pdm_admin(self.env):
            if operator == "ilike" and not (name or "").strip():
                domain = []
            else:
                domain = [("name", operator, name)]
            if args:
                domain = expression.AND([domain, list(args)])
            return self._search(domain, limit=limit, access_rights_uid=name_get_uid)
        return super()._name_search(
            name=name, args=args, operator=operator, limit=limit, name_get_uid=name_get_uid,
        )
