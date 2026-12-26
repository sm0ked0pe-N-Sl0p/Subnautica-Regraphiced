![A ringed planet, an aurora and a shooting star over the burning Aurora at night, mirrored in the sea](docs/night.jpg)

# Regraphiced

A graphics mod for the original Subnautica (Steam build 83031), built on BepInEx.

- Ambient occlusion and bounce light, darker and moodier depths, eye adaptation
- Light shafts, lamp glow, and torches and headlights that cast shadows
- New sky: towering clouds, sunbeams and cloud shadows, sunsets, stars, auroras, storms, optional planet rings
- An open sea with swell and gusts instead of a repeating pattern, mirroring the sky
- A burning Aurora: drifting smoke columns, flames that light hull and sea, a bigger explosion and a glowing wreck
- A more dramatic arrival of the Sunbeam
- Glowing haze in the deep biomes
- Silt, bubbles, vehicle wakes, caustics and clearer water
- Screen-space reflections, sharpening and colour grading
- Sharper textures for scenery, creatures, gear and vehicles, made on your own PC from your own copy of the game

F8 switches the mod on and off in game. Settings are in Options, under the Regraphiced tab.
It is visual only. It works alongside Nitrox, and other players do not need it.

## Install

1. Download `Regraphiced.zip` from the [latest release](https://github.com/sm0ked0pe-N-Sl0p/Subnautica-Regraphiced/releases/latest).
2. Extract it into the folder that holds `Subnautica.exe`. In Steam: right-click the game, Manage, Browse local files.
3. On Linux or Steam Deck, also set these launch options: `WINEDLLOVERRIDES="winhttp=n,b" %command%`
4. Start the game.

**Sharper textures** are made from your own game files, in the background, starting at the first launch. This uses
only spare graphics power, so it can take a few hours. You can quit at any time and it carries on at the next start.
A notice tells you when they are ready. It needs 3 GB of disk space.
The sharpest creature textures load only on graphics cards with 10 GB of memory or more.

**Updates** are offered in the main menu. The button under Options, Regraphiced downloads one and restarts the game.
Only textures that changed are made again.

**Internet use:** the mod asks GitHub for a newer version at start (`CheckForUpdates` in the config turns this off) and
downloads six free ground textures from ambientcg.com once.

**Uninstall:** delete `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version` and the `BepInEx` folder.

This repository contains no game files, game textures or decompiled code. You need your own copy of Subnautica.

## Build

Needs Linux, the .NET SDK and Unity 2019.4.36f1 with Windows build support.

1. Copy your Subnautica folder to `game/` and extract BepInEx 5 (x64) into it.
2. Install the Unity editor under `unity/`, so that `unity/Editor/Unity` exists.
3. Run `./build.sh shaders`. After that, `./build.sh` alone rebuilds the plugin.
4. Run `./package.sh` to make both release files in `dist/`. The first run fetches Python and the upscaler.

To release: raise `Version` in `src/Plugin.cs` and `src/Regraphiced.csproj`, tag it `vX.Y.Z`, and attach both files.

`textures/bake.py` can also be run by hand; its header lists what it needs. The textures it makes derive from the
game's own art, so do not share them. Scan sources are in `textures/SOURCES.md`.

## Testing

- `./run.sh` starts the copy in `game/` through Proton 9.0.
- `./shots.sh <name>` captures every scene in `scenes.txt`, stock and modded.
- `./update-test.sh` updates the copy in `game/` through the real updater, from a local server.
- `./nitrox-test.sh` joins a throwaway local Nitrox world.

Not affiliated with Unknown Worlds Entertainment.
