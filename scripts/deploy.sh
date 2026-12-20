#!/usr/bin/env bash
# Build the LLMBridge mod and install it into the game's XMLMods folder.
#
#   scripts/deploy.sh            build + install
#   scripts/deploy.sh --dry-run  build, show what would be copied
#
# Only ever writes to "$AIW2_ROOT/XMLMods/LLMBridge". A previous install is copied to
# .deploy-backups/<timestamp>/ first (last 5 kept). The game must be closed if it has the
# mod loaded: Windows locks the DLL.
set -euo pipefail

REPO="$(cd "$(dirname "$0")/.." && pwd)"
AIW2_ROOT="${AIW2_ROOT:-/mnt/c/Program Files (x86)/Steam/steamapps/common/AI War 2}"
DEST="$AIW2_ROOT/XMLMods/LLMBridge"
DRY=0
[[ "${1:-}" == "--dry-run" ]] && DRY=1

[[ -d "$AIW2_ROOT/XMLMods" ]] || { echo "AI War 2 not found at: $AIW2_ROOT (set AIW2_ROOT)" >&2; exit 1; }

export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
echo "== building"
dotnet build "$REPO/mod/LLMBridge.csproj" -c Release -nologo -v quiet -p:AIW2Root="$AIW2_ROOT" | grep -vE '^\s*$' || true
DLL="$REPO/mod/bin/Release/LLMBridge.dll"
[[ -f "$DLL" ]] || { echo "build produced no DLL" >&2; exit 1; }

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
cp -r "$REPO/mod/xml/." "$STAGE/"
mkdir -p "$STAGE/ModdableLogicDLLs"
cp "$DLL" "$STAGE/ModdableLogicDLLs/"

if (( DRY )); then
  echo "== would install to: $DEST"
  (cd "$STAGE" && find . -type f | sort)
  exit 0
fi

if [[ -d "$DEST" ]]; then
  BK="$REPO/.deploy-backups/$(date +%Y%m%d-%H%M%S)"
  mkdir -p "$BK"
  cp -r "$DEST/." "$BK/"
  echo "== backed up previous install to ${BK#$REPO/}"
  ls -1d "$REPO/.deploy-backups/"* 2>/dev/null | head -n -5 | xargs -r rm -rf
fi

echo "== installing to $DEST"
mkdir -p "$DEST"
# Files the new build no longer has (e.g. a removed XML override) must go, or the game keeps loading them.
(cd "$DEST" && find . -type f) | while read -r f; do
  if [[ ! -e "$STAGE/$f" ]]; then rm -f "$DEST/$f" && echo "   removed stale ${f#./}"; fi
done
find "$DEST" -mindepth 1 -type d -empty -delete
if ! cp -r "$STAGE/." "$DEST/" 2>/dev/null; then
  echo "copy failed: is AI War 2 running with the mod loaded? Close it and retry." >&2
  exit 1
fi
(cd "$DEST" && find . -type f | sort)
echo "== done. Enable 'LLM Bridge' in the game's mod list (needs a restart of the game)."
