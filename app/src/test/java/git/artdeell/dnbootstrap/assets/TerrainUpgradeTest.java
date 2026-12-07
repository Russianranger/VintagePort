package git.artdeell.dnbootstrap.assets;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import git.artdeell.dnbootstrap.io.IOUtil;

import java.io.File;
import java.io.FileInputStream;
import java.io.RandomAccessFile;
import java.nio.file.Files;

import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class TerrainUpgradeTest {
    @Rule public TemporaryFolder files = new TemporaryFolder();

    private AppDirs installedGame(String profile, String version) throws Exception {
        AppDirs dirs = new AppDirs(files.getRoot(), profile);
        File game = new File(dirs.vs, "vintagestory");
        Files.createDirectories(new File(game, "assets").toPath());
        Files.createFile(new File(game, "assets/version-" + version + ".txt").toPath());
        Files.createFile(new File(game, "Vintagestory.dll").toPath());
        IOUtil.markComponentInstalled(dirs.vs, version);
        IOUtil.markComponentInstalled(dirs.runtime, AppDirs.DOTNET_RUNTIME_VERSION);
        IOUtil.markComponentInstalled(dirs.fontconfig, "1");
        return dirs;
    }

    @Test public void existingStableInstallRequiresOneCompanionRefresh() throws Exception {
        AppDirs dirs = installedGame(AppDirs.STABLE, "1.22.7");
        extractBundle(dirs);
        assertTrue(dirs.isGameInstalled());
        assertTrue(dirs.needsTouch());
        for (String previous : new String[] {"0.2.2-pad1", "0.2.2-pad1-terrain1", "0.2.2-pad1-terrain2", "0.2.2-pad1-perf1",
                "0.2.2-pad1-perf2", "0.2.2-pad1-perf3", "0.2.2-pad1-perf4"}) {
            IOUtil.markComponentInstalled(dirs.touchController, previous);
            assertFalse(dirs.isFullyInstalled());
        }
        IOUtil.markComponentInstalled(dirs.touchController, AppDirs.TOUCHCONTROLLER_VERSION);
        assertTrue(dirs.isFullyInstalled());
    }

    private static void extractBundle(AppDirs dirs) throws Exception {
        try (FileInputStream archive = new FileInputStream("src/main/assets/touchcontroller.tgz")) {
            IOUtil.extractTarGzFile(archive, dirs.getGameDirectory());
        }
    }

    @Test public void currentMarkerCannotHideReplacedRendererOrStartupCode() throws Exception {
        AppDirs dirs = installedGame(AppDirs.STABLE, "1.22.7");
        IOUtil.markComponentInstalled(dirs.touchController, AppDirs.TOUCHCONTROLLER_VERSION);
        extractBundle(dirs);
        for (String name : new String[] {"TouchController.VintagestoryLib.dll",
                "TouchController.dll", "Mods/TouchController.dll", "VintagePort.Mesh.dll", "TouchController.deps.json",
                "TouchController.runtimeconfig.json", "VintagePort.Mesh.deps.json", "VintagePort.Mesh.runtimeconfig.json"}) {
            // Keep the same file size and a valid marker, as a mere existence check missed this bug.
            try (RandomAccessFile dll = new RandomAccessFile(new File(dirs.getGameDirectory(), name), "rw")) {
                int first = dll.readUnsignedByte();
                dll.seek(0);
                dll.writeByte(first ^ 1);
            }
            assertEquals(name, TouchBundle.changedFile(dirs.getGameDirectory()));
            assertFalse(dirs.isFullyInstalled());
            extractBundle(dirs);
            assertTrue(dirs.isFullyInstalled());
        }
    }

    @Test public void otherVersionsStillUseTheirImportedRenderer() throws Exception {
        for (AppDirs dirs : new AppDirs[] {
                installedGame(AppDirs.STABLE, "1.22.8"),
                installedGame(AppDirs.PREVIEW, "1.23.0-pre.3") }) {
            assertFalse(dirs.needsTouch());
            assertTrue(dirs.isFullyInstalled());
            assertFalse(dirs.touchController.exists());
        }
    }
}
