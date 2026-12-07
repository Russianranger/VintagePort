using Mono.Cecil;
using Mono.Cecil.Cil;
using VintagePort;

// Only reached after the 1.22.7 companion hash check in BlockFaces.
internal static class PhaseHooks
{
    private const string Client = "Vintagestory.Client.NoObf.";

    public static void Apply(ModuleDefinition module)
    {
        // The startup assembly is already loaded. Use the client's own core
        // type references, not those of the .NET 8 build host.
        var identity = typeof(FramePhases).Assembly.GetName();
        var assembly = module.AssemblyReferences.SingleOrDefault(a => a.Name == identity.Name);
        if (assembly == null)
        {
            assembly = AssemblyNameReference.Parse(identity.FullName!);
            module.AssemblyReferences.Add(assembly);
        }
        var helper = new TypeReference("VintagePort", nameof(FramePhases), module, assembly);
        var stock = new FieldReference(nameof(FramePhases.Stock), module.TypeSystem.Boolean, helper);
        MethodReference Hook(string name, params TypeReference[] args)
        {
            var hook = new MethodReference(name, module.TypeSystem.Void, helper);
            foreach (var arg in args) hook.Parameters.Add(new ParameterDefinition(arg));
            return hook;
        }
        MethodDefinition Method(string type, string name) =>
            module.GetType(type).Methods.Single(m => m.Name == name);
        Instruction Call(MethodDefinition method, string name) =>
            method.Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == name);
        void After(MethodDefinition method, Instruction op, string name)
        {
            var il = method.Body.GetILProcessor();
            il.InsertAfter(op, il.Create(OpCodes.Call, Hook(name)));
        }

        var window = Method(Client + "ClientPlatformWindows", "window_RenderFrame");
        var main = Method(Client + "ClientMain", "MainRenderLoop");
        var loop = Method(Client + "ClientMain", "MainGameLoop");
        var screen = Method("Vintagestory.Client.ScreenManager", "Render");
        var updated = main.Body.Instructions.Single(i => i.Operand is "gametick").Next;
        if (Call(window, "OnNewFrame").Offset != 0x138 || Call(window, "SwapBuffers").Offset != 0x143 ||
            updated.Offset != 0xe5 || updated.Operand is not MethodReference { Name: "Mark" } ||
            Call(loop, "MainRenderLoop").Offset != 0x4a || Call(loop, "ExecuteMainThreadTasks").Offset != 0x51)
            throw new InvalidDataException("Unexpected 1.22.7 client loop.");

        // Between SwapBuffers returning and the next render callback OpenTK
        // dispatches input. Handbook work often runs entirely in that gap.
        var il = window.Body.GetILProcessor();
        il.InsertBefore(window.Body.Instructions[0], il.Create(OpCodes.Call, Hook(nameof(FramePhases.EnterFrame))));
        After(window, Call(window, "OnNewFrame"), nameof(FramePhases.BeforeSwap));
        After(window, Call(window, "SwapBuffers"), nameof(FramePhases.AfterSwap));
        il = main.Body.GetILProcessor();
        var first = main.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, main.DeclaringType.Fields.Single(f => f.Name == "IsPaused")));
        il.InsertBefore(first, il.Create(OpCodes.Call, Hook(nameof(FramePhases.EnterClient), module.TypeSystem.Boolean)));
        After(main, updated, nameof(FramePhases.AfterUpdate));
        After(loop, Call(loop, "MainRenderLoop"), nameof(FramePhases.AfterWorld));
        After(loop, Call(loop, "ExecuteMainThreadTasks"), nameof(FramePhases.AfterTasks));
        After(screen, Call(screen, "BlitPrimaryToDefault"), nameof(FramePhases.AfterBlit));
        foreach (bool open in new[] { true, false })
        {
            var gui = Method(Client + "GuiManager", open ? "OnGuiOpened" : "OnGuiClosed");
            if (gui.Parameters.Single().ParameterType.Name != "GuiDialog")
                throw new InvalidDataException("Unexpected dialog callback.");
            il = gui.Body.GetILProcessor();
            first = gui.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(open ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, Hook(nameof(FramePhases.Dialog),
                module.TypeSystem.Object, module.TypeSystem.Boolean)));
        }

        // Exact 1.22.7 companion, with one non-overlapping Use/Stop pair
        // per timed pass. Never instrument inside the per-pool draw loops.
        int pass = 0;
        foreach (var (name, expected) in new[] { ("RenderOpaque", 3), ("RenderOIT", 2), ("RenderAfterOIT", 1) })
        {
            var method = Method(Client + "ChunkRenderer", name);
            var boundaries = method.Body.Instructions.Where(i => i.Operand is MethodReference m &&
                m.DeclaringType.Name == "ShaderProgramBase" && m.Name is "Use" or "Stop").ToArray();
            if (boundaries.Length != 2 * expected || boundaries.Where((op, n) =>
                ((MethodReference)op.Operand).Name != (n % 2 == 0 ? "Use" : "Stop")).Any())
                throw new InvalidDataException("Unexpected terrain shader boundaries in " + name);
            il = method.Body.GetILProcessor();
            for (int i = 0; i < boundaries.Length; i += 2)
            {
                il.InsertBefore(boundaries[i], il.Create(OpCodes.Call, Hook(nameof(FramePhases.BeginTerrain))));
                var id = il.Create(OpCodes.Ldc_I4, pass++);
                il.InsertAfter(boundaries[i + 1], id);
                il.InsertAfter(id, il.Create(OpCodes.Call, Hook(nameof(FramePhases.EndTerrain), module.TypeSystem.Int32)));
            }
        }

        var server = Method("Vintagestory.Server.ServerMain", "Process");
        var elapsed = server.Body.Instructions.Single(i => i.Offset == 0x318);
        if (elapsed.Operand is not MethodReference { Name: "get_ElapsedMilliseconds" } ||
            elapsed.Previous.Operand is not FieldReference { Name: "lastFramePassedTime" })
            throw new InvalidDataException("Unexpected server tick timer.");
        // Read a second time after capturing the game's own scheduling value.
        var insert = elapsed.Next.Next;
        il = server.Body.GetILProcessor();
        il.InsertBefore(insert, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(insert, il.Create(OpCodes.Ldfld, (FieldReference)elapsed.Previous.Operand));
        il.InsertBefore(insert, il.Create(OpCodes.Callvirt, (MethodReference)window.Body.Instructions.First(i =>
            i.Operand is MethodReference { Name: "get_ElapsedTicks" }).Operand));
        il.InsertBefore(insert, il.Create(OpCodes.Call, Hook(nameof(FramePhases.ServerTick), module.TypeSystem.Int64)));

        var stage = Method(Client + "ClientMain", "TriggerRenderStage");
        SkipInactiveProfiler(stage, stock, "beginrenderstage-", "Mark");
        SkipInactiveProfiler(server, stock, "{0} players online - ", "Begin");

        // The sealed Android backend checks this flag before doing anything.
        // Preserve error checking, custom platforms and the profiler's debug mode.
        var label = stage.Body.Instructions.Single(i => i.Operand is "After render stage ");
        var platform = window.DeclaringType;
        var check = Call(stage, "CheckGlError");
        if (!platform.IsSealed || check.Next.OpCode != OpCodes.Ret ||
            label.Previous.Operand is not FieldReference { Name: "Platform" })
            throw new InvalidDataException("Unexpected render diagnostic path.");
        var enabled = Method(Client + "ClientPlatformAbstract", "get_GlErrorChecking");
        il = stage.Body.GetILProcessor();
        il.InsertBefore(label, il.Create(OpCodes.Ldsfld, stock));
        il.InsertBefore(label, il.Create(OpCodes.Brtrue_S, label));
        il.InsertBefore(label, il.Create(OpCodes.Dup));
        il.InsertBefore(label, il.Create(OpCodes.Isinst, platform));
        il.InsertBefore(label, il.Create(OpCodes.Brfalse_S, label));
        il.InsertBefore(label, il.Create(OpCodes.Dup));
        il.InsertBefore(label, il.Create(OpCodes.Callvirt, enabled));
        il.InsertBefore(label, il.Create(OpCodes.Brtrue_S, label));
        il.InsertBefore(label, il.Create(OpCodes.Pop));
        il.InsertBefore(label, il.Create(OpCodes.Ret));
    }

    // Avoid boxing each stage and acquiring every client dictionary lock just
    // to prepare arguments for inactive FrameProfilerUtil.Mark/Begin calls.
    private static void SkipInactiveProfiler(MethodDefinition caller, FieldReference stock, string label, string method)
    {
        var text = caller.Body.Instructions.Single(i => i.Operand is string s && s == label);
        if (text.Previous.Operand is not FieldReference { Name: "FrameProfiler" } profiler)
            throw new InvalidDataException("Unexpected profiler.");
        var call = caller.Body.Instructions.Single(i => i.Operand is MethodReference m &&
            m.Name == method && m.DeclaringType.FullName == profiler.FieldType.FullName && m.Parameters.Count == 2);
        var il = caller.Body.GetILProcessor();
        il.InsertBefore(text, il.Create(OpCodes.Ldsfld, stock));
        il.InsertBefore(text, il.Create(OpCodes.Brtrue_S, text));
        foreach (string name in new[] { "Enabled", "PrintSlowTicks" })
        {
            var flag = new FieldReference(name, caller.Module.TypeSystem.Boolean, profiler.FieldType);
            il.InsertBefore(text, il.Create(OpCodes.Dup));
            il.InsertBefore(text, il.Create(OpCodes.Ldfld, flag));
            il.InsertBefore(text, il.Create(OpCodes.Brtrue_S, text));
        }
        il.InsertBefore(text, il.Create(OpCodes.Pop));
        il.InsertBefore(text, il.Create(OpCodes.Br, call.Next));
    }
}
