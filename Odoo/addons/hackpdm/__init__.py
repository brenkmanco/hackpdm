from odoo import SUPERUSER_ID, api

from . import models


def post_init_hook(cr, registry):
    """Ensure the vault root directory exists on fresh installation."""
    env = api.Environment(cr, SUPERUSER_ID, {})
    Directory = env["hp.directory"]
    if not Directory.browse(1).exists() and not Directory.search(
        [("parent_id", "=", False), ("name", "=ilike", "root")], limit=1
    ):
        Directory.create({"name": "root"})
