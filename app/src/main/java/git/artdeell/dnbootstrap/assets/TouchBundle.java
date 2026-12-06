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
    private static final String[][] FILES = {
            {"TouchController.dll", "ba73340b2e379e9242931dcd04dec27b65d8851737cdee2e7268a2a37071b640"},
            {"Mods/TouchController.dll", "ba73340b2e379e9242931dcd04dec27b65d8851737cdee2e7268a2a37071b640"},
            {"TouchController.VintagestoryLib.dll", "066e09248a661803c2b92a357d64169776236fc056aae086b46aaec382fbd96e"},
            {"TouchController.deps.json", "19a53c69d7bd6f86e6b6e1c62f8a5d9b7314ec6f0383964b6366505c0cdc3e6f"},
            {"VintagePort.Mesh.dll", "adeacab1d39215549b38afeeec63083ada445920f37518d5059fcc8bec373a76"}
    };

    /** Returns the first stale entry, or null if all installed files match the APK. */
    public static String changedFile(File game) throws IOException {
        MessageDigest digest;
        try {
            digest = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException impossible) {
            throw new AssertionError(impossible);
        }
        byte[] buffer = new byte[65536];
        File root = game.getCanonicalFile();
        for (String[] entry : FILES) {
            String name = entry[0];
            File file = new File(root, name);
            if (!file.isFile() || file.length() > 8 * 1024 * 1024 || !file.equals(file.getCanonicalFile())) return name;
            try (FileInputStream in = new FileInputStream(file)) {
                int count;
                while ((count = in.read(buffer)) != -1) digest.update(buffer, 0, count);
            }
            String expected = entry[1];
            byte[] bytes = digest.digest();
            for (int i = 0; i < bytes.length; i++) {
                if (Character.forDigit((bytes[i] & 255) >>> 4, 16) != expected.charAt(2 * i) ||
                        Character.forDigit(bytes[i] & 15, 16) != expected.charAt(2 * i + 1)) return name;
            }
        }
        return null;
    }
}
