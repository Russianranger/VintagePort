package git.artdeell.dnbootstrap.assets;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import git.artdeell.dnbootstrap.io.IOUtil;

import java.io.File;
import java.io.FileInputStream;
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
        // Even when every companion file is present, the 0.3.0 marker must trigger replacement.
        try (FileInputStream archive = new FileInputStream("src/main/assets/touchcontroller.tgz")) {
            IOUtil.extractTarGzFile(archive, dirs.getGameDirectory());
        }
        IOUtil.markComponentInstalled(dirs.touchController, "0.2.2-pad1");
        assertTrue(dirs.isGameInstalled());
        assertTrue(dirs.needsTouch());
        assertFalse(dirs.isFullyInstalled());
        IOUtil.markComponentInstalled(dirs.touchController, AppDirs.TOUCHCONTROLLER_VERSION);
        assertTrue(dirs.isFullyInstalled());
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
