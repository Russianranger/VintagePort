package git.artdeell.dnbootstrap;

import git.artdeell.dnbootstrap.mods.ModStore;
import java.io.File;
import android.app.ActivityManager;
import android.app.AlertDialog;
import android.content.Context;
import android.os.Bundle;
import android.widget.Toast;

import androidx.annotation.Nullable;
import androidx.appcompat.app.AppCompatActivity;

import org.apache.commons.io.FileUtils;

import java.io.IOException;

import git.artdeell.dnbootstrap.assets.AppDirs;
import git.artdeell.dnbootstrap.utils.Utils;

public class ManageDataActivity extends AppCompatActivity {

    private AppDirs dirs;

    @Override
    protected void onCreate(@Nullable Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        dirs = AppDirs.active(this);
        setTitle(dirs.isPreview() ? "Preview storage" : "Stable storage");
        setContentView(R.layout.activity_manage_data);
        findViewById(R.id.manage_space_uninstall_game).setOnClickListener(v->performAction(this::uninstallGame));
        findViewById(R.id.manage_space_uninstall_components).setOnClickListener(v->performAction(this::uninstallComponents));
        findViewById(R.id.manage_space_uninstall_everything).setOnClickListener(v -> new AlertDialog.Builder(this)
                .setMessage("Delete both profiles, including all saved worlds, mods and controller settings?")
                .setNegativeButton(android.R.string.cancel, null)
                .setPositiveButton("Delete all data", (dialog, which) -> eraseAppData()).show());
        findViewById(R.id.manage_space_open_data_directory).setOnClickListener(v->{
            Utils.openPath(this, dirs.base, false);
        });
    }



    private void performAction(UninstallAction action) {
        new Thread(()->{
            try (ModStore.ProfileLock ignored = ModStore.lockProfile(dirs.home)) {
                action.performAction();
                showDone();
            }catch (IOException e) {
                Utils.showErrorDialog(this, e, false);
            }
        }).start();
    }

    private void uninstallGame() throws IOException {
        FileUtils.deleteDirectory(dirs.vs);
        FileUtils.deleteDirectory(new File(dirs.base, "vs.previous"));
    }

    private void uninstallComponents() throws IOException {
        uninstallGame();
        FileUtils.deleteDirectory(dirs.runtime);
        FileUtils.deleteDirectory(dirs.fontconfig);
        FileUtils.deleteDirectory(dirs.touchController);
    }

    private void eraseAppData() {
        ActivityManager activityManager = (ActivityManager) getSystemService(Context.ACTIVITY_SERVICE);
        activityManager.clearApplicationUserData();
    }

    private void showDone() {
        runOnUiThread(()-> Toast.makeText(this, R.string.manage_data_done, Toast.LENGTH_SHORT).show());
    }

    private interface UninstallAction {
        void performAction() throws IOException;
    }
}
