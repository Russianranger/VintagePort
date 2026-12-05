package git.artdeell.dnbootstrap.utils;

import android.system.ErrnoException;
import android.system.Os;

import java.io.File;
import java.io.IOException;

public class SymlinkUtil {
    private final File mGameLibDir;
    private final File mNativeLibDir;

    public SymlinkUtil(File mGameLibDir, File mNativeLibDir) {
        this.mGameLibDir = mGameLibDir;
        this.mNativeLibDir = mNativeLibDir;
    }

    public void symlinkLibrary(String srcLib, String targetLib) throws IOException {

        File src = new File(mNativeLibDir, srcLib);
        File targetFile = new File(mGameLibDir, targetLib);

        try {
            String link = Os.readlink(targetFile.getAbsolutePath());
            if(src.getAbsolutePath().equals(link) && src.isFile()) return;
        }catch (ErrnoException ignored) {}

        if (!src.isFile()) throw new IOException("Missing packaged Android library: " + srcLib);
        File temporary = new File(mGameLibDir, targetLib + ".android-link");
        try {
            // replace the imported x86-64 library or an obsolete APK link atomically.
            temporary.delete();
            Os.symlink(src.getAbsolutePath(), temporary.getAbsolutePath());
            Os.rename(temporary.getAbsolutePath(), targetFile.getAbsolutePath());
        } catch (ErrnoException e) {
            throw new IOException("Cannot link Android library " + targetLib, e);
        } finally {
            temporary.delete();
        }
    }
}
