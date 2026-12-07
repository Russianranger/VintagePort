using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string client = "Vintagestory.Client.NoObf.";
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
var stock = Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_RENDER") == "1";
var game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    foreach (var folder in new[] { game, Path.Combine(game, "Lib") })
    {
        var path = Path.Combine(folder, name.Name + ".dll");
        if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
    }
    return null;
};
static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
}

Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(args[1])!, "VintagePort.Mesh.dll"));
var raw = File.ReadAllBytes(args[1]);
var intact = Assembly.Load(raw);
using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(game);
resolver.AddSearchDirectory(Path.Combine(game, "Lib"));
using var image = ModuleDefinition.ReadModule(new MemoryStream(raw), new ReaderParameters { AssemblyResolver = resolver });
var policy = image.GetType("VintagePort.RenderPolicy").Fields.Single(f => f.Name == "Stock");
var patched = image.Types.SelectMany(t => t.Methods).Where(m => m.HasBody &&
    m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand == policy)).ToList();
Check(patched.Count == 27, $"Unexpected number of patched methods: {patched.Count}");
foreach (var method in patched)
{
    // Verify the actual shipped method, before substituting any GL calls.
    var handle = intact.ManifestModule.ResolveMethod(method.MetadataToken.ToInt32())!.MethodHandle;
    RuntimeHelpers.PrepareMethod(handle);
}

// Inspect every guarded interval in the frame passes. A guard must never cover
// a render, a clear, another uniform, or anything outside these adjacent calls.
foreach (var (name, expected) in new[]
{
    ("BlitPrimaryToDefault", "get_ClientSize,get_ClientSize,Viewport"),
    ("RenderPostprocessingEffects", "get_ClientSize,get_ClientSize,Viewport;Uniform"),
    ("OnRenderBefore", "LoadFrameBuffer")
})
{
    var ops = patched.Single(m => m.Name == name).Body.Instructions;
    var spans = new List<string>();
    foreach (var guard in ops.Where(i => i.Operand == policy))
    {
        var start = guard.Next;
        if (name == "OnRenderBefore")
        {
            Check(start.OpCode == OpCodes.Brtrue_S && start.Next.Next.OpCode == OpCodes.Isinst &&
                start.Next.Next.Operand is TypeReference { Name: "ClientPlatformWindows" }, "backend or bypass check");
            var load = (Instruction)start.Operand;
            Check(load.OpCode == OpCodes.Ldc_I4_0 && load.Previous.Operand == load.Next.Next &&
                ops.Take(ops.IndexOf(guard)).Last(i => i.Operand is MethodReference).Operand is MethodReference
                { Name: "UnloadFrameBuffer" }, "liquid depth restore");
            start = load.Previous;
        }
        else Check(start.OpCode == OpCodes.Brfalse, $"Missing stock bypass in {name}");
        var body = ops.Skip(ops.IndexOf(start) + 1).TakeWhile(i => i != start.Operand).ToList();
        if (body.Last().Operand is MethodReference { Name: "Uniform" })
            Check(body.Single(i => i.OpCode == OpCodes.Ldstr).Operand is "frameSize", "unexpected SSAO uniform");
        spans.Add(string.Join(",", body.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name)));
    }
    Check(string.Join(";", spans) == expected, $"Unexpected duplicate call span in {name}");
}

var setters = patched.Where(m => m.DeclaringType.Name == "ShaderProgramBase" && m.Name is not ("Use" or "Stop")).ToArray();
foreach (var setter in setters)
{
    // Leave the original location on the stack for the recorder. All other
    // GL arguments are evaluated and discarded in this disposable copy only.
    var il = setter.Body.GetILProcessor();
    foreach (var op in setter.Body.Instructions.ToArray())
    {
        if (op.Operand is not MethodReference { DeclaringType.FullName: "OpenTK.Graphics.OpenGL.GL" } gl) continue;
        bool upload = gl.Name.StartsWith("Uniform", StringComparison.Ordinal);
        for (int n = upload ? 1 : 0; n < gl.Parameters.Count; n++) il.InsertBefore(op, il.Create(OpCodes.Pop));
        if (!upload) il.InsertBefore(op, il.Create(OpCodes.Ldstr, gl.Name));
        op.Operand = image.ImportReference(typeof(Recorder).GetMethod(upload ? "Upload" : "State")!);
    }
}
// Keep Use/Stop intact except for the driver, game settings and platform globals.
// Count real uniform uploads and exercise the game's OrderedDictionary both ways.
var setup = patched.Single(m => m.Name == "Use");
var stop = patched.Single(m => m.Name == "Stop");
foreach (var method in new[] { setup, stop })
{
    var il = method.Body.GetILProcessor();
    foreach (var op in method.Body.Instructions.ToArray())
    {
        if (op.Operand is FieldReference { Name: "Platform" })
        {
            op.OpCode = OpCodes.Ldnull;
            op.Operand = null;
        }
        if (op.Operand is not MethodReference call) continue;
        switch (call.Name)
        {
            case "get_ShaderUniforms": case "get_FrameBuffers":
                op.OpCode = OpCodes.Pop;
                op.Operand = null;
                var field = typeof(Recorder).GetField(call.Name == "get_ShaderUniforms" ? "Uniforms" : "Buffers")!;
                il.InsertAfter(op, il.Create(OpCodes.Castclass, call.ReturnType));
                il.InsertAfter(op, il.Create(OpCodes.Ldsfld, image.ImportReference(field)));
                break;
            case "UseProgram": op.OpCode = OpCodes.Pop; op.Operand = null; break;
            case "get_ViewDistance": op.OpCode = OpCodes.Ldc_I4; op.Operand = 192; break;
            case "get_LodBias": op.OpCode = OpCodes.Ldc_R4; op.Operand = 1f; break;
            case "Bind": case "Unbind":
                op.OpCode = OpCodes.Call;
                op.Operand = image.ImportReference(typeof(Recorder).GetMethod(call.Name)!);
                break;
        }
    }
}
// Supply unpacked chunk data, then run the original flood fill, queue, face
// mapping, and freshness writes. In this copy only, allow forced stock scans.
var scan = patched.Single(m => m.Name == "RegenTraversabilityGraph");
var scanIl = scan.Body.GetILProcessor();
foreach (var op in scan.Body.Instructions.ToArray())
{
    if (op.Operand == policy) op.Operand = image.ImportReference(typeof(Recorder).GetField("StockScan")!);
    if (op.Operand is FieldReference { Name: "WorldMap" })
    {
        op.OpCode = OpCodes.Nop;
        op.Operand = null;
    }
    if (op.Operand is not MethodReference call) continue;
    if (call.Name is "GetClientChunk" or "ChunkHasData" or "get_Empty" or "TemporaryUnpack")
    {
        op.OpCode = OpCodes.Call;
        op.Operand = image.ImportReference(typeof(Recorder).GetMethod(call.Name)!);
        if (call.Name == "GetClientChunk") scanIl.InsertAfter(op, scanIl.Create(OpCodes.Castclass, call.ReturnType));
    }
    if (call.Name == "Dequeue")
        scanIl.InsertBefore(op, scanIl.Create(OpCodes.Call, image.ImportReference(typeof(Recorder).GetMethod("Dequeued")!)));
}
using var copy = new MemoryStream();
image.Write(copy);
copy.Position = 0;
var lib = AssemblyLoadContext.Default.LoadFromStream(copy);
var shader = lib.GetType(client + "ShaderProgram", true)!;
var program = RuntimeHelpers.GetUninitializedObject(shader);
var active = shader.BaseType!.GetField("CurrentShaderProgram", flags)!;
active.SetValue(null, program);
var locations = new Dictionary<string, int>();
shader.GetField("uniformLocations")!.SetValue(program, locations);
shader.GetField("customSamplers")!.SetValue(program, new Dictionary<string, int> { ["test"] = 47 });
shader.GetField("clampTToEdge")!.SetValue(program, true);
var log = new StringWriter();
var output = Console.Out;
Console.SetOut(log);
int countChecks = 0;
foreach (var setter in setters)
{
    var method = (MethodInfo)lib.ManifestModule.ResolveMethod(setter.MetadataToken.ToInt32())!;
    var argsForCall = method.GetParameters().Select(p =>
    {
        Type t = p.ParameterType;
        if (t.IsByRef) t = t.GetElementType()!;
        if (t == typeof(string)) return (object)"test";
        if (t == typeof(float[])) return new float[32];
        return RuntimeHelpers.GetUninitializedObject(t);
    }).ToArray();
    bool counted = argsForCall is [_, int, float[]];
    if (counted) argsForCall[1] = 1;
    // Relink the same name twice, including valid location zero and a scalar zero.
    foreach (int location in new[] { -1, 0, 13, -1 })
    {
        locations["test"] = location;
        Recorder.Reset();
        method.Invoke(program, argsForCall);
        Check(Recorder.Locations.SequenceEqual(stock || location != -1 ? new[] { location } : Array.Empty<int>()),
            $"{setter.FullName} upload at {location}");
        string expected = method.Name switch
        {
            "BindTexture2D" => "ActiveTexture,BindTexture,BindSampler,TexParameter",
            "BindTextureCube" => "ActiveTexture,BindTexture,TexParameter",
            _ => ""
        };
        Check(string.Join(",", Recorder.Calls) == expected, $"Texture state changed in {setter.Name}");
    }
    if (counted)
    {
        locations["test"] = 0;
        argsForCall[1] = 0;
        Recorder.Reset();
        method.Invoke(program, argsForCall);
        Check(Recorder.Locations.Count == (stock ? 1 : 0), $"Zero count in {setter.FullName}");
        countChecks++;
    }
    locations.Clear();
    try { method.Invoke(program, argsForCall); throw new Exception("Missing key ignored"); }
    catch (TargetInvocationException e) when (e.InnerException is KeyNotFoundException) { }
}
Check(countChecks == 6, "Missing counted upload");
active.SetValue(null, null);
locations["test"] = -1;
try { shader.GetMethod("Uniform", new[] { typeof(string), typeof(int) })!.Invoke(program, new object[] { "test", 0 });
    throw new Exception("Inactive program accepted"); }
catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { }
var includes = new HashSet<string>();
shader.GetField("includes")!.SetValue(program, includes);
shader.GetField("customSamplers")!.SetValue(program, new Dictionary<string, int>());
var ubos = shader.GetField("ubos")!;
var bindings = Activator.CreateInstance(ubos.FieldType)!;
ubos.SetValue(program, bindings);
var useProgram = shader.GetMethod("Use")!.CreateDelegate<Action>(program);
var stopProgram = shader.GetMethod("Stop")!.CreateDelegate<Action>(program);
var api = Assembly.Load("VintagestoryAPI");
Recorder.Uniforms = RuntimeHelpers.GetUninitializedObject(api.GetType("Vintagestory.API.Client.DefaultShaderUniforms", true)!);
foreach (var name in new[] { "PlayerPos", "LightPosition3D" })
{
    var field = Recorder.Uniforms.GetType().GetField(name)!;
    field.SetValue(Recorder.Uniforms, Activator.CreateInstance(field.FieldType));
}
useProgram();
stopProgram();
long bytes = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1000; i++) { useProgram(); stopProgram(); }
bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
Check(stock ? bytes > 0 : bytes == 0, $"unexpected empty shader allocation ({bytes})");
var ubo = Activator.CreateInstance(lib.GetType(client + "UBO", true)!)!;
ubos.FieldType.GetMethod("Add", new[] { typeof(string), ubo.GetType().BaseType! })!.Invoke(bindings, new[] { "one", ubo });
useProgram();
Check(active.GetValue(null) == program, "lost current shader while binding UBO");
stopProgram();
Check(active.GetValue(null) == null && Recorder.BindingCalls.SequenceEqual(new[] { "bind", "unbind" }), "UBO lifecycle");
ubos.FieldType.GetMethod("Clear")!.Invoke(bindings, null);
var fb = api.GetType("Vintagestory.API.Client.FrameBufferRef", true)!;
var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(fb))!;
for (int i = 0; i < 13; i++) list.Add(RuntimeHelpers.GetUninitializedObject(fb));
Recorder.Buffers = list;
foreach (var op in setup.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr))
    locations.TryAdd((string)op.Operand, locations.Count);
shader.GetField("textureLocations")!.SetValue(program, locations);
foreach (bool shadows in new[] { true, false })
foreach (bool vertex in new[] { true, false })
foreach (bool fragment in new[] { true, false })
{
    shader.BaseType!.GetField("shadowmapQuality")!.SetValue(null, shadows ? 1 : 0);
    includes.Clear();
    if (vertex) includes.Add("fogandlight.vsh");
    if (fragment) includes.Add("fogandlight.fsh");
    Recorder.Reset();
    useProgram();
    stopProgram();
    int pairs = (vertex ? 1 : 0) + (shadows && fragment && (stock || !vertex) ? 1 : 0);
    foreach (var name in new[] { "viewDistance", "viewDistanceLod0" })
        Check(Recorder.Locations.Count(x => x == locations[name]) == pairs, "shadow view limit " + name);
}
Check(Recorder.BindingCalls.Count == 2 && active.GetValue(null) == null, "stale UBO after removal");

var scanner = RuntimeHelpers.GetUninitializedObject(lib.GetType(client + "SystemChunkVisibilityCalc", true)!);
var scanMethod = scanner.GetType().GetMethod(scan.Name, flags)!;
var position = new[] { Activator.CreateInstance(scanMethod.GetParameters()[0].ParameterType) };
Recorder.Chunk = RuntimeHelpers.GetUninitializedObject(lib.GetType(client + "ClientChunk", true)!);
var mask = Recorder.Chunk.GetType().GetField("traversability")!;
var fresh = Recorder.Chunk.GetType().GetField("traversabilityFresh")!;
var block = api.GetType("Vintagestory.API.Common.Block", true)!;
var side = block.GetField("SideOpaque")!;
var types = Array.CreateInstance(block, 64);
for (int i = 0; i < 64; i++)
{
    var b = RuntimeHelpers.GetUninitializedObject(block);
    side.SetValue(b, Activator.CreateInstance(side.FieldType, i));
    types.SetValue(b, i);
}
var queueField = scanner.GetType().GetField("bfsQueue", flags)!;
var queue = Activator.CreateInstance(queueField.FieldType)!;
queueField.SetValue(scanner, queue);
var cells = new int[32768];
scanner.GetType().GetField("Blocks", flags)!.SetValue(scanner, cells);
scanner.GetType().GetField("blocksFast", flags)!.SetValue(scanner, types);
scanner.GetType().GetField("visitedBlock", flags)!.SetValue(scanner, new uint[cells.Length]);
int Scan(bool original)
{
    Recorder.StockScan = original;
    Recorder.Pops = 0;
    fresh.SetValue(Recorder.Chunk, false);
    mask.SetValue(Recorder.Chunk, ushort.MaxValue);
    scanMethod.Invoke(scanner, position);
    Check(fresh.GetValue(Recorder.Chunk) is true && queue.GetType().GetField("Count")!.GetValue(queue) is 0, "unfinished graph");
    return (ushort)mask.GetValue(Recorder.Chunk)!;
}
var random = new Random(2207);
int referencePops = 0, actualPops = 0;
for (int scene = 0; scene < 28; scene++)
{
    for (int i = 0; i < cells.Length; i++)
        cells[i] = scene switch
        {
            0 => 0, 1 => 63, 2 => (i % 32 == 16) ? 63 : 0,
            3 => (i % 32 == 16 && i != 16) ? 63 : 0,
            4 => (i / 1024 == 13) ? 0 : 63,
            5 => 64, // unknown block ID
            _ => scene % 2 == 0 ? random.Next(64) : random.Next(100) < scene * 3 ? 63 : 0
        };
    int reference = Scan(true);
    referencePops += Recorder.Pops;
    Check(Scan(stock) == reference, $"visibility mask differs in scene {scene}");
    actualPops += Recorder.Pops;
    if (!stock && scene == 1) Check(Recorder.Pops == 0, "queued isolated rock seeds");
    if (scene == 0) Check(reference == 32767, "missing face pairs in open space");
}
Check(stock ? actualPops == referencePops : actualPops < referencePops, "visibility queue work");
Console.SetOut(output);
var message = log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Single();
Check(message.StartsWith(stock ? "VintagePort render original" : "VintagePort render skipping"), "Wrong activation log");
Console.WriteLine($"{message}. Verified 20 setters, 6 empty arrays, texture side effects and 4 guarded frame sequences.");

Console.WriteLine($"Empty shader pairs: {bytes} B/1000. Visibility: 28 matching masks, {actualPops} vs {referencePops} stock dequeues.");

public static class Recorder
{
    public static object Uniforms = null!, Buffers = null!, Chunk = null!;
    public static bool StockScan;
    public static int Pops;
    public static void Dequeued() => Pops++;
    public static object GetClientChunk(object map, int x, int y, int z) => Chunk;
    public static bool ChunkHasData(object chunk) => true;
    public static bool get_Empty(object chunk) => false;
    public static bool TemporaryUnpack(object chunk, int[] data) => true;
    public static readonly List<string> BindingCalls = new();
    public static void Bind(object ubo) => BindingCalls.Add("bind");
    public static void Unbind(object ubo) => BindingCalls.Add("unbind");
    public static readonly List<int> Locations = new();
    public static readonly List<string> Calls = new();
    public static void Upload(int location) => Locations.Add(location);
    public static void State(string name) => Calls.Add(name);
    public static void Reset() { Locations.Clear(); Calls.Clear(); }
}
