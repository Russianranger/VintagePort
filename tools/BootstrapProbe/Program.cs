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
var expectedId = new Guid(optimized ? "7066be3d-4e4d-4623-a145-24ed7ddd6f88" : "83c0addd-72c9-42ba-a23e-5e05fe098ba0");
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
