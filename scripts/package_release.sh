#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UNITY_PLUGINS="$ROOT/src/Novilune.Unity/Plugins"

echo "[1/4] Building Release (Novilune, Novilune.Compiler, Novilune.Cli)..."
dotnet build "$ROOT/src/Novilune.Cli/Novilune.Cli.csproj" -c Release

echo "[2/4] Running full xUnit test suite..."
dotnet test "$ROOT/Novilune.sln" -c Debug

echo "[3/4] Syncing Release DLLs to src/Novilune.Unity/Plugins/..."
mkdir -p "$UNITY_PLUGINS"
cp "$ROOT/src/Novilune/bin/Release/netstandard2.1/Novilune.dll" "$UNITY_PLUGINS/"
cp "$ROOT/src/Novilune/bin/Release/netstandard2.1/Novilune.xml" "$UNITY_PLUGINS/"
cp "$ROOT/src/Novilune.Compiler/bin/Release/netstandard2.1/Novilune.Compiler.dll" "$UNITY_PLUGINS/"
cp "$ROOT/src/Novilune.Compiler/bin/Release/netstandard2.1/Novilune.Compiler.xml" "$UNITY_PLUGINS/"

if [[ "${1:-}" == "--aot" ]]; then
    OUT_DIR="$ROOT/artifacts/nlc-linux-x64"
    echo "[4/4] Publishing NativeAOT CLI to $OUT_DIR..."
    dotnet publish "$ROOT/src/Novilune.Cli/Novilune.Cli.csproj" \
        -c Release -r linux-x64 -p:AotCli=true -p:CppCompilerAndLinker=gcc -o "$OUT_DIR"
else
    echo "[4/4] Skipping NativeAOT publish (pass --aot to also emit artifacts/nlc-linux-x64)."
fi

echo "Done! Unity package plugins synced:"
ls -lh "$UNITY_PLUGINS"
