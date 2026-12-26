#!/usr/bin/env bash
# Capture stock/mod screenshot pairs: ./shots.sh <output-name>
set -eu
P=$(cd "$(dirname "$0")" && pwd); O=$P/shots/$1
mkdir -p "$O"; cp "$P/scenes.txt" "$O/"
PULSE_SERVER=none REGRAPHICED_SHOTS="Z:$O" timeout "${T:-900}" "$P/run.sh" > "$O/run.log" 2>&1 || true
cp "$P/game/BepInEx/LogOutput.log" "$O/bepinex.log"
grep -E 'shots: |Error|Exception|Regraphiced' "$O/bepinex.log" | grep -v "shots: location" || true
