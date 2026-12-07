#!/bin/bash

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Ensure DISPLAY is set to the active graphical session
export DISPLAY=:0

# Kill any running Odoo server processes
pkill -f "python.*odoo-bin" || true

# Optional: set XAUTHORITY if needed (depends on your setup)
# export XAUTHORITY=/home/moony/.Xauthority

# Launch a visible terminal window on the remote desktop
gnome-terminal -- bash -c "
    cd \"$SCRIPT_DIR\" &&
    source odoo-venv/bin/activate &&
    echo 'Launching Odoo server...' &&
    /opt/odoo/odoo-bin -c config/odoo.conf -d odoopdm -u hackpdm --workers=0 --max-cron-threads=0 --stop-after-init &&
    /opt/odoo/odoo-bin -c config/odoo.conf -d odoopdm;
    exec bash"
