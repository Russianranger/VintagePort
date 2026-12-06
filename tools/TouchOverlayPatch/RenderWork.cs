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
        GuardUploads(module.GetType(Client + "ShaderProgramBase"), stock);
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
        il.Emit(OpCodes.Ldstr, "VintagePort render skipping inactive uniforms and redundant framebuffer state");
        il.Emit(OpCodes.Br_S, log);
        il.Append(original);
        il.Append(log);
        il.Emit(OpCodes.Ret);
        return stock;
    }
}
