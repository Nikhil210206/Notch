#!/bin/bash
# Installs Notch for macOS into /Applications and opens it.
#
#   curl -fsSL https://notch-phi-eight.vercel.app/install.sh | bash
#
# Downloading with curl, rather than a browser, means macOS doesn't block the
# app on first launch. Notch isn't notarized by Apple yet.
set -euo pipefail

URL="https://github.com/Nikhil210206/Notch/releases/latest/download/Notch-macOS.zip"
DEST="/Applications"

if [ "$(uname)" != "Darwin" ]; then
  echo "This installer is for macOS. For Windows, download Notch-Windows.zip from"
  echo "https://github.com/Nikhil210206/Notch/releases/latest"
  exit 1
fi

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

echo "Downloading Notch..."
curl -fsSL "$URL" -o "$TMP/Notch.zip"
ditto -x -k "$TMP/Notch.zip" "$TMP"

# Close a copy that is already running, so it can be replaced.
pkill -x Notch 2>/dev/null || true

if [ -w "$DEST" ]; then
  rm -rf "$DEST/Notch.app"
  ditto "$TMP/Notch.app" "$DEST/Notch.app"
else
  echo "Copying Notch to $DEST needs your Mac password."
  sudo rm -rf "$DEST/Notch.app"
  sudo ditto "$TMP/Notch.app" "$DEST/Notch.app"
fi
xattr -dr com.apple.quarantine "$DEST/Notch.app" 2>/dev/null || true

echo "Notch is installed in $DEST. Opening it..."
open "$DEST/Notch.app"
echo "When macOS asks, allow Input Monitoring so Notch can see agent keystrokes."
