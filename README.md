# KSP Ray Tracer 0.90

![Ray tracing off and on](header-vab-off-on.png)

Traced shadows, reflections and bounced light for KSP Retooled 1.13 (Unity 6000.7). It doesn't touch the game's files.
Traced shadows, reflections and bounced light for KSP Retooled 1.13 (Unity 6000.7). It doesn't touch the game's files.

It is still under development. Back up your saves before trying it.

Everything is in one folder, `GameData\KSPRayTracer`: traced shadows, reflections and bounced light, interiors (IVA), a camera look and
the KSC's night lights.

## Requirements

- KSP Retooled 1.13 (Unity 6000.7). It is not made for stock KSP 1.12.
- Direct3D 12. For the RT cores, a DXR 1.1 GPU (RTX 20xx or newer, RX 6000 or newer). Without one, use Light mode.
- Deferred, for reflections and planet materials.
- Module Manager, for the per-part material menu (right-click on a part) and the puddle patch.
- Optional: TUFX, for the camera look.

## Install

1. Close KSP.
2. Copy `GameData\KSPRayTracer` to your KSP's `GameData` folder. If you are updating, replace the files: your saved settings are kept.
3. Start the game on Direct3D 12: make a shortcut to `KSP_x64.exe` and add ` -force-d3d12` at the end of its Target. On Steam, put
   `-force-d3d12` in the game's launch options.

Remove these from `GameData` if you have them, because they do the same thing twice: NaturalLight, and earlier test versions of this mod
(KSPReborn, KSPVisuals or KSPPathTracer).

## The modes

| Mode | For | What it does |
|---|---|---|
| **Light** | GPUs without RT cores | Bounced light from probes placed around the craft. Reflections come from what is on screen, and only very smooth surfaces send a real ray. Shadows are KSP's |
| **Ray tracing** | RTX 20xx, RX 6000 and newer | 2 bounces, 1 sample per pixel, light at 1/3 resolution |
| **Path tracing** | Fast RT cards and screenshots | 3 bounces, 2 samples, light at 1/2 resolution and longer rays |
| **Ultra** | The fastest RT cards and screenshots | 4 bounces, 3 samples, and EVE's volumetric clouds inside the traced scene |

All of them are hybrid: KSP still rasterizes what the camera sees, and the light is traced from there. The first time, the mod starts in
Light by itself if it finds no RT cores.

- **Compare half and half:** a line you can move, with KSP alone on the left and the chosen mode on the right.
- Keys: **Alt+O** on/off, **Shift+O** planet and cloud editor, **Alt+P** tracer views.

## Planets

Each planet's ground is one more material in the traced scene, with its own smoothness, reflectance and light for each kind of terrain.
On Minmus the ice reflects your craft and the hills.

- `GameData\KSPRayTracer\Planets.cfg` has the stock planets. **For another planet pack**, add one node with the body's name to any `.cfg`:

  ```
  KSPRT_PLANET
  {
      name = MyPlanet
      Mid = 0.20, 0.04     // smoothness, reflectance
  }
  ```

  The top of the file explains the rest. A planet without a node takes its values from its Parallax config.
- **Shift+O** opens an editor: choose a planet and a material, move the values and export them. They go to
  `PluginData\PlanetsEdited.cfg` and to the clipboard.

## Clouds (Ultra)

With EVE's volumetric clouds (Blackrack) installed, Ultra puts them in the traced scene: they light it, shade bounced light and show in
reflections. Each layer is a material: how much light it returns, how much it glows against the Sun, its density and
its own light. `GameData\KSPRayTracer\Clouds.cfg` has the values, per planet or per layer, and Shift+O, Clouds edits them live.
Up to 4 layers go in at once, the ones that matter most where you are. Auroras stay out unless you give them Light.

## Changes in 0.90

- The camera look no longer darkens the traced light. It took up to half the light from the shadows, left dark ground plain black, closed
  down in bright views and darkened the creases a second time. Camera > "Extra creases" brings that last one back.
- New: Camera > "Shadow darkness". 0 leaves the traced light as it is, higher values give darker, deeper shadows, and below 0 they get lighter.

## Changes in the test versions (0.16)

- Night has no made-up light: where the Sun is down, the sky gives almost none (2 %, starlight). Before, the whole planet got whatever
  sunset the camera could see, and from far away its night side looked golden. This applies to every planet.
- The planet seen from space is no longer traced: only the Sun lights it, as KSP and Scatterer already do.
- Auroras no longer light the ground, unless you give them Light in `Clouds.cfg`.
- Night exposure is fixed: it no longer changes with what enters or leaves the view. Camera > "Night exposure" sets it.
- Up to 24 lamps in the rays, 4 before. At the KSC by night the set changed as the camera moved, and the scene jumped in light and color.
- Fewer sparkles in dark scenes.
- 0.16.1: the camera look loads again, and the flats of Minmus are a mirror.
- 0.16.2: from high above, the night side of a planet no longer gets a light reddish tint from the sunset at its edge.

## Good to know

- Craft lights cast traced shadows in Ray tracing and Path tracing.
- Puddles from the volumetric clouds dry in about one game hour (`Puddles.cfg`). Delete that file to go back to the default.
- Still to be confirmed in game: the fix for the teal screen when the camera gets close on Direct3D 12.

## If something goes wrong

Please send `KSP.log` right after it happens, your GPU and driver version, your resolution, and a screenshot. If the FPS are too low, use
a lighter mode or lower the light resolution on the Quality tab.

## What has been tested and what hasn't

- Tested in KSP on Direct3D 12 with an RTX 5070, on Kerbin, Minmus and Duna.
- An earlier version (0.14) ran on an RX 7600 with its RT cores.
- On a test bench, the light was compared against a reference image made with many more rays.
- Light is an approximation: on that bench it was off 3 to 5 times more than Ray tracing, mostly in corners and tight spaces.
- **Not tested:** this version on AMD, Intel GPUs, and installs with a very different set of mods.
- In Ultra, the clouds on screen are still drawn by EVE. The light you give a layer lights the scene and shows in reflections, not on
  the cloud you look at. In reflections the overall shape is the same and the fine detail is approximate.
- Transparent things don't enter the rays. Unreadable meshes cast shadows, but show a fallback color in reflections.

## Build it yourself

The source code is at https://github.com/matanegros446/KSP-Ray-Tracer

`build.bat` compiles the shaders with Unity 6000.7.0b11 into `GameData\KSPRayTracer`. The DLLs come already built; to build them too (.NET SDK
8 or newer), run `build.bat "D:\path\to\KSP"`.

## License

MIT, see `LICENSE`. The parts by Ishiaki keep their own license, CC BY 4.0: see `THIRD-PARTY.md`.

## Credits

- **Claude (Anthropic)**: design and programming of the menu, the tracer, the light probes and the shaders, the build script, the
  documentation and the English translation.
- **Ishiaki**: the camera look, the light from windows and the red lamps. They come from
  [Natural Light](https://github.com/IshiakiZ/ksp-natural-light) 0.15.0 and [Keystone](https://github.com/IshiakiZ/ksp-keystone) 0.13.2, both
  licensed [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Modified: only those parts, with different settings, start-up and
  paths. The licence is in `GameData\KSPRayTracer\PluginData\NaturalLight`.
- **Blackrack**: the volumetric clouds (EVE). Ultra reads their data while they run; nothing from that mod is copied.
- **TUFX** (Unity's Post Processing Stack v2), **Deferred** and **Scatterer**, which several parts depend on.
- Technical reference: the light probes follow the idea of DDGI (Majercik et al., 2019); Unity's official example of inline ray tracing in the
  Built-in pipeline (INedelcu/InlineRayTracingShadows) and NVAPI's public headers.
