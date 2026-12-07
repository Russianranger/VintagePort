using System.Diagnostics;

namespace VintagePort;

// The 1.22.7 companion calls these directly. No reflection or string creation in
// the per-frame path. Each timestamp closes one phase and starts the next.
public static class FramePhases
{
    public static readonly bool Stock = Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_RENDER") == "1";
    private static readonly long Period = 10 * Stopwatch.Frequency;
    [ThreadStatic] private static Recorder? render;
    [ThreadStatic] private static TickWindow server;

    private static long Us(long ticks) => (long)(ticks * (1000000.0 / Stopwatch.Frequency));
    private static long Ms(long ticks) => (long)(ticks * (1000.0 / Stopwatch.Frequency));

    public static void AfterSwap() => (render ??= new Recorder()).Start(Stopwatch.GetTimestamp());
    public static void EnterFrame() => render?.Mark(0);
    public static void EnterClient(bool paused)
    {
        if (render == null) return;
        render.Playing = true;
        render.Paused = paused;
        render.Mark(1);
    }
    public static void AfterUpdate() => render?.Mark(2);
    // Use wall time around complete shader passes, never a GL query or a
    // synchronization point. A pass can include driver or scheduler waits.
    public static void BeginTerrain()
    {
        if (render != null) render.PassStart = Stopwatch.GetTimestamp();
    }
    public static void EndTerrain(int pass) => render?.EndPass(pass);
    public static void AfterWorld() => render?.Mark(3);
    public static void AfterTasks() => render?.Mark(4);
    public static void AfterBlit() => render?.Mark(5);
    public static void BeforeSwap() => render?.Finish(Stopwatch.GetTimestamp());

    // Dialog callbacks can be dispatched between frames. Only remember the
    // known dialog and direction. Never record search text, pages or mod names.
    public static void Dialog(object? dialog, bool open)
    {
        if (render != null && dialog?.GetType().FullName == "Vintagestory.GameContent.GuiDialogSurvivalHandbook")
        {
            render.Handbook = open ? "open" : "close";
            render.Book.Transition(open);
        }
    }

    private sealed class Recorder
    {
        private readonly long[] frame = new long[7], totals = new long[7];
        private long start, last, window, peak;
        private int count, game, paused, stalls, details;
        public bool Playing, Paused;
        public string? Handbook;
        public HandbookWindow Book;
        private readonly long[] passes = new long[6];
        private long passPeak, passEnd;
        private int passCount, peakId = -1;
        public long PassStart;

        public void EndPass(int pass)
        {
            if (PassStart == 0 || (uint)pass >= passes.Length) return;
            long end = Stopwatch.GetTimestamp();
            long elapsed = end - PassStart;
            PassStart = 0;
            passes[pass] += elapsed;
            passCount++;
            if (elapsed > passPeak)
            {
                passPeak = elapsed;
                peakId = pass;
                passEnd = end;
            }
        }

        public void Start(long now)
        {
            if (Book.Active) Book.AfterSwap(start, now);
            if (window == 0) window = now;
            start = last = now;
            PassStart = 0;
            Playing = Paused = false;
            Handbook = null;
            Array.Clear(frame);
        }

        public void Mark(int phase) => Mark(phase, Stopwatch.GetTimestamp());

        private void Mark(int phase, long now)
        {
            frame[phase] += now - last;
            last = now;
        }

        public void Finish(long now)
        {
            Mark(6, now);
            long work = now - start;
            count++;
            if (Playing) game++;
            if (Paused) paused++;
            for (int i = 0; i < frame.Length; i++) totals[i] += frame[i];
            bool stall = work >= Stopwatch.Frequency / 10;
            if (stall) stalls++;
            // Bound output during loading. Always retain handbook transitions
            // and a new worst hitch in the interval.
            if (Handbook != null || (stall && (details < 4 || work > peak)))
            {
                details++;
                try
                {
                    Console.WriteLine($"VintagePort detail uptimeMs={Ms(now)} workUs={Us(work)} inGame={(Playing ? 1 : 0)} paused={(Paused ? 1 : 0)} handbook={Handbook ?? "none"} {Times(frame)}");
                }
                catch (Exception) { /* A closed diagnostic stream must not break a frame. */ }
            }
            peak = Math.Max(peak, work);
            if (now - window < Period) return;
            try
            {
                Console.WriteLine($"VintagePort phases uptimeMs={Ms(now)} intervalMs={Ms(now - window)} frames={count} gameFrames={game} pausedFrames={paused} over100={stalls} maxWorkUs={Us(peak)} {Times(totals)}");
            }
            catch (Exception) { }
            if (passCount > 0)
            {
                try
                {
                    Console.WriteLine($"VintagePort terrain uptimeMs={Ms(now)} passes={passCount} opaqueUs={Us(passes[0])} topsoilUs={Us(passes[1])} cutoutDecorUs={Us(passes[2])} liquidUs={Us(passes[3])} transparentUs={Us(passes[4])} afterOitUs={Us(passes[5])} maxPass={peakId} maxPassUs={Us(passPeak)} maxPassEndMs={Ms(passEnd)}");
                }
                catch (Exception) { }
                Array.Clear(passes);
                passPeak = passEnd = passCount = 0;
                peakId = -1;
            }
            window = now;
            peak = count = game = paused = stalls = details = 0;
            Array.Clear(totals);
        }

        private static string Times(long[] t) =>
            $"dispatchUs={Us(t[0])} setupUs={Us(t[1])} updateUs={Us(t[2])} worldUs={Us(t[3])} tasksUs={Us(t[4])} compositionUs={Us(t[5])} guiUs={Us(t[6])}";
    }

    // This is the game's own running stopwatch, read before the server sleeps.
    // The local server is on a separate thread and its times overlap rendering.
    public static void ServerTick(long elapsedTicks) => server.Add(Stopwatch.GetTimestamp(), elapsedTicks);

    private struct TickWindow
    {
        private long start, total, max;
        private int count;
        public void Add(long now, long elapsed)
        {
            if (start == 0) start = now - elapsed;
            total += elapsed;
            max = Math.Max(max, elapsed);
            count++;
            if (now - start < Period) return;
            try
            {
                Console.WriteLine($"VintagePort simulation uptimeMs={Ms(now)} intervalMs={Ms(now - start)} ticks={count} totalUs={Us(total)} maxUs={Us(max)}");
            }
            catch (Exception) { }
            this = default;
        }
    }
}
