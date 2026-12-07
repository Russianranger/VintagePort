using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

var helper = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "VintagePort.Mesh.dll"));
var type = helper.GetType("VintagePort.GcSampling", throwOnError: true);
var start = type.GetMethod("Start", BindingFlags.Static | BindingFlags.Public);
// Inspect the actual Android assembly metadata without loading or executing it.
using (var stream = File.OpenRead(args[0]))
using (var pe = new PEReader(stream))
{
    var metadata = pe.GetMetadataReader();
    if (!metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
        .Any(t => metadata.GetString(t.Namespace) == "Mono" && metadata.GetString(t.Name) == "RuntimeStructs"))
        throw new Exception("Recheck GC pause support on this Android runtime.");
}

const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
var pause = type.GetMethod("ReadPauseUs", Hidden);
var delta = type.GetMethod("Delta", Hidden);
long Delta(long now, long last) => (long)delta.Invoke(null, new object[] { now, last });
if ((long)pause.Invoke(null, new object[] { true }) != -1 ||
    Delta(-1, -1) != -1 || Delta(-1, 200) != -1 || Delta(300, -1) != -1 ||
    Delta(10, 12) != -1 || Delta(10, 10) != 0 || Delta(99, 10) != 89)
    throw new Exception("A missing or reset counter must never look like a measured pause.");

bool heapEnabled = Environment.GetEnvironmentVariable("VINTAGEPORT_SAMPLE_HEAP") == "1";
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
            Math.Abs(now - fields["uptimeMs"]) > 1000 || fields["counterReadUs"] < 0 || fields["terrainSavedMiB"] != 0 ||
            (heapEnabled ? fields["heapBytes"] < size || fields["heapReadUs"] < 0 :
                fields["heapBytes"] != -1 || fields["heapReadUs"] != -1) ||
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
Console.WriteLine("PASS  Android Mono marker, unavailable and reset handling, CoreCLR timer counters and disposal.");

sealed class Capture : StringWriter
{
    public readonly BlockingCollection<string> Lines = new();
    public override void WriteLine(string value) => Lines.Add(value);
}
