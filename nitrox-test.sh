#!/usr/bin/env bash
# Join a throwaway local Nitrox world with the mod loaded, and press the toggle key while in it.
# Server and client data live in dl/nitrox, away from real saves; no port forwarding or LAN discovery.
set -eu
P=$(cd "$(dirname "$0")" && pwd); D=$P/dl/nitrox; O=$P/shots/nitrox
rm -f "$P/game/BepInEx/LogOutput.log"
rm -rf "$D" "$O"; mkdir -p "$D/saves/test" "$O"
echo "{\"PreferredGamePath\":\"$P/game\"}" > "$D/nitrox.cfg"
printf 'ServerPort=11999\nMaxConnections=2\nGameMode=CREATIVE\nPortForward=False\nLanDiscovery=False\n' > "$D/saves/test/server.cfg"
sleep 400 | "${NITROX_DIR:-/opt/nitrox}"/Nitrox.Server.Subnautica --data-path "$D" --save test > "$O/server.log" 2>&1 &
S=$!
trap 'pkill -TERM -f "Nitrox.Server.Subnautica --data-path $D" || true' EXIT
for _ in $(seq 60); do grep -qiE 'listening|started|11999' "$O/server.log" && break; sleep 1; done
( for _ in $(seq 100); do
    grep -q 'joined multiplayer' "$P/game/BepInEx/LogOutput.log" 2>/dev/null && { sleep 24; xdotool search --name '^Subnautica$' windowactivate --sync key F8; break; }; sleep 2
  done ) &
PULSE_SERVER=none NITROX=1 REGRAPHICED_JOIN=11999 REGRAPHICED_SHOTS="Z:$O" timeout 300 \
  "$P/run.sh" --data-path "Z:${D}" > "$O/run.log" 2>&1 || true
cp "$P/game/BepInEx/LogOutput.log" "$O/bepinex.log"
