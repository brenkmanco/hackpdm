#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="${1:-$SCRIPT_DIR}"
if [[ ! -d "$APP_DIR" ]]; then
  echo "Error: application directory does not exist: $APP_DIR" >&2
  exit 1
fi
APP_DIR="$(cd "$APP_DIR" && pwd)"
if [[ "$APP_DIR" =~ [[:cntrl:]] ]]; then
  echo "Error: application directory path must not contain control characters." >&2
  exit 1
fi
if [[ ! -x "$APP_DIR/HackPDM" ]]; then
  echo "Error: executable HackPDM binary not found at: $APP_DIR/HackPDM" >&2
  exit 1
fi
TEMPLATE_FILE="$SCRIPT_DIR/hackpdm.desktop"
if [[ ! -f "$TEMPLATE_FILE" ]]; then
  echo "Error: desktop entry template not found at: $TEMPLATE_FILE" >&2
  exit 1
fi

DESKTOP_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
ICON_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"

mkdir -p "$DESKTOP_DIR" "$ICON_DIR"
if [[ -f "$APP_DIR/Assets/Square150x150Logo.scale-200.png" ]]; then
  cp "$APP_DIR/Assets/Square150x150Logo.scale-200.png" "$ICON_DIR/hackpdm.png"
fi

TMP_DESKTOP="$(mktemp "$DESKTOP_DIR/.hackpdm.desktop.XXXXXX")"
trap 'rm -f "${TMP_DESKTOP:-}"' EXIT

APP_EXEC="$APP_DIR/HackPDM" awk '
  BEGIN {
    raw = ENVIRON["APP_EXEC"]
    escaped = ""
    n = length(raw)
    for (i = 1; i <= n; i++) {
      c = substr(raw, i, 1)
      if (c == "\\") escaped = escaped "\\\\\\\\"
      else if (c == "\"") escaped = escaped "\\\\\""
      else if (c == "$") escaped = escaped "\\\\$"
      else if (c == "`") escaped = escaped "\\\\`"
      else if (c == "%") escaped = escaped "%%"
      else escaped = escaped c
    }
  }
  $0 == "Exec=HackPDM" { print "Exec=\"" escaped "\""; next }
  { print }
' "$TEMPLATE_FILE" > "$TMP_DESKTOP"
chmod +x "$TMP_DESKTOP"
mv -f "$TMP_DESKTOP" "$DESKTOP_DIR/hackpdm.desktop"
TMP_DESKTOP=""

command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$DESKTOP_DIR" || true
echo "Installed HackPDM desktop entry at $DESKTOP_DIR/hackpdm.desktop"
