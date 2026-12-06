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

Install the update over 0.3.0, 0.3.1 or 0.3.2 and press **Play**. The launcher checks the controller and renderer files against the APK and repairs stale copies. The controller loads the supplied renderer directly, preserving the block-face fix through startup. You can keep your imported client and worlds. To compare, fully exit the game, clear **Fix missing block faces**, and reopen the same world. Walk around a trunk, look down at loose stones from opposite sides, and check the ground underneath them and the exposed walls of slopes. The preview client uses its own renderer.

Leave **Use device OpenGL ES** off for the default ANGLE renderer. If you still see gaps, fully exit the game and check this experimental option to try the device driver on 1.22.7. Uncheck it in the launcher to return to ANGLE if rendering or startup gets worse. The preview profile always uses ANGLE.

The launcher also applies targeted compatibility changes to recognized, unmodified shaders. Use **Export diagnostics** to save a ZIP after a graphics issue or failed startup. The report checks the installed controller and renderer files again. The runtime log records the requested EGL driver and the culling and depth state for both the opaque and topsoil passes.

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

When rebuilding the controller archive with `tools/TouchOverlayPatch`, update the matching SHA-256 values in `TouchBundle.java` and run `:app:testReleaseUnitTest`.
