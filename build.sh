#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONFIG="${1:-Release}"
PROJECT="$ROOT/src/Emby.JavDBPlaylists/Emby.JavDBPlaylists.csproj"
OUT_DIR="$ROOT/dist/JavDBPlaylists"
ZIP="$ROOT/dist/JavDBPlaylists.zip"

if [ -x "$ROOT/.tools/dotnet/dotnet" ]; then
  DOTNET="$ROOT/.tools/dotnet/dotnet"
elif [ -x "$ROOT/.tools/dotnet/dotnet.exe" ]; then
  DOTNET="$ROOT/.tools/dotnet/dotnet.exe"
else
  DOTNET="dotnet"
fi

echo "Using dotnet: $DOTNET"
"$DOTNET" --version

echo "Building $PROJECT ($CONFIG) ..."
"$DOTNET" build "$PROJECT" -c "$CONFIG" --nologo

BIN="$ROOT/src/Emby.JavDBPlaylists/bin/$CONFIG/net8.0/Emby.JavDBPlaylists.dll"
if [ ! -f "$BIN" ]; then
  echo "Plugin dll not found: $BIN" >&2
  exit 1
fi

rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"
cp "$BIN" "$OUT_DIR/"

rm -f "$ZIP"
if command -v zip >/dev/null 2>&1; then
  (cd "$OUT_DIR" && zip -q "$ZIP" ./*)
else
  "$DOTNET" tool >/dev/null 2>&1 || true
  echo "zip not found; skip archive. dll is at $OUT_DIR/Emby.JavDBPlaylists.dll"
fi

echo
echo "Output: $OUT_DIR"
[ -f "$ZIP" ] && echo "Zip   : $ZIP"
echo
echo "Deploy: copy the folder into Emby's plugins directory, then restart Emby."
echo "  Linux : /var/lib/emby/plugins/JavDBPlaylists/"
echo "  Docker: /config/plugins/JavDBPlaylists/"
