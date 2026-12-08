from __future__ import annotations

import logging
from typing import Any

from psycopg2 import DataError as PgDataError

from odoo import api, fields, models
from odoo.exceptions import AccessError, UserError

from . import hp_guard


class hp_common_model(models.AbstractModel):
    _name = "hp.common.model"
    _description = "commmon model functions for hp models"
    _inherit = "hp.domain.guard"

    commit_id = fields.Many2one(comodel_name="hp.pdm.commit", string="commit id")

    def _form_dict(self, value, arr, depth):
        data = {
            "id": value.id,
            "name": value.name if "name" in value._fields else "",
            "model": value._name,
        }
        if arr:
            data["path"] = arr
        return data

    def _help_gather(self, value, parts, arr, depth):
        if len(parts) != 1:
            return None
        if isinstance(value, models.BaseModel):
            if len(value) == 1:
                return self._form_dict(value, arr, depth)
            return [self._form_dict(rec, arr, depth) for rec in value]
        return {"value": value, "path": arr} if arr else value

    @staticmethod
    def _clean_id_list(ids, name="ids"):
        return hp_guard.clean_id_list(ids, name=name)

    def _check_field_path(self, path):
        return hp_guard.check_field_path(self, path, unknown_as_user_error=True)

    def _resolve_field(self, record, parts, arr, depth):
        """Recursively resolve dot-notated fields into nested value/path structures."""
        field = parts[0]
        value = record[field]
        if len(parts) == 1 or not isinstance(value, models.BaseModel):
            return self._help_gather(value, [field], arr, depth)
        rest = parts[1:]
        return [
            self._resolve_field(child, rest, arr + [self._form_dict(child, None, depth)], depth + 1)
            for child in value
        ]

    def _fetch_smart_records(self, domain, ids):
        if not domain:
            self.check_access_rights("read")
            records = self.browse(ids).exists()
            if records:
                records.check_access_rule("read")
            return records
        try:
            search_domain = domain if not ids else domain + [("id", "in", ids)]
            with self.env.cr.savepoint(flush=False):
                return self.search(search_domain)
        except (AccessError, UserError):
            raise
        except (ValueError, PgDataError) as exc:
            raise UserError(str(exc)) from exc

    @api.model
    def smart_read(self, domain, ids, fields):
        """Read records resolving dotted field paths through relations with full ACL checks."""
        logging.info("\nfields: %s\nmodel_name: %s\ndomain: %s\nIDs: %s", fields, self._name, domain, ids)
        if domain is not None and domain is not False and not isinstance(domain, (list, tuple)):
            raise UserError(f"domain must be a list or None, got {domain!r}.")
        domain = list(domain) if domain else []
        ids = self._clean_id_list(ids, "ids")
        fields = hp_guard.clean_field_names(fields)
        if not domain and not ids:
            return []
        if domain:
            hp_guard.check_domain(self, domain, validate_structure=True)
        for field in fields:
            self._check_field_path(field)

        records = self._fetch_smart_records(domain, ids)
        if not records:
            return []
        results: list[dict[str, Any]] = []
        for rec in records:
            data: dict[str, Any] = {"id": rec.id}
            for field in fields:
                data[field] = self._resolve_field(rec, field.split("."), [], 0)
            results.append(data)
        return results

    @api.model
    def fast_read(self, ids, fields):
        """Read plain field values keyed by string id through ORM read() (unknown fields omitted)."""
        ids = self._clean_id_list(ids, "ids")
        fields = hp_guard.clean_field_names(fields)
        if not ids or not fields:
            return {}
        known = [f for f in fields if f in self._fields]
        if not known:
            return {}
        if not hp_guard.is_pdm_admin(self.env):
            for field in known:
                hp_guard.check_field_path(self, field, unknown_as_user_error=False)
        records = self.browse(ids).exists()
        if not records:
            return {}
        return {
            str(row["id"]): {field: row[field] for field in known if field in row}
            for row in records.read(known)
        }

    @api.model
    def related_browse(self, ids, field_name, fields):
        """Follow a relational field or dotted path from ids and read the target records."""
        ids = self._clean_id_list(ids, "ids")
        fields = hp_guard.clean_field_names(fields, empty_as_none=True)
        terminal = self._check_field_path(field_name)
        if not terminal.relational:
            raise UserError(f"Field '{field_name}' on {self._name} is not relational.")
        hp_guard.check_related_fields(self.env, terminal.comodel_name, fields)
        if not ids:
            return []
        recordset = self.browse(ids).exists()
        if not recordset:
            return []
        recordset.check_access_rule("read")
        return recordset.mapped(field_name).read(fields)
