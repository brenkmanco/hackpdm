import logging
from typing import Any

from psycopg2 import DataError as PgDataError

from odoo import fields, models, api
from odoo.exceptions import AccessError, UserError
from odoo.osv import expression

from . import hp_guard


class hp_common_model(models.AbstractModel):
    #base fields
    _name = 'hp.common.model'
    _description = 'commmon model functions for hp models'
    _inherit = 'hp.domain.guard'

    commit_id = fields.Many2one(
        comodel_name='hp.pdm.commit',
        string='commit id',
    )

    def _form_dict(self, value, arr, depth):
       data = {"id": value.id, "name": value.name if "name" in value._fields else "", "model": value._name}
       if arr:
           data["path"] = arr
       return data


    def _help_gather(self, value, parts, arr, depth):
       if len(parts) == 1:
           if isinstance(value, models.BaseModel):
               if len(value) == 1:
                   return self._form_dict(value, arr, depth)
               else:
                   return [self._form_dict(rec, arr, depth) for rec in value]
           else:
               return {"value": value, "path": arr} if len(arr) > 0 else value

    @staticmethod
    def _clean_id_list(ids, name="ids"):
        if ids is None or ids is False or ids == []:
            return []
        if isinstance(ids, int) and not isinstance(ids, bool):
            if ids <= 0:
                raise UserError(f"{name} must contain positive integers, got {ids!r}.")
            return [ids]
        if isinstance(ids, (list, tuple)):
            cleaned = []
            for item in ids:
                if not isinstance(item, int) or isinstance(item, bool) or item <= 0:
                    raise UserError(f"{name} must contain positive integers, got {item!r}.")
                cleaned.append(item)
            return cleaned
        raise UserError(f"{name} must be an integer or list of integers, got {ids!r}.")

    def _check_field_path(self, path):
        """Each step of a dotted field path ("dir_id.parent_id.name") must exist and be readable by
        the caller: record[field] in Python skips the field-group checks read() makes."""
        return hp_guard.check_field_path(self, path, unknown_as_user_error=True)

    @staticmethod
    def _validate_domain_structure(domain):
        for item in domain:
            if isinstance(item, str):
                if item not in ("&", "|", "!"):
                    raise UserError(f"Invalid domain operator {item!r}.")
            elif isinstance(item, (list, tuple)):
                if len(item) != 3:
                    raise UserError(f"Invalid domain leaf {item!r}.")
                left, op, _right = item
                is_const = (
                    isinstance(left, int) and not isinstance(left, bool)
                    and tuple(item) in ((1, "=", 1), (0, "=", 1))
                )
                if not is_const and (
                    not isinstance(left, str) or not left.strip()
                    or not isinstance(op, str) or not op.strip()
                ):
                    raise UserError(f"Invalid domain leaf {item!r}.")
            else:
                raise UserError(f"Invalid domain token {item!r}.")
        try:
            expression.normalize_domain(list(domain))
        except (ValueError, IndexError, AssertionError, TypeError) as exc:
            raise UserError(f"Invalid domain: {exc}") from exc

    def _resolve_field(self, record, parts, arr, depth):
        """Recursively resolve dot-notated fields into rich structures."""
        field = parts[0]
        value = record[field]

        if len(parts) == 1: # Terminal field → return raw value
            return self._help_gather(value, parts, arr, depth)

         # Still more parts to traverse
        rest = parts[1:]
        if not isinstance(value, models.BaseModel):
            return self._help_gather(value, [field], arr, depth)
        if len(value) == 1: # Many2one
            return [    
                    self._resolve_field(
                        value, 
                        rest, 
                        arr + [self._form_dict(value, None, depth)], 
                        depth+1
                    )
                ]
        else: # One2many / Many2many
            return [
                    self._resolve_field(
                        child, 
                        rest, 
                        arr + [self._form_dict(child, None, depth)], 
                        depth+1
                    ) 
                    for child in value
                ]

    @api.model
    def smart_read(self, domain, ids, fields):
        """Reads records with dotted field paths resolved through relations, for every hp model.

        Each dotted path ("dir_id.parent_id.name") is checked first: every step must be a real field
        the caller may read, otherwise nothing is read. Plain fields come back as their value; a
        relational field as ``{"id", "name", "model"}`` (a list of those for x2many); a dotted path as
        nested values carrying a "path" of the records it went through.

        Args:
            domain (list | None): Odoo search domain. Combined with ``ids`` when both are given.
            ids (list[int] | None): Record ids to read.
            fields (list[str] | None): Field names or dotted field paths. None or empty reads only ids.

        Returns:
            list[dict]: One dict per record, always with "id", plus one key per requested field;
            ``[]`` when neither ``domain`` nor ``ids`` is given or nothing matches.

        Raises:
            UserError: A field path names a field that does not exist, or arguments are invalid.
            AccessError: The caller may not read a model or field along a path.
        """
        # domain=None, ids=None, fields=None
        logging.info(f"\nfields: {fields}\nmodel_name: {self._name}\ndomain: {domain}\nIDs: {ids}")

        if domain is not None and domain is not False and not isinstance(domain, (list, tuple)):
            raise UserError(f"domain must be a list or None, got {domain!r}.")
        domain = list(domain) if domain else []
        ids = self._clean_id_list(ids, "ids")
        if fields is None or fields is False:
            fields = []
        elif isinstance(fields, (list, tuple)):
            fields = list(fields)
            if not all(isinstance(f, str) and f.strip() for f in fields):
                raise UserError("fields must be a list of field name strings.")
        else:
            raise UserError(f"fields must be a list of field names, got {fields!r}.")

        Model = self

        if not domain and not ids:
            return []

        if domain:
            hp_guard.check_domain(self, domain)
            self._validate_domain_structure(domain)

        for field in fields:
            self._check_field_path(field)

        if not domain:
            Model.check_access_rights("read")
            records = Model.browse(ids).exists()
            if records:
                records.check_access_rule("read")
        else:
            try:
                search_domain = domain if not ids else domain + [('id', 'in', ids)]
                with self.env.cr.savepoint(flush=False):
                    records = Model.search(search_domain)
            except (AccessError, UserError):
                raise
            except (ValueError, PgDataError) as exc:
                raise UserError(str(exc)) from exc

        if not records or len(records) == 0:
            return []


        results:list[dict[str, Any]] = []

        for rec in records:
            # always identify the record, like read() does; callers that asked only for other
            # fields could not tell which record they got (an existing entry looked new)
            data:dict[str, Any] = {"id": rec.id}
            for field in fields or []:
                parts:list[str] = field.split(".")
                data[field] = self._resolve_field(rec, parts, [], 0)
            results.append(data)
        return results

    @api.model
    def fast_read(self, ids, fields):
        """Reads plain field values for records, keyed by id, through ``read()`` (access rules apply).

        Args:
            ids (list[int]): Record ids.
            fields (list[str]): Field names; names the model does not have are left out silently.

        Returns:
            dict[str, dict]: ``{"<id>": {field: value}}``; ``{}`` when ``ids`` or ``fields`` is empty.

        Raises:
            AccessError: The caller may not read the records or one of the fields.
            UserError: ``ids`` or ``fields`` is invalid.
        """
        ids = self._clean_id_list(ids, "ids")
        if fields is None or fields is False:
            fields = []
        elif isinstance(fields, (list, tuple)):
            fields = list(fields)
            if not all(isinstance(f, str) and f.strip() for f in fields):
                raise UserError("fields must be a list of field name strings.")
        else:
            raise UserError(f"fields must be a list of field names, got {fields!r}.")
        if not ids or not fields:
            return {}
        known = [field for field in fields if field in self._fields]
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
        """Follows a relational field from some records and reads the records it leads to.

        Args:
            ids (list[int]): Ids of records of this model.
            field_name (str): Relational field (or dotted path) to follow, e.g. "version_ids".
            fields (list[str]): Fields to read on the related records.

        Returns:
            list[dict]: ``read()`` rows of the related records (each once); ``[]`` when ``ids`` is empty.

        Raises:
            UserError: ``field_name`` names a field that does not exist or is not relational, or arguments are invalid.
            AccessError: The caller may not read along the path or the related records.
        """
        ids = self._clean_id_list(ids, "ids")
        if fields is not None and fields is not False:
            if not isinstance(fields, (list, tuple)) or not all(isinstance(f, str) and f.strip() for f in fields):
                raise UserError(f"fields must be a list of field names, got {fields!r}.")
            fields = list(fields) or None
        else:
            fields = None

        terminal = self._check_field_path(field_name)
        if not terminal.relational:
            raise UserError(f"Field '{field_name}' on {self._name} is not relational.")
        if not hp_guard.is_pdm_admin(self.env):
            comodel_name = terminal.comodel_name
            if comodel_name in hp_guard._FORBIDDEN_TRAVERSAL_MODELS:
                raise AccessError(f"Access denied to related model '{comodel_name}'.")
            if fields is None:
                if comodel_name in ("res.users", "ir.attachment"):
                    raise AccessError(f"Access denied to unrestricted fields on '{comodel_name}'.")
            else:
                comodel = self.env[comodel_name]
                for f in fields:
                    if comodel_name == "res.users" and f not in hp_guard._SAFE_RES_USERS_TRAVERSAL_FIELDS:
                        raise AccessError(f"Access denied to user field '{f}' on '{comodel_name}'.")
                    if comodel_name == "ir.attachment" and f not in hp_guard._SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS:
                        raise AccessError(f"Access denied to attachment field '{f}' on '{comodel_name}'.")
                    hp_guard.check_field_path(comodel, f, unknown_as_user_error=False)

        if not ids:
            return []

        recordset = self.browse(ids).exists()
        if not recordset:
            return []
        recordset.check_access_rule("read")
        related_records = recordset.mapped(field_name)
        return related_records.read(fields)
