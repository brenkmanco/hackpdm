"""Server-side safeguards shared by the hackpdm models.

Clients turn vault records into local file paths, so the names stored here must be safe to use
as a single Windows/Linux path segment, and a client bug or a hand-made RPC call must not be able
to take over another user's checkout or run maintenance jobs."""
import logging
import re

from odoo import api, models
from odoo.exceptions import AccessError, UserError, ValidationError
from odoo.tools import sql

_logger = logging.getLogger(__name__)

# characters Windows refuses in a file name, plus the path separators of every OS
_FORBIDDEN_CHARS = re.compile(r'[<>:"/\\|?*\x00-\x1f\x7f]')
# device names Windows reserves, with or without an extension ("CON", "nul.txt")
_RESERVED_STEMS = frozenset(
    ["CON", "PRN", "AUX", "NUL"]
    + [f"COM{i}" for i in range(1, 10)]
    + [f"LPT{i}" for i in range(1, 10)]
)
MAX_NAME_LENGTH = 255


def is_pdm_admin(env):
    """Superuser mode or a HackPDM administrator (Settings administrators are ones): may bypass the user-level guards."""
    return env.su or env.user.has_group("hackpdm.group_pdm_admin")


def require_admin(env, what):
    """Maintenance/migration jobs touch every record and commit mid-transaction: administrators only."""
    if not is_pdm_admin(env):
        raise AccessError(f"Only an administrator can run '{what}'.")


def name_problem(name):
    """Why name cannot be a file or folder name, or None when it can."""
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
    """Raises ValidationError when name is unsafe as a single path segment."""
    problem = name_problem(name)
    if problem:
        raise ValidationError(f"Invalid {kind} name {name!r}: {problem}.")


def create_case_insensitive_unique_index(cr, table, index_name, scope_column):
    """Unique (scope, lower(name)) index, so two clients cannot both create "Part.SLDPRT" and
    "part.sldprt" in one folder (they are the same file on Windows). Skipped, with a warning, while
    existing rows already break it: those have to be renamed by hand first."""
    if sql.index_exists(cr, index_name):
        return
    scope = f'COALESCE("{scope_column}", 0)'
    cr.execute(
        f'SELECT {scope}, lower(name), count(*) FROM "{table}" '
        f"GROUP BY 1, 2 HAVING count(*) > 1 LIMIT 5"
    )
    duplicates = cr.fetchall()
    if duplicates:
        _logger.warning(
            "%s: not creating %s, these (%s, name) pairs differ only by case: %s",
            table, index_name, scope_column, duplicates,
        )
        return
    sql.create_unique_index(cr, index_name, table, [scope, "lower(name)"])


_FIELD_AGG_PREFIX_RE = re.compile(r"^\s*([\w.]+)(?::(\w+)(?:\(([\w.]+)\))?)?")

# Safe fields when a non-admin traverses INTO res.users or ir.attachment from another model.
_SAFE_RES_USERS_TRAVERSAL_FIELDS = frozenset(("id", "name", "display_name", "active"))
_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS = frozenset((
    "id", "name", "display_name", "checksum", "file_size", "mimetype",
    "res_model", "res_field", "res_id", "type",
))

# Direct searches/groupbys on res.users for non-admins cannot reference credential/auth/acl/log fields.
_SENSITIVE_RES_USERS_FIELDS = frozenset((
    "password", "new_password", "password_crypt",
    "totp_secret", "totp_enabled", "totp_trusted_device_ids",
    "api_key_ids",
    "oauth_access_token", "oauth_uid", "oauth_provider_id",
    "log_ids", "login_date",
    "groups_id", "groups_count", "accesses_count", "rules_count",
    "signature",
))

# Sensitive field names blocked on ANY model for non-admins.
_SENSITIVE_FIELD_NAMES = frozenset((
    "password", "new_password", "password_crypt",
    "totp_secret", "totp_enabled", "totp_trusted_device_ids",
    "api_key_ids", "oauth_access_token", "oauth_uid", "oauth_provider_id",
    "access_token", "apikey", "api_key", "secret",
))

# Model-specific sensitive fields.
_SENSITIVE_MODEL_FIELDS = frozenset((
    ("hp.upload", "token"),
    ("ir.attachment", "raw"),
    ("ir.attachment", "datas"),
    ("ir.attachment", "db_datas"),
    ("ir.attachment", "store_fname"),
    ("ir.attachment", "index_content"),
    ("ir.attachment", "url"),
    ("ir.attachment", "access_token"),
))

# Models a non-admin may NEVER traverse into via dotted paths (or out of res.users).
_FORBIDDEN_TRAVERSAL_MODELS = frozenset((
    "ir.config_parameter",
    "ir.mail_server",
    "ir.cron",
    "ir.logging",
    "ir.rule",
    "ir.model.access",
    "res.users.apikeys",
    "res.users.apikeys.description",
    "res.users.apikeys.show",
    "res.users.log",
    "res.users.identitycheck",
    "auth_totp.device",
    "auth_totp.wizard",
    "change.password.wizard",
    "change.password.user",
    "change.password.own",
    "res.groups",
    "res.partner",
    "res.company",
))


def _res_users_private_fields():
    try:
        from odoo.addons.base.models.res_users import USER_PRIVATE_FIELDS
        return set(USER_PRIVATE_FIELDS)
    except Exception:
        return set()


def check_field_path(root_model, path, *, unknown_as_user_error=True):
    """Validate a single or dotted field path for non-admin read/search/group access.

    Enforces model read ACL, field-level `groups` (including NO_ACCESS), res.users /
    ir.attachment traversal allowlists, and forbidden system/credential models.
    Returns the terminal Field (or None if unknown and unknown_as_user_error=False).
    """
    if not isinstance(path, str) or not path.strip():
        raise UserError(f"Invalid field path: {path!r}.")
    if is_pdm_admin(root_model.env):
        model = root_model
        parts = path.split(".")
        last_idx = len(parts) - 1
        terminal = None
        for idx, name in enumerate(parts):
            if not name or not name.strip() or name != name.strip():
                raise UserError(f"Invalid field path: {path!r}.")
            field = model._fields.get(name)
            if field is None:
                if unknown_as_user_error:
                    raise UserError(f"Unknown field '{name}' on {model._name} (in '{path}').")
                return None
            if idx < last_idx:
                if not field.relational or not field.comodel_name:
                    if unknown_as_user_error:
                        raise UserError(
                            f"Cannot traverse non-relational field '{name}' on {model._name} (in '{path}')."
                        )
                    return None
                model = root_model.env[field.comodel_name]
            terminal = field
        return terminal

    model = root_model
    parts = path.split(".")
    last_idx = len(parts) - 1
    terminal = None
    for idx, name in enumerate(parts):
        if not name or not name.strip() or name != name.strip():
            raise UserError(f"Invalid field path: {path!r}.")

        # Check sensitive/allowlisted fields BEFORE _fields.get() so non-installed auth
        # fields (e.g. totp_secret, oauth_access_token) also fail closed with AccessError.
        if idx > 0 and model._name in _FORBIDDEN_TRAVERSAL_MODELS:
            raise AccessError(f"Access denied to field '{path}' on {root_model._name}.")
        if idx > 0 and model._name == "res.users" and name not in _SAFE_RES_USERS_TRAVERSAL_FIELDS:
            raise AccessError(f"Access denied to user field '{path}' on {root_model._name}.")
        if idx > 0 and model._name == "ir.attachment" and name not in _SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS:
            raise AccessError(f"Access denied to attachment field '{path}' on {root_model._name}.")
        if model._name == "res.users" and idx == 0 and name not in _SAFE_RES_USERS_TRAVERSAL_FIELDS:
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
        field = model._fields.get(name)
        if field is None:
            if unknown_as_user_error:
                raise UserError(f"Unknown field '{name}' on {model._name} (in '{path}').")
            return None

        # Enforces field.groups (including fields.NO_ACCESS == '.')
        model.check_field_access_rights("read", [name])

        if idx < last_idx:
            if not field.relational or not field.comodel_name:
                if unknown_as_user_error:
                    raise UserError(
                        f"Cannot traverse non-relational field '{name}' on {model._name} (in '{path}')."
                    )
                return None
            next_model = root_model.env[field.comodel_name]
            if next_model._name in _FORBIDDEN_TRAVERSAL_MODELS:
                raise AccessError(f"Access denied to field '{path}' on {root_model._name}.")
            model = next_model
        terminal = field
    return terminal


def check_domain(model, domain):
    """Validate every term in an Odoo search domain (including boolean operators and nested lists)."""
    if is_pdm_admin(model.env) or not domain:
        return
    if not isinstance(domain, (list, tuple)):
        raise UserError(f"Domain must be a list or tuple, got {domain!r}.")

    def _walk(items):
        for item in items:
            if isinstance(item, str) and item in ("&", "|", "!"):
                continue
            if isinstance(item, (list, tuple)):
                if len(item) == 3 and not isinstance(item[0], (list, tuple)):
                    left = item[0]
                    if isinstance(left, int) and not isinstance(left, bool) and left in (0, 1):
                        continue
                    if not isinstance(left, str):
                        raise UserError(f"Invalid domain term field {left!r} in {item!r}.")
                    check_field_path(model, left, unknown_as_user_error=False)
                else:
                    _walk(item)
            else:
                raise UserError(f"Invalid domain token: {item!r}.")

    _walk(domain)


def check_order_spec(model, order_spec):
    """Validate order / orderby string against sensitive fields for non-admins."""
    if is_pdm_admin(model.env) or order_spec is None or order_spec is False or order_spec == "":
        return
    if not isinstance(order_spec, str):
        raise UserError(f"Invalid order specification: {order_spec!r}.")
    if not order_spec.strip():
        return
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
            if not isinstance(gb, str) or not gb.strip():
                raise UserError(f"Invalid groupby parameter: {gb!r}.")
            fname = gb.split(":", 1)[0]
            check_field_path(model, fname, unknown_as_user_error=False)
    if fields_list is not None and fields_list is not False:
        if not isinstance(fields_list, (list, tuple)):
            raise UserError(f"Invalid read_group fields parameter: {fields_list!r}.")
        for fspec in fields_list:
            if not isinstance(fspec, str) or not fspec.strip():
                raise UserError(f"Invalid read_group field specification: {fspec!r}.")
            if fspec in ("sequence", "__count"):
                continue
            match = _FIELD_AGG_PREFIX_RE.match(fspec)
            if not match:
                raise UserError(f"Invalid read_group field specification: {fspec!r}.")
            name, func, fname = match.groups()
            target = (fname or name) if func else name
            check_field_path(model, target, unknown_as_user_error=False)
            if match.end() != len(fspec) or fspec != fspec.strip():
                raise UserError(f"Invalid read_group field specification: {fspec!r}.")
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
