# VintagePort for Android

VintagePort runs a user-supplied Vintage Story Linux client on ARM64 Android. This fork targets the AYN Thor Max and Odin 3. It installs as `io.github.russianranger.vintageport` alongside the original dnbootstrap app.

## Install and play

1. Install the signed APK and open **VintagePort**.
2. Keep **Stable** selected and use **Import Linux client archive** to select the full Linux client `.tar.gz` from your Vintage Story account. The initial target is **1.22.7**.
3. Select **Play**. Complete the game's account sign-in on first use.
4. To try a prerelease, choose **Preview**, import the full prerelease client and select **Play**. Preview has its own worlds, mods and game settings. Switch back to Stable to return to your stable installation.

The launcher reads the version from the archive. Reimporting a client replaces that profile's game files and preserves its user data. Preview runs the imported client's own game assemblies. The on-screen TouchController bundled for 1.22.7 is specific to that version. Physical controls work through the Android input layer.

## Controller

**Controller settings** opens the binding editor. There are two layers, **Main** and **Alt**. By default, tap LT to cycle between them. In Options you can select a different button or use hold-for-Alt, set the dead zone, adjust camera and pointer speeds, or change automatic touch hiding. Physical input hides the touch overlay and touching the screen brings it back.

| Default input | Action |
| --- | --- |
| Left stick / right stick | Move / look in the world. The right stick controls the pointer in menus. |
| A / B | Jump / sneak in the world. Click / go back in menus. |
| RT / LB | Attack or break / interact or place. Left / right click in inventory. |
| Y | Inventory and crafting |
| D-pad left / right | Previous / next hotbar slot |
| Alt + B, then click | Hold B while clicking for a Shift-click transfer |
| Alt + Select | Open the Android keyboard |

## Mods and graphics

Open **Mods** in the selected profile to import a mod ZIP or toggle an installed mod. The Android file manager's **Open with** action also imports ZIPs. End the active game before making changes to its profile. Use mods compatible with the installed game version.

On 1.22.7, **Fix missing block faces** is on by default. It draws both sides of solid blocks and topsoil in sequence with depth testing and depth writes enabled. This targets hollow-looking trunks and stones as well as gaps in the forest floor. Foliage, surface decorations, water, shadows and menus keep their usual settings. Drawing both sides may increase GPU work.

Install the update over your existing signed 0.3.x build and press **Play**. The launcher checks the controller and renderer files against the APK and repairs stale copies. The controller loads the supplied renderer directly, preserving the block-face fix through startup. You can keep your imported client and worlds. To compare, fully exit the game, clear **Fix missing block faces**, and reopen the same world. Walk around a trunk, look down at loose stones from opposite sides, and check the ground underneath them and the exposed walls of slopes. The preview client uses its own renderer.

Leave **Use device OpenGL ES** off for the default ANGLE renderer. If you still see gaps, fully exit the game and check this experimental option to try the device driver on 1.22.7. Uncheck it in the launcher to return to ANGLE if rendering or startup gets worse. The preview profile always uses ANGLE.

The launcher also applies targeted compatibility changes to recognized, unmodified shaders. Use **Export diagnostics** to save a ZIP after a graphics issue or failed startup. The report checks the installed controller and renderer files again. The runtime log records the requested EGL driver and the culling and depth state for both the opaque and topsoil passes.

## Performance mode

Install **0.4.1** directly over 0.3.3 or 0.4.0. **Optimize terrain draws (ANGLE)** is on by default. Contiguous triangle batches use the original index buffer, and separated ranges use native multi-draw when the active ANGLE context supports it. Other cases use the original LTW implementation. Disable just this option to compare against the 0.4.0 CPU and pacing changes. The option requires Performance mode and the ANGLE driver.

On Stable 1.22.7, **Performance mode** defaults to on. It targets 60 FPS without editing the game's graphics options, resolution, tick rate or view distance. Leave **Fix missing block faces** on and **Use device OpenGL ES** off for the tested ANGLE configuration. A 60 FPS target allows 16.67 ms per frame. Actual speed depends on the device and world.

- Chunk uploads share a soft 1.5 ms allowance per frame. A single upload can exceed that time. Nearby edits keep priority, and the ordinary queue reuses its sort order for up to three more batches. Watch for delayed terrain when moving quickly.
- The launcher builds a separate mesh accounting cache once from an exact match of the imported API. It verifies both the source and generated file. A changed or unsupported API falls back to the user's original. The public full recalculation remains available for mods.
- Idle world generation wakes on queued work. Five periodic workers wait for their next eligible tick. Simulation, networking and mod workers keep their original scheduling.
- The Android renderer waits only for time remaining after work and buffer swaps. It handles duplicate surface notifications without repeatedly rebinding EGL and limits offscreen rendering to 20 FPS.

Fully exit the game to change modes. Turning the switch off restores the original draw, mesh, chunk scheduling, worker timing and foreground pacing paths on the next launch. The surface lifecycle fixes, offscreen limit, diagnostics and independent block-face setting remain in place. Other client versions keep their own game code.

### Compare two sessions

Use the same world, graphics options and route in each run. Allow the game to warm up, stand still, walk through previously loaded forest and then explore new ground. To compare world generation, start both runs with equivalent copies of the world. Watch for missing terrain, input delay and long frames after the device warms up. Save **Export diagnostics** after each run, before starting another game. Startup replaces the previous runtime log.

The ZIP includes `performance.txt`. The draws line counts direct, native multi-draw and stock batches cumulatively. Each foreground interval covers about ten seconds of swaps. `fps`, `p95Ms` and `p99Ms` describe swap returns, which can differ from display presentation. `over25ms` counts longer stalls. `overBudget` includes small variations above 16.67 ms. `swapMs` and `pacingMs` are mean wait times. `gpuTailMs` is the sampled time from queueing until GPU completion where EGL exposes timestamps. It is unavailable on some devices and does not measure all GPU work. CPU usage covers the game process including the local server. 100% means one busy core. Thermal status comes from Android. Uptime in milliseconds aligns the samples. Menus and loading screens also produce samples.

## Build

Use JDK 21, Android SDK 36, CMake 3.22.1 and NDK 27.0.12077973.

```sh
git clone --recurse-submodules --branch main https://github.com/Russianranger/VintagePort.git
cd VintagePort
./build.sh
```

The debug APK is written under `app/build/outputs/apk/debug/`. A local debug build uses a different signing identity from the distributed APK.

### Renderer regression checks

Use a local, extracted Linux 1.22.7 client for the host tests. The startup test needs the .NET 10 SDK. The pixel test needs Python, ModernGL and EGL.

```sh
tools/BootstrapProbe/run.sh /path/to/vintagestory
python tools/shaders/opaque_faces.py /path/to/vintagestory
```

The first test runs the bundled controller entry point in a temporary directory and checks which renderer the game would load. It fails if startup rewrites either library. The second checks visibility with synthetic geometry and the client's opaque shader. Neither substitutes for checking a world on the handheld.

### Performance checks

The shipped archive is enough for an Android build. To regenerate it, use the original touch bundle, a .NET SDK with .NET 8 targeting support, and the extracted Linux 1.22.7 client. The patch tool uses its API for type resolution. The game API itself stays outside the APK.

```sh
client=/path/to/vintagestory
git show 61991400fcaab0b2e424341a362baf4f802895cd:app/src/main/assets/touchcontroller.tgz > /tmp/vp-upstream.tgz
dotnet run -c Release --project tools/TouchOverlayPatch -- /tmp/vp-upstream.tgz app/src/main/assets/touchcontroller.tgz "$client"
tools/BootstrapProbe/run.sh "$client"
tools/ChunkUploadProbe/run.sh "$client"
tools/IdleWorkerProbe/run.sh "$client"
tools/MeshAccountingProbe/run.sh "$client"
tools/terrain_draw/run.sh
cc -std=c11 -Wall -Wextra -Werror tools/test-frame-timing.c -o /tmp/vp-frame-test && /tmp/vp-frame-test
```

Update the corresponding SHA-256 pins in `TouchBundle.java` after verifying a regenerated bundle. Run `:app:testReleaseUnitTest` and verify the upgrade from the previous signed APK. The mesh probe checks the actual assembly selected at startup, including a warm cache, opt-out and recovery from a truncated cache. The other probes exercise the original and modified client paths in temporary directories.
