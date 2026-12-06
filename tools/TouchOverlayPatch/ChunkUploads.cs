using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class ChunkUploads
{
    // Called only after BlockFaces has verified the exact 1.22.7 companion hash.
    public static void Apply(ModuleDefinition module)
    {
        var manager = module.GetType("Vintagestory.Client.NoObf.ChunkTesselatorManager");
        var frame = manager.Methods.Single(m => m.Name == "OnBeforeFrame");
        var body = frame.Body;
        var byOffset = body.Instructions.ToDictionary(i => i.Offset);
        Instruction At(int offset, Code code)
        {
            if (!byOffset.TryGetValue(offset, out var op) || op.OpCode.Code != code)
                throw new InvalidDataException($"Unexpected chunk upload instruction at IL_{offset:x4}.");
            return op;
        }

        var priorityTest = At(0x0144, Code.Ldarg_0);
        var normalTest = At(0x0299, Code.Ldarg_0);
        var sort = At(0x01c9, Code.Ldarg_0);
        var done = At(0x02bd, Code.Ret);
        if (!body.InitLocals || body.ExceptionHandlers.Count != 2 ||
            body.ExceptionHandlers.Any(h => h.HandlerType != ExceptionHandlerType.Finally) ||
            At(0x008e, Code.Br).Operand != priorityTest || At(0x01eb, Code.Br).Operand != normalTest ||
            At(0x0070, Code.Ldfld).Operand is not FieldReference { Name: "processPrioQueue" } ||
            At(0x0145, Code.Ldfld).Operand is not FieldReference { Name: "tessChunksQueuePriority" } priority ||
            At(0x014a, Code.Callvirt).Operand is not MethodReference { Name: "get_Count" } priorityCount ||
            At(0x01db, Code.Callvirt).Operand is not MethodReference { Name: "RunForEach" } ||
            At(0x01e6, Code.Callvirt).Operand is not MethodReference { Name: "Sort" } ||
            At(0x0175, Code.Stloc_3).Previous.Operand is not FieldReference { Name: "Count" } ||
            manager.Methods.Any(m => m.Name == ".cctor"))
            throw new InvalidDataException("Unexpected chunk upload loop or queue lock layout.");

        var members = module.GetMemberReferences().ToArray();
        var frequency = members.OfType<FieldReference>().Single(f =>
            f.FullName == "System.Int64 System.Diagnostics.Stopwatch::Frequency");
        var timestamp = new MethodReference("GetTimestamp", module.TypeSystem.Int64, frequency.DeclaringType);
        var ticks = new FieldDefinition("vintagePortUploadTicks",
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly, module.TypeSystem.Int64);
        var skipSort = new FieldDefinition("vintagePortSkipSort", FieldAttributes.Private, module.TypeSystem.Int32);
        manager.Fields.Add(ticks);
        manager.Fields.Add(skipSort);

        // One opt-out read per process. Use the game's own runtime references and a monotonic clock.
        var init = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        manager.Methods.Add(init);
        var startup = init.Body.GetILProcessor();
        var end = startup.Create(OpCodes.Ret);
        startup.Emit(OpCodes.Ldstr, "VINTAGEPORT_STOCK_UPLOADS");
        startup.Emit(OpCodes.Call, members.OfType<MethodReference>().First(m =>
            m.FullName == "System.String System.Environment::GetEnvironmentVariable(System.String)"));
        startup.Emit(OpCodes.Ldstr, "1");
        startup.Emit(OpCodes.Call, members.OfType<MethodReference>().First(m =>
            m.FullName == "System.Boolean System.String::op_Equality(System.String,System.String)"));
        startup.Emit(OpCodes.Brtrue, end);
        startup.Emit(OpCodes.Ldsfld, frequency);
        startup.Emit(OpCodes.Ldc_I8, 3L);
        startup.Emit(OpCodes.Mul);
        startup.Emit(OpCodes.Ldc_I8, 2000L);
        startup.Emit(OpCodes.Div); // 1.5 ms, shared by both queues
        startup.Emit(OpCodes.Stsfld, ticks);
        startup.Append(end);

        var il = body.GetILProcessor();
        void Before(Instruction anchor, params Instruction[] ops)
        {
            foreach (var op in ops) il.InsertBefore(anchor, op);
        }
        var deadline = new VariableDefinition(module.TypeSystem.Int64);
        body.Variables.Add(deadline);
        var checkFlag = At(0x006f, Code.Ldarg_0);
        Before(checkFlag,
            il.Create(OpCodes.Ldsfld, ticks),
            il.Create(OpCodes.Brfalse, checkFlag), // zero-initialized deadline selects stock behavior
            il.Create(OpCodes.Call, timestamp),
            il.Create(OpCodes.Ldsfld, ticks),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Stloc, deadline),
            // The producer can set processPrioQueue just before the old loop clears it.
            // Also check the pending count. The actual dequeue stays inside the monitor.
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, priority),
            il.Create(OpCodes.Callvirt, priorityCount),
            il.Create(OpCodes.Brtrue, At(0x007a, Code.Ldarg_0)));

        // Leave after a complete upload (including the callback) or stale-mesh disposal.
        // The initial jump to each loop test bypasses this check, ensuring forward progress.
        // 'leave' runs the stock monitor finally and skips clearing the priority work flag.
        void CheckBudget(Instruction test, int noListener, int notified)
        {
            var check = il.Create(OpCodes.Ldloc, deadline);
            foreach (var branch in new[] { At(noListener, Code.Br_S), At(notified, Code.Br_S) })
            {
                if (branch.Operand != test) throw new InvalidDataException("Unexpected mesh callback branch.");
                branch.Operand = check;
            }
            Before(test, check,
                il.Create(OpCodes.Brfalse, test),
                il.Create(OpCodes.Call, timestamp),
                il.Create(OpCodes.Ldloc, deadline),
                il.Create(OpCodes.Blt, test),
                il.Create(OpCodes.Leave, done));
        }
        CheckBudget(priorityTest, 0x012d, 0x013c);
        CheckBudget(normalTest, 0x0282, 0x0291);

        // Retain the game's view-dependent ordering, refreshing it every fourth eligible
        // batch. New normal meshes append in FIFO order between refreshes. Priority edits
        // never use this sort. Leave vertex limits, queue merging and singleton delay intact.
        var startLoop = At(0x01eb, Code.Br);
        var refresh = il.Create(OpCodes.Ldarg_0);
        Before(sort,
            il.Create(OpCodes.Ldloc, deadline),
            il.Create(OpCodes.Brfalse, sort),
            il.Create(OpCodes.Ldloc_3),
            il.Create(OpCodes.Ldc_I4_2),
            il.Create(OpCodes.Blt, startLoop),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, skipSort),
            il.Create(OpCodes.Brfalse, refresh),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Dup),
            il.Create(OpCodes.Ldfld, skipSort),
            il.Create(OpCodes.Ldc_I4_1),
            il.Create(OpCodes.Sub),
            il.Create(OpCodes.Stfld, skipSort),
            il.Create(OpCodes.Br, startLoop),
            refresh,
            il.Create(OpCodes.Ldc_I4_3),
            il.Create(OpCodes.Stfld, skipSort));
    }
}
