#!/bin/bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
VERSION="${VERSION:-1.2}"
# Ad-hoc ("-") by default. macOS keys Location Services / Automation consent to the code
# signature, so an ad-hoc build re-prompts on every update. Pass a stable identity
# (Developer ID, or a self-signed "Redlight" certificate) to avoid that:
#   SIGN_IDENTITY="Developer ID Application: …" ./build.sh
SIGN_IDENTITY="${SIGN_IDENTITY:--}"
APP="$ROOT/Redlight.app"
CONTENTS="$APP/Contents"
DMG="$ROOT/Redlight-${VERSION}.dmg"
YEAR="$(date +%Y)"

# Universal binary so the DMG runs on Intel and Apple silicon Macs alike.
ARCH_FLAGS=(--arch arm64 --arch x86_64)
BIN_DIR="$(swift build -c release "${ARCH_FLAGS[@]}" --package-path "$ROOT" --show-bin-path)"
swift build -c release "${ARCH_FLAGS[@]}" --package-path "$ROOT"

# App icon: regenerated from Tools/make-icon.swift each build (fast, no deps).
# Fail soft — if the generator or iconutil breaks, keep a previously generated
# Resources/Redlight.icns, or warn and build without an icon.
ICONSET="$ROOT/.build/Redlight.iconset"
ICNS="$ROOT/Resources/Redlight.icns"
mkdir -p "$ROOT/Resources"
if ! { swift "$ROOT/Tools/make-icon.swift" "$ICONSET" && iconutil -c icns "$ICONSET" -o "$ICNS"; }; then
    echo "warning: icon generation failed; using existing Redlight.icns if present" >&2
fi

rm -rf "$APP"
mkdir -p "$CONTENTS/MacOS" "$CONTENTS/Resources"

cp "$BIN_DIR/Redlight" "$CONTENTS/MacOS/Redlight"

# Sparkle (auto-update). SwiftPM links the framework but doesn't embed it, so copy it in
# and point the binary's rpath at Contents/Frameworks.
SPARKLE_FW="$ROOT/.build/artifacts/sparkle/Sparkle/Sparkle.xcframework/macos-arm64_x86_64/Sparkle.framework"
mkdir -p "$CONTENTS/Frameworks"
ditto "$SPARKLE_FW" "$CONTENTS/Frameworks/Sparkle.framework"
if ! otool -l "$CONTENTS/MacOS/Redlight" | grep -q "@executable_path/../Frameworks"; then
    install_name_tool -add_rpath "@executable_path/../Frameworks" "$CONTENTS/MacOS/Redlight"
fi

if [[ -f "$ICNS" ]]; then
    cp "$ICNS" "$CONTENTS/Resources/Redlight.icns"
else
    echo "warning: no Redlight.icns available; app will show the generic icon" >&2
fi

cat > "$CONTENTS/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleExecutable</key>
    <string>Redlight</string>
    <key>CFBundleIdentifier</key>
    <string>com.redlight.app</string>
    <key>CFBundleName</key>
    <string>Redlight</string>
    <key>CFBundleDisplayName</key>
    <string>Redlight</string>
    <key>LSApplicationCategoryType</key>
    <string>public.app-category.utilities</string>
    <key>NSHumanReadableCopyright</key>
    <string>© ${YEAR} Andrew Fitzgerald. All rights reserved.</string>
    <key>CFBundleVersion</key>
    <string>${VERSION}</string>
    <key>CFBundleShortVersionString</key>
    <string>${VERSION}</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>LSUIElement</key>
    <true/>
    <key>CFBundleIconFile</key>
    <string>Redlight</string>
    <key>NSAppleEventsUsageDescription</key>
    <string>Redlight uses System Events to toggle the system light/dark appearance.</string>
    <key>NSLocationWhenInUseUsageDescription</key>
    <string>Redlight uses your location to follow local sunrise and sunset times.</string>
    <key>NSLocationUsageDescription</key>
    <string>Redlight uses your location to follow local sunrise and sunset times.</string>
    <key>SUFeedURL</key>
    <string>https://github.com/andrewfitz/redlight/releases/latest/download/appcast.xml</string>
    <key>SUPublicEDKey</key>
    <string>SEcy337jNOT0XmvFnGPciypmt8hO3YKfa/uXUHQXiI4=</string>
    <key>SUEnableAutomaticChecks</key>
    <true/>
</dict>
</plist>
PLIST

codesign --force --deep --sign "$SIGN_IDENTITY" "$APP"

STAGE="$(mktemp -d "${TMPDIR:-/tmp}/redlight-dmg.XXXXXX")"
cleanup() { rm -rf "$STAGE"; }
trap cleanup EXIT
cp -R "$APP" "$STAGE/Redlight.app"
ln -s /Applications "$STAGE/Applications"
rm -f "$DMG"
hdiutil create -volname "Redlight" -srcfolder "$STAGE" -ov -format UDZO \
    -imagekey zlib-level=9 "$DMG" >/dev/null

echo "Built: $APP"
echo "Disk image: $DMG"
