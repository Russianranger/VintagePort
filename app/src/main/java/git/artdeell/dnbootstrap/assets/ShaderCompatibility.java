package git.artdeell.dnbootstrap.assets;

import java.io.DataInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Arrays;

/** Patches only recognized vanilla imports. The launcher holds the profile lock during this call. */
public final class ShaderCompatibility {
    private ShaderCompatibility() {}

    public static final String REPORT_NAME = "vintageport-shaders.txt";

    // Path followed by pairs of original and patched SHA-256. The source is checked
    // before the atomic replacement and the result is identifiable on later game launches.
    private static final String[][] PASSES = {
        {"game/shaders/sky.fsh",
                "180bf383f3a9dc809374953a6040225fb7a897e756f4203591a0071dd76cb33a",
                "0d96e4eea048d5577fb6582806c3c5c11eb036bb7a67915980838fb3d00dd151",
                "911a0b42b3ac9c40668a8e342ce9362df2b48cc27c8b5c2f7eab579baf85b933",
                "db8ac4f0fdee59a07860e72934458a01b9000e717b74ab760cbd4ccb00bbdcae"},
        {"game/shaders/nightsky.fsh",
                "d822f4787d6555f47f29e42830f15082775af45fc0eb466296bf6c1a649eaff8",
                "14033b5b5e5140c35c30d4f1854986fbafe985454b8964b36a899f45f7ddfece"},
        {"game/shaders/blockhighlights.fsh",
                "172178d3f32a0bfcdcbf24987e197d69e551ff902ca2b77f90b9969c1b8adf88",
                "1d0d18048113d2672d15ec5d408461d82edfd959d9468ef29fd205ceb154b1d7"},
        {"game/shaders/cloudmap.fsh",
                "be42585ade68c57c1a3ff7e23687ac33b64e69d36b9af225a1716c105f4ce0a7",
                "379cd78d7d4e4cd16a12dc80c811ae21797c944c9780a9b38f54478d7bdb91f6"},
        {"game/shaders/clouds.fsh",
                "424ecb7db7ce7bac5d652d7cda85254aab0a60cb69fe672483b07da22ce9d3ee",
                "68ab05f61c9a2d8fad32cde6b3df72a1c8d4926414e566da909f8dcfba6aea74"},
        {"game/shaders/celestialobject.fsh",
                "eba0b964b78829e973a722e4245dbeb685ee87cdeefeb62e2a411a0d7d07d6bb",
                "f1ae5c24336f9e416e87e212195288cce0b0311c3b444f981bf4ead4e7a8bfa0",
                "5f568e2d6f16de96552fb0b6876272d0955c2807e7ed97067013f70fd63f2ada",
                "0ad93a37a96945a04a0fdc73df7cf72ca896f6b303970bd3c7112e7881c0372a"},
        {"survival/shaders/rift.fsh",
                "791227e566011c6bd2f11116c7da3a613b60c49aca6cc6ba638d4c07bc7f69b7",
                "c4646d35efca0f03e0df66d3edbf55f28f30ae761df4677c4fc7e32c731655b9"},
        {"game/shaders/aurora.fsh",
                "2304e6d8f4c3d20f1cc6ab0e6da9910eef0dcf3175ac53f912687bbf3741da1c",
                "9a8e9bfac6493b5d36b02ef09f9440d8fd4375c512fffae150189304404a3c74"},
        {"survival/shaders/machinegear.fsh",
                "96f9fe5c63b71a7eaa8717451cb26f53465b1142426f685ca6f72ddc303ff7e5",
                "6808a65537da210367cec3450963002a172536dc33d63543890122e4ba56ba71"},
    };

    public static int apply(File gameDirectory, String version) throws IOException {
        File assets = new File(gameDirectory.getCanonicalFile(), "assets");
        StringBuilder report = new StringBuilder("VintagePort shader profile ").append(version).append('\n');
        int changed = 0;
        for (String[] pass : PASSES) {
            File file = new File(assets, pass[0]);
            byte[] bytes = readSmallFile(file);
            String status = "no matching patch; using installed shader";
            if (bytes == null) {
                status = "file absent, oversized or symlinked; skipped";
            } else {
                String digest = sha256(bytes);
                for (int i = 1; i < pass.length; i += 2) {
                    if (pass[i].equals(digest)) {
                        byte[] patched = patch(file.getName(), new String(bytes, StandardCharsets.UTF_8));
                        if (!pass[i + 1].equals(sha256(patched))) {
                            throw new IOException("Unexpected shader patch result: " + pass[0]);
                        }
                        replaceAtomically(file, patched);
                        changed++;
                        status = "compatibility patch present";
                        break;
                    }
                    if (pass[i + 1].equals(digest)) {
                        status = "compatibility patch present";
                        break;
                    }
                }
            }
            report.append("VintagePort shader ").append(pass[0]).append(" - ").append(status).append('\n');
        }
        File reportFile = new File(gameDirectory.getCanonicalFile(), REPORT_NAME);
        byte[] summary = report.toString().getBytes(StandardCharsets.UTF_8);
        if (!Arrays.equals(summary, readSmallFile(reportFile))) replaceAtomically(reportFile, summary);
        return changed;
    }

    private static byte[] readSmallFile(File file) throws IOException {
        long size = file.length();
        if (!file.isFile() || size > 16384 || !file.equals(file.getCanonicalFile())) return null;
        byte[] bytes = new byte[(int) size];
        try (DataInputStream input = new DataInputStream(new FileInputStream(file))) {
            input.readFully(bytes);
        }
        return bytes;
    }

    private static byte[] patch(String filename, String source) {
        // These effects include the common fog functions but never produce shadow-map coordinates.
        // Remove the unused fragment interface before LTW translates the two stages independently.
        // Stable aurora and machinegear also sampled unwritten coordinates. The preview uses fog
        // alone for those two effects, so backport that behavior to their known stable versions.
        String newline = source.contains("\r\n") ? "\r\n" : "\n";
        String include = "#include fogandlight.fsh";
        source = source.replace(include, "#undef SHADOWQUALITY" + newline + "#define SHADOWQUALITY 0"
                + newline + include);
        if (filename.equals("nightsky.fsh")) {
            source = source.replace("in float worldPosY;", "")
                    .replace("out vec4 outColor;", "layout(location = 0) out vec4 outColor;");
        } else if (filename.equals("celestialobject.fsh")) {
            // Celestial objects have no view-space normal or depth. Use the preview's G-buffer
            // sentinel instead of passing undefined vertex outputs on stable.
            source = source.replace("in vec4 fragPosition;", "").replace("in vec4 gnormal;", "")
                    .replace("vec4(fragPosition.xyz, fogAmount + glowLevel)", "vec4(0, 0, 0, 1)")
                    .replace("vec4(gnormal.xyz, 0)", "vec4(0)");
        }
        return source.getBytes(StandardCharsets.UTF_8);
    }

    private static void replaceAtomically(File file, byte[] contents) throws IOException {
        File temp = File.createTempFile("vs-shader-", ".tmp", file.getParentFile());
        try {
            try (FileOutputStream output = new FileOutputStream(temp)) {
                output.write(contents);
                output.getFD().sync();
            }
            if (!temp.renameTo(file)) throw new IOException("Could not update " + file);
        } finally {
            if (temp.exists()) temp.delete();
        }
    }

    private static String sha256(byte[] data) {
        try {
            byte[] bytes = MessageDigest.getInstance("SHA-256").digest(data);
            char[] hex = "0123456789abcdef".toCharArray();
            StringBuilder result = new StringBuilder(bytes.length * 2);
            for (byte b : bytes) result.append(hex[(b & 0xff) >>> 4]).append(hex[b & 0xf]);
            return result.toString();
        } catch (NoSuchAlgorithmException e) {
            throw new AssertionError(e);
        }
    }
}
