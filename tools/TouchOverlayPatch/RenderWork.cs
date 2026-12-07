using Mono.Cecil;
using Mono.Cecil.Cil;

// BlockFaces checks the companion's exact 1.22.7 hash. These are local no-ops,
// never a GL state cache: mods may change state and shaders may be re-linked.
internal static class RenderWork
{
    private const string Client = "Vintagestory.Client.NoObf.";
    private const string Gl = "OpenTK.Graphics.OpenGL.GL";

    public static void Apply(ModuleDefinition module)
    {
        var stock = StockSwitch(module);
        var shader = module.GetType(Client + "ShaderProgramBase");
        GuardUploads(shader, stock);
        GuardShaderSetup(shader, stock);
        GuardVisibilityWork(module, stock);
        ScopeTerrainClones(module, stock);
        var platform = module.GetType(Client + "ClientPlatformWindows");

        // The sealed Windows backend (also used on Android) restores Primary and
        // its viewport in UnloadFrameBuffer(LiquidDepth), even with offscreen off.
        // Keep the liquid clear and render. Later programs sample its depth.
        var chunk = module.GetType(Client + "ChunkRenderer").Methods.Single(m => m.Name == "OnRenderBefore");
        var unload = chunk.Body.Instructions.Single(i => Calls(i, "UnloadFrameBuffer"));
        var load = chunk.Body.Instructions.Last(i => Calls(i, "LoadFrameBuffer"));
        if (unload.Previous.OpCode != OpCodes.Ldc_I4_5 || load.Previous.OpCode != OpCodes.Ldc_I4_0 ||
            load.Previous.Previous.Operand is not FieldReference { Name: "Platform" } ||
            load.Next.OpCode != OpCodes.Ret || !platform.IsSealed)
            throw new InvalidDataException("Unexpected liquid depth restore.");
        var il = chunk.Body.GetILProcessor();
        var primary = load.Previous;
        // Platform is already on the stack. Preserve the call for any other backend.
        il.InsertBefore(primary, il.Create(OpCodes.Ldsfld, stock));
        il.InsertBefore(primary, il.Create(OpCodes.Brtrue_S, primary));
        il.InsertBefore(primary, il.Create(OpCodes.Dup));
        il.InsertBefore(primary, il.Create(OpCodes.Isinst, platform));
        il.InsertBefore(primary, il.Create(OpCodes.Brfalse_S, primary));
        il.InsertBefore(primary, il.Create(OpCodes.Pop));
        il.InsertBefore(primary, il.Create(OpCodes.Br_S, load.Next));

        // LoadFrameBuffer(Default) just set the full window viewport. Conversely
        // BlurHorizontalLowRes sets the quarter-size viewport immediately after
        // the redundant one. Keep each authoritative call in LoadFrameBuffer.
        var blit = platform.Methods.Single(m => m.Name == "BlitPrimaryToDefault");
        var bind = blit.Body.Instructions.Single(i => Calls(i, "LoadFrameBuffer"));
        var window = blit.Body.Instructions.Single(i => Calls(i, "Viewport"));
        var post = platform.Methods.Single(m => m.Name == "RenderPostprocessingEffects");
        var quarter = post.Body.Instructions.First(i => Calls(i, "Viewport"));
        var draw = post.Body.Instructions.Last(i => i.Offset < quarter.Offset && Calls(i, "RenderFullscreenTriangle"));
        if (bind.Previous.OpCode != OpCodes.Ldc_I4_M1 || bind.Next.OpCode != OpCodes.Ldc_I4_0 ||
            draw.Next.OpCode != OpCodes.Ldc_I4_0 || quarter.Next.Next.Operand is not (sbyte)9 ||
            !Calls(quarter.Next.Next.Next, "LoadFrameBuffer"))
            throw new InvalidDataException("Unexpected viewport setup.");
        SkipDuplicate(blit, bind.Next, window, stock);
        SkipDuplicate(post, draw.Next, quarter, stock);

        // Each horizontal/vertical SSAO pair shares the same program and the
        // same local FrameBufferRef. Keep the horizontal update on every pair.
        var sizes = post.Body.Instructions.Where(i => i.Operand is "frameSize" &&
            i.Previous.OpCode == OpCodes.Ldloc_3).ToArray();
        if (sizes.Length != 2 || !Calls(sizes[1].Previous.Previous, "set_IsVertical"))
            throw new InvalidDataException("Unexpected bilateral blur uniforms.");
        var setter = post.Body.Instructions.First(i => i.Offset > sizes[1].Offset && Calls(i, "Uniform"));
        SkipDuplicate(post, sizes[1].Previous, setter, stock);
    }

    // The four LOD copies are the only consumers of CloneUsingRecycler in
    // this companion. Keep the original API call in both modes, including
    // when startup falls back to a stock API without the compact copy hook.
    private static void ScopeTerrainClones(ModuleDefinition module, FieldDefinition stock)
    {
        var tesselator = module.GetType(Client + "ChunkTesselator");
        var populate = tesselator.Methods.Single(m => m.Name == "populateTesselatedChunkPart");
        var calls = populate.Body.Instructions.Where(i => Calls(i, "CloneUsingRecycler")).ToArray();
        if (!calls.Select(i => i.Offset).SequenceEqual(new[] { 0xa6, 0xba, 0xce, 0xe2 }) ||
            calls.Any(i => i.OpCode != OpCodes.Callvirt || i.Operand is not MethodReference
                { DeclaringType.FullName: "Vintagestory.API.Client.MeshData", Parameters.Count: 0 }))
            throw new InvalidDataException("Unexpected terrain mesh clone sites.");
        var clone = (MethodReference)calls[0].Operand;
        var mesh = clone.DeclaringType;
        var fields = module.GetMemberReferences().OfType<FieldReference>()
            .Where(f => f.DeclaringType.FullName == mesh.FullName).ToDictionary(f => f.Name);
        var assembly = AssemblyNameReference.Parse(typeof(VintagePort.TerrainBuffers).Assembly.FullName!);
        module.AssemblyReferences.Add(assembly);
        var helper = new TypeReference("VintagePort", nameof(VintagePort.TerrainBuffers), module, assembly);
        var begin = new MethodReference(nameof(VintagePort.TerrainBuffers.Begin), module.TypeSystem.Boolean, helper);
        var end = new MethodReference(nameof(VintagePort.TerrainBuffers.End), module.TypeSystem.Void, helper);
        var wrapper = new MethodDefinition("VintagePortCloneTerrain",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, mesh);
        wrapper.Parameters.Add(new ParameterDefinition(mesh));
        wrapper.Body.Variables.Add(new VariableDefinition(mesh));
        wrapper.Body.InitLocals = true;
        tesselator.Methods.Add(wrapper);
        var il = wrapper.Body.GetILProcessor();
        var original = il.Create(OpCodes.Ldarg_0);
        var enter = il.Create(OpCodes.Ldarg_0);
        var cleanup = il.Create(OpCodes.Call, end);
        var result = il.Create(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ldsfld, stock);
        il.Emit(OpCodes.Brtrue_S, original);
        foreach (var name in new[] { "CustomInts", "CustomFloats", "CustomShorts", "VerticesCount" })
        {
            begin.Parameters.Add(new ParameterDefinition(name == "VerticesCount" ?
                module.TypeSystem.Int32 : module.TypeSystem.Object));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fields[name]);
        }
        il.Emit(OpCodes.Call, begin);
        il.Emit(OpCodes.Brfalse_S, original);
        il.Append(enter);
        il.Emit(OpCodes.Callvirt, clone);
        il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Leave_S, result);
        il.Append(cleanup);
        il.Emit(OpCodes.Endfinally);
        il.Append(result);
        il.Emit(OpCodes.Ret);
        il.Append(original);
        il.Emit(OpCodes.Callvirt, clone);
        il.Emit(OpCodes.Ret);
        wrapper.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = enter, TryEnd = cleanup, HandlerStart = cleanup, HandlerEnd = result
        });
        foreach (var call in calls)
        {
            call.OpCode = OpCodes.Call;
            call.Operand = wrapper;
        }
    }

    // OrderedDictionary.GetEnumerator boxes a List enumerator, even when a shader
    // has no uniform buffers. Query the live list on every Use/Stop so modded
    // buffers still bind/unbind in order and the original finally still runs.
    private static void GuardShaderSetup(TypeDefinition shader, FieldDefinition stock)
    {
        foreach (string name in new[] { "Use", "Stop" })
        {
            var method = shader.Methods.Single(m => m.Name == name);
            var get = method.Body.Instructions.Single(i => Calls(i, "GetEnumerator"));
            var finish = method.Body.ExceptionHandlers.Single().HandlerEnd;
            if (get.Previous.Operand is not FieldReference { Name: "ubos" } ubos ||
                (name == "Use" ? finish.OpCode != OpCodes.Ret : finish.Next.Operand is not FieldReference { Name: "CurrentShaderProgram" }))
                throw new InvalidDataException("Unexpected uniform buffer loop.");
            var count = new MethodReference("get_Count", shader.Module.TypeSystem.Int32, ubos.FieldType) { HasThis = true };
            var il = method.Body.GetILProcessor();
            il.InsertBefore(get, il.Create(OpCodes.Ldsfld, stock));
            il.InsertBefore(get, il.Create(OpCodes.Brtrue_S, get));
            il.InsertBefore(get, il.Create(OpCodes.Dup));
            il.InsertBefore(get, il.Create(OpCodes.Callvirt, count));
            il.InsertBefore(get, il.Create(OpCodes.Brtrue_S, get));
            il.InsertBefore(get, il.Create(OpCodes.Pop));
            il.InsertBefore(get, il.Create(OpCodes.Br_S, finish));
        }

        // With shadows, fogandlight.fsh and fogandlight.vsh both send the same
        // view limits. When both are present, retain the last pair of writes.
        // No draws, textures, or mod callbacks occur between these two pairs.
        var use = shader.Methods.Single(m => m.Name == "Use");
        var pairs = use.Body.Instructions.Where(i => i.Operand is "viewDistance").ToArray();
        var vertex = use.Body.Instructions.Single(i => i.Operand is "fogandlight.vsh");
        var first = pairs[0].Previous;
        if (pairs.Length != 2 || first.Offset != 0x0159 || pairs[1].Offset != 0x0243 ||
            vertex.Previous.Operand is not FieldReference { Name: "includes" } includes ||
            vertex.Next.Operand is not MethodReference { Name: "Contains" } contains ||
            !Calls(vertex.Previous.Previous.Previous, "Uniform"))
            throw new InvalidDataException("Unexpected shadow view uniforms.");
        var setup = use.Body.GetILProcessor();
        setup.InsertBefore(first, setup.Create(OpCodes.Ldsfld, stock));
        setup.InsertBefore(first, setup.Create(OpCodes.Brtrue_S, first));
        setup.InsertBefore(first, setup.Create(OpCodes.Ldarg_0));
        setup.InsertBefore(first, setup.Create(OpCodes.Ldfld, includes));
        setup.InsertBefore(first, setup.Create(OpCodes.Ldstr, "fogandlight.vsh"));
        setup.InsertBefore(first, setup.Create(OpCodes.Callvirt, contains));
        setup.InsertBefore(first, setup.Create(OpCodes.Brtrue_S, vertex.Previous.Previous));
    }

    // The visibility worker flood-fills up to 32^3 blocks per loaded chunk.
    // Preserve the exact connectivity rules. Only stop once a *single*
    // connected component already reaches all 6 faces (all 15 pairs).
    private static void GuardVisibilityWork(ModuleDefinition module, FieldDefinition stock)
    {
        var type = module.GetType(Client + "SystemChunkVisibilityCalc");
        var scan = type.Methods.Single(m => m.Name == "RegenTraversabilityGraph");
        var ops = scan.Body.Instructions.ToDictionary(i => i.Offset);
        if (!Calls(ops[0x0039], "setFullyTraversable") || !Calls(ops[0x004b], "Clear") ||
            !Calls(ops[0x00a3], "Enqueue") || !Calls(ops[0x00b3], "Dequeue") ||
            ops[0x00b8].OpCode != OpCodes.Stloc_S || ops[0x016e].OpCode != OpCodes.Stloc_3 ||
            !Calls(ops[0x01c6], "connectFacesAndSetTraversable") ||
            ops[0x01e2].Operand is not FieldReference { Name: "traversabilityFresh" })
            throw new InvalidDataException("Unexpected chunk visibility traversal.");
        var il = scan.Body.GetILProcessor();
        void Before(int offset, params Instruction[] code)
        {
            foreach (var op in code) il.InsertBefore(ops[offset], op);
        }
        // The queue is empty at each new component. Process the seed directly
        // instead of queueing it just to dequeue it, especially in solid rock.
        Before(0x009b,
            il.Create(OpCodes.Ldsfld, stock),
            il.Create(OpCodes.Brtrue_S, ops[0x009b]),
            il.Create(OpCodes.Ldloc, (VariableDefinition)ops[0x00a1].Operand),
            il.Create(OpCodes.Br_S, ops[0x00b8]));
        // No exits means this component cannot contribute any face pairs.
        Before(0x01c3,
            il.Create(OpCodes.Ldloc_3),
            il.Create(OpCodes.Brtrue_S, ops[0x01c3]),
            il.Create(OpCodes.Ldsfld, stock),
            il.Create(OpCodes.Brfalse_S, ops[0x01cb]));
        // On saturation drain the scratch queue and use the game's own full
        // connectivity routine. The next scan uses a new visited generation.
        Before(0x016f,
            il.Create(OpCodes.Ldloc_3),
            il.Create(OpCodes.Ldc_I4_S, (sbyte)63),
            il.Create(OpCodes.Bne_Un_S, ops[0x016f]),
            il.Create(OpCodes.Ldsfld, stock),
            il.Create(OpCodes.Brtrue_S, ops[0x016f]),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, (FieldReference)ops[0x0046].Operand),
            il.Create(OpCodes.Callvirt, (MethodReference)ops[0x004b].Operand),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldloc_0),
            il.Create(OpCodes.Call, (MethodReference)ops[0x0039].Operand),
            il.Create(OpCodes.Br, ops[0x01e0]));
    }

    private static bool Calls(Instruction i, string name) => i.Operand is MethodReference m && m.Name == name;

    private static void SkipDuplicate(MethodDefinition method, Instruction first, Instruction last, FieldDefinition stock)
    {
        var il = method.Body.GetILProcessor();
        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, stock));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, last.Next));
    }

    private static void GuardUploads(TypeDefinition shader, FieldDefinition stock)
    {
        int uploads = 0, arrays = 0;
        foreach (var method in shader.Methods.Where(m => m.HasBody))
        {
            var ops = method.Body.Instructions;
            var upload = ops.SingleOrDefault(i => i.Operand is MethodReference call &&
                call.DeclaringType.FullName == Gl && call.Name.StartsWith("Uniform", StringComparison.Ordinal));
            if (upload == null) continue;
            var lookup = ops.Single(i => Calls(i, "get_Item") &&
                i.Previous.Previous.Operand is FieldReference { Name: "uniformLocations" });
            var value = lookup.Next;
            var il = method.Body.GetILProcessor();
            var check = il.Create(OpCodes.Ldsfld, stock);
            // Compile keeps entries optimized out by the linker at location -1.
            // Check the actual lookup on every write. Preserve key errors and
            // CheckShaderIsActive, and skip only the upload for texture setters.
            il.InsertBefore(value, il.Create(OpCodes.Dup));
            il.InsertBefore(value, il.Create(OpCodes.Ldc_I4_M1));
            if (method.Parameters.Count == 3 && method.Parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                method.Parameters[2].ParameterType.FullName == "System.Single[]")
            {
                il.InsertBefore(value, il.Create(OpCodes.Beq_S, check));
                il.InsertBefore(value, il.Create(OpCodes.Ldarg_2));
                il.InsertBefore(value, il.Create(OpCodes.Brtrue_S, value));
                arrays++;
            }
            else il.InsertBefore(value, il.Create(OpCodes.Bne_Un_S, value));
            il.InsertBefore(value, check);
            il.InsertBefore(value, il.Create(OpCodes.Brtrue_S, value));
            il.InsertBefore(value, il.Create(OpCodes.Pop));
            il.InsertBefore(value, il.Create(OpCodes.Br_S, upload.Next));
            uploads++;
        }
        if (uploads != 20 || arrays != 6)
            throw new InvalidDataException($"Unexpected shader setters ({uploads} uploads, {arrays} arrays).");
    }

    private static FieldDefinition StockSwitch(ModuleDefinition module)
    {
        var type = new TypeDefinition("VintagePort", "RenderPolicy", TypeAttributes.Abstract | TypeAttributes.Sealed,
            module.TypeSystem.Object);
        module.Types.Add(type);
        var stock = new FieldDefinition("Stock", FieldAttributes.Assembly | FieldAttributes.Static |
            FieldAttributes.InitOnly, module.TypeSystem.Boolean);
        type.Fields.Add(stock);
        var init = new MethodDefinition(".cctor", MethodAttributes.Static | MethodAttributes.Private |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        type.Methods.Add(init);
        var refs = module.GetMemberReferences().OfType<MethodReference>().ToList();
        var il = init.Body.GetILProcessor();
        var original = il.Create(OpCodes.Ldstr, "VintagePort render original");
        var log = il.Create(OpCodes.Call, refs.First(m => m.FullName == "System.Void System.Console::WriteLine(System.String)"));
        il.Emit(OpCodes.Ldstr, "VINTAGEPORT_STOCK_RENDER");
        il.Emit(OpCodes.Call, refs.First(m => m.FullName == "System.String System.Environment::GetEnvironmentVariable(System.String)"));
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, refs.First(m => m.FullName == "System.Boolean System.String::op_Equality(System.String,System.String)"));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stsfld, stock);
        il.Emit(OpCodes.Brtrue_S, original);
        il.Emit(OpCodes.Ldstr, "VintagePort render skipping redundant shader, framebuffer and chunk visibility work");
        il.Emit(OpCodes.Br_S, log);
        il.Append(original);
        il.Append(log);
        il.Emit(OpCodes.Ret);
        return stock;
    }
}
