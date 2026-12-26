#!/usr/bin/env bash
# Build the two release files in dist/:
#   Regraphiced.zip         everything a player needs, to extract into the Subnautica folder
#   Regraphiced-update.zip  only the mod's own files, fetched by the in-game updater
set -eu
P=$(cd "$(dirname "$0")" && pwd); T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
[ -f "$P/dist/Regraphiced-texture-tool.zip" ] || "$P/textures/tool.sh"
cd "$P/game"
M=BepInEx/plugins/Regraphiced
mkdir -p "$T/update/$M" "$T/update/BepInEx/regraphiced"
cp $M/Regraphiced.dll $M/regraphiced "$T/update/$M/"
cp "$P"/textures/{bake.py,manifest.tsv,SOURCES.md} "$T/update/BepInEx/regraphiced/"
cp -r "$T/update" "$T/full"
cp -r --parents winhttp.dll doorstop_config.ini .doorstop_version BepInEx/core BepInEx/patchers/Regraphiced.Patcher.dll "$T/full"
unzip -q "$P/dist/Regraphiced-texture-tool.zip" -d "$T/full/BepInEx/regraphiced"
cat >> "$T/full/BepInEx/regraphiced/LICENSES.txt" <<'L'
BepInEx 5, HarmonyX, MonoMod and Mono.Cecil (MIT)   https://github.com/BepInEx/BepInEx
UnityDoorstop (winhttp.dll, LGPL-2.1)               https://github.com/NeighTools/UnityDoorstop
L
for l in BepInEx/BepInEx/v5-lts xinntao/Real-ESRGAN/master xinntao/Real-ESRGAN-ncnn-vulkan/master; do
  f=$P/dl/toolsrc/LICENSE-$(echo "$l" | cut -d/ -f2).txt
  [ -s "$f" ] || curl -sfL -A generic-client -o "$f" "https://raw.githubusercontent.com/$l/LICENSE"
  cp "$f" "$T/full/BepInEx/regraphiced/"
done
cat > "$T/full/Regraphiced-README.txt" <<'R'
Regraphiced for Subnautica (original, Steam build 83031)

Install: extract everything here into the folder that holds Subnautica.exe, then start the game.
Linux/Proton: also put this in the Steam launch options:
  WINEDLLOVERRIDES="winhttp=n,b" %command%

F8 switches the mod on and off. Settings and updates: Options, Regraphiced tab.
Fine tuning: BepInEx/config/sm0ked0pe-N-Sl0p.regraphiced.cfg (created on first launch).

Sharper textures: made from your own game files in the background while you play, using only spare graphics
power. The first time can take a few hours, 3 GB of disk and up to 1.7 GB of video memory. You get a notice when
they are ready. You can quit at any time; it carries on at the next start. To pause: Options, Regraphiced, "Make textures while playing".

Internet use: asks GitHub for a newer version at start (can be turned off in the config file), and downloads six
free ground textures from ambientcg.com once.

Uninstall: delete winhttp.dll, doorstop_config.ini, .doorstop_version and the BepInEx folder.
Nitrox: works alongside it; other players do not need this mod.
R
# Finished textures derive from the game's own and must never ship.
! find "$T" -name "*.rgt" | grep -q . || { echo "refusing: baked textures in package"; exit 1; }
for z in full:Regraphiced update:Regraphiced-update; do
  rm -f "$P/dist/${z#*:}.zip"; (cd "$T/${z%%:*}" && zip -qrX "$P/dist/${z#*:}.zip" .)
done
ls -l "$P"/dist/Regraphiced.zip "$P/dist/Regraphiced-update.zip"
