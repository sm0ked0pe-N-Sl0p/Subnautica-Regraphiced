#!/usr/bin/env bash
# Update the copy in game/ from a pretend 0.9.0 to the current build through the real updater, using a local server.
set -eu
P=$(cd "$(dirname "$0")" && pwd); O=$P/shots/update; W=$P/dl/update-test; G=$P/game/BepInEx
rm -rf "$O" "$W"; mkdir -p "$O" "$W"; rm -rf "$G/regraphiced/update" "$G/regraphiced/restarted"
"$P/build.sh" >/dev/null; "$P/package.sh" >/dev/null
Z=$P/dist/Regraphiced-update.zip; cp "$Z" "$W/"
sum=${BAD_SUM:-$(sha256sum "$Z" | cut -d' ' -f1)}
V=$(sed -n 's/.*const string Version = "\(.*\)".*/\1/p' "$P/src/Plugin.cs")
echo "{\"tag_name\":\"v$V\",\"assets\":[{\"name\":\"Regraphiced-update.zip\",\"browser_download_url\":\"http://127.0.0.1:18999/Regraphiced-update.zip\",\"digest\":\"sha256:$sum\"}]}" > "$W/latest"
new=$(sha256sum < "$G/plugins/Regraphiced/Regraphiced.dll")
sed -i "s/Version = \"$V\"/Version = \"0.9.0\"/" "$P/src/Plugin.cs"
trap 'sed -i "s/Version = \"0.9.0\"/Version = \"$V\"/" "$P/src/Plugin.cs"; kill $S 2>/dev/null || true' EXIT
python3 -m http.server 18999 --bind 127.0.0.1 -d "$W" >/dev/null 2>&1 & S=$!
"$P/build.sh" >/dev/null
export REGRAPHICED_MENU=update REGRAPHICED_SHOTS="Z:$O" REGRAPHICED_UPDATE_URL=http://127.0.0.1:18999/latest PULSE_SERVER=none
for run in 1 2; do timeout 150 "$P/run.sh" > "$O/run$run.log" 2>&1 || true; cp "$G/LogOutput.log" "$O/log$run.txt"; done
grep -hE 'Regraphiced' "$O"/log?.txt | grep -E 'version|toast|update|install|rror|restart'
[ "$new" = "$(sha256sum < "$G/plugins/Regraphiced/Regraphiced.dll")" ] && echo "PASS: new files installed" || echo "FAIL: still the old files"
[ -f "$G/regraphiced/restarted" ] && echo "PASS: relaunch reached the Steam client" || echo "FAIL: no relaunch"
