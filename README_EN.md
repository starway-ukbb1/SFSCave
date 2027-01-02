# SFSCave

A terrain-editing cave mod for **Spaceflight Simulator 1.6 / 1.7 (PC / Steam)**.

**Current version: 2.2.0** · [中文 README](README.md) · [Forum release post (BBCode)](FORUM_POST_EN.txt)

## Features

- **Dig playable caves** — turn on Dig mode and left-drag to carve tunnels and chambers you can actually fly into. The native terrain mesh is cut along the cave wall outline, leaving real openings with terrain and coastline shading preserved.
- **Terrain sculpting** — hold the brush above ground to raise terrain, or sink it into the ground to lower terrain. The surface follows the brush, can be painted repeatedly, and can be undone. Space center buildings and rocket spawn locations follow the sculpted surface.
- **Solid cave walls** — wall colliders stay active around the whole circumference so fast rockets don't clip through; the native surface is lowered only at real cave openings, and untouched areas keep the game's original terrain.
- **Ocean cross-sections** — in underground view, water is drawn from sea level down to the seabed with a coastline that matches the real terrain; cave cavities never trigger water physics by mistake.
- **Live preview** — digging and terrain shaping results appear while you drag.
- **Autosave** — strokes are saved automatically when you release the mouse, per planet, and loaded when you switch planets.
- **Undo / Redo / Clear** — panel buttons; undo is refused if it would bury the rocket.
- **Collider debug overlay** — cyan cave walls, yellow compensation arcs, magenta native height field, orange thickened solid collider band.
- **8 languages** — English, 简体中文, Español, Français, Deutsch, Português, Русский, 日本語; auto-detected from the game's language, switchable from the panel.

## Installation

1. Download `SFSCave.dll` (from `dist/` or the GitHub release).
2. Launch **Spaceflight Simulator**, open **Mod Loader** → **Open Mods Folder**.
3. Drop `SFSCave.dll` directly into the `Mods` folder (the game moves it into its own subfolder on next launch). Restart the game.
4. Enter a planet and use the **Dig** button on the SFSCave panel, then left-drag to dig.

Requirements: built-in mod loader + Harmony (both included with the PC game). **Minimum game version: 1.6**; tested on 1.7. PC / Steam only — mobile DLL mods are not supported. No UITools or other mod dependencies.

## Controls

| Action | Description |
| --- | --- |
| Top row | Undo / Redo / Clear |
| Middle row | Dig toggle / Collider debug toggle / Language switch |
| Bottom row | Terrain sculpting toggle / stroke status & notifications |
| Left-drag | Dig or sculpt terrain (when the corresponding mode is on) |

No hotkeys are bound; everything is controlled from the panel. The title bar can be dragged to move the panel.

### Languages

On first launch the mod uses the language selected in the game's settings (falls back to English). Click the language button on the middle row to cycle through all 8 languages; your choice is remembered. Chinese and Japanese automatically use a dynamic OS CJK font so IMGUI text renders correctly.

## Building from source

Requires the .NET SDK. Pass your game installation directory via `GameDir`:

```
dotnet build SFSCave/SFSCave.csproj -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\Spaceflight Simulator"
```

Output: `SFSCave/bin/Release/netstandard2.1/SFSCave.dll`

## Project structure

- `SFSCave/` — mod source (Harmony patches, brush, panel, localization, ocean, preview, terrain sculpting, building tilt)
- `CaveGeom/` — geometry library compiled into the main DLL (no separate DLL needed)
- `dist/` — prebuilt single `SFSCave.dll`

## License

MIT — see [LICENSE](LICENSE).
