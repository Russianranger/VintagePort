using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

var helper = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "VintagePort.Mesh.dll"));
var type = helper.GetType("VintagePort.GcSampling", throwOnError: true);
var start = type.GetMethod("Start", BindingFlags.Static | BindingFlags.Public);
var original = Console.Out;
using var log = new Capture();
Console.SetOut(log);
try
{
    var clock = Stopwatch.StartNew();
    using (var sampler = (IDisposable)start.Invoke(null, null) ?? throw new Exception("Sampler did not start"))
    {
        // This workload belongs only to the isolated test process. Keep the large object
        // live through the sample. The sampler's allocation estimate may lag slightly.
        const int size = 8 * 1024 * 1024;
        byte[] live = new byte[size];
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        if (!log.Lines.TryTake(out string line, TimeSpan.FromSeconds(20)) ||
            !line.StartsWith("VintagePort gc uptimeMs=", StringComparison.Ordinal))
            throw new Exception("Expected a timer sample, got " + (line ?? "timeout"));
        var fields = line.Split(' ').Skip(2).Select(pair => pair.Split('='))
            .ToDictionary(pair => pair[0], pair => long.Parse(pair[1]));
        long interval = fields["intervalMs"];
        long now = (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency));
        if (interval < 9500 || interval > 15000 || Math.Abs(clock.ElapsedMilliseconds - interval) > 1000 ||
            Math.Abs(now - fields["uptimeMs"]) > 1000 || fields["heapBytes"] < size ||
            fields["allocatedBytes"] < size * 0.95 || fields["gen0"] < 2 || fields["gen1"] < 1 ||
            fields["gen2"] < 1 || fields["pauseUs"] <= 0 || fields["pauseUs"] > interval * 1000)
            throw new Exception("Unexpected GC counters or interval: " + line);
        GC.KeepAlive(live);
        original.WriteLine(line);
    }
    // Wait through the next scheduled tick to verify actual cleanup, without invoking Sample directly.
    if (log.Lines.TryTake(out string extra, TimeSpan.FromSeconds(11)))
        throw new Exception("Unexpected output after sampler disposal: " + extra);
}
finally { Console.SetOut(original); }
Console.WriteLine("PASS  Packaged GC sampler reports allocations, collections and pause time, then stops.");

sealed class Capture : StringWriter
{
    public readonly BlockingCollection<string> Lines = new();
    public override void WriteLine(string value) => Lines.Add(value);
}
