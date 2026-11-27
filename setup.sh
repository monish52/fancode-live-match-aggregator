#!/usr/bin/env bash
# Makes sure a .NET 10 SDK is available (macOS, Intel or Apple Silicon, and Linux).
# If none is installed, downloads Microsoft's official install script and installs the SDK into
# .dotnet/ inside this repository. No sudo needed, nothing is installed system-wide;
# delete the .dotnet folder to remove it.
#
#   ./setup.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
LOCAL="$ROOT/.dotnet"
MARKER="$LOCAL/.install-complete"   # written only after a successful install

has_sdk10() { "$1" --list-sdks 2>/dev/null | grep -q '^10\.'; }

if command -v dotnet >/dev/null 2>&1 && has_sdk10 dotnet; then
  echo ".NET 10 SDK found on PATH. Nothing to install."
  exit 0
fi
if [ -x "$LOCAL/dotnet" ] && [ -f "$MARKER" ] && has_sdk10 "$LOCAL/dotnet"; then
  echo ".NET 10 SDK already installed in $LOCAL"
  exit 0
fi

# Anything else in .dotnet is a partial install (e.g. an interrupted download): start clean.
rm -rf "$LOCAL"
mkdir -p "$LOCAL"
echo "Downloading the official installer from https://dot.net/v1/dotnet-install.sh"
echo "and installing the .NET 10 SDK into $LOCAL"
if ! curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$LOCAL/dotnet-install.sh" \
   || ! bash "$LOCAL/dotnet-install.sh" --channel 10.0 --install-dir "$LOCAL" --no-path \
   || ! has_sdk10 "$LOCAL/dotnet"; then
  rm -rf "$LOCAL"
  echo ".NET 10 SDK install failed. Removed the partial install; run ./setup.sh again." >&2
  exit 1
fi

touch "$MARKER"
echo "Done. Use ./dev.sh to build, test and run with it."
