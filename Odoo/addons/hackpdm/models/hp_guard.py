"""Server-side safeguards, validation helpers, and guard mixins shared by hackpdm models."""
import logging
import re

from odoo import api, models
from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.osv import expression
from odoo.tools import sql

_logger = logging.getLogger(__name__)

_FORBIDDEN_CHARS = re.compile(r'[<>:"/\\|?*\x00-\x1f\x7f]')
_RESERVED_STEMS = frozenset(
    ["CON", "PRN", "AUX", "NUL"]
    + [f"COM{i}" for i in range(1, 10)]
    + [f"LPT{i}" for i in range(1, 10)]
)
MAX_NAME_LENGTH = 255
_FIELD_AGG_PREFIX_RE = re.compile(r"^\s*([\w.]+)(?::(\w+)(?:\(([\w.]+)\))?)?")

_SAFE_RES_USERS_TRAVERSAL_FIELDS = frozenset(("id", "name", "display_name", "active"))
_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS = frozenset((
    "id", "name", "display_name", "checksum", "file_size", "mimetype",
    "res_model", "res_field", "res_id", "type",
))
_TRAVERSAL_ALLOWLISTS = {
    "res.users": ("user", _SAFE_RES_USERS_TRAVERSAL_FIELDS),
    "ir.attachment": ("attachment", _SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS),
}
_AUTH_SECRET_FIELDS = frozenset((
    "password", "new_password", "password_crypt",
    "totp_secret", "totp_enabled", "totp_trusted_device_ids",
    "api_key_ids", "oauth_access_token", "oauth_uid", "oauth_provider_id",
))
_SENSITIVE_RES_USERS_FIELDS = _AUTH_SECRET_FIELDS | frozenset((
    "log_ids", "login_date", "groups_id", "groups_count",
    "accesses_count", "rules_count", "signature",
))
_SENSITIVE_FIELD_NAMES = _AUTH_SECRET_FIELDS | frozenset(("access_token", "apikey", "api_key", "secret"))
_SENSITIVE_MODEL_FIELDS = frozenset(
    {("hp.upload", "token")}
    | {
        ("ir.attachment", f)
        for f in ("raw", "datas", "db_datas", "store_fname", "index_content", "url", "access_token")
    }
)
_FORBIDDEN_TRAVERSAL_MODELS = frozenset((
    "ir.config_parameter", "ir.mail_server", "ir.cron", "ir.logging",
    "ir.rule", "ir.model.access",
    "res.users.apikeys", "res.users.apikeys.description", "res.users.apikeys.show",
    "res.users.log", "res.users.identitycheck",
    "auth_totp.device", "auth_totp.wizard",
    "change.password.wizard", "change.password.user", "change.password.own",
    "res.groups", "res.partner", "res.company",
))


def is_pdm_admin(env):
    """True for superuser mode or HackPDM administrators."""
    return env.su or env.user.has_group("hackpdm.group_pdm_admin")


def require_admin(env, what):
    """Raise AccessError unless caller is a HackPDM administrator."""
    if not is_pdm_admin(env):
        raise AccessError(f"Only an administrator can run '{what}'.")


def is_pos_int(val):
    return isinstance(val, int) and not isinstance(val, bool) and val > 0


def has_val(vals, key):
    return key in vals and vals[key] is not False and vals[key] is not None


def require_int(val, message, *, min_value=1):
    if not isinstance(val, int) or isinstance(val, bool) or val < min_value:
        raise UserError(message)
    return val


def require_dict(val, kind):
    if not isinstance(val, dict):
        raise UserError(f"{kind} payload must be a dictionary.")
    return val


def require_str(val, kind):
    if not isinstance(val, str):
        raise UserError(f"Invalid {kind} name {val!r}: expected a string.")
    return val


def _require_nonempty_str(val, message):
    if not isinstance(val, str) or not val.strip():
        raise UserError(message)
    return val


def clear_checkout_vals():
    """Return a fresh values dict clearing all checkout fields on a version record."""
    return {"checkout_user": False, "checkout_date": False, "checkout_node": False}


def check_checkout_target(uid, raw_holder):
    """Unwrap an RPC [id, name] Many2one checkout_user and ensure non-admins target only themselves."""
    holder = (raw_holder[0] if raw_holder else False) if isinstance(raw_holder, (list, tuple)) else raw_holder
    if holder and (isinstance(holder, bool) or holder != uid):
        raise AccessError("You can only check entries out to yourself.")
    return holder


def check_checkout_holder(uid, holder, entry_name):
    """Raise UserError if entry is currently checked out to another user."""
    if holder and holder.id != uid:
        raise UserError(f"'{entry_name}' is checked out to {holder.name}; only they or an administrator can change it.")


def require_record(env, model_name, rec_id, *, not_found_msg, invalid_msg=None, sudo=False):
    if not is_pos_int(rec_id):
        raise UserError(invalid_msg or not_found_msg)
    rec = (env[model_name].sudo() if sudo else env[model_name]).browse(rec_id).exists()
    if not rec:
        raise UserError(not_found_msg)
    return rec


def clean_id_list(ids, *, name="ids", allow_empty=True, allow_none=True, allow_set=False, error_msg=None):
    """Validate and normalize an int or sequence of positive integer IDs."""
    bad_type = error_msg or f"{name} must be an integer or list of integers, got {ids!r}."
    if ids is None or ids is False:
        if allow_none:
            return []
        raise UserError(bad_type)
    if is_pos_int(ids):
        return [ids]
    if isinstance(ids, (list, tuple, set) if allow_set else (list, tuple)):
        cleaned = list(ids)
        if not cleaned and not allow_empty:
            raise UserError(error_msg or f"{name} must not be empty, got {ids!r}.")
        for item in cleaned:
            if not is_pos_int(item):
                raise UserError(error_msg or f"{name} must contain positive integers, got {item!r}.")
        return cleaned
    raise UserError(bad_type)


def clean_field_names(fields_list, *, empty_as_none=False):
    """Validate an optional sequence of non-empty field name strings."""
    if fields_list is None or fields_list is False:
        return None if empty_as_none else []
    if not isinstance(fields_list, (list, tuple)) or not all(isinstance(f, str) and f.strip() for f in fields_list):
        raise UserError(f"fields must be a list of field names, got {fields_list!r}.")
    result = list(fields_list)
    return (result or None) if empty_as_none else result


def name_problem(name):
    """Return why name cannot be a safe single Windows/Linux path segment, or None."""
    if not name or not name.strip():
        return "the name is empty"
    if len(name) > MAX_NAME_LENGTH:
        return f"the name is longer than {MAX_NAME_LENGTH} characters"
    if name in (".", ".."):
        return f"'{name}' is not a valid name"
    bad = _FORBIDDEN_CHARS.search(name)
    if bad:
        char = bad.group(0)
        shown = char if char.isprintable() else f"\\x{ord(char):02x}"
        return f"the name contains '{shown}', which is not allowed in file names"
    if name != name.rstrip(" ."):
        return "the name ends with a space or a dot"
    if name.split(".", 1)[0].strip().upper() in _RESERVED_STEMS:
        return f"'{name}' is a reserved device name on Windows"
    return None


def check_name(name, kind):
    """Raise ValidationError when name is unsafe as a single path segment."""
    problem = name_problem(name)
    if problem:
        raise ValidationError(f"Invalid {kind} name {name!r}: {problem}.")


def create_case_insensitive_unique_index(cr, table, index_name, scope_column):
    """Create unique (scope, lower(name)) index unless existing rows collide by case."""
    if sql.index_exists(cr, index_name):
        return
    scope = f'COALESCE("{scope_column}", 0)'
    cr.execute(f'SELECT {scope}, lower(name), count(*) FROM "{table}" GROUP BY 1, 2 HAVING count(*) > 1 LIMIT 5')
    duplicates = cr.fetchall()
    if duplicates:
        _logger.warning(
            "%s: not creating %s, these (%s, name) pairs differ only by case: %s",
            table, index_name, scope_column, duplicates,
        )
        return
    sql.create_unique_index(cr, index_name, table, [scope, "lower(name)"])


def _res_users_private_fields():
    try:
        from odoo.addons.base.models.res_users import USER_PRIVATE_FIELDS
        return set(USER_PRIVATE_FIELDS)
    except Exception:
        return set()


def _check_segment_access(root_model, model, path, name, idx):
    """Enforce non-admin traversal allowlists and sensitive field blocks before field lookup."""
    if idx > 0:
        if model._name in _FORBIDDEN_TRAVERSAL_MODELS:
            raise AccessError(f"Access denied to field '{path}' on {root_model._name}.")
        allow = _TRAVERSAL_ALLOWLISTS.get(model._name)
        if allow and name not in allow[1]:
            raise AccessError(f"Access denied to {allow[0]} field '{path}' on {root_model._name}.")
    elif model._name == "res.users" and name not in _SAFE_RES_USERS_TRAVERSAL_FIELDS:
        if (
            name in _SENSITIVE_RES_USERS_FIELDS
            or name in _res_users_private_fields()
            or name in _SENSITIVE_FIELD_NAMES
            or name in model._fields
        ):
            raise AccessError(f"Access denied to user field '{path}'.")
    if (model._name, name) in _SENSITIVE_MODEL_FIELDS or name in _SENSITIVE_FIELD_NAMES:
        raise AccessError(f"Access denied to sensitive field '{path}' on {root_model._name}.")
    model.check_access_rights("read")


def check_field_path(root_model, path, *, unknown_as_user_error=True):
    """Validate a single or dotted field path, enforcing ACLs and traversal allowlists for non-admins."""
    _require_nonempty_str(path, f"Invalid field path: {path!r}.")
    is_admin = is_pdm_admin(root_model.env)
    model = root_model
    parts = path.split(".")
    last_idx = len(parts) - 1
    terminal = None
    for idx, name in enumerate(parts):
        if not name or not name.strip() or name != name.strip():
            raise UserError(f"Invalid field path: {path!r}.")
        if not is_admin:
            _check_segment_access(root_model, model, path, name, idx)
        field = model._fields.get(name)
        if field is None:
            if unknown_as_user_error:
                raise UserError(f"Unknown field '{name}' on {model._name} (in '{path}').")
            return None
        if not is_admin:
            model.check_field_access_rights("read", [name])
        if idx < last_idx:
            if not field.relational or not field.comodel_name:
                if unknown_as_user_error:
                    raise UserError(f"Cannot traverse non-relational field '{name}' on {model._name} (in '{path}').")
                return None
            next_model = root_model.env[field.comodel_name]
            if not is_admin and next_model._name in _FORBIDDEN_TRAVERSAL_MODELS:
                raise AccessError(f"Access denied to field '{path}' on {root_model._name}.")
            model = next_model
        terminal = field
    return terminal


def check_related_fields(env, comodel_name, fields_list):
    """Validate related_browse target model and requested fields for non-admins."""
    if is_pdm_admin(env):
        return
    if comodel_name in _FORBIDDEN_TRAVERSAL_MODELS:
        raise AccessError(f"Access denied to related model '{comodel_name}'.")
    allow = _TRAVERSAL_ALLOWLISTS.get(comodel_name)
    if fields_list is None:
        if allow:
            raise AccessError(f"Access denied to unrestricted fields on '{comodel_name}'.")
        return
    comodel = env[comodel_name]
    for field_name in fields_list:
        if allow and field_name not in allow[1]:
            raise AccessError(f"Access denied to {allow[0]} field '{field_name}' on '{comodel_name}'.")
        check_field_path(comodel, field_name, unknown_as_user_error=False)


def check_domain(model, domain, *, validate_structure=False):
    """Validate domain field access (non-admins) and optionally strict domain structure."""
    if not domain:
        return
    is_admin = is_pdm_admin(model.env)
    if is_admin and not validate_structure:
        return
    if not isinstance(domain, (list, tuple)):
        raise UserError(f"Domain must be a list or tuple, got {domain!r}.")

    def _walk(items):
        for item in items:
            if isinstance(item, str):
                if item not in ("&", "|", "!"):
                    raise UserError(f"Invalid domain operator {item!r}.")
                continue
            if not isinstance(item, (list, tuple)):
                raise UserError(f"Invalid domain token {item!r}.")
            if len(item) == 3 and not isinstance(item[0], (list, tuple)):
                left, op, _right = item
                is_const = isinstance(left, int) and not isinstance(left, bool) and (
                    tuple(item) in ((1, "=", 1), (0, "=", 1)) if validate_structure else left in (0, 1)
                )
                if is_const:
                    continue
                if not isinstance(left, str) or (
                    validate_structure and (not left.strip() or not isinstance(op, str) or not op.strip())
                ):
                    raise UserError(f"Invalid domain leaf {item!r}.")
                if not is_admin:
                    check_field_path(model, left, unknown_as_user_error=False)
            elif not validate_structure:
                _walk(item)
            else:
                raise UserError(f"Invalid domain leaf {item!r}.")

    _walk(domain)
    if validate_structure:
        try:
            expression.normalize_domain(list(domain))
        except (ValueError, IndexError, AssertionError, TypeError) as exc:
            raise UserError(f"Invalid domain: {exc}") from exc


def check_order_spec(model, order_spec):
    """Validate order / orderby string against sensitive fields for non-admins."""
    if is_pdm_admin(model.env) or order_spec is None or order_spec is False or order_spec == "":
        return
    if not isinstance(order_spec, str):
        raise UserError(f"Invalid order specification: {order_spec!r}.")
    for part in order_spec.split(","):
        tokens = part.strip().split()
        if not tokens:
            continue
        fname = tokens[0].strip()
        if fname.endswith(".id"):
            fname = fname[:-3]
        fname = fname.split(":", 1)[0]
        if fname and fname != "id":
            check_field_path(model, fname, unknown_as_user_error=False)


def check_read_group_args(model, fields_list, groupby, orderby=False):
    """Validate read_group fields, groupby, and orderby for non-admins."""
    if is_pdm_admin(model.env):
        return
    if groupby:
        if isinstance(groupby, str):
            gb_items = [groupby]
        elif isinstance(groupby, (list, tuple)):
            gb_items = list(groupby)
        else:
            raise UserError(f"Invalid groupby parameter: {groupby!r}.")
        for gb in gb_items:
            _require_nonempty_str(gb, f"Invalid groupby parameter: {gb!r}.")
            check_field_path(model, gb.split(":", 1)[0], unknown_as_user_error=False)
    if fields_list is not None and fields_list is not False:
        if not isinstance(fields_list, (list, tuple)):
            raise UserError(f"Invalid read_group fields parameter: {fields_list!r}.")
        for fspec in fields_list:
            bad_spec = f"Invalid read_group field specification: {fspec!r}."
            _require_nonempty_str(fspec, bad_spec)
            if fspec in ("sequence", "__count"):
                continue
            match = _FIELD_AGG_PREFIX_RE.match(fspec)
            if not match:
                raise UserError(bad_spec)
            name, func, fname = match.groups()
            check_field_path(model, (fname or name) if func else name, unknown_as_user_error=False)
            if match.end() != len(fspec) or fspec != fspec.strip():
                raise UserError(bad_spec)
    check_order_spec(model, orderby)


class hp_domain_guard(models.AbstractModel):
    """Zero-field mixin enforcing domain/groupby/order checks on every hp.* model."""
    _name = "hp.domain.guard"
    _description = "HackPDM domain and field-traversal guard"

    @api.model
    def _search(self, domain, offset=0, limit=None, order=None, count=False, access_rights_uid=None):
        check_domain(self, domain)
        check_order_spec(self, order)
        return super()._search(
            domain, offset=offset, limit=limit, order=order,
            count=count, access_rights_uid=access_rights_uid,
        )

    @api.model
    def _read_group_raw(self, domain, fields, groupby, offset=0, limit=None, orderby=False, lazy=True):
        check_domain(self, domain)
        check_read_group_args(self, fields, groupby, orderby=orderby)
        return super()._read_group_raw(
            domain, fields, groupby, offset=offset, limit=limit, orderby=orderby, lazy=lazy,
        )

    @api.model
    def _name_search(self, name="", args=None, operator="ilike", limit=100, name_get_uid=None):
        check_domain(self, args)
        return super()._name_search(
            name=name, args=args, operator=operator, limit=limit, name_get_uid=name_get_uid,
        )


class hp_admin_only(models.AbstractModel):
    """Mixin restricting create, write, and unlink to HackPDM administrators."""
    _name = "hp.admin.only"
    _description = "HackPDM admin-only CRUD guard"

    @api.model_create_multi
    def create(self, vals_list):
        require_admin(self.env, f"create {self._name}")
        return super().create(vals_list)

    def write(self, vals):
        require_admin(self.env, f"write {self._name}")
        return super().write(vals)

    def unlink(self):
        require_admin(self.env, f"unlink {self._name}")
        return super().unlink()
