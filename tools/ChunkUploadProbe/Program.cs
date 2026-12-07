using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string ns = "Vintagestory.Client.NoObf.";
const string managerName = ns + "ChunkTesselatorManager";
string game = Path.GetFullPath(args[0]);
var stock = Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_UPLOADS") == "1";
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    foreach (var dir in new[] { game, Path.Combine(game, "Lib") })
    {
        var path = Path.Combine(dir, name.Name + ".dll");
        if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
    }
    return null;
};
var raw = File.ReadAllBytes(args[1]);
// JIT the actual shipped method before replacing any external calls for deterministic tests.
var intact = Assembly.Load(raw).GetType(managerName, true)!;
RuntimeHelpers.PrepareMethod(intact.GetMethod("OnBeforeFrame")!.MethodHandle);
RuntimeHelpers.PrepareMethod(intact.TypeInitializer!.MethodHandle);
RuntimeHelpers.PrepareMethod(intact.GetMethod("VintagePortChunkFrame",
    BindingFlags.NonPublic | BindingFlags.Instance)!.MethodHandle);

using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(game);
resolver.AddSearchDirectory(Path.Combine(game, "Lib"));
using var image = ModuleDefinition.ReadModule(new MemoryStream(raw), new ReaderParameters { AssemblyResolver = resolver });
var type = image.GetType(managerName);
var frame = type.Methods.Single(m => m.Name == "OnBeforeFrame");
var il = frame.Body.GetILProcessor();
foreach (var op in frame.Body.Instructions.ToArray())
{
    if (op.Operand is not MethodReference call) continue;
    string? stub = call.Name switch
    {
        "GetTimestamp" => nameof(Fake.Timestamp),
        "GetChunkAtBlockPos" => nameof(Fake.Resolve),
        "AddTesselatedChunk" => nameof(Fake.Upload),
        "TriggerChunkRetesselated" => nameof(Fake.Notify),
        "UnusedDispose" => nameof(Fake.Dispose),
        "get_ChunkVerticesUploadRateLimiter" => nameof(Fake.Limiter),
        _ => null
    };
    if (stub == null) continue;
    op.OpCode = OpCodes.Call;
    op.Operand = image.ImportReference(typeof(Fake).GetMethod(stub)!);
    if (stub == nameof(Fake.Resolve)) il.InsertAfter(op, il.Create(OpCodes.Castclass, call.ReturnType));
}
var report = type.Methods.Single(m => m.Name == "VintagePortChunkFrame");
foreach (var op in report.Body.Instructions)
    if (op.Operand is MethodReference { Name: "GetTimestamp" })
        op.Operand = image.ImportReference(typeof(Fake).GetMethod(nameof(Fake.Timestamp))!);
var recalc = type.Methods.Single(m => m.Name.StartsWith("<OnBeforeFrame>"));
recalc.Body = new Mono.Cecil.Cil.MethodBody(recalc);
var callback = recalc.Body.GetILProcessor();
callback.Emit(OpCodes.Call, image.ImportReference(typeof(Fake).GetMethod(nameof(Fake.Recalc))!));
callback.Emit(OpCodes.Ret);
using var bytes = new MemoryStream();
image.Write(bytes);
var client = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(bytes.ToArray()));
var manager = RuntimeHelpers.GetUninitializedObject(client.GetType(managerName, true)!);
var update = manager.GetType().GetMethod("OnBeforeFrame")!.CreateDelegate<Action<float>>(manager);
var world = Init(manager, "game");
foreach (var field in new[] { "dirtyChunks", "dirtyChunksPriority", "dirtyChunksLast" }) Init(world, field, true);
foreach (var field in new[] { "eventManager", "frustumCuller" }) Init(world, field);
var priority = Init(manager, "tessChunksQueuePriority", true);
var normal = Init(manager, "tessChunksQueue", true);
var locks = new[] { Init(manager, "tessChunksQueuePriorityLock", true), Init(manager, "tessChunksQueueLock", true) };
Init(manager, "tmpPos", true);
Fake.Host = RuntimeHelpers.GetUninitializedObject(client.GetType(ns + "ClientChunk", true)!);
var chunks = new List<object>();
void Enqueue(object queue, int id)
{
    var mesh = Activator.CreateInstance(client.GetType(ns + "TesselatedChunk", true)!)!;
    var host = Init(mesh, "chunk");
    chunks.Add(host);
    Field(host, "queuedForUpload").SetValue(host, true);
    Field(mesh, "positionX").SetValue(mesh, id);
    Field(mesh, "priority").SetValue(mesh, id);
    queue.GetType().GetMethod("Enqueue")!.Invoke(queue, new[] { mesh });
}
var stdout = Console.Out;
using var telemetry = new StringWriter();
Console.SetOut(telemetry);
int frameCount = 0;
void Next(float dt = 1f / 60)
{
    update(dt);
    frameCount++;
    Check(!locks.Any(Monitor.IsEntered), "monitor leaked across frames");
}
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message + " [" + string.Join(",", Fake.Uploads) + "]");
}
var dirty = Field(world, "dirtyChunks").GetValue(world)!;
dirty.GetType().GetMethod("Enqueue")!.Invoke(dirty, new object[] { 42L });
foreach (int id in new[] { 9, -1, 8 }) Enqueue(priority, id);
Field(manager, "processPrioQueue").SetValue(manager, true);
for (int i = 7; i >= 1; i--) Enqueue(normal, i);
Next();
if (stock)
{
    Check(Fake.Uploads.Count == 9 && Fake.Recalcs == 7, "stock should drain in one batch");
}
else
{
    Check(Fake.Uploads.SequenceEqual(new[] { 9 }) && Fake.Disposals == 0, "priority deadline");
    Next();
    Check(Fake.Uploads.Count == 1 && Fake.Disposals == 1, "stale chunk disposal");
    Next();
    Check(Fake.Uploads.Count == 2 && Fake.Recalcs == 0, "priority carry-over");
    for (int i = 1; i <= 5; i++)
    {
        Next();
        Check(Fake.Uploads.Count == 2 + i, "one oversized upload per frame");
        Check(Fake.Recalcs == (i < 5 ? 7 : 10), "refresh priority every fourth batch");
    }
}
for (int i = 0; i < 15; i++) Next();
Check(Fake.Uploads.SequenceEqual(new[] { 9, 8, 1, 2, 3, 4, 5, 6, 7 }), "order or progress");
Check(Fake.Notifications == 9 && Fake.Disposals == 1, "callback/disposal imbalance");
Check(chunks.All(c => Field(c, "queuedForUpload").GetValue(c) is false), "queued flag not cleared");
// A single 0.75 ms priority upload leaves room for exactly one more before 1.5 ms.
Fake.Uploads.Clear();
Fake.Cost = Stopwatch.Frequency * 3 / 4000;
Enqueue(priority, 20);
Field(manager, "processPrioQueue").SetValue(manager, stock); // also simulate a lost wake-up in optimized mode
Enqueue(normal, 21);
Enqueue(normal, 22);
Next();
Check(Fake.Uploads.Count == (stock ? 3 : 2) && Fake.Uploads[0] == 20, "budget shared across queues");
for (int i = 0; i < 15; i++) Next();
Check(Fake.Uploads.SequenceEqual(new[] { 20, 21, 22 }), "last singleton stranded");
Check(Fake.Notifications == 12, "missing callbacks after backlog");
// Cross the ten-second boundary without making a real-time test. The stale mesh
// counts toward the batch time, but must not inflate the successful-upload count.
dirty.GetType().GetMethod("Clear")!.Invoke(dirty, null);
Fake.Now = 110 * Stopwatch.Frequency - 1;
Next();
Check(telemetry.GetStringBuilder().Length == 0, "logging too often");
Fake.Now++;
Next();
void CheckReport(params (string Key, long Value)[] expected)
{
    string[] lines = telemetry.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Check(lines.Length == 1 && lines[0].StartsWith("VintagePort chunks "), "missing or duplicate report");
    var fields = lines[0].Trim().Split(' ').Skip(2).Select(pair => pair.Split('='))
        .ToDictionary(parts => parts[0], parts => long.Parse(parts[1]));
    foreach (var item in expected)
        Check(fields[item.Key] == item.Value, $"expected {item.Key}={item.Value}, got {lines[0]}");
    telemetry.GetStringBuilder().Clear();
    stdout.WriteLine(lines[0]);
}
CheckReport(("uptimeMs", 110000), ("intervalMs", 10000), ("budgetUs", stock ? 0 : 1500),
    ("frames", frameCount), ("uploads", 12), ("priorityUploads", 3), ("queuedPeak", 10),
    ("priorityPeak", 3), ("dirtyPeak", 1), ("uploadUs", 20250), ("maxUploadUs", 2000),
    ("sorts", 2), ("sortUs", Fake.Recalcs * 10), ("maxSortUs", 70),
    ("batchUs", 22250 + Fake.Recalcs * 10), ("maxBatchUs", stock ? 20070 : 2070), ("reducedBatches", 0));

// Bypass the probe's own checks while measuring the idle hot path.
long allocated = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1000; i++) update(1f / 60);
Check(GC.GetAllocatedBytesForCurrentThread() == allocated, "idle scheduler allocated");
Fake.Now = 120 * Stopwatch.Frequency;
Next();
CheckReport(("uptimeMs", 120000), ("intervalMs", 10000), ("frames", 1001), ("uploads", 0),
    ("priorityUploads", 0), ("queuedPeak", 0), ("priorityPeak", 0), ("dirtyPeak", 0),
    ("uploadUs", 0), ("maxUploadUs", 0), ("sorts", 0), ("sortUs", 0), ("maxSortUs", 0),
    ("batchUs", 0), ("maxBatchUs", 0), ("reducedBatches", 0));

// At 0.4 ms per mesh, a slow frame fits two normal uploads, a recovered frame fits four.
Fake.Cost = Stopwatch.Frequency / 2500;
Fake.Uploads.Clear();
for (int i = 0; i < 8; i++) Enqueue(normal, 30 + i);
Next(0.021f);
Check(Fake.Uploads.Count == (stock ? 8 : 2), "normal queue ignored slow frame");
Next(0.020f);
Check(Fake.Uploads.Count == (stock ? 8 : 6), "full budget did not return immediately");
Next(0.025f);
Check(Fake.Uploads.SequenceEqual(Enumerable.Range(30, 8)), "adaptive schedule changed order");

// Priority edits retain their allowance. The first eligible normal mesh still makes
// progress when those edits have consumed more than the reduced deadline.
Fake.Uploads.Clear();
for (int i = 0; i < 3; i++) Enqueue(priority, 40 + i);
Field(manager, "processPrioQueue").SetValue(manager, true);
for (int i = 0; i < 4; i++) Enqueue(normal, 43 + i);
Next(0.030f);
Check(Fake.Uploads.SequenceEqual(Enumerable.Range(40, stock ? 7 : 4)), "slow frame priority or progress");
Next();
Check(Fake.Uploads.SequenceEqual(Enumerable.Range(40, 7)), "deferred meshes not resumed");
Fake.Now = 130 * Stopwatch.Frequency;
Next();
CheckReport(("uploads", 15), ("priorityUploads", 3), ("reducedBatches", stock ? 0 : 3));

// At the large-backlog threshold a full batch handles three or four meshes,
// depending on whether this batch also refreshed the sort order.
Fake.Uploads.Clear();
for (int i = 0; i < 64; i++) Enqueue(normal, 50 + i);
Next(0.030f);
Check(stock ? Fake.Uploads.Count == 64 : Fake.Uploads.Count is 3 or 4, "loading backlog throttled");
for (int i = 0; i < 50; i++) Next();
Check(Fake.Uploads.SequenceEqual(Enumerable.Range(50, 64)), "loading backlog lost meshes");
Check(Fake.Notifications == 91 && Fake.Disposals == 1, "callback or disposal imbalance after slow frames");
Fake.Now = 140 * Stopwatch.Frequency;
Next();
CheckReport(("uploads", 64), ("queuedPeak", 64), ("reducedBatches", 0));

// Replay the peak in-world queue depth under sustained pressure. Even when each
// mesh exceeds the short allowance, only the stock singleton delay can stall it.
Fake.Uploads.Clear();
Fake.Cost = Stopwatch.Frequency / 1250;
for (int i = 0; i < 47; i++) Enqueue(normal, 120 + i);
for (int i = 1; i <= 46; i++)
{
    Next(0.025f);
    Check(Fake.Uploads.Count == (stock ? 47 : i), "no progress under sustained pressure");
}
for (int i = 0; i < 15; i++) Next(0.025f);
Check(Fake.Uploads.SequenceEqual(Enumerable.Range(120, 47)), "tail of sustained backlog stranded");
Check(chunks.All(c => Field(c, "queuedForUpload").GetValue(c) is false), "queued flag still set after drain");
Fake.Now = 150 * Stopwatch.Frequency;
Next();
CheckReport(("uploads", 47), ("queuedPeak", 47), ("reducedBatches", stock ? 0 : 46));
Console.SetOut(stdout);
Console.WriteLine($"PASS  Chunk uploads (stock={stock}), scheduling, telemetry and idle allocations.");

static FieldInfo Field(object obj, string name) => obj.GetType().GetField(name,
    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
static object Init(object obj, string name, bool construct = false)
{
    var field = Field(obj, name);
    var value = construct ? Activator.CreateInstance(field.FieldType)! : RuntimeHelpers.GetUninitializedObject(field.FieldType);
    field.SetValue(obj, value);
    return value;
}

public static class Fake
{
    public static object Host = null!;
    public static readonly List<int> Uploads = new();
    public static int Recalcs, Notifications, Disposals;
    public static long Cost = Stopwatch.Frequency / 500; // An indivisible 2 ms upload.
    public static long Now = 100 * Stopwatch.Frequency;
    public static long Timestamp() => Now;
    public static int Limiter() => 0;
    public static void Recalc()
    {
        Recalcs++;
        Now += Stopwatch.Frequency / 100000; // 10 microseconds per priority calculation.
    }
    public static object? Resolve(object map, int x, int y, int z) => x < 0 ? null : Host;
    public static void Notify(object listener, object pos, object host) => Notifications++;
    public static void Upload(object renderer, object mesh, object host)
    {
        var field = mesh.GetType().GetField("positionX", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Uploads.Add((int)field.GetValue(mesh)!);
        Now += Cost;
    }
    public static void Dispose(object mesh)
    {
        Disposals++;
        Now += Cost;
    }
}
