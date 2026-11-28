package git.artdeell.dnbootstrap.assets;

import java.io.File;

import git.artdeell.dnbootstrap.io.IOUtil;

public class AppDirs {
    public static final String DOTNET_RUNTIME_VERSION = "10.0.0";
    public static final String TOUCHCONTROLLER_VERSION = "0.2.2";

    public final File base;
    public final File vs;
    public final File runtime;
    public final File fontconfig;
    public final File touchController;

    public AppDirs(File baseDir) {
        base = baseDir;
        vs = new File(baseDir, "vs");
        runtime = new File(baseDir, "dotnet-runtime");
        fontconfig = new File(baseDir, "fonts");
        touchController = new File(baseDir, "touchcontroller");
    }

    public File getGameDirectory() {
        File archiveDirectory = new File(vs, "vintagestory");
        if(new File(archiveDirectory, "Vintagestory.dll").isFile()) return archiveDirectory;
        return vs;
    }

    public boolean isGameInstalled() {
        return IOUtil.checkComponentInstalled(vs) && new File(getGameDirectory(), "Vintagestory.dll").isFile();
    }

    public boolean isFullyInstalled() {
        return isGameInstalled()
                && IOUtil.checkComponentInstalled(runtime, DOTNET_RUNTIME_VERSION)
                && IOUtil.checkComponentInstalled(fontconfig)
                && IOUtil.checkComponentInstalled(touchController, TOUCHCONTROLLER_VERSION)
                && new File(getGameDirectory(), "Mods/TouchController.dll").isFile()
                && new File(getGameDirectory(), "TouchController.dll").isFile()
                && new File(getGameDirectory(), "assets/touchcontroller/textures/gui/sprites/ui/new_joystick_pad.png").isFile();
    }
}
