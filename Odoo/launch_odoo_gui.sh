#!/bin/bash
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export DISPLAY=:0
pkill -f "python.*odoo-bin" || true
gnome-terminal -- bash -c "
    cd \"$SCRIPT_DIR\" &&
    source odoo-venv/bin/activate &&
    echo 'Launching Odoo server...' &&
    /opt/odoo/odoo-bin -c config/odoo.conf -d odoopdm -u hackpdm --workers=0 --max-cron-threads=0 --stop-after-init &&
    /opt/odoo/odoo-bin -c config/odoo.conf -d odoopdm;
    exec bash"
