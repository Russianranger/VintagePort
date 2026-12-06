using System.Diagnostics;

namespace VintagePort;

// Use cumulative runtime counters only. No forced collections, heap walks or
// work on the render thread. Some Mono builds expose fewer counters than CoreCLR.
internal sealed class GcSampling : IDisposable
{
    private readonly Timer timer;
    private Snapshot last;
    private int busy;
    private volatile bool stopped;

    public static IDisposable? Start()
    {
        try { return new GcSampling(); }
        catch (Exception error)
        {
            Unavailable(error);
            return null;
        }
    }

    private GcSampling()
    {
        last = Read();
        timer = new Timer(Sample, null, 10000, 10000);
    }

    private readonly record struct Snapshot(long Ms, long Allocated, long PauseUs, int Gen0, int Gen1, int Gen2);

    private static Snapshot Read()
    {
        long allocated = -1, pause = -1;
        try { allocated = GC.GetTotalAllocatedBytes(precise: false); }
        catch (NotSupportedException) { }
        catch (NotImplementedException) { }
        try { pause = GC.GetTotalPauseDuration().Ticks / 10; }
        catch (NotSupportedException) { }
        catch (NotImplementedException) { }
        return new Snapshot((long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency)),
            allocated, pause, GC.CollectionCount(0), GC.MaxGeneration >= 1 ? GC.CollectionCount(1) : -1,
            GC.MaxGeneration >= 2 ? GC.CollectionCount(2) : -1);
    }

    private static long Delta(long current, long previous) =>
        previous < 0 || current < previous ? -1 : current - previous;

    private void Sample(object? unused)
    {
        if (stopped || Interlocked.Exchange(ref busy, 1) != 0) return;
        try
        {
            var s = Read();
            if (stopped) return;
            Console.WriteLine($"VintagePort gc uptimeMs={s.Ms} intervalMs={s.Ms - last.Ms} heapBytes={GC.GetTotalMemory(false)} allocatedBytes={Delta(s.Allocated, last.Allocated)} gen0={Delta(s.Gen0, last.Gen0)} gen1={Delta(s.Gen1, last.Gen1)} gen2={Delta(s.Gen2, last.Gen2)} pauseUs={Delta(s.PauseUs, last.PauseUs)}");
            last = s;
        }
        catch (Exception error)
        {
            Dispose();
            Unavailable(error);
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    private static void Unavailable(Exception error)
    {
        try { Console.WriteLine("VintagePort gc unavailable " + error.GetType().Name); }
        catch (Exception) { /* Diagnostics must never prevent startup or crash a timer thread. */ }
    }

    public void Dispose()
    {
        stopped = true;
        timer.Dispose();
    }
}
