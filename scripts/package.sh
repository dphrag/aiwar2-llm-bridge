#!/usr/bin/env bash
# Build a release zip that players can install without building anything:
#
#   release/aiwar2-llm-bridge-v<version>.zip
#     LLMBridge/            copy into <AI War 2>/XMLMods/
#     mcp-server/aiwar2-mcp.mjs   the MCP server as one file (needs only Node 20+)
#     INSTALL.txt
#
# Needs the .NET SDK (see README) and the game installed (the mod compiles against its DLLs).
set -euo pipefail

REPO="$(cd "$(dirname "$0")/.." && pwd)"
AIW2_ROOT="${AIW2_ROOT:-/mnt/c/Program Files (x86)/Steam/steamapps/common/AI War 2}"
VERSION="$(grep -oP 'ModVersion = "\K[^"]+' "$REPO/mod/src/BridgeBehaviour.cs")"
OUT="$REPO/release"
NAME="aiwar2-llm-bridge-v$VERSION"

export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
echo "== building the mod ($VERSION)"
dotnet build "$REPO/mod/LLMBridge.csproj" -c Release -nologo -v quiet -p:AIW2Root="$AIW2_ROOT" | grep -vE '^\s*$' || true
DLL="$REPO/mod/bin/Release/LLMBridge.dll"
[[ -f "$DLL" ]] || { echo "build produced no DLL" >&2; exit 1; }

echo "== bundling the MCP server"
( cd "$REPO/mcp-server" && npm ci --silent && npx tsc && npx esbuild src/index.ts --bundle --platform=node --format=esm \
    --target=node20 --outfile="$OUT/stage/mcp-server/aiwar2-mcp.mjs" \
    --banner:js="import { createRequire } from 'node:module'; const require = createRequire(import.meta.url);" --log-level=warning )

STAGE="$OUT/stage"
mkdir -p "$STAGE/LLMBridge/ModdableLogicDLLs"
cp -r "$REPO/mod/xml/." "$STAGE/LLMBridge/"
cp "$DLL" "$STAGE/LLMBridge/ModdableLogicDLLs/"
cp "$REPO/LICENSE" "$STAGE/"
cat > "$STAGE/INSTALL.txt" <<EOF
AI War 2 LLM Bridge v$VERSION
=============================

1. Copy the LLMBridge folder into your game's XMLMods folder, e.g.
   C:\\Program Files (x86)\\Steam\\steamapps\\common\\AI War 2\\XMLMods\\LLMBridge
2. Start AI War 2, open the mod list, turn on "LLM Bridge", and let the game restart.
3. Install Node.js 20 or newer (https://nodejs.org).
4. Register the MCP server with your MCP client. Claude Code:
     claude mcp add aiwar2 -- node "C:\\path\\to\\mcp-server\\aiwar2-mcp.mjs"
   Claude Desktop (Settings > Developer > Edit Config), inside "mcpServers":
     "aiwar2": { "command": "node", "args": ["C:\\\\path\\\\to\\\\mcp-server\\\\aiwar2-mcp.mjs"] }
5. Start or load a game, then ask Claude to play. It should begin with get_status.

Everything stays on your computer: the mod only listens on 127.0.0.1 (port 39871, changeable
in Settings > Game > LLM Bridge). The activity log is written to mcp-server/logs/.

Streaming: while a game runs, the mod writes PlayerData/LLMBridge/balance.html, a
balance-of-power overlay. Add it in OBS as a Browser source (Local file, 560 x 420).
Full docs: https://github.com/dphrag/aiwar2-llm-bridge
EOF

rm -f "$OUT/$NAME.zip"
python3 - "$STAGE" "$OUT/$NAME.zip" "$NAME" <<'PY'
import os, sys, zipfile
stage, out, top = sys.argv[1:4]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for root, _, files in os.walk(stage):
        for f in sorted(files):
            full = os.path.join(root, f)
            z.write(full, os.path.join(top, os.path.relpath(full, stage)))
PY
rm -rf "$STAGE"
echo "== $OUT/$NAME.zip"
python3 -c "import zipfile,sys; [print('  ', n) for n in zipfile.ZipFile(sys.argv[1]).namelist()]" "$OUT/$NAME.zip"
