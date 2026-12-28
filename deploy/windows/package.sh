#!/usr/bin/env bash
# AgOpenWeb
# Copyright (C) 2024-2026 AgOpenWeb Contributors
# SPDX-License-Identifier: Apache-2.0

# AgOpenWeb — build a deployable Windows bundle (all-in-one WebView launcher).
#
# Cross-publishes the self-contained Desktop exe on a build machine (dev Mac / Linux / CI)
# and zips it. On Windows the user just extracts and double-clicks AgOpenWeb.Desktop.exe:
# no args → a maximized window that starts the in-process guidance host and fills itself
# with the web UI in an embedded WebView2 (one double-click = host + UI on this box). The
# host still binds 0.0.0.0, so cab tablets/phones can connect over the LAN too. No installer,
# no service, no .NET install needed — it's app-like, the way the Windows AgOpen audience
# expects. (Linux/macOS use deploy/linux instead.)
#
# Requires the WebView2 Evergreen Runtime on the target PC for the embedded UI to render.
# It's pre-installed on Windows 11 and current Windows 10; the publish bundles the native
# WebView2Loader.dll (via Photino.Native) but not the runtime itself.
#
# Usage:
#   ./package.sh                  # win-x64 bundle (default)
#   ./package.sh --arch arm64     # win-arm64 bundle (Windows on ARM)
#   ./package.sh --out /tmp       # choose output dir
#
# Requires: bash + the .NET 10 SDK + git. Runs anywhere dotnet can cross-publish.
#
# The bundle also carries AgOpenGPS's GPS_Out (NMEA out to a third-party device; Network IO ›
# "Start GPS_Out with AgOpenWeb" finds it with the path left empty), in a GPS_Out\ folder of its
# own: it is a .NET Framework 4.8 program whose libraries must not sit beside the app's. It is
# built from AgOpenGPS's source at the commit pinned below (Apache 2.0, its licence copied beside
# it). To take a newer GPS_Out, change GPS_OUT_COMMIT. --no-gps-out leaves it out.

set -euo pipefail

ARCH="x64"
OUT_DIR="$(pwd)"
GPS_OUT=1
GPS_OUT_REPO="https://github.com/AgOpenGPS-Official/AgOpenGPS"
GPS_OUT_COMMIT="23274b416809eebb9952ad279f77d0e0728cdd81"   # AgOpenGPS develop, 12 Dec 2026
while [[ $# -gt 0 ]]; do
  case "$1" in
    --arch) ARCH="$2"; shift 2 ;;
    --out) OUT_DIR="$2"; shift 2 ;;
    --no-gps-out) GPS_OUT=0; shift ;;
    -h|--help) sed -n '2,31p' "$0"; exit 0 ;;
    *) echo "unknown arg: $1" >&2; exit 2 ;;
  esac
done

case "$ARCH" in
  x64|amd64)     RID="win-x64" ;;
  arm64|aarch64) RID="win-arm64" ;;
  *) echo "error: unsupported --arch '$ARCH' (use x64 or arm64)" >&2; exit 2 ;;
esac

command -v dotnet >/dev/null || { echo "error: dotnet SDK not found" >&2; exit 1; }
command -v zip >/dev/null || { echo "error: zip not found" >&2; exit 1; }

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
CSPROJ="$REPO_ROOT/Platforms/AgOpenWeb.Desktop/AgOpenWeb.Desktop.csproj"

NAME="agopenweb-$RID"
STAGE="$(mktemp -d)/$NAME"
mkdir -p "$STAGE"

echo "==> Publishing self-contained $RID (no trim — the app uses reflection)…"
# DesktopOnly=true collapses the shared projects' net10.0;net10.0-ios multi-target to
# net10.0 so a cross-publish doesn't try to pull the iOS/Mono runtime packs (NU1102).
dotnet publish "$CSPROJ" \
  -c Release -r "$RID" --self-contained true \
  -p:DesktopOnly=true \
  -p:PublishTrimmed=false -p:PublishSingleFile=false \
  -o "$STAGE"

cp "$SCRIPT_DIR/README.md" "$STAGE/" 2>/dev/null || true
# Windows Service installer (the headless-daemon option, alongside the double-click launcher)
# + a double-click .cmd wrapper that self-elevates and bypasses the PS execution policy.
cp "$SCRIPT_DIR/install-service.ps1" "$SCRIPT_DIR/install-service.cmd" "$STAGE/" 2>/dev/null || true
# cmd.exe mis-parses LF-only batch files ("missing terminator"); force CRLF in the bundle
# regardless of how the working copy was checked out.
[ -f "$STAGE/install-service.cmd" ] && perl -i -pe 's/\r?\n/\r\n/g' "$STAGE/install-service.cmd"

# GPS_Out from AgOpenGPS's own source, at the pinned commit. Only its folder and the build
# settings above it are taken (global.json is left out: it pins the SDK AgOpenGPS builds with).
# A failure stops the bundle: a download without the GPS_Out it says it has is worse.
if [ "$GPS_OUT" = 1 ]; then
  command -v git >/dev/null || { echo "error: git not found (needed for GPS_Out)" >&2; exit 1; }
  echo "==> Building GPS_Out from AgOpenGPS ${GPS_OUT_COMMIT:0:10}…"
  GO_WORK="$(mktemp -d)"
  git -C "$GO_WORK" init -q src
  git -C "$GO_WORK/src" remote add origin "$GPS_OUT_REPO"
  git -C "$GO_WORK/src" fetch -q --depth 1 --filter=blob:none origin "$GPS_OUT_COMMIT"
  git -C "$GO_WORK/src" sparse-checkout set --no-cone /SourceCode/GPS_Out/ /SourceCode/Directory.Build.props /LICENSE
  git -C "$GO_WORK/src" checkout -q FETCH_HEAD
  mkdir -p "$GO_WORK/build"
  cp -r "$GO_WORK/src/SourceCode/GPS_Out" "$GO_WORK/src/SourceCode/Directory.Build.props" "$GO_WORK/build/"
  # net48 Windows Forms: EnableWindowsTargeting lets the SDK build it off Windows; the newer
  # SDK's analyzers are not AgOpenGPS's, so their warnings are not made errors here.
  dotnet build "$GO_WORK/build/GPS_Out/Source/GPS_Out.csproj" -c Release \
    -p:EnableWindowsTargeting=true -p:TreatWarningsAsErrors=false \
    -o "$GO_WORK/out"
  [ -f "$GO_WORK/out/GPS_Out.exe" ] || { echo "error: GPS_Out.exe was not built" >&2; exit 1; }
  mkdir -p "$STAGE/GPS_Out"
  # The program, its config and its libraries; no symbols or build files.
  find "$GO_WORK/out" -maxdepth 1 -type f \( -name '*.exe' -o -name '*.dll' -o -name '*.config' \) \
    -exec cp {} "$STAGE/GPS_Out/" \;
  cp "$GO_WORK/src/LICENSE" "$STAGE/GPS_Out/LICENSE.txt"
  printf '%s\r\n' \
    "GPS_Out comes from AgOpenGPS (Apache License 2.0, see LICENSE.txt)." \
    "Built from $GPS_OUT_REPO" \
    "at commit $GPS_OUT_COMMIT, folder SourceCode/GPS_Out." \
    "AgOpenWeb starts it from Network IO > Start GPS_Out with AgOpenWeb." \
    > "$STAGE/GPS_Out/README.txt"
  rm -rf "$GO_WORK"
fi

# Strip debug symbols — not needed at runtime. SkiaSharp ships an ~84 MB native
# libSkiaSharp.pdb that otherwise dominates the zip.
find "$STAGE" -name '*.pdb' -delete

mkdir -p "$OUT_DIR"
ZIP="$OUT_DIR/$NAME.zip"
echo "==> Writing ${ZIP} ..."
rm -f "$ZIP"
( cd "$(dirname "$STAGE")" && zip -r -q "$ZIP" "$NAME" )
rm -rf "$(dirname "$STAGE")"

echo "==> Done: $ZIP ($(du -h "$ZIP" | cut -f1))"
echo
echo "On Windows: extract the zip and run AgOpenWeb.Desktop.exe — the launcher opens."
