package git.artdeell.dnbootstrap;

import static org.junit.Assert.*;

import java.io.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.zip.*;

import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class GraphicsReportTest {
    @Rule public final TemporaryFolder files = new TemporaryFolder();

    @Test public void performanceReportOnlyIncludesFilteredTelemetry() throws Exception {
        File home = files.newFolder(), game = files.newFolder(), report = files.newFile();
        String log = "VintagePort performance mode=on\nVintagePort device cpuPct=201.5 thermalStatus=2\n"
                + "VintagePort frames fps=59.60 gpuTailMs=unavailable\nVintagePort draws cumulative batches direct=15\n"
                + "VintagePort mesh accounting active cached\nVintagePort frames token=secret\n"
                + "VintagePort device username=secret\nVintagePort device https://secret\n"
                + "VintagePort renderer unrelated message\nuser note\n";
        Files.write(new File(home, "vintageport-runtime.log").toPath(), log.getBytes(StandardCharsets.UTF_8));
        try (ZipOutputStream zip = new ZipOutputStream(new FileOutputStream(report))) {
            GraphicsReport.write(zip, home, game, "test");
        }
        try (ZipFile zip = new ZipFile(report);
             InputStream in = zip.getInputStream(zip.getEntry("performance.txt"))) {
            String stats = new String(in.readAllBytes(), StandardCharsets.UTF_8);
            for (String value : new String[] {"mode=on", "cpuPct=201.5", "thermalStatus=2", "fps=59.60",
                    "gpuTailMs=unavailable", "direct=15", "active cached"}) assertTrue(value, stats.contains(value));
            assertFalse(stats.contains("secret"));
            assertFalse(stats.contains("unrelated"));
            assertFalse(stats.contains("user note"));
        }
    }
}
