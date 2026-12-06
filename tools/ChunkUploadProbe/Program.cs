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
void Next()
{
    update(1f / 60);
    Check(!locks.Any(Monitor.IsEntered), "monitor leaked across frames");
}
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message + " [" + string.Join(",", Fake.Uploads) + "]");
}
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
Console.WriteLine($"PASS  Chunk uploads (stock={stock}), callbacks, disposal, locks and ordering.");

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
    private static long now;
    public static long Timestamp() => now;
    public static int Limiter() => 0;
    public static void Recalc() => Recalcs++;
    public static object? Resolve(object map, int x, int y, int z) => x < 0 ? null : Host;
    public static void Notify(object listener, object pos, object host) => Notifications++;
    public static void Upload(object renderer, object mesh, object host)
    {
        var field = mesh.GetType().GetField("positionX", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Uploads.Add((int)field.GetValue(mesh)!);
        now += Cost;
    }
    public static void Dispose(object mesh)
    {
        Disposals++;
        now += Cost;
    }
}
