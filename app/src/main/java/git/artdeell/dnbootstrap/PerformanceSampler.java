package git.artdeell.dnbootstrap;

import android.content.Context;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.PowerManager;
import android.os.Process;
import android.os.SystemClock;

/** One sample per ten seconds of foreground gameplay. Never calls into a rendering context. */
final class PerformanceSampler implements Runnable {
    private static final int PERIOD_MS = 10_000;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final PowerManager power;
    private long lastTime, lastCpu;

    PerformanceSampler(Context context) {
        power = (PowerManager) context.getSystemService(Context.POWER_SERVICE);
    }

    void start() {
        stop();
        lastTime = SystemClock.uptimeMillis();
        lastCpu = Process.getElapsedCpuTime();
        handler.postDelayed(this, PERIOD_MS);
    }

    void stop() {
        handler.removeCallbacks(this);
    }

    @Override public void run() {
        long now = SystemClock.uptimeMillis();
        long cpu = Process.getElapsedCpuTime();
        int thermal = -1;
        if (power != null && Build.VERSION.SDK_INT >= 29) {
            try { thermal = power.getCurrentThermalStatus(); }
            catch (RuntimeException unavailable) { /* The device may lack a thermal service. */ }
        }
        record(now, now - lastTime, cpu - lastCpu, thermal);
        lastTime = now;
        lastCpu = cpu;
        handler.postDelayed(this, PERIOD_MS);
    }

    private static native void record(long uptime, long interval, long cpu, int thermal);
}
