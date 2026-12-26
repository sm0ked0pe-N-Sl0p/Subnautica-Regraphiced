#!/usr/bin/env bash
# Build dist/Regraphiced.zip: BepInEx + the mod, to extract into the Subnautica folder.
set -eu
P=$(cd "$(dirname "$0")" && pwd); T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
cd "$P/game"
cp -r --parents winhttp.dll doorstop_config.ini .doorstop_version BepInEx/core "$T"
# Baked textures derive from the game's own and must never ship; the tool that makes them does.
mkdir -p "$T/BepInEx/plugins/Regraphiced/texture-tool"
cp BepInEx/plugins/Regraphiced/Regraphiced.dll BepInEx/plugins/Regraphiced/regraphiced "$T/BepInEx/plugins/Regraphiced/"
cp "$P"/textures/{bake.py,manifest.tsv,SOURCES.md} "$T/BepInEx/plugins/Regraphiced/texture-tool/"
cat > "$T/Regraphiced-README.txt" <<'R'
Regraphiced for Subnautica (original, Steam build 83031)

Install: extract everything here into the folder that holds Subnautica.exe.
Linux/Proton: add this before %command% in the Steam launch options:
  WINEDLLOVERRIDES="winhttp=n,b"
F8 switches the mod on and off in game.
Settings: Options, Regraphiced tab. Fine tuning: BepInEx/config/sm0ked0pe-N-Sl0p.regraphiced.cfg (created on first launch).
Sharper textures (optional, about 2 GB of disk and up to 1.7 GB of video memory):
  python bake.py <game folder> <path to realesrgan-ncnn-vulkan> <game folder>/BepInEx/plugins/Regraphiced/textures
  from BepInEx/plugins/Regraphiced/texture-tool; bake.py lists what it needs. Takes about an hour.
Uninstall: delete winhttp.dll, doorstop_config.ini, .doorstop_version and the BepInEx folder.
Nitrox: works alongside it; other players do not need this mod.
R
mkdir -p "$P/dist"; rm -f "$P/dist/Regraphiced.zip"
! find "$T" -name "*.rgt" | grep -q . || { echo "refusing: baked textures in package"; exit 1; }
(cd "$T" && zip -qr "$P/dist/Regraphiced.zip" .)
unzip -l "$P/dist/Regraphiced.zip" | tail -1
