package git.artdeell.dnbootstrap;

import git.artdeell.dnbootstrap.assets.GameBuild;
import git.artdeell.dnbootstrap.assets.ShaderCompatibility;
import git.artdeell.dnbootstrap.assets.TouchBundle;
import java.io.File;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Date;
import java.util.List;
import java.util.Locale;
import java.util.TimeZone;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;

/** A bounded, offline export. Game settings can contain account credentials, so only
 * rendering, startup and error messages from the known log files enter the report. */
final class GraphicsReport {
    private static final int SAMPLE = 256 * 1024;

    static void write(ZipOutputStream zip, File home, File game, String summary) throws IOException {
        File logs = new File(home, ".config/VintagestoryData/Logs");
        List<String> markers = new ArrayList<>();
        File[] versions = new File(game, "assets").listFiles((d, n) -> n.matches("version-[0-9][0-9A-Za-z.\\-]*\\.txt"));
        if (versions != null) for (File file : versions) markers.add(file.getName());
        Collections.sort(markers);
        StringBuilder index = new StringBuilder(summary).append("Game version markers ").append(markers).append('\n');
        if (markers.contains("version-" + GameBuild.TOUCH_BUILD + ".txt")) {
            try {
                String changed = TouchBundle.changedFile(game);
                index.append("VintagePort renderer and bootstrap — ")
                        .append(changed == null ? "match APK" : "missing or changed " + changed).append('\n');
            } catch (IOException failure) {
                index.append("VintagePort renderer verification unavailable\n");
            }
        }
        StringBuilder performance = new StringBuilder(
                "Swap intervals include game work and pacing. CPU 100% means one busy core.\n"
                + "Thermal status -1 unavailable, 0 none, 1 light, 2 moderate, 3 severe, 4 critical, 5 emergency, 6 shutdown.\n"
                + "Uptime is monotonic milliseconds. Match overlapping intervals across sample types.\n"
                + "Threads show up to six TIDs/roles/CPU percentages present in both snapshots. Match renderTid in frames.\n"
                + "renderCpuMs is CPU time over the interval. GPU fence lower/upper values bound the time from submission to completion.\n"
                + "phases sums managed wall time in microseconds outside SwapBuffers. detail highlights long intervals and handbook transitions.\n"
                + "dispatchUs includes input. setupUs includes game waits. updateUs includes the client tick. simulation is concurrent server work.\n"
                + "Device gcPauseUs measures time managed threads were fully stopped. gcPauseMaxEndMs is uptime at the longest stop's end.\n"
                + "GC heapBytes and heapReadUs are -1 unless the one-launch heap test was requested. counterReadUs times the other counters.\n"
                + "Allocation, collection and pause counters are deltas. terrainSavedMiB is cumulative. -1 means unavailable.\n"
                + "Handbook frameUs includes presentation. readFrames excludes transitions. Allocation includes other render-thread work through close.\n"
                + "Terrain totals measure CPU-side wall time, including waits. maxPass is zero-based in the order of the six pass fields.\n"
                + "Present groups the frames record by swap duration (slow >8 ms). Indices exclude fallback batches and unhooked draws.\n"
                + "Chunk upload, sort and batch times are microseconds. Batches include sorting and uploads. Peaks are per interval.\n");
        File[] files = {
                new File(game, ShaderCompatibility.REPORT_NAME), new File(home, "vintageport-runtime.log"),
                new File(logs, "client-main.log"),
                new File(logs, "client-debug.log"), new File(logs, "client-crash.txt"),
                new File(logs, "client-crash.log"), new File(logs, "server-main.log"),
                new File(logs, "server-crash.log")
        };
        // A failure before ClientLogger opens leaves game logs from the previous run.
        SimpleDateFormat modified = new SimpleDateFormat("yyyy-MM-dd HH:mm:ss 'UTC'", Locale.ROOT);
        modified.setTimeZone(TimeZone.getTimeZone("UTC"));
        for (File file : files) {
            if (!file.isFile()) continue;
            index.append(file.getName()).append(" — ").append(file.length()).append(" bytes, modified ")
                    .append(modified.format(new Date(file.lastModified()))).append('\n');
            String contents = extract(file);
            put(zip, file.getName(), contents);
            if (file.getName().equals("vintageport-runtime.log")) {
                for (String line : contents.split("\n")) {
                    if (line.startsWith("VintagePort frames ") || line.startsWith("VintagePort device ")
                            || line.startsWith("VintagePort draws ") || line.startsWith("VintagePort mesh ")
                            || line.startsWith("VintagePort threads ") || line.startsWith("VintagePort gc ")
                            || line.startsWith("VintagePort phases ") || line.startsWith("VintagePort detail ")
                            || line.startsWith("VintagePort simulation ") || line.startsWith("VintagePort handbook ")
                            || line.startsWith("VintagePort terrain ") || line.startsWith("VintagePort present ")
                            || line.startsWith("VintagePort chunks ") || line.startsWith("VintagePort drops ")
                            || line.startsWith("VintagePort render ") || line.startsWith("VintagePort performance ")
                            || line.startsWith("VintagePort startup ") || line.startsWith("[middle of log omitted]"))
                        performance.append(line).append('\n');
                }
            }
        }
        put(zip, "performance.txt", performance.toString());
        put(zip, "device.txt", index.toString());
    }

    private static String extract(File file) throws IOException {
        StringBuilder result = new StringBuilder();
        try (RandomAccessFile input = new RandomAccessFile(file, "r")) {
            long length = input.length();
            int tail = file.getName().equals("vintageport-runtime.log") ? 7 * SAMPLE : SAMPLE;
            if (length <= SAMPLE + tail) {
                sample(input, (int) length, result, false, false);
            } else {
                // Never split a frame record or apply the privacy filter to a partial line.
                sample(input, SAMPLE, result, false, true);
                result.append("[middle of log omitted]\n");
                input.seek(length - tail);
                sample(input, tail, result, true, false);
            }
        }
        if (result.length() == 0) return "No matching graphics or startup messages in this log.\n";
        return result.toString();
    }

    private static void sample(RandomAccessFile input, int bytes, StringBuilder result,
                               boolean trimStart, boolean trimEnd) throws IOException {
        byte[] chunk = new byte[bytes];
        input.readFully(chunk);
        String text = new String(chunk, StandardCharsets.UTF_8);
        int start = trimStart ? text.indexOf('\n') + 1 : 0;
        int end = trimEnd ? text.lastIndexOf('\n') + 1 : text.length();
        if ((trimStart && start == 0) || start >= end) return;
        for (String line : text.substring(start, end).split("\\r?\\n")) {
            String s = line.toLowerCase(Locale.ROOT);
            if (s.contains("token") || s.contains("password") || s.contains("sessionid") || s.contains("useruid")
                    || s.contains("authorization") || s.contains("login") || s.contains("username")
                    || s.contains("http://") || s.contains("https://") || s.contains("@")) continue;
            if (s.contains("shader") || s.contains("renderer") || s.contains("opengl") || s.contains("vulkan")
                    || s.contains("texture atlas") || s.contains("framebuffer") || s.contains("adreno")
                    || s.contains("graphics") || s.contains("[error]") || s.contains("[fatal]")
                    || s.contains("exception") || s.contains("hostfxr") || s.contains("vintageport")
                    || s.startsWith("[touchcontroller] starting vintage story") || s.contains("client logger started")
                    || s.contains("critical error occurred") || s.contains("crashreport failed")
                    || s.contains("version:") || s.contains("[warning]") || s.contains("failed to"))
                result.append(line, 0, Math.min(2048, line.length())).append('\n');
        }
    }

    private static void put(ZipOutputStream zip, String name, String contents) throws IOException {
        zip.putNextEntry(new ZipEntry(name));
        zip.write(contents.getBytes(StandardCharsets.UTF_8));
        zip.closeEntry();
    }
}
