// Replacement game entry point for the disposable host test only. The real TouchController
// executable must preload its patched VintagestoryLib before this method runs.
using System.Reflection;
using System.Runtime.CompilerServices;

var renderer = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "VintagestoryLib");
var expected = Path.Combine(AppContext.BaseDirectory, "TouchController.VintagestoryLib.dll");
if (renderer.Location != expected || Assembly.Load("VintagestoryLib") != renderer)
    throw new InvalidOperationException("The game is binding to a different renderer.");

var bootstrap = Assembly.GetEntryAssembly()!.GetType("TouchController.TouchBootstrap", throwOnError: true)!;
if (bootstrap.GetProperty("Installed")!.GetValue(null) is not true)
    throw new InvalidOperationException("Touch controls were not initialized before game entry.");
bootstrap.GetMethod("Install")!.Invoke(null, null); // The mod loader also invokes this on world entry.

var chunks = renderer.GetType("Vintagestory.Client.NoObf.ChunkRenderer", throwOnError: true)!;
var setup = chunks.GetMethod("VintagePortBeginOpaque", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new MissingMethodException("The touch bootstrap discarded the terrain patch.");
RuntimeHelpers.PrepareMethod(setup.MethodHandle);
RuntimeHelpers.PrepareMethod(chunks.GetMethod("RenderOpaque")!.MethodHandle);
Console.WriteLine("PASS  Verified controls and terrain code before game entry and after repeated initialization.");
