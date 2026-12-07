package git.artdeell.dnbootstrap;

import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.view.View;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.ScrollView;
import android.widget.LinearLayout;
import android.widget.TextView;

import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.contract.ActivityResultContracts;
import androidx.appcompat.app.AppCompatActivity;

import git.artdeell.dnbootstrap.assets.AppDirs;
import java.io.IOException;
import java.io.OutputStream;
import java.util.zip.ZipOutputStream;

public final class DiagnosticsActivity extends AppCompatActivity {
    private AppDirs dirs;
    private Button export;
    private TextView message;
    private TextView progress;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        setTitle("Game diagnostics");
        dirs = AppDirs.fromIntent(this, getIntent());
        ActivityResultLauncher<String> destination = registerForActivityResult(
                new ActivityResultContracts.CreateDocument("application/zip"), this::exportTo);
        int pad = Math.round(20 * getResources().getDisplayMetrics().density);
        LinearLayout column = new LinearLayout(this);
        column.setOrientation(LinearLayout.VERTICAL);
        column.setPadding(pad, pad, pad, pad);
        message = new TextView(this);
        message.setText("The report includes frame and GPU timing, thread CPU use, chunk uploads, garbage collection, "
                + "thermal status, graphics messages and startup "
                + "errors for the " + dirs.profile + " profile. Play for at least a minute before exporting. "
                + "Save the report before starting another session.");
        column.addView(message);
        export = new Button(this);
        export.setText("Save diagnostic ZIP");
        export.setOnClickListener(v -> destination.launch("VintagePort-" + dirs.profile + "-diagnostics.zip"));
        column.addView(export);
        progress = new TextView(this);
        progress.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        column.addView(progress);
        if (!dirs.isPreview()) {
            CheckBox heap = new CheckBox(this);
            heap.setText("Measure heap size on the next Stable 1.22.7 launch only. This test may cause stutters.");
            var settings = getSharedPreferences("launcher", MODE_PRIVATE);
            heap.setChecked(settings.getBoolean(AppDirs.EXTRA_HEAP_SAMPLE, false));
            heap.setOnCheckedChangeListener((button, enabled) ->
                    settings.edit().putBoolean(AppDirs.EXTRA_HEAP_SAMPLE, enabled).apply());
            column.addView(heap);
        }
        ScrollView scroll = new ScrollView(this);
        scroll.addView(column);
        setContentView(scroll);
    }

    private void exportTo(Uri destination) {
        if (destination == null) return;
        export.setEnabled(false);
        progress.setText("Saving…");
        new Thread(() -> {
            String result;
            try (OutputStream raw = getContentResolver().openOutputStream(destination, "wt")) {
                if (raw == null) throw new IOException("Could not open the selected file");
                try (ZipOutputStream zip = new ZipOutputStream(raw)) {
                    String version = getPackageManager().getPackageInfo(getPackageName(), 0).versionName;
                    String device = "VintagePort " + version + "\nProfile " + dirs.profile
                            + "\nDevice " + Build.MANUFACTURER + " " + Build.MODEL
                            + "\nAndroid " + Build.VERSION.RELEASE + " (API " + Build.VERSION.SDK_INT + ")\n"
                            + "ABIs " + android.text.TextUtils.join(", ", Build.SUPPORTED_ABIS) + "\n";
                    GraphicsReport.write(zip, dirs.home, dirs.getGameDirectory(), device);
                }
                result = "Diagnostic ZIP saved.";
            } catch (Exception e) {
                result = "Could not save the report. " + e.getMessage();
            }
            String status = result;
            runOnUiThread(() -> {
                if (isDestroyed()) return;
                export.setEnabled(true);
                progress.setText(status);
            });
        }, "vintageport-diagnostics").start();
    }
}
