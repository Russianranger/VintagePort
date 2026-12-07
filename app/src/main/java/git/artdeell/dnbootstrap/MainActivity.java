package git.artdeell.dnbootstrap;

import git.artdeell.dnbootstrap.mods.ModStore;
import git.artdeell.dnbootstrap.assets.GameSession;
import android.util.Log;
import android.app.AlertDialog;
import android.os.Process;
import static android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.os.Build;
import android.os.Bundle;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.SurfaceView;

import androidx.annotation.RequiresApi;

import java.io.File;

import git.artdeell.dnbootstrap.assets.AppDirs;
import git.artdeell.dnbootstrap.glfw.GLFW;
import git.artdeell.dnbootstrap.glfw.KeyCodes;
import git.artdeell.dnbootstrap.input.GamepadInput;
import git.artdeell.dnbootstrap.input.SoftInputCallback;
import git.artdeell.dnbootstrap.input.TouchCharInput;
import git.artdeell.dnbootstrap.input.TouchInputBridge;
import git.artdeell.dnbootstrap.utils.InsetUtils;
import git.artdeell.dnbootstrap.utils.Utils;

public class MainActivity extends Activity implements SoftInputCallback {
    static {
        System.loadLibrary("glfw");
        GLFW.initialize();
        System.loadLibrary("dnbootstrap");
    }

    private TouchCharInput touchCharInput;
    private GamepadInput gamepad;
    private PerformanceSampler sampler;

    private static boolean isRunning = false;

    @SuppressLint("ClickableViewAccessibility")
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        setContentView(R.layout.activity_main);
        SurfaceView surfaceView = findViewById(R.id.surface_view);
        sampler = new PerformanceSampler(this);
        touchCharInput = findViewById(R.id.touch_char_input);
        InsetUtils.setInsetsMode(this, true, false);
        surfaceView.getHolder().addCallback(new NativeSurfaceListener());
        TouchInputBridge.attach(this, surfaceView, touchCharInput);
        gamepad = new GamepadInput(this, surfaceView, findViewById(R.id.gamepad_cursor),
                findViewById(R.id.gamepad_layer));
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            registerOnBackInvoked();
        }
        if(!isRunning) {
            isRunning = true;
            new Thread(this::kickstart).start();
        }

    }

    @Override
    public void requestSoftInput() {
        touchCharInput.requestKeyboard();
    }

    @RequiresApi(api = Build.VERSION_CODES.TIRAMISU)
    private void registerOnBackInvoked() {
        getOnBackInvokedDispatcher().registerOnBackInvokedCallback(PRIORITY_DEFAULT, this::onBackPressed);
    }

    public void kickstart() {
        try {
            AppDirs profile = AppDirs.fromIntent(this, getIntent());
            try (GameSession game =
                         GameSession.start(getFilesDir(), profile.profile);
                 ModStore.ProfileLock ignored =
                         ModStore.lockProfile(profile.home)) {
                DotnetStarter.kickstart(profile, new File(getApplicationInfo().nativeLibraryDir),
                        getIntent().getBooleanExtra(AppDirs.EXTRA_TWO_SIDED, true),
                        getIntent().getBooleanExtra(AppDirs.EXTRA_DEVICE_GLES, false),
                        getIntent().getBooleanExtra(AppDirs.EXTRA_PERFORMANCE, true),
                        getIntent().getBooleanExtra(AppDirs.EXTRA_DRAWS, true),
                        getIntent().getBooleanExtra(AppDirs.EXTRA_HEAP_SAMPLE, false));
            }
        }catch (Throwable t) {
            Log.e("VintagePort", "Game startup failed", t);
            runOnUiThread(() -> new AlertDialog.Builder(this)
                    .setTitle("Game stopped").setMessage(t.getMessage() == null ? t.toString() : t.getMessage())
                    .setCancelable(false).setPositiveButton(android.R.string.ok, (dialog, which) -> {
                        finish();
                        Process.killProcess(Process.myPid());
                    }).show());
        }
    }

    @Override
    public boolean dispatchTouchEvent(MotionEvent event) {
        if (gamepad != null && (event.getActionMasked() == MotionEvent.ACTION_DOWN ||
                event.getActionMasked() == MotionEvent.ACTION_POINTER_DOWN)) gamepad.touch();
        TouchInputBridge.dispatch(event);
        return true;
    }

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        if (gamepad != null && gamepad.key(event)) return true;
        int keyCode = event.getKeyCode();
        if(keyCode >= KeyEvent.KEYCODE_F1 && keyCode <= KeyEvent.KEYCODE_F12) {
            int action = event.getAction();
            if(action == KeyEvent.ACTION_DOWN || action == KeyEvent.ACTION_UP) {
                GLFW.sendRawKeyEvent(keyCode, action == KeyEvent.ACTION_DOWN ? 1 : 0, event.getMetaState());
            }
            return true;
        }
        return super.dispatchKeyEvent(event);
    }

    @SuppressLint("GestureBackNavigation")
    @Override
    public void onBackPressed() {
        GLFW.sendKeyEvent(KeyCodes.GLFW_KEY_ESCAPE, 1, 0);
        GLFW.sendKeyEvent(KeyCodes.GLFW_KEY_ESCAPE, 0, 0);
    }

    public static native int runDotnet(String dotnetRoot, String vsDir, boolean useTouchBootstrap);

    @Override
    public boolean dispatchGenericMotionEvent(MotionEvent event) {
        if (gamepad != null && gamepad.motion(event)) return true;
        return super.dispatchGenericMotionEvent(event);
    }

    @Override
    public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (!focused && gamepad != null) gamepad.reset();
    }

    @Override
    protected void onResume() {
        super.onResume();
        sampler.start();
        if (gamepad != null) gamepad.reloadBindings(this);
    }

    @Override
    protected void onPause() {
        sampler.stop();
        if (gamepad != null) gamepad.reset();
        TouchInputBridge.cancelHeld();
        super.onPause();
    }

    @Override
    protected void onDestroy() {
        if (gamepad != null) gamepad.close();
        super.onDestroy();
    }
}
