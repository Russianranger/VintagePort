// Replacement game entry point for the disposable host test only. The real TouchController
// executable must preload its patched VintagestoryLib before this method runs.
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;

if (args.Contains("--probe-startup-failure"))
    throw new InvalidOperationException("must-not-appear-in-diagnostics");

var renderer = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "VintagestoryLib");
var expected = Path.Combine(AppContext.BaseDirectory, "TouchController.VintagestoryLib.dll");
if (renderer.Location != expected || Assembly.Load("VintagestoryLib") != renderer)
    throw new InvalidOperationException("The game is binding to a different renderer.");

var entry = Assembly.GetEntryAssembly()!;
if (entry.GetName().Name != "VintagePort.Mesh" || entry.EntryPoint?.DeclaringType?.FullName != "VintagePort.MeshBootstrap")
    throw new InvalidOperationException("The runtime bypassed the mesh startup shim.");
var api = Assembly.Load("VintagestoryAPI");
bool optimized = Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_MESH") != "1";
var expectedId = new Guid(optimized ? "96045dd5-de54-436f-b492-76c2055f2459" : "83c0addd-72c9-42ba-a23e-5e05fe098ba0");
var poolType = api.GetType("Vintagestory.API.Client.MeshDataPool", true)!;
if (api.ManifestModule.ModuleVersionId != expectedId ||
    (poolType.GetMethod("VintagePortUpdateFragmentation", BindingFlags.Instance | BindingFlags.NonPublic) != null) != optimized)
    throw new InvalidOperationException("Unexpected API binding.");
var controller = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "TouchController");
var bootstrap = controller.GetType("TouchController.TouchBootstrap", throwOnError: true)!;
if (bootstrap.GetProperty("Installed")!.GetValue(null) is not true)
    throw new InvalidOperationException("Touch controls were not initialized before game entry.");
bootstrap.GetMethod("Install")!.Invoke(null, null); // The mod loader also invokes this on world entry.

var chunks = renderer.GetType("Vintagestory.Client.NoObf.ChunkRenderer", throwOnError: true)!;
var setup = chunks.GetMethod("VintagePortBeginOpaque", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new MissingMethodException("The touch bootstrap discarded the terrain patch.");
RuntimeHelpers.PrepareMethod(setup.MethodHandle);
RuntimeHelpers.PrepareMethod(chunks.GetMethod("RenderOpaque")!.MethodHandle);
// The 0.3.2 DLL passed the preload check but re-enabled culling before topsoil.
// Check the actual sequence in the loaded binary, independent of the patch generator.
using var image = ModuleDefinition.ReadModule(renderer.Location);
var opaque = image.GetType(chunks.FullName!).Methods.Single(m => m.Name == "RenderOpaque");
var stages = opaque.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
    .Where(m => (m.DeclaringType.Name, m.Name) is
        ("ChunkRenderer", "VintagePortBeginOpaque" or "VintagePortObserveTopsoil") or
        ("ClientPlatformAbstract", "GlEnableCullFace" or "GlDisableCullFace") or
        ("MeshDataPoolManager", "Render") or ("ShaderProgramBase", "Use" or "Stop"))
    .Select(m => m.Name).ToArray();
string[] expectedStages = {
    "VintagePortBeginOpaque", "Use", "Render", "Stop",
    "Use", "VintagePortObserveTopsoil", "Render", "Stop",
    "GlDisableCullFace", "Use", "Render", "Render", "GlEnableCullFace", "Render", "Stop"
};
if (!stages.SequenceEqual(expectedStages))
    throw new InvalidOperationException("Unexpected terrain sequence: " + string.Join(", ", stages));
RuntimeHelpers.PrepareMethod(chunks.GetMethod("VintagePortObserveTopsoil",
    BindingFlags.Static | BindingFlags.NonPublic)!.MethodHandle);
Console.WriteLine("PASS  Verified startup, opaque and topsoil continuity, and later culling transitions.");

// Compile the exact modified client and server bodies against both API bindings.
// A malformed jump, mismatched field type or missing helper can otherwise hide
// until the player opens a world.
var hookMethods = image.Types.SelectMany(t => t.Methods).Where(m => m.HasBody &&
    m.Body.Instructions.Any(i => i.Operand is MemberReference r &&
        r.DeclaringType?.FullName == "VintagePort.FramePhases")).ToArray();
var markers = hookMethods.Where(m => m.DeclaringType.Name == "ChunkRenderer")
    .OrderBy(m => m.Name switch { "RenderOpaque" => 0, "RenderOIT" => 1, "RenderAfterOIT" => 2, _ => 3 })
    .SelectMany(m => m.Body.Instructions).Where(i => i.Operand is MethodReference mr &&
        mr.DeclaringType.FullName == "VintagePort.FramePhases").ToArray();
if (markers.Length != 12 || markers.Where((i, n) => n % 2 == 0
        ? ((MethodReference)i.Operand).Name != "BeginTerrain" || i.Next.Operand is not MethodReference { Name: "Use" }
        : ((MethodReference)i.Operand).Name != "EndTerrain" || (int)i.Previous.Operand != n / 2 ||
            i.Previous.Previous.Operand is not MethodReference { Name: "Stop" }).Any())
    throw new InvalidOperationException("Pass timing lost a shader boundary.");
if (hookMethods.Length != 11)
    throw new InvalidOperationException("Unexpected phase hook count " + hookMethods.Length);
foreach (var method in hookMethods)
    RuntimeHelpers.PrepareMethod(renderer.ManifestModule.ResolveMethod(method.MetadataToken.ToInt32())!.MethodHandle);

var phases = entry.GetType("VintagePort.FramePhases", true)!;
T Hook<T>(string name) where T : Delegate => phases.GetMethod(name)!.CreateDelegate<T>();
var reset = Hook<Action>("AfterSwap");
var start = Hook<Action>("EnterFrame");
var client = Hook<Action<bool>>("EnterClient");
var update = Hook<Action>("AfterUpdate");
var beginPass = Hook<Action>("BeginTerrain");
var endPass = Hook<Action<int>>("EndTerrain");
var world = Hook<Action>("AfterWorld");
var tasks = Hook<Action>("AfterTasks");
var blit = Hook<Action>("AfterBlit");
var done = Hook<Action>("BeforeSwap");
var dialog = Hook<Action<object, bool>>("Dialog");
var tick = Hook<Action<long>>("ServerTick");
void PlayFrame()
{
    start();
    client(false);
    update();
    for (int id = 0; id < 6; id++) { beginPass(); endPass(id); }
    world();
    tasks();
    blit();
    done();
    tick(100);
    reset();
}
reset();
for (int i = 0; i < 100; i++) PlayFrame();
long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1000; i++) PlayFrame();
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
if (allocated != 0) throw new Exception($"Frame markers allocated {allocated} bytes.");

var real = Console.Out;
using var buffer = new StringWriter();
try
{
    Console.SetOut(buffer);
    var handbook = new Vintagestory.GameContent.GuiDialogSurvivalHandbook();
    // Simulate a long input dispatch before OpenTK invokes its frame callback.
    dialog(handbook, true);
    Thread.Sleep(115);
    start();
    client(true);
    update();
    beginPass();
    Thread.Sleep(5);
    endPass(3);
    world();
    tasks();
    blit();
    done();
    reset();
    dialog(new object(), true);
    PlayFrame();
    dialog(handbook, false);
    PlayFrame();
    // Force the aggregate windows to flush without a 10-second test sleep.
    var record = phases.GetField("render", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    record.GetType().GetField("window", BindingFlags.NonPublic | BindingFlags.Instance)!
        .SetValue(record, System.Diagnostics.Stopwatch.GetTimestamp() - 11 * System.Diagnostics.Stopwatch.Frequency);
    PlayFrame();
    var server = phases.GetField("server", BindingFlags.NonPublic | BindingFlags.Static)!;
    server.SetValue(null, null);
    tick(11 * System.Diagnostics.Stopwatch.Frequency);
}
finally { Console.SetOut(real); }
var lines = buffer.ToString().Split('\n');
var opened = lines.Single(l => l.Contains("handbook=open"));
long Number(string line, string key) => long.Parse(line.Split(' ').Single(s => s.StartsWith(key + "=")).Split('=')[1]);
var sum = new[] { "dispatch", "setup", "update", "world", "tasks", "composition", "gui" }
    .Sum(label => Number(opened, label + "Us"));
var terrain = lines.Single(l => l.StartsWith("VintagePort terrain "));
if (Number(terrain, "passes") != 1103 * 6 + 1 || Number(terrain, "liquidUs") < 4000 ||
    Number(terrain, "maxPassUs") < 4000 || Number(terrain, "maxPassEndMs") <= 0)
    throw new Exception("Unexpected terrain pass attribution " + terrain);
var summary = lines.Single(l => l.StartsWith("VintagePort phases "));
if (!opened.Contains("paused=1") || Number(opened,"dispatchUs") < 100000 ||
    Math.Abs(Number(opened,"workUs") - sum) > 7 || !lines.Any(l => l.Contains("handbook=close")) ||
    lines.Count(l => l.StartsWith("VintagePort detail ")) != 2 || Number(summary, "pausedFrames") != 1 ||
    Number(summary, "over100") != 1 || !lines.Any(l => l.Contains("ticks=1 totalUs=11000000 maxUs=11000000")))
    throw new Exception("Unexpected phase attribution " + buffer);
Console.WriteLine("PASS  Client and server hook JIT, allocation-free normal frames, handbook transitions and stall timing.");

namespace Vintagestory.GameContent
{
    internal sealed class GuiDialogSurvivalHandbook { }
}
