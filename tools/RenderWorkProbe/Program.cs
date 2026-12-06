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

var raw = File.ReadAllBytes(args[1]);
var intact = Assembly.Load(raw);
using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(game);
resolver.AddSearchDirectory(Path.Combine(game, "Lib"));
using var image = ModuleDefinition.ReadModule(new MemoryStream(raw), new ReaderParameters { AssemblyResolver = resolver });
var policy = image.GetType("VintagePort.RenderPolicy").Fields.Single(f => f.Name == "Stock");
var patched = image.Types.SelectMany(t => t.Methods).Where(m => m.HasBody &&
    m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand == policy)).ToList();
Check(patched.Count == 23, $"Unexpected number of patched methods: {patched.Count}");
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

var setters = patched.Where(m => m.DeclaringType.Name == "ShaderProgramBase").ToArray();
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
Console.SetOut(output);
var message = log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Single();
Check(message.StartsWith(stock ? "VintagePort render original" : "VintagePort render skipping"), "Wrong activation log");
Console.WriteLine($"{message}. Verified 20 setters, 6 empty arrays, texture side effects and 4 guarded frame sequences.");

public static class Recorder
{
    public static readonly List<int> Locations = new();
    public static readonly List<string> Calls = new();
    public static void Upload(int location) => Locations.Add(location);
    public static void State(string name) => Calls.Add(name);
    public static void Reset() { Locations.Clear(); Calls.Clear(); }
}
