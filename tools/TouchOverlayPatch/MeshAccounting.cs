using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class MeshAccounting
{
    // Stable 1.22.7 stores non-overlapping locations in vertex order. The sum of
    // the gaps before and between locations is last.VerticesEnd - sum(lengths).
    // This removes the extra walk of the pool on each successful insert/remove.
    public static void Apply(ModuleDefinition module)
    {
        var pool = module.GetType("Vintagestory.API.Client.MeshDataPool");
        var location = module.GetType("Vintagestory.API.Client.ModelDataPoolLocation");
        var insert = pool.Methods.Single(m => m.Name == "InsertAt");
        var remove = pool.Methods.Single(m => m.Name == "RemoveLocation");
        var scan = pool.Methods.Single(m => m.Name == "CalcFragmentation");
        var addCall = insert.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && i.Operand == scan);
        var removeCall = remove.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && i.Operand == scan);
        var scanEnd = scan.Body.Instructions.Last();
        if (addCall.Offset != 0x213 || addCall.Next.OpCode != OpCodes.Ldloc_0 ||
            insert.Body.Variables[0].VariableType != location || removeCall.Offset != 0xb2 ||
            remove.Parameters.Single().ParameterType != location || scanEnd.Offset != 0x90 ||
            scanEnd.OpCode != OpCodes.Ret || scanEnd.Previous.Operand is not FieldReference { Name: "CurrentFragmentation" })
            throw new InvalidDataException("Unexpected 1.22.7 mesh accounting layout.");

        var start = location.Fields.Single(f => f.Name == "VerticesStart");
        var end = location.Fields.Single(f => f.Name == "VerticesEnd");
        var used = pool.Fields.Single(f => f.Name == "UsedVertices");
        var position = pool.Fields.Single(f => f.Name == "verticesPosition");
        var fragmentation = pool.Fields.Single(f => f.Name == "CurrentFragmentation");
        var locations = pool.Fields.Single(f => f.Name == "poolLocations");
        MethodReference ListMethod(string name) => remove.Body.Instructions.Select(i => i.Operand)
            .OfType<MethodReference>().First(m => m.Name == name && m.DeclaringType.FullName == locations.FieldType.FullName);

        // InsertAt runs before TryAppend advances verticesPosition. In particular the
        // first append must still publish zero, while retaining its length for later.
        var live = new FieldDefinition("vintagePortLiveVertices", FieldAttributes.Private, module.TypeSystem.Int32);
        pool.Fields.Add(live);
        var update = new MethodDefinition("VintagePortUpdateFragmentation",
            MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        update.Parameters.Add(new ParameterDefinition("delta", ParameterAttributes.None, module.TypeSystem.Int32));
        pool.Methods.Add(update);
        var il = update.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldfld, live);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, live);

        var nonzero = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, position);
        il.Emit(OpCodes.Brtrue_S, nonzero);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, used);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stfld, fragmentation);
        il.Emit(OpCodes.Ret);

        il.Append(nonzero);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, live);
        il.Emit(OpCodes.Stfld, used);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, locations);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Callvirt, ListMethod("get_Count"));
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, ListMethod("get_Item"));
        il.Emit(OpCodes.Ldfld, end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, live);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, position);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stfld, fragmentation);
        il.Emit(OpCodes.Ret);

        // Reuse the stock success paths. Failed removals and rejected meshes do
        // not reach either call. The insert result is local 0, the removal arg 1.
        void ReplaceScan(MethodDefinition caller, Instruction call, OpCode load, bool subtract)
        {
            var body = caller.Body.GetILProcessor();
            body.InsertBefore(call, body.Create(load));
            body.InsertBefore(call, body.Create(OpCodes.Ldfld, end));
            body.InsertBefore(call, body.Create(load));
            body.InsertBefore(call, body.Create(OpCodes.Ldfld, start));
            body.InsertBefore(call, body.Create(OpCodes.Sub));
            if (subtract) body.InsertBefore(call, body.Create(OpCodes.Neg));
            call.Operand = update;
        }
        ReplaceScan(insert, addCall, OpCodes.Ldloc_0, false);
        ReplaceScan(remove, removeCall, OpCodes.Ldarg_1, true);

        // Keep the public full recomputation available to mods and resynchronize
        // our private count after an explicit scan.
        var full = scan.Body.GetILProcessor();
        full.InsertBefore(scanEnd, full.Create(OpCodes.Ldarg_0));
        full.InsertBefore(scanEnd, full.Create(OpCodes.Ldarg_0));
        full.InsertBefore(scanEnd, full.Create(OpCodes.Ldfld, used));
        full.InsertBefore(scanEnd, full.Create(OpCodes.Stfld, live));
    }
}
