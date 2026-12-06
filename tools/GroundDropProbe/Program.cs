using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string ns = "Vintagestory.Client.NoObf.";
const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
string game = Path.GetFullPath(args[0]);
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
var intact = Assembly.Load(raw);
RuntimeHelpers.PrepareMethod(intact.GetType(ns + "InventoryItemRenderer", true)!
    .GetMethod("GetItemStackRenderInfo")!.MethodHandle);
RuntimeHelpers.PrepareMethod(intact.GetType(ns + "ChunkRenderer", true)!
    .GetMethod("VintagePortDropCull", hidden)!.MethodHandle);

// Verify the actual game's contract before simulating its GL state transitions.
using var essentials = ModuleDefinition.ReadModule(Path.Combine(game, "Mods", "VSEssentials.dll"));
var entity = essentials.GetType("Vintagestory.GameContent.EntityItemRenderer")
    .Methods.Single(m => m.Name == "DoRender3DOpaque").Body.Instructions;
var toggles = entity.Where(i => i.Operand is MethodReference
    { Name: "GlDisableCullFace" or "GlEnableCullFace" or "RenderMultiTextureMesh" }).ToArray();
var checks = entity.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "CullFaces" }).ToArray();
if (!toggles.Select(i => ((MethodReference)i.Operand).Name).SequenceEqual(
    new[] { "GlDisableCullFace", "RenderMultiTextureMesh", "GlEnableCullFace" }) ||
    checks.Length != 2 || checks.Any(i => i.Next.OpCode.Code is not (Code.Brtrue or Code.Brtrue_S)) ||
    checks[0].Offset > toggles[0].Offset || checks[1].Offset < toggles[1].Offset)
    throw new Exception("Unexpected EntityItemRenderer culling contract.");

using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(game);
resolver.AddSearchDirectory(Path.Combine(game, "Lib"));
using var image = ModuleDefinition.ReadModule(new MemoryStream(raw), new ReaderParameters { AssemblyResolver = resolver });
var decision = image.GetType(ns + "ChunkRenderer").Methods.Single(m => m.Name == "VintagePortDropCull");
var query = decision.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "IsEnabled" });
query.Operand = image.ImportReference(typeof(FakeGl).GetMethod(nameof(FakeGl.IsEnabled))!);

// In a disposable copy retain the real block/pass predicate, injected call and
// CullFaces assignment. Skip world setup, texture loading and the mod callbacks.
var info = image.GetType(ns + "InventoryItemRenderer").Methods.Single(m => m.Name == "GetItemStackRenderInfo");
var code = info.Body.Instructions;
var store = code.Single(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference { Name: "CullFaces" });
if (store.Previous.Operand != decision ||
    code.Count(i => i.Offset > store.Offset && i.Operand is MethodReference { Name: "OnBeforeRender" }) != 2)
    throw new Exception("The drop correction must run before slot and collectible callbacks.");
var slice = code.Where(i => i.Offset >= 0x02dd && i.Offset <= store.Offset).ToArray();
var ctor = (MethodReference)code.First(i => i.OpCode == OpCodes.Newobj &&
    i.Operand is MethodReference { DeclaringType.Name: "ItemRenderInfo" }).Operand;
info.Parameters[1].ParameterType = info.Body.Variables[0].VariableType;
code.Clear();
var il = info.Body.GetILProcessor();
il.Emit(OpCodes.Ldarg_1);
il.Emit(OpCodes.Stloc_0);
il.Emit(OpCodes.Newobj, ctor);
il.Emit(OpCodes.Stloc_1);
foreach (var op in slice) il.Append(op);
il.Emit(OpCodes.Ldloc_1);
il.Emit(OpCodes.Ret);

using var output = new MemoryStream();
image.Write(output);
var client = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(output.ToArray()));
var chunks = client.GetType(ns + "ChunkRenderer", true)!;
var renderInfo = client.GetType(ns + "InventoryItemRenderer", true)!.GetMethod(info.Name)!;
var parameters = renderInfo.GetParameters();
var world = RuntimeHelpers.GetUninitializedObject(parameters[0].ParameterType);
var stageField = world.GetType().GetField("currentRenderStage", BindingFlags.Instance | BindingFlags.NonPublic)!;
var stack = RuntimeHelpers.GetUninitializedObject(parameters[1].ParameterType);
var blockField = stack.GetType().GetField("block", BindingFlags.Instance | BindingFlags.NonPublic)!;
var block = RuntimeHelpers.GetUninitializedObject(blockField.FieldType);
var passField = block.GetType().GetField("RenderPass")!;
var cullField = renderInfo.ReturnType.GetField("CullFaces")!;
var stdout = Console.Out;
int cases = 0;
foreach (bool enabled in new[] { false, true })
foreach (bool incoming in new[] { false, true })
{
    chunks.GetField("vintagePortTwoSided", hidden)!.SetValue(null, enabled);
    chunks.GetField("vintagePortDropsLogged", hidden)!.SetValue(null, false);
    using var log = new StringWriter();
    Console.SetOut(log);
    foreach (var target in Enum.GetValues(parameters[2].ParameterType))
    foreach (var stage in Enum.GetValues(stageField.FieldType))
    foreach (int pass in new[] { -1, 0, 1, 3, 5, 8 })
    {
        blockField.SetValue(stack, pass < 0 ? null : block);
        passField.SetValue(block, Enum.ToObject(passField.FieldType, Math.Max(0, pass)));
        stageField.SetValue(world, stage);
        FakeGl.Cull = incoming;
        FakeGl.Queries = 0;
        var result = renderInfo.Invoke(null, new[] { world, stack, target, 0f })!;
        bool cull = (bool)cullField.GetValue(result)!;
        bool vanilla = pass is 0 or 5;
        bool affected = enabled && vanilla && target.ToString() == "Ground" && stage.ToString() == "Opaque";
        bool during = cull && incoming;
        bool after = cull ? incoming : true;
        if (FakeGl.Queries != (affected ? 1 : 0) ||
            (affected ? during || after != incoming : cull != vanilla))
            throw new Exception($"Unexpected drop state for {target}, {stage}, pass {pass}, enabled={enabled}, incoming={incoming}");
        cases++;
    }
    Console.SetOut(stdout);
    var marker = enabled ? $"two-sided (incoming GL_CULL_FACE={(incoming ? 1 : 0)})" : "original (opaque ground blocks)";
    if (log.ToString().Trim() != "VintagePort drops " + marker) throw new Exception("Expected one drop diagnostic.");
}
Console.WriteLine($"PASS  {cases} dropped-block, inventory, hand, shadow and opt-out cases.");

public static class FakeGl
{
    public static bool Cull;
    public static int Queries;
    public static bool IsEnabled(int cap)
    {
        if (cap != 0x0B44) throw new Exception("Expected GL_CULL_FACE.");
        Queries++;
        return Cull;
    }
}
