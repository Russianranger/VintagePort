package git.artdeell.dnbootstrap.assets;

import android.content.Context;
import android.content.Intent;

import java.io.File;
import java.io.IOException;

import git.artdeell.dnbootstrap.io.IOUtil;

public class AppDirs {
    public static final String DOTNET_RUNTIME_VERSION = "10.0.0";
    public static final String TOUCHCONTROLLER_VERSION = "0.2.2-pad1-perf5";
    public static final String STABLE = "stable";
    public static final String PREVIEW = "preview";
    public static final String EXTRA_PROFILE = "vintageport.profile";
    public static final String EXTRA_TWO_SIDED = "vintageport.twoSidedBlocks";
    public static final String EXTRA_DRAWS = "vintageport.terrainDraws";
    public static final String EXTRA_PERFORMANCE = "vintageport.performance";
    public static final String EXTRA_HEAP_SAMPLE = "vintageport.sampleHeapOnce";
    public static final String EXTRA_DEVICE_GLES = "vintageport.deviceGles";

    public final String profile;
    public final File base, home, vs, runtime, fontconfig, touchController;

    public AppDirs(File filesDir) {
        this(filesDir, STABLE);
    }

    public AppDirs(File filesDir, String choice) {
        profile = PREVIEW.equals(choice) ? PREVIEW : STABLE;
        base = PREVIEW.equals(profile) ? new File(filesDir, "profiles/preview") : filesDir;
        home = new File(base, "home");
        vs = new File(base, "vs");
        runtime = new File(base, "dotnet-runtime");
        fontconfig = new File(base, "fonts");
        touchController = new File(base, "touchcontroller");
    }

    public static AppDirs active(Context context) {
        return new AppDirs(context.getFilesDir(), context.getSharedPreferences("launcher", Context.MODE_PRIVATE)
                .getString("profile", STABLE));
    }

    public static AppDirs fromIntent(Context context, Intent intent) {
        if (intent != null && intent.hasExtra(EXTRA_PROFILE)) {
            return new AppDirs(context.getFilesDir(), intent.getStringExtra(EXTRA_PROFILE));
        }
        return active(context);
    }

    public void select(Context context) {
        context.getSharedPreferences("launcher", Context.MODE_PRIVATE).edit().putString("profile", profile).apply();
    }

    public boolean isPreview() { return PREVIEW.equals(profile); }

    static File locateGame(File install) {
        File nested = new File(install, "vintagestory");
        return new File(nested, "Vintagestory.dll").isFile() ? nested : install;
    }

    public File getGameDirectory() { return locateGame(vs); }

    public boolean isGameInstalled() {
        return IOUtil.checkComponentInstalled(vs) && new File(getGameDirectory(), "Vintagestory.dll").isFile();
    }

    public boolean needsTouch() throws IOException {
        return GameBuild.TOUCH_BUILD.equals(GameBuild.version(getGameDirectory()));
    }

    public boolean isFullyInstalled() throws IOException {
        if (!isGameInstalled() || !IOUtil.checkComponentInstalled(runtime, DOTNET_RUNTIME_VERSION)
                || !IOUtil.checkComponentInstalled(fontconfig)) return false;
        File game = getGameDirectory();
        return !needsTouch() || (IOUtil.checkComponentInstalled(touchController, TOUCHCONTROLLER_VERSION)
                && new File(game, "assets/touchcontroller/textures/gui/sprites/ui/new_joystick_pad.png").isFile()
                && TouchBundle.changedFile(game) == null);
    }
}
