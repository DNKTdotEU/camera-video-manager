#!/bin/bash
# Builds "Camera Video Manager.app" into dist/macos. Run it on a Mac with the .NET 10 SDK.
# The app uses FFmpeg from Homebrew: brew install ffmpeg
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
case "$(uname -m)" in arm64) rid=osx-arm64 ;; *) rid=osx-x64 ;; esac
app="$root/dist/macos/Camera Video Manager.app"
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
dotnet publish "$root/src/App" -c Release -r "$rid" --self-contained -o "$app/Contents/MacOS" --nologo -v q
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Camera Video Manager</string>
  <key>CFBundleIdentifier</key><string>eu.dnkt.camera-video-manager</string>
  <key>CFBundleExecutable</key><string>CameraVideoManager</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>0.1</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSRemovableVolumesUsageDescription</key><string>Aplikace čte záznamy z vloženého DVD.</string>
</dict>
</plist>
PLIST
codesign --force --deep --sign - "$app"
command -v ffmpeg >/dev/null || echo "FFmpeg is missing. Run: brew install ffmpeg"
echo "Ready: $app"
