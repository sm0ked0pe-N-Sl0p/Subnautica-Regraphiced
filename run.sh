#!/usr/bin/env bash
# Launch the isolated game copy (own Proton prefix, no Nitrox). Steam must be running.
set -eu
P=$(cd "$(dirname "$0")" && pwd); C=$HOME/.local/share/Steam/steamapps/common
mkdir -p "$P/pfx"
# Nitrox stays off unless NITROX=1, for compatibility checks.
unset NITROX_LAUNCHER_PATH
[ "${NITROX:-}" = 1 ] && export NITROX_LAUNCHER_PATH="Z:${NITROX_DIR:-/opt/nitrox}"
export STEAM_COMPAT_DATA_PATH=$P/pfx STEAM_COMPAT_CLIENT_INSTALL_PATH=$HOME/.local/share/Steam
export SteamAppId=264710 SteamGameId=264710 WINEDLLOVERRIDES="winhttp=n,b"
export STEAM_COMPAT_MOUNTS=$P PRESSURE_VESSEL_FILESYSTEMS_RW=$P
cd "$P/game"
# Personal defaults such as MONITOR=2 can go in local.env, which git ignores. WINDOWED=1 gives a window.
[ -f "$P/local.env" ] && . "$P/local.env"
S=(-screen-fullscreen 1 -monitor "${MONITOR:-1}")
[ "${WINDOWED:-0}" = 1 ] && S=(-screen-fullscreen 0)
exec "$C/SteamLinuxRuntime_sniper/run" -- "$C/Proton 9.0 (Beta)/proton" run "$P/game/Subnautica.exe" \
  "${S[@]}" -screen-width "${W:-1920}" -screen-height "${H:-1080}" "$@"
