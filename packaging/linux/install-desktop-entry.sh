#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="${1:-$SCRIPT_DIR}"
if [[ ! -d "$APP_DIR" ]]; then
  echo "Error: application directory does not exist: $APP_DIR" >&2
  exit 1
fi
APP_DIR="$(cd "$APP_DIR" && pwd)"
DESKTOP_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
ICON_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"

mkdir -p "$DESKTOP_DIR" "$ICON_DIR"
if [[ -f "$APP_DIR/Assets/Square150x150Logo.scale-200.png" ]]; then
  cp "$APP_DIR/Assets/Square150x150Logo.scale-200.png" "$ICON_DIR/hackpdm.png"
fi

APP_EXEC="$APP_DIR/HackPDM" awk '
  BEGIN { app_exec = ENVIRON["APP_EXEC"] }
  $0 == "Exec=HackPDM" { print "Exec=\"" app_exec "\""; next }
  { print }
' "$SCRIPT_DIR/hackpdm.desktop" > "$DESKTOP_DIR/hackpdm.desktop"
chmod +x "$DESKTOP_DIR/hackpdm.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$DESKTOP_DIR" || true
echo "Installed HackPDM desktop entry at $DESKTOP_DIR/hackpdm.desktop"
