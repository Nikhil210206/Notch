#!/bin/bash
# Builds Notch.app (Apple silicon and Intel) and Notch-macOS.zip.
# Needs the Xcode command line tools:  xcode-select --install
#
#   ./macos/build.sh            -> macos/dist/Notch.app, macos/dist/Notch-macOS.zip

set -euo pipefail
cd "$(dirname "$0")"

OUT="${1:-dist}"
APP="$OUT/Notch.app"
TARGET="13.0"

# The version: from the release tag on GitHub (NOTCH_VERSION), otherwise the VERSION file.
VERSION="${NOTCH_VERSION:-$(tr -d '[:space:]' < ../VERSION)}"
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Version '$VERSION' should look like 1.2.3." >&2
  exit 1
fi

rm -rf "$APP" "$OUT/Notch.iconset"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

for arch in arm64 x86_64; do
  swiftc -O -swift-version 5 -target "$arch-apple-macos$TARGET" -o "$OUT/Notch-$arch" Notch.swift
done
lipo -create -output "$APP/Contents/MacOS/Notch" "$OUT/Notch-arm64" "$OUT/Notch-x86_64"
rm -f "$OUT/Notch-arm64" "$OUT/Notch-x86_64"
cp Info.plist "$APP/Contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $VERSION" -c "Set :CFBundleVersion $VERSION" \
  "$APP/Contents/Info.plist"

# The app draws its own icon.
"$APP/Contents/MacOS/Notch" --export-iconset "$OUT/Notch.iconset"
iconutil -c icns "$OUT/Notch.iconset" -o "$APP/Contents/Resources/Notch.icns"
rm -rf "$OUT/Notch.iconset"

# Ad-hoc signature, so it runs on Apple silicon. (Not notarized: see README.)
codesign --force --deep --sign - "$APP"

rm -f "$OUT/Notch-macOS.zip"
ditto -c -k --keepParent "$APP" "$OUT/Notch-macOS.zip"
echo "Built $APP and $OUT/Notch-macOS.zip (version $VERSION)"
