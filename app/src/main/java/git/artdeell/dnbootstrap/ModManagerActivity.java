package git.artdeell.dnbootstrap;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ContentResolver;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.Switch;
import android.widget.TextView;

import java.io.IOException;
import java.io.InputStream;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import git.artdeell.dnbootstrap.assets.AppDirs;
import git.artdeell.dnbootstrap.mods.ModStore;

public class ModManagerActivity extends Activity {
    private static final int PICK_ZIP = 1;
    private Session session;
    private LinearLayout rows;
    private TextView status;
    private Button importButton;
    private AlertDialog confirmation;
    private String returnFocusToMod;

    @Override
    protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        session = (Session) getLastNonConfigurationInstance();
        AppDirs dirs = AppDirs.fromIntent(this, getIntent());
        if (session == null) session = new Session(getApplicationContext(), dirs);
        session.view = this;
        setContentView(R.layout.activity_mod_manager);
        ((TextView) findViewById(R.id.mod_heading)).setText(session.profile + " mods");
        rows = findViewById(R.id.mod_rows);
        status = findViewById(R.id.mod_status);
        importButton = findViewById(R.id.mod_import);
        importButton.setOnClickListener(v -> {
            Intent picker = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE);
            // Some file managers label mod ZIPs as application/octet-stream. Check the actual ZIP on import.
            picker.setType("*/*");
            startActivityForResult(picker, PICK_ZIP);
        });
        findViewById(R.id.mod_back).setOnClickListener(v -> finish());
        if (saved == null && Intent.ACTION_VIEW.equals(getIntent().getAction())) {
            session.confirmExternal = getIntent().getData();
        }
        if (!session.loaded && !session.busy) session.refresh();
        render();
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (session.loaded && !session.busy && session.confirmExternal == null && session.conflict == null) {
            session.refresh();
        }
    }

    @Override
    public Object onRetainNonConfigurationInstance() {
        return session;
    }

    @Override
    protected void onDestroy() {
        session.view = null;
        if (confirmation != null) confirmation.dismiss();
        super.onDestroy();
    }

    @Override
    protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == PICK_ZIP && result == RESULT_OK && data != null && data.getData() != null) {
            session.importZip(data.getData(), null);
        }
    }

    private void render() {
        if (isFinishing() || isDestroyed()) return;
        importButton.setEnabled(!session.busy);
        status.setText(session.message);
        status.setVisibility(session.message.isEmpty() ? View.GONE : View.VISIBLE);
        rows.removeAllViews();
        for (ModStore.Mod mod : session.mods) {
            if (mod.problem == null) {
                Switch toggle = new Switch(this);
                toggle.setText(mod.name + "  " + mod.version + "\n" + mod.id);
                toggle.setChecked(mod.enabled);
                toggle.setMinHeight(Math.round(58 * getResources().getDisplayMetrics().density));
                toggle.setEnabled(!session.busy);
                toggle.setOnCheckedChangeListener((button, enabled) -> {
                    if (!button.isInTouchMode()) returnFocusToMod = mod.id;
                    session.toggle(mod, enabled);
                });
                rows.addView(toggle);
                if (!session.busy && mod.id.equals(returnFocusToMod)) {
                    toggle.requestFocus();
                    returnFocusToMod = null;
                }
            } else {
                TextView detail = new TextView(this);
                detail.setText(mod.name + "\n" + mod.problem);
                rows.addView(detail);
            }
        }
        if (session.busy || (confirmation != null && confirmation.isShowing())) return;
        if (session.confirmExternal != null) {
            Uri uri = session.confirmExternal;
            showConfirmation("Import mod ZIP?", "Import this file into the " + session.profile + " profile?",
                    "Import", () -> session.importZip(uri, null));
        } else if (session.conflict != null) {
            ModStore.ExistingMod conflict = session.conflict;
            Uri uri = session.conflictUri;
            showConfirmation("Replace installed mod?", "Replace " + conflict.installed.name + " "
                    + conflict.installed.version + " with " + conflict.incoming.name + " "
                    + conflict.incoming.version + " in " + session.profile + "?",
                    "Replace", () -> session.importZip(uri, conflict.installed));
        }
    }

    private void showConfirmation(String title, String message, String accept, Runnable action) {
        confirmation = new AlertDialog.Builder(this).setTitle(title).setMessage(message)
                .setPositiveButton(accept, (dialog, which) -> {
                    session.clearConfirmation();
                    action.run();
                })
                .setNegativeButton(android.R.string.cancel, (dialog, which) -> session.clearConfirmation())
                .setOnCancelListener(dialog -> session.clearConfirmation()).show();
    }

    /** Operations survive rotations. Only application context is needed to read granted content URIs. */
    private static final class Session {
        private static final ExecutorService WORK = Executors.newSingleThreadExecutor();
        private final Handler main = new Handler(Looper.getMainLooper());
        private final ContentResolver resolver;
        private final ModStore store;
        final String profile;
        ModManagerActivity view;
        boolean busy;
        boolean loaded;
        String message = "";
        List<ModStore.Mod> mods = Collections.emptyList();
        Uri confirmExternal;
        Uri conflictUri;
        ModStore.ExistingMod conflict;

        Session(Context context, AppDirs dirs) {
            resolver = context.getContentResolver();
            store = new ModStore(dirs.home);
            profile = dirs.isPreview() ? "Preview" : "Stable";
        }

        void clearConfirmation() {
            confirmExternal = null;
            conflict = null;
            conflictUri = null;
        }

        void refresh() {
            run("Reading mods…", null, () -> "");
        }

        void toggle(ModStore.Mod mod, boolean enabled) {
            run("Saving mod settings…", null, () -> {
                store.setEnabled(mod, enabled);
                return (enabled ? "Enabled " : "Disabled ") + mod.name + ".";
            });
        }

        void importZip(Uri uri, ModStore.Mod replace) {
            run("Importing mod…", uri, () -> {
                if (!ContentResolver.SCHEME_CONTENT.equals(uri.getScheme())) {
                    throw new IOException("Choose a ZIP in Android Files.");
                }
                try (InputStream input = resolver.openInputStream(uri)) {
                    return "Imported " + store.install(input, replace) + ".";
                }
            });
        }

        private interface Operation {
            String execute() throws IOException;
        }

        private void run(String progress, Uri uri, Operation operation) {
            if (busy) return;
            busy = true;
            message = progress;
            if (view != null) view.render();
            WORK.execute(() -> {
                String outcome;
                ModStore.ExistingMod duplicate = null;
                try {
                    outcome = operation.execute();
                } catch (ModStore.ExistingMod e) {
                    duplicate = e;
                    outcome = e.getMessage();
                } catch (IOException | RuntimeException e) {
                    outcome = e.getMessage() == null ? "Unable to update mods." : e.getMessage();
                }
                List<ModStore.Mod> current = null;
                try {
                    current = store.list();
                    if (outcome.isEmpty() && current.isEmpty()) outcome = "No user mods installed.";
                } catch (IOException | RuntimeException e) {
                    if (outcome.isEmpty()) outcome = e.getMessage();
                }
                final List<ModStore.Mod> result = current;
                final String feedback = outcome == null ? "Unable to read mods." : outcome;
                final ModStore.ExistingMod pending = duplicate;
                main.post(() -> {
                    busy = false;
                    loaded = true;
                    if (result != null) mods = result;
                    message = feedback;
                    conflict = pending;
                    conflictUri = uri;
                    if (view != null) view.render();
                });
            });
        }
    }
}
