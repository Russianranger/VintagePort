package git.artdeell.dnbootstrap.assets;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

import org.apache.commons.io.FileUtils;

/** Inspect metadata shipped inside the Linux client, independently of the download filename. */
public final class GameBuild {
    private static final Pattern MARKER = Pattern.compile("version-([0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.\\-]+)?)\\.txt");
    public static final String TOUCH_BUILD = "1.22.7";

    private GameBuild() {}

    public static String version(File game) throws IOException {
        File[] markers = new File(game, "assets").listFiles((dir, name) -> MARKER.matcher(name).matches());
        if (markers == null || markers.length != 1 || !markers[0].isFile()) {
            throw new IOException("Expected a single Vintage Story version marker in the client's assets.");
        }
        Matcher match = MARKER.matcher(markers[0].getName());
        if (!match.matches()) throw new IOException("Unreadable game version.");
        return match.group(1);
    }

    public static String inspect(File game, boolean preview) throws IOException {
        for (String path : new String[] {"Vintagestory.desktop", "Vintagestory.dll", "VintagestoryAPI.dll", "Mods/VSEssentials.dll", "Vintagestory.runtimeconfig.json"}) {
            if (!new File(game, path).isFile()) throw new IOException("Select the full Linux client archive. Missing " + path + ".");
        }
        if (!new File(game, "assets/game/shaders").isDirectory()) throw new IOException("The client archive is missing game shaders.");
        String version = version(game);
        if (preview != version.contains("-")) {
            throw new IOException(version + " belongs in the " + (preview ? "Stable" : "Preview") + " profile. Switch profiles to import it.");
        }
        try {
            String json = FileUtils.readFileToString(new File(game, "Vintagestory.runtimeconfig.json"), StandardCharsets.UTF_8);
            JSONObject runtime = new JSONObject(json).getJSONObject("runtimeOptions").getJSONObject("framework");
            if (!"Microsoft.NETCore.App".equals(runtime.getString("name")) || !"10.0.0".equals(runtime.getString("version"))) {
                throw new IOException("This client requests " + runtime + ". The port bundles Microsoft.NETCore.App 10.0.0.");
            }
        } catch (JSONException error) {
            throw new IOException("The client runtime requirements could not be read.", error);
        }
        return version;
    }
}
