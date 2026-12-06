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

Since **0.4.2**, this setting also covers dropped opaque and topsoil blocks in the main world pass. It respects the culling state that was active before each draw. Held items, inventory icons, shadows, and later mod callbacks keep their original paths. Drop a few dirt blocks and stones, circle them as they rotate and watch for missing faces. A first qualifying drop logs the selected mode in the diagnostic ZIP.

Install the update over your existing signed build and press **Play**. The launcher checks the controller and renderer files against the APK and repairs stale copies. The controller loads the supplied renderer directly, preserving the block-face fix through startup. You can keep your imported client and worlds. To compare, fully exit the game, clear **Fix missing block faces**, and reopen the same world. Walk around a trunk, look down at loose stones from opposite sides, and check the ground underneath them and the exposed walls of slopes. The preview client uses its own renderer.

Leave **Use device OpenGL ES** off for the default ANGLE renderer. If you still see gaps, fully exit the game and check this experimental option to try the device driver on 1.22.7. Uncheck it in the launcher to return to ANGLE if rendering or startup gets worse. The preview profile always uses ANGLE.

The launcher also applies targeted compatibility changes to recognized, unmodified shaders. Use **Export diagnostics** to save a ZIP after a graphics issue or failed startup. The report checks the installed controller and renderer files again. The runtime log records the requested EGL driver and the culling and depth state for both the opaque and topsoil passes.

## Performance mode

Install **0.4.4** over the previous signed build and press **Play**. The launcher refreshes its own components. The first optimized launch rebuilds the private 1.22.7 API cache automatically. Keep your imported client, saves, mods and settings in place.

The Survival Handbook filters pages when opening and can repeat the search when closing. An empty query matches every character boundary. Performance mode counts those positions directly and uses the runtime's count-only search for ordinary queries. Custom expressions with a timeout or a derived regex type keep the original matching path. The handbook's pause setting, page ordering and search controls are unchanged.

If 0.4.2 returns to the launcher before opening a game log, turning off **Performance mode** temporarily bypasses that cache. Turn it back on after updating. The diagnostic ZIP lists each log's modification time in UTC so you can distinguish earlier sessions from a failed startup.

**Optimize terrain draws (ANGLE)** is on by default. Contiguous triangle batches use the original index buffer, and separated ranges use native multi-draw when the active ANGLE context supports it. Other cases use the original LTW implementation. Disable just this option to isolate the effect of terrain batching. The option requires Performance mode and the ANGLE driver.

On Stable 1.22.7, **Performance mode** defaults to on. It targets 60 FPS without editing the game's graphics options, resolution, tick rate or view distance. Leave **Fix missing block faces** on and **Use device OpenGL ES** off for the tested ANGLE configuration. A 60 FPS target allows 16.67 ms per frame. Actual speed depends on the device and world.

- Chunk uploads share a soft 1.5 ms allowance per frame. A single upload can exceed that time. Nearby edits keep priority, and the ordinary queue reuses its sort order for up to three more batches. Watch for delayed terrain when moving quickly.
- The startup helper selects the mesh API before loading TouchController. It creates a separate cache only for the exact 1.22.7 API, checks both hashes, then verifies the loaded module ID and method. A changed or unsupported API falls back to the user's original. The public full recalculation remains available for mods.
- Idle world generation wakes on queued work. Five periodic workers wait for their next eligible tick. Simulation, networking and mod workers keep their original scheduling.
- When calculating chunk visibility, the worker can finish once one connected region reaches all six faces. The same 15 face connections are then known. Solid starting blocks avoid a redundant trip through the queue. Chunk upload priority and the time allowance stay the same.
- The renderer skips inactive shader uniforms, empty array uploads, empty uniform-buffer loops and duplicate view distance, framebuffer, viewport and blur settings. It keeps the original draws, water depth clear and quality settings.
- The game skips formatting diagnostic labels and counting connected clients for inactive profiling calls. Turning on game profiling or GL error checks retains the relevant checks.
- After six fast swaps with spare time, the Android renderer can move its wait ahead of submission, reserving 2 ms for the swap. It waits once per frame at most and returns to ordinary pacing on slow swaps or a sampled GPU backlog. VSync stays unchanged. It handles duplicate surface notifications without repeatedly rebinding EGL and limits offscreen rendering to 20 FPS.

Fully exit the game to change modes. Turning the switch off restores the original search, shader and draw calls, mesh accounting, visibility scans, chunk scheduling, worker timing and foreground pacing on the next launch. The surface lifecycle fixes, offscreen limit, diagnostics and independent block-face setting remain in place. Other client versions keep their own game code.

### Compare two sessions

Use the same world, graphics options and route in each run. Allow the game to warm up, stand still, walk through previously loaded forest and then explore new ground. To compare world generation, start both runs with equivalent copies of the world. Watch for missing terrain, input delay and long frames after the device warms up. Save **Export diagnostics** after each run, before starting another game. Startup replaces the previous runtime log.

Start with **Performance mode** on, **Fix missing block faces** on, and **Use device OpenGL ES** off. For the comparison run turn off only **Performance mode**. Keep the block-face setting on so both tests use the same geometry.

For a focused test, open the Survival Handbook with an empty search, enter a term, close the book, then reopen it. Include a minute near spawn and a walk into new terrain during daylight. Keep the usual graphics settings for comparison.

Read `performance.txt` in the ZIP. Samples generally cover about ten seconds. Match the overlapping intervals by `uptimeMs`. Menus and loading screens produce samples too.

| Record | What to check |
| --- | --- |
| `mesh`, `render`, `drops` | Look for `active generated` or `active cached` with `update=True`, the selected shader policy and the first qualifying dropped block. A binding conflict or fallback identifies the API the game actually used. |
| `frames` | FPS and p95/p99 measure the intervals between buffer swap returns. The display may present frames at a different rate. `under10ms` counts short intervals. Frames over 25 ms are classified by their longest component. `workMs` includes all elapsed time outside swaps and launcher waits, including in-game waits. |
| GPU fields in `frames` | Where available, EGL reports the time between queueing and GPU completion as `gpuTailMs`. Otherwise the renderer samples a private fence about once every 12 swaps with zero-timeout checks. `gpuPendingAtReturn` and `gpuPendingNextSwap` count unfinished samples at those points. For sampled swaps taking over 8 ms, compare `gpuPendingSlowSwap` with `gpuSlowSwapSamples`. Lower and upper bounds estimate submission-to-completion latency. Neither method measures GPU execution time directly. |
| `phases`, `detail` | Wall time outside the native swap call, in microseconds. The summary gives totals across the interval. Detail records mark Survival Handbook opens and closes and selected stalls of at least 100 ms. No search contents are logged. `dispatchUs` includes input and event handling, `setupUs` includes game waits and setup, `updateUs` covers client updates, `worldUs` covers the world render, `tasksUs` covers queued main-thread work, then `compositionUs` and `guiUs` cover composition and overlays. Menus can skip in-world phases. |
| `simulation` | Local server tick count, total and maximum wall time before its scheduled sleep. Server work overlaps rendering. Never add it to the client frame time. |
| `device`, `threads` | CPU usage includes the local server. 100% means one busy core. Android provides thermal status. Match `renderTid` and `renderCpuMs` to the busiest threads. The ranking covers up to six threads found in both snapshots and uses fixed role labels. Android may restrict access. |
| `chunks` | Check peak queue depths, uploads, priority uploads and the maximum upload and batch times. Batch times include sorting and uploads. Values ending in `Us` are microseconds. |
| `gc` | Compare heap size, allocated bytes and per-generation collections. On bundled Mono, the managed `pauseUs` counter always reports -1 because the framework returns a placeholder zero. In Performance mode check the `device` fields `gcPauses`, `gcPauseUs`, `gcPauseMaxUs` and `gcPauseMaxEndMs`. These measure periods when Mono held managed threads fully stopped. The last field is the end time of the longest pause on the uptime clock. A pause is counted in the interval when it ends. Missing or incomplete measurements report -1. No collection is requested. |
| `draws` | Counts of direct, native multi-draw and stock terrain batches are cumulative. |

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

The first test runs the bundled mesh and controller startup sequence in a temporary directory and checks which renderer the game would load. It fails if startup rewrites either library. The second checks visibility with synthetic geometry and the client's opaque shader. Neither substitutes for checking a world on the handheld.

### Performance checks

The shipped archive is enough for an Android build. To regenerate it, use the original touch bundle, a .NET SDK with .NET 8 targeting support, and the extracted Linux 1.22.7 client. The patch tool uses its API for type resolution. The game API itself stays outside the APK.

```sh
client=/path/to/vintagestory
git show 61991400fcaab0b2e424341a362baf4f802895cd:app/src/main/assets/touchcontroller.tgz > /tmp/vp-upstream.tgz
dotnet run -c Release --project tools/TouchOverlayPatch -- /tmp/vp-upstream.tgz app/src/main/assets/touchcontroller.tgz "$client"
tools/BootstrapProbe/run.sh "$client"
tools/ClientLaunchProbe/run.sh "$client"
tools/HandbookProbe/run.sh "$client"
tools/ChunkUploadProbe/run.sh "$client"
tools/IdleWorkerProbe/run.sh "$client"
tools/MeshAccountingProbe/run.sh "$client"
tools/GroundDropProbe/run.sh "$client"
tools/RenderWorkProbe/run.sh "$client"
tools/GcSamplingProbe/run.sh app/src/main/assets/touchcontroller.tgz
tools/terrain_draw/run.sh
cc -std=c11 -Wall -Wextra -Werror tools/test-thread-usage.c -o /tmp/vp-thread-test && /tmp/vp-thread-test
cc -std=c11 -Wall -Wextra -Werror tools/test-frame-timing.c -ldl -o /tmp/vp-frame-test && /tmp/vp-frame-test
```

Update the corresponding SHA-256 pins in `TouchBundle.java` after verifying a regenerated bundle. Run `:app:testReleaseUnitTest` and verify the upgrade from the previous signed APK. The client launch probe runs the real 1.22.7 entry point and logger in a temporary directory without debug symbols. It verifies a fresh log and stack trace before stopping at the platform constructor. The mesh probe checks the actual assembly selected at startup, including a warm cache, opt-out and recovery from a truncated cache. The handbook probe compares search results and allocations on a synthetic page list. The bootstrap probe also compiles the instrumented client and server methods and exercises the timing hooks. The GC probe uses a fake native profiler and checks the packaged Mono runtime metadata. The other probes exercise the original and modified client paths in temporary directories. These tests do not measure on-device FPS.
