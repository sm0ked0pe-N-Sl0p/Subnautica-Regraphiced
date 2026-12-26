#!/usr/bin/env bash
# Build shaders (./build.sh shaders) and/or the plugin, then install into the game copy.
set -eu
P=$(cd "$(dirname "$0")" && pwd)
if [ "${1:-}" = shaders ]; then
  rm -rf "$P/shaders/bin"
  # Unity Hub must be running and signed in: it holds the licence token.
  if ! pgrep -x unityhub >/dev/null; then
    setsid unityhub >/dev/null 2>&1 &
    echo "started Unity Hub for its licence"; sleep 15
  fi
  # No -batchmode: with a Hub-issued Personal licence this editor then demands a password. Windowed works.
  # It may crash on exit after a good build, so success is judged by the bundle existing.
  LD_LIBRARY_PATH=$P/unity/lib "$P/unity/Editor/Unity" \
    -quit -projectPath "$P/shaders" -executeMethod Build.Bundle -logFile "$P/dl/unity.log" || true
  grep -iE 'shader error|shader warning|error CS' "$P/dl/unity.log" || true
  # A broken shader still makes a bundle.
  [ -f "$P/shaders/bin/regraphiced" ] && ! grep -qi 'shader error' "$P/dl/unity.log" || { echo "SHADER BUILD FAILED, see dl/unity.log"; exit 1; }
fi
dotnet build "$P/src" -c Release -v q --nologo
dotnet build "$P/patcher" -c Release -v q --nologo
D=$P/game/BepInEx/plugins/Regraphiced
R=$P/game/BepInEx/regraphiced
mkdir -p "$D" "$R" "$P/game/BepInEx/patchers"
cp "$P/patcher/bin/Release/net472/Regraphiced.Patcher.dll" "$P/game/BepInEx/patchers/"
cp "$P"/textures/{bake.py,manifest.tsv,SOURCES.md} "$R/"
cp "$P/src/bin/Release/net472/Regraphiced.dll" "$P/shaders/bin/regraphiced" "$D/"
echo "installed to $D"
