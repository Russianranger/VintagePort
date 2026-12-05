package git.artdeell.dnbootstrap.mods;

import org.json.JSONObject;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

/** Run with ./gradlew :app:testDebugUnitTest --tests '*ModStoreTest'. */
public class ModStoreTest {
    @Rule public TemporaryFolder files = new TemporaryFolder();

    @Test public void disabledModStaysDisabledOnReplacementAndAcrossReopens() throws Exception {
        File stableHome = new File(files.getRoot(), "home");
        File previewHome = new File(files.getRoot(), "profiles/preview/home");
        File settings = new File(stableHome, ".config/VintagestoryData/clientsettings.json");
        Files.createDirectories(settings.getParentFile().toPath());
        Files.write(settings.toPath(), ("{\"intSettings\":{\"viewDistance\":96},"
                + "\"stringListSettings\":{\"disabledMods\":[\"neighbor@2.0\"]}}").getBytes(StandardCharsets.UTF_8));

        ModStore stable = new ModStore(stableHome);
        ModStore preview = new ModStore(previewHome);
        stable.install(packageFor("1.0"), null);
        stable.setEnabled(stable.list().get(0), false);
        assertFalse(new ModStore(stableHome).list().get(0).enabled);
        assertTrue(preview.list().isEmpty());

        preview.install(packageFor("1.0"), null);
        ModStore.ExistingMod duplicate = assertThrows(ModStore.ExistingMod.class,
                () -> stable.install(packageFor("1.1"), null));
        assertEquals("1.0", stable.list().get(0).version);
        stable.install(packageFor("1.1"), duplicate.installed);
        ModStore.Mod updated = new ModStore(stableHome).list().get(0);
        assertEquals("1.1", updated.version);
        assertFalse(updated.enabled);

        JSONObject config = new JSONObject(new String(Files.readAllBytes(settings.toPath()), StandardCharsets.UTF_8));
        assertEquals(96, config.getJSONObject("intSettings").getInt("viewDistance"));
        String disabled = config.getJSONObject("stringListSettings").getJSONArray("disabledMods").toString();
        assertTrue(disabled.contains("\"neighbor@2.0\""));
        assertTrue(disabled.contains("\"sample@1.1\""));
        ModStore.Mod previewMod = new ModStore(previewHome).list().get(0);
        assertEquals("1.0", previewMod.version);
        assertTrue(previewMod.enabled);

        stable.setEnabled(updated, true);
        assertTrue(new ModStore(stableHome).list().get(0).enabled);
    }

    private static ByteArrayInputStream packageFor(String version) throws Exception {
        JSONObject manifest = new JSONObject().put("Type", 1).put("Name", "Sample")
                .put("ModID", "sample").put("Version", version);
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        try (ZipOutputStream zip = new ZipOutputStream(bytes)) {
            zip.putNextEntry(new ZipEntry("modinfo.json"));
            zip.write(manifest.toString().getBytes(StandardCharsets.UTF_8));
            zip.closeEntry();
        }
        return new ByteArrayInputStream(bytes.toByteArray());
    }
}
