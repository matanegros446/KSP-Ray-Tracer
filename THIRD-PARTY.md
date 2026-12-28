# Third-party content

The MIT license in `LICENSE` covers KSP Ray Tracer except the parts below, which keep their own license.

## Natural Light 0.15.0 and Keystone 0.13.2

- **Author:** Ishiaki. Copyright (c) 2026 Ishiaki.
- **Sources:** https://github.com/IshiakiZ/ksp-natural-light and https://github.com/IshiakiZ/ksp-keystone
- **License:** Creative Commons Attribution 4.0 International (CC BY 4.0), https://creativecommons.org/licenses/by/4.0/
- **What is used:** the camera look, the light from windows and the red lamps on tall buildings.
- **Where it is in the mod:** `GameData/KSPRayTracer/PluginData/NaturalLight`, and compiled into `KSPRayTracer.dll` and
  `KSPRayTracerTUFX.dll`.
- **Where it is in the source code:** `Source/KSPRayTracer/RayTracing/NaturalLight` and `Source/KSPRayTracerTUFX`.
- **Changes:** only those parts are used, with different namespaces, settings, start-up, file paths, exposure,
  contrast and creases.
  `light-windows.bundle` is unchanged.

## Mods it works with

KSP Ray Tracer does not include files from these mods. It uses them if they are installed, and each one has its own license:
KSP Retooled, Deferred, Module Manager, TUFX, Scatterer, Parallax Continued and EVE's volumetric clouds (Blackrack).

## Technical references

No code from these is included:

- The light probes follow the idea of DDGI (Majercik et al., 2019, "Dynamic Diffuse Global Illumination with Ray-Traced Irradiance Fields").
- Unity's official example of inline ray tracing in the Built-in pipeline (INedelcu/InlineRayTracingShadows).
- NVAPI's public headers.
