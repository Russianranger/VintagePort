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
                + "VintagePort threads top=42/game/58.8\nVintagePort frames renderTid=42 gpuFenceSamples=46\n"
                + "VintagePort detail handbook=close paused=0 dispatchUs=1700\nVintagePort phases gameFrames=525\n"
                + "VintagePort simulation ticks=300 totalUs=8123\nVintagePort device gcPauseMaxUs=291\n"
                + "VintagePort detail token=secret\nVintagePort phases password=secret\nVintagePort simulation username=secret\n"
                + "VintagePort handbook event=open frameUs=75000\nVintagePort handbook token=secret\n"
                + "VintagePort terrain opaqueUs=34515\nVintagePort terrain password=secret\n"
                + "VintagePort present slowIndices=1600\nVintagePort present useruid=secret\n"
                + "VintagePort gc heapBytes=-1 heapReadUs=-1 counterReadUs=28\n"
                + "VintagePort gc pauseUs=3800\nVintagePort chunks maxUploadUs=3250\n"
                + "VintagePort drops two-sided\nVintagePort render skipping inactive uniforms\n"
                + "VintagePort startup failed stage=client error=TypeInitializationException site=LoggerBase..cctor\n"
                + "VintagePort threads password=secret\nVintagePort gc useruid=secret\n"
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
                    "gpuTailMs=unavailable", "direct=15", "active cached", "42/game/58.8", "renderTid=42", "gpuFenceSamples=46",
                    "handbook=close paused=0 dispatchUs=1700", "gameFrames=525", "ticks=300 totalUs=8123", "gcPauseMaxUs=291",
                    "event=open frameUs=75000", "opaqueUs=34515", "slowIndices=1600", "heapReadUs=-1 counterReadUs=28",
                    "site=LoggerBase..cctor", "pauseUs=3800", "maxUploadUs=3250", "drops two-sided", "skipping inactive uniforms"}) assertTrue(value, stats.contains(value));
            assertFalse(stats.contains("secret"));
            assertFalse(stats.contains("unrelated"));
            assertFalse(stats.contains("user note"));
        }
    }

    @Test public void longReportsKeepWholeSamplesAndFilterBothSidesOfTheCut() throws Exception {
        File home = files.newFolder(), game = files.newFolder(), report = files.newFile();
        String head = "VintagePort mesh accounting active generated\n";
        String tail = "VintagePort frames swapHitches=17\n";
        String log = head + "VintagePort threads secret" + "x".repeat(2_150_000)
                + " token=hidden VintagePort gc secret\n" + tail;
        Files.write(new File(home, "vintageport-runtime.log").toPath(), log.getBytes(StandardCharsets.UTF_8));
        try (ZipOutputStream zip = new ZipOutputStream(new FileOutputStream(report))) {
            GraphicsReport.write(zip, home, game, "test");
        }
        try (ZipFile zip = new ZipFile(report)) {
            for (String name : new String[]{"vintageport-runtime.log", "performance.txt"}) {
                try (InputStream in = zip.getInputStream(zip.getEntry(name))) {
                    String data = new String(in.readAllBytes(), StandardCharsets.UTF_8);
                    assertTrue(data.contains(head + "[middle of log omitted]\n" + tail));
                    assertFalse(data.contains("secret"));
                }
            }
        }
    }

    @Test public void includesActualClientAndServerCrashNamesAndStartupProgress() throws Exception {
        File home = files.newFolder(), game = files.newFolder(), report = files.newFile();
        File logs = new File(home, ".config/VintagestoryData/Logs");
        assertTrue(logs.mkdirs());
        for (String name : new String[]{"client-crash.log", "server-crash.log", "client-crash.txt"}) {
            Files.write(new File(logs, name).toPath(),
                    "Critical error occurred\nSystem.Exception: token=secret\n".getBytes(StandardCharsets.UTF_8));
        }
        Files.write(new File(home, "vintageport-runtime.log").toPath(),
                ("[TouchController] Starting Vintage Story through the integrated bootstrap\n"
                        + "[Client Notification] Client logger started.\n").getBytes(StandardCharsets.UTF_8));
        try (ZipOutputStream zip = new ZipOutputStream(new FileOutputStream(report))) {
            GraphicsReport.write(zip, home, game, "test");
        }
        try (ZipFile zip = new ZipFile(report)) {
            for (String name : new String[]{"client-crash.log", "server-crash.log", "client-crash.txt"}) {
                try (InputStream in = zip.getInputStream(zip.getEntry(name))) {
                    assertEquals("Critical error occurred\n", new String(in.readAllBytes(), StandardCharsets.UTF_8));
                }
            }
            try (InputStream in = zip.getInputStream(zip.getEntry("vintageport-runtime.log"))) {
                String data = new String(in.readAllBytes(), StandardCharsets.UTF_8);
                assertTrue(data.contains("Starting Vintage Story"));
                assertTrue(data.contains("Client logger started."));
            }
            try (InputStream in = zip.getInputStream(zip.getEntry("device.txt"))) {
                String index = new String(in.readAllBytes(), StandardCharsets.UTF_8);
                assertTrue(index.contains("bytes, modified "));
                assertTrue(index.contains(" UTC"));
            }
        }
    }
}
