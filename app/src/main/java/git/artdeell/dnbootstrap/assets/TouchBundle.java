package git.artdeell.dnbootstrap.assets;

import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;

/** Checks the shipped 1.22.7 assemblies on the setup worker, before the game process starts. */
public final class TouchBundle {
    private TouchBundle() {}

    // Pinned to the output of tools/TouchOverlayPatch. The old bootstrap could replace the
    // renderer with a valid settings-only DLL while leaving the installation marker intact.
    private static final String BOOTSTRAP = "341b912a053618b2647b8bd6ddc3ed302c288967c73c7a0015c174f90f9c6a7c";
    private static final String RENDERER = "f602f5434572a24a72f7682e37c7bb822aea3b2275879f3251f5cf8bbf44a3d9";
    private static final String[] FILES = {
            "TouchController.dll", "Mods/TouchController.dll", "TouchController.VintagestoryLib.dll"
    };

    /** Returns the first stale entry, or null if all three installed files match the APK. */
    public static String changedFile(File game) throws IOException {
        MessageDigest digest;
        try {
            digest = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException impossible) {
            throw new AssertionError(impossible);
        }
        byte[] buffer = new byte[65536];
        File root = game.getCanonicalFile();
        for (String name : FILES) {
            File file = new File(root, name);
            if (!file.isFile() || file.length() > 8 * 1024 * 1024 || !file.equals(file.getCanonicalFile())) return name;
            try (FileInputStream in = new FileInputStream(file)) {
                int count;
                while ((count = in.read(buffer)) != -1) digest.update(buffer, 0, count);
            }
            String expected = name.equals("TouchController.VintagestoryLib.dll") ? RENDERER : BOOTSTRAP;
            byte[] bytes = digest.digest();
            for (int i = 0; i < bytes.length; i++) {
                if (Character.forDigit((bytes[i] & 255) >>> 4, 16) != expected.charAt(2 * i) ||
                        Character.forDigit(bytes[i] & 15, 16) != expected.charAt(2 * i + 1)) return name;
            }
        }
        return null;
    }
}
