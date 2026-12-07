package git.artdeell.dnbootstrap;

import git.artdeell.dnbootstrap.io.IOUtil;
import git.artdeell.dnbootstrap.assets.GameBuild;
import git.artdeell.dnbootstrap.assets.ShaderCompatibility;
import android.util.Log;
import android.system.Os;

import java.io.File;
import java.io.IOException;

import git.artdeell.dnbootstrap.assets.AppDirs;
import git.artdeell.dnbootstrap.utils.SymlinkUtil;

public class DotnetStarter {

    private static File findCertsDir() {
        File certsDir = new File("/apex/com.android.conscrypt/cacerts/");
        if(certsDir.exists()) return certsDir;
        certsDir = new File("/system/etc/security/cacerts");
        if(certsDir.exists()) return certsDir;
        return null;
    }

    public static void kickstart(AppDirs appDirs, File appNativeDir, boolean twoSidedBlocks,
                                 boolean deviceGles, boolean performance, boolean draws, boolean sampleHeap) throws IOException {

        File homeDir = appDirs.home;
        IOUtil.tryMkdirs(homeDir);
        File certsDir = findCertsDir();

        if(certsDir == null) throw new IOException("Cannot start: can't find HTTPS certificate directory");
        File trueVsDir = appDirs.getGameDirectory();
        String version = GameBuild.inspect(trueVsDir, appDirs.isPreview());
        int patched = ShaderCompatibility.apply(trueVsDir, version);
        Log.i("VintagePort", "Starting " + version + " in " + appDirs.profile + ", shader files updated: " + patched);

        try {
            Os.setenv("HOME", homeDir.getAbsolutePath(), true);
            Os.setenv("FONTCONFIG_PATH", appDirs.fontconfig.getAbsolutePath(), true);
            Os.setenv("SSL_CERT_DIR", certsDir.getAbsolutePath(), true);
            Os.setenv("LIBGL_NOERROR", "1", true);
            if (GameBuild.TOUCH_BUILD.equals(version)) {
                Os.setenv("VINTAGEPORT_SAMPLE_HEAP", !appDirs.isPreview() && sampleHeap ? "1" : "0", true);
                Os.setenv("VINTAGEPORT_BLOCK_FACES", twoSidedBlocks ? "two-sided" : "original", true);
            }
            boolean optimize = performance && !appDirs.isPreview() && GameBuild.TOUCH_BUILD.equals(version);
            for (String feature : new String[]{"MESH", "WORKERS", "UPLOADS", "PACING", "RENDER"}) {
                Os.setenv("VINTAGEPORT_STOCK_" + feature, optimize ? "0" : "1", true);
            }
            // LTW selects its EGL implementation when GLFW first loads it in the game process.
            boolean useDeviceDriver = deviceGles && !appDirs.isPreview() && GameBuild.TOUCH_BUILD.equals(version);
            Os.setenv("VINTAGEPORT_STOCK_DRAWS", optimize && draws && !useDeviceDriver ? "0" : "1", true);
            Os.setenv("LIBGL_EGL", useDeviceDriver ? "libEGL.so" : "libEGL_angle.so", true);
        } catch (Exception e) {
            throw new RuntimeException(e);
        }

        SymlinkUtil symlinkUtil = new SymlinkUtil(trueVsDir, appNativeDir);

        symlinkUtil.symlinkLibrary("libopenal.so", "libopenal.so.1");
        symlinkUtil.symlinkLibrary("libcairo.so", "libcairo.so.2");

        // The Linux client includes x86-64 binaries in Lib. Point those names at the Android ARM64 implementations.
        SymlinkUtil gameLibraries = new SymlinkUtil(new File(trueVsDir, "Lib"), appNativeDir);
        gameLibraries.symlinkLibrary("libglfw.so", "libglfw.so.3");
        gameLibraries.symlinkLibrary("libopenal.so", "libopenal.so.1");
        for (String name : new String[] {"libSkiaSharp.so", "libe_sqlite3.so", "libnanosvg.so", "libzstd.so"}) {
            gameLibraries.symlinkLibrary(name, name);
        }

        int status = MainActivity.runDotnet(appDirs.runtime.getAbsolutePath(), trueVsDir.getAbsolutePath(),
                GameBuild.TOUCH_BUILD.equals(version));
        if (status != 0) throw new IOException("Game startup returned 0x" + Integer.toHexString(status)
                + ". Export diagnostics from the launcher.");
        System.exit(0);
    }
}
