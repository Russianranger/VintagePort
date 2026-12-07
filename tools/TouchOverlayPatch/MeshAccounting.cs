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
        MakeLoggerSymbolIndependent(module);
        Handbook.Apply(module);
        GuardTerrainCopies(module);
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

    // CustomMeshDataPart<T>.SetFrom clones the whole backing array, including
    // the largest unused tail ever reached by a terrain worker. The other
    // metadata and interleave copies stay intact. Only the original terrain
    // layouts with automatic sizing are eligible for the smaller copy.
    private static void GuardTerrainCopies(ModuleDefinition module)
    {
        var part = module.GetType("Vintagestory.API.Client.CustomMeshDataPart`1");
        var method = part.Methods.Single(m => m.Name == "SetFrom");
        var ops = method.Body.Instructions;
        var clone = ops.Single(i => i.Offset == 0x33);
        if (clone.Operand is not MethodReference { Name: "Clone", DeclaringType.FullName: "System.Array" } ||
            clone.Previous.Operand is not FieldReference { Name: "Values" } ||
            clone.Next.OpCode != OpCodes.Castclass || clone.Next.Next.Operand is not FieldReference { Name: "Values" })
            throw new InvalidDataException("Unexpected custom mesh copy.");
        var assembly = AssemblyNameReference.Parse(typeof(VintagePort.TerrainBuffers).Assembly.FullName!);
        module.AssemblyReferences.Add(assembly);
        var helper = new TypeReference("VintagePort", nameof(VintagePort.TerrainBuffers), module, assembly);
        var copy = new MethodReference(nameof(VintagePort.TerrainBuffers.Copy), module.TypeSystem.Object, helper);
        foreach (var arg in new[] { module.TypeSystem.Object, module.TypeSystem.Object, module.TypeSystem.Int32 })
            copy.Parameters.Add(new ParameterDefinition(arg));
        var fields = ops.Where(i => i.OpCode == OpCodes.Ldfld).Select(i => (FieldReference)i.Operand)
            .DistinctBy(f => f.Name).ToDictionary(f => f.Name);
        var il = method.Body.GetILProcessor();
        void Before(Instruction op) => il.InsertBefore(clone, op);
        foreach (var name in new[] { "customAllocationSize", "Instanced", "BaseOffset",
                     "InterleaveSizes", "InterleaveOffsets", "InterleaveStride" })
        {
            Before(il.Create(OpCodes.Ldarg_1));
            Before(il.Create(OpCodes.Ldfld, fields[name]));
            Before(il.Create(OpCodes.Brtrue_S, clone));
        }
        Before(il.Create(OpCodes.Ldarg_1));
        Before(il.Create(OpCodes.Ldarg_1));
        Before(il.Create(OpCodes.Ldfld, fields["Count"]));
        Before(il.Create(OpCodes.Call, copy));
        Before(il.Create(OpCodes.Br_S, clone.Next));
    }

    // The private cache has no matching PDB. The 1.22.7 logger deliberately
    // throws, then splits the source filename from that exception to infer a
    // build-machine prefix. A null filename poisons the entire logger type,
    // including the client's own crash reporter. There is no prefix to strip
    // from this assembly. Leave the imported API and its symbols untouched.
    private static void MakeLoggerSymbolIndependent(ModuleDefinition module)
    {
        var logger = module.GetType("Vintagestory.API.Common.LoggerBase");
        var init = logger.Methods.Single(m => m.Name == ".cctor");
        var clean = logger.Methods.Single(m => m.Name == "CleanStackTrace");
        var ops = init.Body.Instructions;
        var prefix = logger.Fields.Single(f => f.Name == "SourcePath");
        var replace = clean.Body.Instructions.Single(i => i.Operand is MethodReference
            { Name: "Replace", DeclaringType.FullName: "System.String" });
        if (ops.Count != 18 || ops[1].Operand is not FieldReference { Name: "_emptyArgs" } ||
            init.Body.ExceptionHandlers.Single().TryStart != ops[2] ||
            ops[9].Operand is not MethodReference { Name: "GetFileName", DeclaringType.FullName: "System.Diagnostics.StackFrame" } ||
            ops[^3].Operand != prefix || replace.Previous.Previous.Operand != prefix ||
            replace.Next.OpCode != OpCodes.Ret)
            throw new InvalidDataException("Unexpected 1.22.7 logger initialization.");

        // Keep the existing Array.Empty<object>() initialization.
        init.Body.ExceptionHandlers.Clear();
        while (ops.Count > 2) ops.RemoveAt(ops.Count - 1);
        var il = init.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, "");
        il.Emit(OpCodes.Stsfld, prefix);
        il.Emit(OpCodes.Ret);

        // Replace rejects an empty search string. Retain normal prefix removal
        // if another component later sets SourcePath, and keep short-trace expansion.
        var empty = module.GetMemberReferences().OfType<MethodReference>().First(m =>
            m.FullName == "System.Boolean System.String::IsNullOrEmpty(System.String)");
        il = clean.Body.GetILProcessor();
        var replacement = replace.Previous;
        il.InsertBefore(replacement, il.Create(OpCodes.Dup));
        il.InsertBefore(replacement, il.Create(OpCodes.Call, empty));
        il.InsertBefore(replacement, il.Create(OpCodes.Brfalse_S, replacement));
        il.InsertBefore(replacement, il.Create(OpCodes.Pop));
        il.InsertBefore(replacement, il.Create(OpCodes.Ret));
    }
}
