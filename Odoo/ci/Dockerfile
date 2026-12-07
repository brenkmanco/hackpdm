# Odoo 16.0 image with the extra Python packages the hackpdm addon imports.
# Used by .github/workflows/odoo-integration.yml
FROM odoo:16.0

USER root
RUN pip3 install --no-cache-dir python-magic
USER odoo
