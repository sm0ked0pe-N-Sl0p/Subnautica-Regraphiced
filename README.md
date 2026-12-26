# Regraphiced

A graphics mod for the original Subnautica (Steam build 83031), built on BepInEx.

- Ambient occlusion and bounce light, darker and moodier depths, eye adaptation
- Light shafts, lamp glow, and torches and headlights that cast shadows
- New sky: sunsets, stars, volumetric clouds, auroras, storms, optional planet rings
- Silt, bubbles, vehicle wakes, caustics and clearer water
- Screen-space reflections, sharpening and colour grading
- Optional sharper textures, made on your own PC from your own copy of the game

F8 switches the mod on and off in game. Settings are in Options, under the Regraphiced tab.
It is visual only. It works alongside Nitrox, and other players do not need it.

This repository contains no game files, game textures or decompiled code. You need your own copy of Subnautica.

## Build

Needs Linux, the .NET SDK and Unity 2019.4.36f1 with Windows build support.

1. Copy your Subnautica folder to `game/` and extract BepInEx 5 (x64) into it.
2. Install the Unity editor under `unity/`, so that `unity/Editor/Unity` exists.
3. Run `./build.sh shaders`. After that, `./build.sh` alone rebuilds the plugin.
4. Run `./package.sh` to make `dist/Regraphiced.zip`.

On Linux, set these Steam launch options: `WINEDLLOVERRIDES="winhttp=n,b" %command%`

## Sharper textures

`textures/bake.py` reads your game folder and writes the upscaled textures; its header lists what it needs.
The results derive from the game's own art, so do not share them. Scan sources are in `textures/SOURCES.md`.

## Testing

- `./run.sh` starts the copy in `game/` through Proton 9.0.
- `./shots.sh <name>` captures every scene in `scenes.txt`, stock and modded.
- `./nitrox-test.sh` joins a throwaway local Nitrox world.

Not affiliated with Unknown Worlds Entertainment.
