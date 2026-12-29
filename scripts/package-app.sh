#!/usr/bin/env bash
set -euo pipefail
RID="${1:-osx-arm64}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
APP="${2:-$ROOT/dist/$RID/Saturn.app}"
ZIP="${3:-$ROOT/dist/$RID/Saturn-macos-$RID.zip}"
mkdir -p "$(dirname "$APP")" "$(dirname "$ZIP")"
APP="$(cd "$(dirname "$APP")" && pwd)/$(basename "$APP")"
ZIP="$(cd "$(dirname "$ZIP")" && pwd)/$(basename "$ZIP")"
rm -rf "$APP"
dotnet publish "$ROOT/src/Saturn.Mac.App/Saturn.Mac.App.csproj" -c Release -r "$RID" --self-contained -o "$APP/Contents/MacOS"
mkdir -p "$APP/Contents/Resources" "$APP/Contents/MacOS/engine"
cp -f "$ROOT/macos/Info.plist" "$APP/Contents/Info.plist"
cp -f "$ROOT/macos/AppIcon.icns" "$APP/Contents/Resources/AppIcon.icns" 2>/dev/null || true
cp -f "$ROOT/third_party/saturn/saturn-client" "$APP/Contents/MacOS/engine/saturn-client"
chmod +x "$APP/Contents/MacOS/engine/saturn-client"
if [[ -f "$ROOT/third_party/saturn/LICENSE" ]]; then
  cp -f "$ROOT/third_party/saturn/LICENSE" "$APP/Contents/MacOS/engine/LICENSE"
fi
codesign --force --deep --sign - --entitlements "$ROOT/macos/Saturn.entitlements" "$APP"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$ZIP"
echo "Packaged $APP -> $ZIP"
