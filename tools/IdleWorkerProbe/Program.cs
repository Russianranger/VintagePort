using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;

const string client = "Vintagestory.Client.NoObf.";
const string server = "Vintagestory.Server.";
const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
string game = Path.GetFullPath(args[0]);
bool stock = Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_WORKERS") == "1";
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    foreach (var folder in new[] { game, Path.Combine(game, "Lib") })
    {
        string path = Path.Combine(folder, name.Name + ".dll");
        if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
    }
    return null;
};

var raw = File.ReadAllBytes(args[1]);
var intact = Assembly.Load(raw);
foreach (var (type, method) in new[]
{
    (client + "ClientThread", "Process"), (server + "ServerThread", "Process"),
    (server + "ServerSystemSupplyChunks", "GeneratorThreadLoop")
})
{
    var host = intact.GetType(type, true)!;
    RuntimeHelpers.PrepareMethod(host.GetMethod(method, flags)!.MethodHandle);
    RuntimeHelpers.PrepareMethod(host.GetMethod("VintagePortIdleWait", flags)!.MethodHandle);
}

if (!stock)
{
    // Exercise the real synchronized methods first, including a notification just before Wait.
    var gate = intact.GetType("VintagePort.GenerationWorkers", true)!;
    var wait = gate.GetMethod("Wait", flags)!.CreateDelegate<Action<int, int>>();
    var signal = gate.GetMethod("Signal", flags)!.CreateDelegate<Action>();
    int Epoch() => (int)gate.GetField("Generation", flags)!.GetValue(null)!;
    int earlier = Epoch();
    signal();
    if (!Task.Run(() => wait(earlier, 5000)).Wait(1000)) throw new Exception("Lost a pre-wait notification.");
    int version = Epoch();
    using var started = new CountdownEvent(4);
    var stages = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
    {
        started.Signal();
        wait(version, 5000);
    }, TaskCreationOptions.LongRunning)).ToArray();
    if (!started.Wait(2000) || stages.Any(t => t.IsCompleted)) throw new Exception("Worker did not park.");
    signal();
    if (!Task.WaitAll(stages, 1000)) throw new Exception("Signaling did not wake every stage.");
}

// Record requested delays in a disposable copy, so scheduling jitter cannot affect the assertions.
using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(game);
resolver.AddSearchDirectory(Path.Combine(game, "Lib"));
using var image = ModuleDefinition.ReadModule(new MemoryStream(raw), new ReaderParameters { AssemblyResolver = resolver });
var writers = new[] { image.GetType(server + "ChunkServerThread"), image.GetType(server + "ServerSystemSupplyChunks") }
    .SelectMany(type => type.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
    .Where(op => op.Operand is MethodReference call && call.DeclaringType.Name == "ConcurrentIndexedFifoQueue`1"
        && call.Name is "Enqueue" or "EnqueueWithoutAddingToIndex" or "Requeue").ToArray();
if (writers.Length != 4 || writers.Any(op => op.Next.Operand is not MethodReference
    { Name: "Signal", DeclaringType.FullName: "VintagePort.GenerationWorkers" }))
    throw new Exception("A generation queue writer lacks a wakeup.");
foreach (var method in image.Types.SelectMany(t => t.Methods).Where(m => m.Name == "VintagePortIdleWait"))
{
    foreach (var op in method.Body.Instructions)
    {
        if (op.Operand is MethodReference call && call.Name is "Wait" or "Sleep")
            op.Operand = image.ImportReference(typeof(Recorder).GetMethod(call.Name)!);
    }
}
using var bytes = new MemoryStream();
image.Write(bytes);
bytes.Position = 0;
var lib = AssemblyLoadContext.Default.LoadFromStream(bytes);
object Blank(string name) => RuntimeHelpers.GetUninitializedObject(lib.GetType(name, true)!);
static FieldInfo Field(object obj, string name) => obj.GetType().GetField(name, flags)!;
static void Set(object obj, string name, object value) => Field(obj, name).SetValue(obj, value);
void Check(object worker, int original, int? expectedWait)
{
    Recorder.Delay = 0;
    worker.GetType().GetMethod("VintagePortIdleWait", flags)!.Invoke(worker, null);
    int expected = !stock && expectedWait.HasValue ? expectedWait.Value : -original;
    if (Recorder.Delay != expected) throw new Exception($"{worker.GetType().Name} requested {Recorder.Delay}, expected {expected}.");
}

var clientMain = Blank(client + "ClientMain");
var serverMain = Blank(server + "ServerMain");
foreach (var (systemName, deadline) in new (string, int?)[]
{
    ("SystemCompressChunks", 21), ("ClientSystemRelight", 11), ("SystemChunkVisibilityCalc", 11),
    ("ServerSystemCompressChunks", 11), ("ServerSystemRelight", 11),
    ("SystemNetworkProcess", null), ("ChunkTesselatorManager", null), ("ServerSystemAsync", null)
})
{
    bool isServer = systemName.StartsWith("Server");
    string prefix = isServer ? server : client;
    var system = Blank(prefix + systemName);
    var worker = Blank(prefix + (isServer ? "ServerThread" : "ClientThread"));
    var systems = Array.CreateInstance(system.GetType().BaseType!, 1);
    systems.SetValue(system, 0);
    Set(worker, isServer ? "serversystems" : "clientsystems", systems);
    Set(worker, isServer ? "server" : "game", isServer ? serverMain : clientMain);
    Set(worker, "totalPassedTime", new Stopwatch());
    if (isServer) Set(worker, "SleepMs", 2);
    else Set(worker, "lastFramePassedTime", new Stopwatch());
    if (systemName == "ServerSystemAsync") Set(worker, "vintagePortInterval", 10);
    else worker.GetType().GetMethod("Update", flags)!.Invoke(worker, null);
    int original = isServer ? 2 : 5;
    Check(worker, original, deadline);
    if (!deadline.HasValue) continue;
    Set(system, isServer ? "millisecondsSinceStartSeperateThread" : "threadMillisecondsSinceStart", -4L);
    Check(worker, original, deadline - 4);
    Set(isServer ? worker : clientMain, isServer ? "ShouldPause" : "threadsShouldExit", true);
    Check(worker, original, null);
    Set(isServer ? worker : clientMain, isServer ? "ShouldPause" : "threadsShouldExit", false);
    Set(worker, "vintagePortInterval", -1);
    Check(worker, original, null);
}

var supply = Blank(server + "ServerSystemSupplyChunks");
var chunk = Blank(server + "ChunkServerThread");
var queue = RuntimeHelpers.GetUninitializedObject(Field(chunk, "requestedChunkColumns").FieldType);
Set(supply, "server", serverMain);
Set(supply, "chunkthread", chunk);
Set(chunk, "requestedChunkColumns", queue);
Check(supply, 1, 32);
Set(supply, "pauseAllWorldgenThreads", 1);
Check(supply, 1, null);
Set(supply, "pauseAllWorldgenThreads", 0);
Set(serverMain, "stopped", true);
Check(supply, 1, null);
Set(serverMain, "stopped", false);
Set(queue, "end", 1u);
Check(supply, 1, null);
Console.WriteLine($"PASS worker deadlines, queue, pause and shutdown (stock={stock})");

public static class Recorder
{
    public static int Delay;
    public static void Wait(int generation, int millis) => Delay = millis;
    public static void Sleep(int millis) => Delay = -millis;
}
