package git.artdeell.dnbootstrap.assets;

import android.content.Context;
import android.net.Uri;

import org.apache.commons.io.FileUtils;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;

import git.artdeell.dnbootstrap.io.IOUtil;
import git.artdeell.dnbootstrap.io.ReadCountInputStream;
import git.artdeell.dnbootstrap.mods.ModStore;

public final class AssetsExtractor {
    private final Context context;
    private final AppDirs dirs;

    public AssetsExtractor(Context context, AppDirs dirs) {
        this.context = context.getApplicationContext();
        this.dirs = dirs;
    }

    public void prepare(Uri archive, ReadCountInputStream.Callback progress) throws IOException {
        try (ModStore.ProfileLock ignored = ModStore.lockProfile(dirs.home)) {
            File previous = new File(dirs.base, "vs.previous");
            if (previous.exists() && !dirs.vs.exists()) move(previous, dirs.vs);
            if (archive == null && !dirs.isGameInstalled()) throw new IOException("Import the Linux client first.");
            if (archive == null) GameBuild.inspect(dirs.getGameDirectory(), dirs.isPreview());
            component("dotnet-runtime.tgz", dirs.runtime, AppDirs.DOTNET_RUNTIME_VERSION);
            component("fontconfig.tgz", dirs.fontconfig, "1");

            if (archive != null) {
                File stage = new File(dirs.base, "vs.import");
                FileUtils.deleteDirectory(stage);
                try {
                    IOUtil.tryMkdirs(stage);
                    try (InputStream input = context.getContentResolver().openInputStream(archive)) {
                        if (input == null) throw new IOException("The selected archive could not be opened.");
                        IOUtil.extractTarGzFile(new ReadCountInputStream(input, progress), stage);
                    }
                    File game = AppDirs.locateGame(stage);
                    String version = GameBuild.inspect(game, dirs.isPreview());
                    if (GameBuild.TOUCH_BUILD.equals(version)) installTouch(game);
                    IOUtil.markComponentInstalled(stage, version);
                    FileUtils.deleteDirectory(previous);
                    if (dirs.vs.exists()) move(dirs.vs, previous);
                    try {
                        move(stage, dirs.vs);
                    } catch (IOException failure) {
                        if (previous.exists()) move(previous, dirs.vs);
                        throw failure;
                    }
                    if (GameBuild.TOUCH_BUILD.equals(version)) markTouch();
                    FileUtils.deleteDirectory(previous);
                } finally {
                    FileUtils.deleteQuietly(stage);
                }
            } else if (!dirs.isFullyInstalled() && dirs.needsTouch()) {
                installTouch(dirs.getGameDirectory());
                markTouch();
            }
        }
    }

    private void component(String asset, File target, String version) throws IOException {
        if (IOUtil.checkComponentInstalled(target, version)) return;
        File staged = new File(dirs.base, target.getName() + ".import");
        FileUtils.deleteDirectory(staged);
        unpackAsset(asset, staged);
        IOUtil.markComponentInstalled(staged, version);
        FileUtils.deleteDirectory(target);
        move(staged, target);
    }

    private void unpackAsset(String name, File target) throws IOException {
        IOUtil.tryMkdirs(target);
        try (InputStream stream = context.getAssets().open(name)) {
            IOUtil.extractTarGzFile(stream, target);
        }
    }

    private void installTouch(File game) throws IOException {
        FileUtils.deleteDirectory(new File(game, "assets/touchcontroller"));
        unpackAsset("touchcontroller.tgz", game);
        String changed = TouchBundle.changedFile(game);
        if (changed != null) throw new IOException("Could not verify the bundled file " + changed + ".");
    }

    private void markTouch() throws IOException {
        IOUtil.tryMkdirs(dirs.touchController);
        IOUtil.markComponentInstalled(dirs.touchController, AppDirs.TOUCHCONTROLLER_VERSION);
    }

    private static void move(File from, File to) throws IOException {
        if (!from.renameTo(to)) throw new IOException("Could not move " + from.getName() + " to " + to.getName() + ".");
    }
}
