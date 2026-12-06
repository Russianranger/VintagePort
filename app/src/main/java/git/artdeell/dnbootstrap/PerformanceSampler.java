package git.artdeell.dnbootstrap;

import android.content.Context;
import android.os.Build;
import android.os.PowerManager;
import android.os.Process;
import android.os.SystemClock;

import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

/** One background sample per ten seconds of foreground gameplay. No rendering context needed. */
final class PerformanceSampler {
    private static final ScheduledExecutorService WORKER = Executors.newSingleThreadScheduledExecutor(r -> {
        Thread thread = new Thread(r, "vp-sampler");
        thread.setDaemon(true);
        return thread;
    });
    private final PowerManager power;
    private ScheduledFuture<?> task;

    PerformanceSampler(Context context) {
        power = (PowerManager) context.getApplicationContext().getSystemService(Context.POWER_SERVICE);
    }

    void start() {
        stop();
        // Keep baselines local to this foreground session. Both Java and native
        // samples run serially, including a fresh baseline after every resume.
        task = WORKER.scheduleWithFixedDelay(new Runnable() {
            private long lastTime = -1, lastCpu;

            @Override public void run() {
                long now = SystemClock.uptimeMillis();
                long cpu = Process.getElapsedCpuTime();
                int thermal = -1;
                if (lastTime >= 0 && power != null && Build.VERSION.SDK_INT >= 29) {
                    try { thermal = power.getCurrentThermalStatus(); }
                    catch (RuntimeException unavailable) { /* No thermal service. */ }
                }
                record(now, lastTime < 0 ? 0 : now - lastTime, lastTime < 0 ? 0 : cpu - lastCpu, thermal);
                lastTime = now;
                lastCpu = cpu;
            }
        }, 0, 10, TimeUnit.SECONDS);
    }

    void stop() {
        if (task != null) task.cancel(false);
        task = null;
    }

    private static native void record(long uptime, long interval, long cpu, int thermal);
}
