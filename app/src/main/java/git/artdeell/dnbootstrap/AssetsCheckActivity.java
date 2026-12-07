package git.artdeell.dnbootstrap;

import android.util.Log;
import android.content.Context;
import git.artdeell.dnbootstrap.assets.GameSession;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.widget.CheckBox;
import android.widget.ProgressBar;
import android.widget.RadioGroup;
import android.widget.TextView;

import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.contract.ActivityResultContracts;
import androidx.appcompat.app.AlertDialog;
import androidx.appcompat.app.AppCompatActivity;

import java.io.File;
import java.io.IOException;

import git.artdeell.dnbootstrap.assets.AppDirs;
import git.artdeell.dnbootstrap.assets.AssetsExtractor;
import git.artdeell.dnbootstrap.assets.GameBuild;
import git.artdeell.dnbootstrap.io.IOUtil;

public class AssetsCheckActivity extends AppCompatActivity {
    // Keep one transfer alive through configuration changes, with no retained Activity.
    private static class Transfer {
        final AppDirs dirs;
        final boolean play;
        volatile long total = -1;
        volatile long read;
        volatile boolean done;
        volatile String error;
        Transfer(AppDirs dirs, boolean play) { this.dirs = dirs; this.play = play; }
    }

    private static Transfer transfer;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final Runnable tick = this::refresh;
    private AppDirs dirs;
    private CheckBox twoSided, deviceGles, performance, draws;
    private String pickerProfile;
    private ActivityResultLauncher<String[]> picker;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        setContentView(R.layout.activity_assets_check);
        dirs = transfer == null ? AppDirs.active(this) : transfer.dirs;
        pickerProfile = state == null ? null : state.getString("pickerProfile");
        picker = registerForActivityResult(new ActivityResultContracts.OpenDocument(), uri -> {
            if (uri == null) return;
            AppDirs target = new AppDirs(getFilesDir(), pickerProfile);
            if (target.isGameInstalled()) {
                new AlertDialog.Builder(this).setTitle("Replace installed game files?")
                        .setMessage("Your worlds, settings and imported mods will be kept in this profile.")
                        .setNegativeButton(android.R.string.cancel, null)
                        .setPositiveButton("Import", (dialog, which) -> start(target, uri)).show();
            } else start(target, uri);
        });
        performance = graphicsOption(R.id.performance_mode, AppDirs.EXTRA_PERFORMANCE, true);
        twoSided = graphicsOption(R.id.two_sided_blocks, AppDirs.EXTRA_TWO_SIDED, true);
        deviceGles = graphicsOption(R.id.device_gles, AppDirs.EXTRA_DEVICE_GLES, false);
        draws = graphicsOption(R.id.terrain_draws, AppDirs.EXTRA_DRAWS, true);
        performance.setOnClickListener(v -> updateDrawOption());
        deviceGles.setOnClickListener(v -> updateDrawOption());
        updateDrawOption();
        RadioGroup profiles = findViewById(R.id.profiles);
        profiles.check(dirs.isPreview() ? R.id.preview_profile : R.id.stable_profile);
        profiles.setOnCheckedChangeListener((group, id) -> {
            dirs = new AppDirs(getFilesDir(), id == R.id.preview_profile ? AppDirs.PREVIEW : AppDirs.STABLE);
            dirs.select(this);
            refresh();
        });
        findViewById(R.id.select_game_data_btn).setOnClickListener(v -> {
            pickerProfile = dirs.profile;
            picker.launch(new String[]{"*/*"});
        });
        findViewById(R.id.play_game).setOnClickListener(v -> start(dirs, null));
        findViewById(R.id.manage_mods).setOnClickListener(v -> open(ModManagerActivity.class));
        findViewById(R.id.controller_settings).setOnClickListener(v -> open(ControllerSettingsActivity.class));
        findViewById(R.id.diagnostics).setOnClickListener(v -> open(DiagnosticsActivity.class));
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        state.putString("pickerProfile", pickerProfile);
    }

    @Override protected void onResume() { super.onResume(); refresh(); }
    @Override protected void onPause() { handler.removeCallbacks(tick); super.onPause(); }

    private CheckBox graphicsOption(int id, String key, boolean defaultValue) {
        CheckBox option = findViewById(id);
        option.setChecked(getSharedPreferences("launcher", MODE_PRIVATE).getBoolean(key, defaultValue));
        option.setOnCheckedChangeListener((button, checked) ->
                getSharedPreferences("launcher", MODE_PRIVATE).edit().putBoolean(key, checked).apply());
        return option;
    }

    private void updateDrawOption() {
        draws.setEnabled(performance.isChecked() && !deviceGles.isChecked());
    }

    private void open(Class<?> screen) {
        Intent intent = new Intent(this, screen).putExtra(AppDirs.EXTRA_PROFILE, dirs.profile);
        // The game runs in its own process. Pass the selection made for this launch explicitly.
        if (screen == MainActivity.class) {
            // Rejoining a running game bypasses this path and keeps the one-shot test armed.
            var settings = getSharedPreferences("launcher", MODE_PRIVATE);
            if (!dirs.isPreview() && settings.getBoolean(AppDirs.EXTRA_HEAP_SAMPLE, false)) {
                try {
                    if (dirs.needsTouch()) {
                        intent.putExtra(AppDirs.EXTRA_HEAP_SAMPLE, true);
                        settings.edit().remove(AppDirs.EXTRA_HEAP_SAMPLE).apply();
                    }
                } catch (IOException ignored) { /* Leave the test armed for a supported launch. */ }
            }
            intent.putExtra(AppDirs.EXTRA_DRAWS, draws.isEnabled() && draws.isChecked());
            intent.putExtra(AppDirs.EXTRA_PERFORMANCE, !dirs.isPreview() && performance.isChecked());
            intent.putExtra(AppDirs.EXTRA_TWO_SIDED, twoSided.isChecked());
            intent.putExtra(AppDirs.EXTRA_DEVICE_GLES, !dirs.isPreview() && deviceGles.isChecked());
        }
        startActivity(intent);
    }

    private void start(AppDirs target, Uri archive) {
        if (transfer != null) return;
        if (archive == null) {
            try {
                String live = GameSession.runningProfile(getFilesDir());
                if (target.profile.equals(live)) {
                    startActivity(new Intent(this, MainActivity.class).putExtra(AppDirs.EXTRA_PROFILE, live)
                            .addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT));
                    return;
                }
                if (live != null) throw new IOException("Close the running " + live + " game before starting a different profile.");
            } catch (IOException failure) {
                new AlertDialog.Builder(this).setMessage(failure.getMessage()).setPositiveButton(android.R.string.ok, null).show();
                return;
            }
        }
        Transfer work = new Transfer(target, archive == null);
        transfer = work;
        Context context = getApplicationContext();
        new Thread(() -> {
            try {
                if (archive != null) work.total = IOUtil.getFileSize(context.getContentResolver(), archive);
                new AssetsExtractor(context, target).prepare(archive, bytes -> work.read += bytes);
            } catch (Exception failure) {
                Log.e("VintagePort", "Preparing " + target.profile, failure);
                work.error = failure.getMessage() != null ? failure.getMessage() : failure.toString();
            } finally { work.done = true; }
        }, "VintagePort setup").start();
        refresh();
    }

    private void refresh() {
        handler.removeCallbacks(tick);
        Transfer work = transfer;
        if (work != null && work.done) {
            transfer = null;
            if (work.error != null) new AlertDialog.Builder(this).setTitle("Game setup")
                    .setMessage(work.error).setPositiveButton(android.R.string.ok, null).show();
            else if (work.play) open(MainActivity.class);
            work = null;
        }
        boolean busy = work != null;
        int[] actions = { R.id.stable_profile, R.id.preview_profile, R.id.select_game_data_btn,
                R.id.manage_mods, R.id.controller_settings, R.id.diagnostics };
        for (int id : actions) findViewById(id).setEnabled(!busy);
        boolean installed = dirs.isGameInstalled();
        boolean recoverable = new File(dirs.base, "vs.previous").isDirectory();
        findViewById(R.id.play_game).setEnabled(!busy && (installed || recoverable));
        ProgressBar progress = findViewById(R.id.extraction_progress);
        progress.setVisibility(busy ? View.VISIBLE : View.GONE);
        TextView message = findViewById(R.id.assets_message);
        draws.setVisibility(View.GONE);
        performance.setVisibility(View.GONE);
        twoSided.setVisibility(View.GONE);
        deviceGles.setVisibility(View.GONE);
        if (busy) {
            progress.setIndeterminate(work.total <= 0);
            if (work.total > 0) progress.setProgress((int)Math.min(1000, work.read * 1000 / work.total));
            message.setText(work.play ? "Preparing game…" : "Importing game files…");
            handler.postDelayed(tick, 300);
            return;
        }
        String status = "Import the full Linux client .tar.gz from your Vintage Story account.";
        if (installed) {
            try {
                String version = GameBuild.version(dirs.getGameDirectory());
                status = "Vintage Story " + version;
                if (GameBuild.TOUCH_BUILD.equals(version)) {
                    draws.setVisibility(View.VISIBLE);
                    performance.setVisibility(View.VISIBLE);
                    twoSided.setVisibility(View.VISIBLE);
                    deviceGles.setVisibility(View.VISIBLE);
                }
            } catch (IOException failure) { status = failure.getMessage(); }
        } else if (recoverable) status = "Play to restore the previous installation.";
        if (dirs.isPreview()) status += "\nPreview uses separate worlds, settings and mods. Game compatibility is experimental.";
        message.setText(status);
    }
}
