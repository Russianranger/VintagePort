using System.Diagnostics;

namespace VintagePort;

// Render thread only. Reuse the swap timestamps so ordinary play requires no
// extra clock or allocation-counter reads. Keep no references to the dialog.
internal struct HandbookWindow
{
    private int opens, closes, frames, over25, over100;
    private long peak, peakEnd, allocationStart;
    private bool reading, visible;

    public readonly bool Active => reading || opens != 0 || closes != 0;

    public void Transition(bool open)
    {
        if (open) opens++;
        else closes++;
        visible = open;
    }

    public void AfterSwap(long start, long end)
    {
        long duration = end - start;
        if (opens == 0 && closes == 0)
        {
            frames++;
            if (duration > Stopwatch.Frequency / 40) over25++;
            if (duration > Stopwatch.Frequency / 10) over100++;
            if (duration > peak) { peak = duration; peakEnd = end; }
            return;
        }

        // A close and immediate reopen can share a frame. Report it only once,
        // preserving both events and the final state. Keep transition frames
        // separate from browsing so a long open does not inflate page times.
        long bytes = -1;
        if (reading && closes > 0 && allocationStart >= 0)
        {
            long current = Allocated();
            if (current >= allocationStart) bytes = current - allocationStart;
        }
        string action = opens == 0 ? "close" : closes == 0 ? "open" : "mixed";
        try
        {
            Console.WriteLine($"VintagePort handbook uptimeMs={Ms(end)} event={action} visible={(visible ? 1 : 0)} opens={opens} closes={closes} frameUs={Us(duration)} readFrames={frames} readMaxUs={Us(peak)} readMaxEndMs={Ms(peakEnd)} readOver25={over25} readOver100={over100} throughCloseAllocatedBytes={bytes}");
        }
        catch (Exception) { /* A failed diagnostic write must not disrupt play. */ }
        reading = visible;
        allocationStart = reading ? Allocated() : -1;
        peak = peakEnd = opens = closes = frames = over25 = over100 = 0;
    }

    // Only two samples per visit, after the open record and through the close
    // swap. Includes the render thread's other work while the book was visible.
    private static long Allocated()
    {
        try { return GC.GetAllocatedBytesForCurrentThread(); }
        catch (Exception) { return -1; }
    }

    private static long Us(long ticks) => (long)(ticks * (1000000.0 / Stopwatch.Frequency));
    private static long Ms(long ticks) => (long)(ticks * (1000.0 / Stopwatch.Frequency));
}
