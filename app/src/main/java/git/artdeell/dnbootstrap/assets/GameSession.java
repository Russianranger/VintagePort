package git.artdeell.dnbootstrap.assets;

import java.io.Closeable;
import java.io.EOFException;
import java.io.File;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.nio.channels.FileLock;
import java.nio.channels.OverlappingFileLockException;

/** Shares the identity of the single live native game across the launcher and game processes. */
public final class GameSession implements Closeable {
    private final RandomAccessFile file;
    private final FileLock lock;

    private GameSession(RandomAccessFile file, FileLock lock) {
        this.file = file;
        this.lock = lock;
    }

    private static RandomAccessFile open(File files) throws IOException {
        return new RandomAccessFile(new File(files, ".running-game"), "rw");
    }

    public static String runningProfile(File files) throws IOException {
        try (RandomAccessFile file = open(files)) {
            try (FileLock available = file.getChannel().tryLock()) {
                if (available != null) return null;
            } catch (OverlappingFileLockException ignored) {
                // Another thread in this process owns the game.
            }
            try { return file.readUTF(); }
            catch (EOFException starting) { return "starting"; }
        }
    }

    public static GameSession start(File files, String profile) throws IOException {
        RandomAccessFile file = open(files);
        try {
            FileLock lock = file.getChannel().tryLock();
            if (lock == null) throw new IOException("Another Vintage Story session is running.");
            file.setLength(0);
            file.writeUTF(profile);
            return new GameSession(file, lock);
        } catch (IOException | RuntimeException failure) {
            file.close();
            throw failure;
        }
    }

    @Override public void close() throws IOException {
        try { lock.release(); } finally { file.close(); }
    }
}
