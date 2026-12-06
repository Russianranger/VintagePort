using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class GroundDrops
{
    public static void Apply(ModuleDefinition module)
    {
        const string ns = "Vintagestory.Client.NoObf.";
        var chunks = module.GetType(ns + "ChunkRenderer");
        var game = module.GetType(ns + "ClientMain");
        var stage = game.Fields.Single(f => f.Name == "currentRenderStage");
        var inventory = module.GetType(ns + "InventoryItemRenderer");
        var info = inventory.Methods.Single(m => m.Name == "GetItemStackRenderInfo");
        var code = info.Body.Instructions;
        var store = code.Single(i => i.OpCode == OpCodes.Stfld &&
            i.Operand is FieldReference { Name: "CullFaces", DeclaringType.Name: "ItemRenderInfo" });
        if (!info.IsStatic || info.Parameters[0].ParameterType.FullName != game.FullName ||
            info.Parameters[2].ParameterType.Name != "EnumItemRenderTarget" || store.Offset != 0x0307 ||
            code.Count(i => i.Offset > store.Offset && i.Operand is MethodReference { Name: "OnBeforeRender" }) != 2)
            throw new InvalidDataException("Unexpected 1.22.7 item culling or render callbacks.");

        // The stock expression is true only for opaque/topsoil blocks. All its
        // branches land on this store. Keep that target and both later mod callbacks.
        var decide = CreateDecision(chunks, stage, info.Parameters[2].ParameterType);
        var field = (FieldReference)store.Operand;
        var il = info.Body.GetILProcessor();
        store.OpCode = OpCodes.Ldarg_0;
        store.Operand = null;
        var target = il.Create(OpCodes.Ldarg_2);
        var call = il.Create(OpCodes.Call, decide);
        il.InsertAfter(store, target);
        il.InsertAfter(target, call);
        il.InsertAfter(call, il.Create(OpCodes.Stfld, field));
    }

    private static MethodDefinition CreateDecision(TypeDefinition chunks, FieldDefinition stage, TypeReference target)
    {
        var module = chunks.Module;
        var twoSided = chunks.Fields.Single(f => f.Name == "vintagePortTwoSided");
        var methods = module.GetMemberReferences().OfType<MethodReference>().ToList();
        var enabled = methods.First(m => m.FullName ==
            "System.Boolean OpenTK.Graphics.OpenGL.GL::IsEnabled(OpenTK.Graphics.OpenGL.EnableCap)");
        var writeLine = methods.First(m => m.FullName == "System.Void System.Console::WriteLine(System.String)");
        var logged = new FieldDefinition("vintagePortDropsLogged",
            FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Boolean);
        chunks.Fields.Add(logged);
        var method = new MethodDefinition("VintagePortDropCull",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        method.Parameters.Add(new ParameterDefinition(stage.DeclaringType));
        method.Parameters.Add(new ParameterDefinition(target));
        chunks.Methods.Add(method);

        var il = method.Body.GetILProcessor();
        var result = il.Create(OpCodes.Ldarg_0);
        var query = il.Create(OpCodes.Ldc_I4, 0x0B44); // GL_CULL_FACE
        var logOff = il.Create(OpCodes.Ldstr, "VintagePort drops two-sided (incoming GL_CULL_FACE=0)");
        var log = il.Create(OpCodes.Call, writeLine);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, result);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_4); // EnumItemRenderTarget.Ground
        il.Emit(OpCodes.Bne_Un_S, result);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, stage);
        il.Emit(OpCodes.Ldc_I4_1); // EnumRenderStage.Opaque, excluding both shadow passes
        il.Emit(OpCodes.Bne_Un_S, result);
        il.Emit(OpCodes.Ldsfld, twoSided);
        il.Emit(OpCodes.Brtrue_S, query);
        il.Emit(OpCodes.Ldsfld, logged);
        il.Emit(OpCodes.Brtrue_S, result);
        il.Emit(OpCodes.Ldstr, "VintagePort drops original (opaque ground blocks)");
        il.Emit(OpCodes.Br_S, log);

        // EntityItemRenderer leaves GL alone for true. For false it disables culling
        // around the draw, then enables it. Only request that pair when starting on.
        il.Append(query);
        il.Emit(OpCodes.Call, enabled);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Starg_S, method.Parameters[0]);
        il.Emit(OpCodes.Ldsfld, logged);
        il.Emit(OpCodes.Brtrue_S, result);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brtrue_S, logOff);
        il.Emit(OpCodes.Ldstr, "VintagePort drops two-sided (incoming GL_CULL_FACE=1)");
        il.Emit(OpCodes.Br_S, log);
        il.Append(logOff);
        il.Append(log);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stsfld, logged);
        il.Append(result);
        il.Emit(OpCodes.Ret);
        return method;
    }
}
