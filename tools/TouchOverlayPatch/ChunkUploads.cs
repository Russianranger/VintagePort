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
        if (frame.Parameters.Count != 1 || frame.Parameters[0].ParameterType.MetadataType != MetadataType.Single ||
            !body.InitLocals || body.ExceptionHandlers.Count != 2 ||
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
        var reduced = new FieldDefinition("vintagePort_reducedBatches", FieldAttributes.Private, module.TypeSystem.Int64);
        manager.Fields.Add(ticks);
        manager.Fields.Add(skipSort);
        manager.Fields.Add(reduced);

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
        var frameStart = new VariableDefinition(module.TypeSystem.Int64);
        body.Variables.Add(frameStart);
        body.Variables.Add(deadline);
        var checkFlag = At(0x006f, Code.Ldarg_0);
        Before(checkFlag,
            il.Create(OpCodes.Call, timestamp),
            il.Create(OpCodes.Stloc, frameStart),
            il.Create(OpCodes.Ldsfld, ticks),
            il.Create(OpCodes.Brfalse, checkFlag), // zero-initialized deadline selects stock behavior
            il.Create(OpCodes.Ldloc, frameStart),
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
        var checkSort = il.Create(OpCodes.Ldarg_0);
        Before(sort,
            il.Create(OpCodes.Ldloc, deadline),
            il.Create(OpCodes.Brfalse, sort),
            il.Create(OpCodes.Ldloc_3),
            il.Create(OpCodes.Ldc_I4_2),
            il.Create(OpCodes.Blt, startLoop),
            // OnBeforeFrame receives the render delta in seconds, even after idle frames.
            // Over 20 ms, halve the normal batch allowance for this frame only. Keep the
            // original start so priority work still counts. The first normal item can
            // always finish. Large loading backlogs (64+) retain full throughput.
            il.Create(OpCodes.Ldarg_1),
            il.Create(OpCodes.Ldc_R4, 0.020f),
            il.Create(OpCodes.Ble_Un, checkSort),
            il.Create(OpCodes.Ldloc_3),
            il.Create(OpCodes.Ldc_I4, 64),
            il.Create(OpCodes.Bge, checkSort),
            il.Create(OpCodes.Ldloc, frameStart),
            il.Create(OpCodes.Ldsfld, ticks),
            il.Create(OpCodes.Ldc_I4_1),
            il.Create(OpCodes.Shr),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Stloc, deadline),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Dup),
            il.Create(OpCodes.Ldfld, reduced),
            il.Create(OpCodes.Ldc_I8, 1L),
            il.Create(OpCodes.Add),
            il.Create(OpCodes.Stfld, reduced),
            checkSort,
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
        AddTelemetry(frame, byOffset, frameStart, ticks, reduced, frequency, timestamp, members);
    }

    // Counters belong to one world's render thread. No extra queue walks, synchronization,
    // strings, or boxed values on the hot path. Both schedulers use the same measurements.
    private static void AddTelemetry(MethodDefinition frame, Dictionary<int, Instruction> code,
        VariableDefinition frameStart, FieldDefinition budget, FieldDefinition reduced, FieldReference frequency,
        MethodReference timestamp, MemberReference[] members)
    {
        var manager = frame.DeclaringType;
        var types = manager.Module.TypeSystem;
        var watch = frame.Body.GetILProcessor();
        var max = members.OfType<MethodReference>().First(m =>
            m.FullName == "System.Int64 System.Math::Max(System.Int64,System.Int64)");
        var counters = new List<(string Label, FieldDefinition Field, int Scale)>();
        FieldDefinition Counter(string label, int scale = 0)
        {
            var field = new FieldDefinition("vintagePort_" + label, FieldAttributes.Private, types.Int64);
            manager.Fields.Add(field);
            counters.Add((label, field, scale));
            return field;
        }

        var frames = Counter("frames");
        var dirtyPeak = Counter("dirtyPeak");
        var queuedPeak = Counter("queuedPeak");
        var priorityPeak = Counter("priorityPeak");
        var uploads = Counter("uploads");
        var urgent = Counter("priorityUploads");
        var uploadTime = Counter("uploadUs", 1000000);
        var uploadMax = Counter("maxUploadUs", 1000000);
        var sorts = Counter("sorts");
        var sortTime = Counter("sortUs", 1000000);
        var sortMax = Counter("maxSortUs", 1000000);
        var batchTime = Counter("batchUs", 1000000);
        var batchMax = Counter("maxBatchUs", 1000000);
        counters.Add(("reducedBatches", reduced, 0));
        var start = new FieldDefinition("vintagePortChunkStart", FieldAttributes.Private, types.Int64);
        manager.Fields.Add(start);

        if (code[0x0032].Operand is not FieldReference { Name: "chunksAwaitingTesselation" } dirty ||
            code[0x004e].Operand is not FieldReference { Name: "chunksAwaitingPooling" } queued ||
            code[0x003d].Operand is not MethodReference { Name: "get_Count" } ||
            code[0x00e1].Operand is not MethodReference { Name: "AddTesselatedChunk" } ||
            code[0x0243].Previous.Operand != code[0x00e1].Operand ||
            code[0x00d1].OpCode != OpCodes.Brfalse_S || code[0x022e].OpCode != OpCodes.Brfalse_S ||
            !new[] { 0x018d, 0x01ad, 0x02bd }.All(offset => code[offset].OpCode == OpCodes.Ret))
            throw new InvalidDataException("Unexpected chunk timing boundaries.");

        // Reuse the game's pre-drain samples. Do not sample the worker's queues a second time.
        var priority = new VariableDefinition(types.Int32);
        var timer = new VariableDefinition(types.Int64);
        frame.Body.Variables.Add(priority);
        frame.Body.Variables.Add(timer);
        watch.InsertBefore(code[0x0042], watch.Create(OpCodes.Dup));
        watch.InsertBefore(code[0x0042], watch.Create(OpCodes.Stloc, priority));

        // The successful-upload blocks grow past the short branch range. Keep the stale
        // disposal paths independent; the total batch timer still includes these.
        code[0x00d1].OpCode = code[0x022e].OpCode = OpCodes.Brfalse;
        void Measure(int begin, int after, FieldDefinition count, FieldDefinition total,
            FieldDefinition peak, bool isPriority = false)
        {
            watch.InsertBefore(code[begin], watch.Create(OpCodes.Call, timestamp));
            watch.InsertBefore(code[begin], watch.Create(OpCodes.Stloc, timer));
            void Put(Instruction op) => watch.InsertBefore(code[after], op);
            Put(watch.Create(OpCodes.Call, timestamp));
            Put(watch.Create(OpCodes.Ldloc, timer));
            Put(watch.Create(OpCodes.Sub));
            Put(watch.Create(OpCodes.Stloc, timer));
            void Update(FieldDefinition field, bool increment, bool maximum)
            {
                Put(watch.Create(OpCodes.Ldarg_0));
                Put(watch.Create(OpCodes.Dup));
                Put(watch.Create(OpCodes.Ldfld, field));
                Put(increment ? watch.Create(OpCodes.Ldc_I8, 1L) : watch.Create(OpCodes.Ldloc, timer));
                Put(maximum ? watch.Create(OpCodes.Call, max) : watch.Create(OpCodes.Add));
                Put(watch.Create(OpCodes.Stfld, field));
            }
            Update(count, true, false);
            if (isPriority) Update(urgent, true, false);
            Update(total, false, false);
            Update(peak, false, true);
        }
        Measure(0x00d3, 0x00e6, uploads, uploadTime, uploadMax, isPriority: true);
        Measure(0x0230, 0x0243, uploads, uploadTime, uploadMax);
        // Start just inside the sort block so stock's direct jump and the optimized
        // refresh both enter the measurement. The cached-order branch skips both ends.
        Measure(0x01ca, 0x01eb, sorts, sortTime, sortMax);

        var report = new MethodDefinition("VintagePortChunkFrame",
            MethodAttributes.Private | MethodAttributes.HideBySig, types.Void);
        report.Parameters.Add(new ParameterDefinition(types.Int64));
        report.Parameters.Add(new ParameterDefinition(types.Int32));
        manager.Methods.Add(report);
        // Converge every return at the existing end of the second finally. Both monitors
        // have been released here, including on budget exits via leave.
        var done = code[0x02bd];
        foreach (var exit in new[] { code[0x018d], code[0x01ad] })
        {
            exit.OpCode = OpCodes.Br;
            exit.Operand = done;
        }
        done.OpCode = OpCodes.Ldarg_0;
        watch.Emit(OpCodes.Ldloc, frameStart);
        watch.Emit(OpCodes.Ldloc, priority);
        watch.Emit(OpCodes.Call, report);
        watch.Emit(OpCodes.Ret);

        var il = report.Body.GetILProcessor();
        var elapsed = new VariableDefinition(types.Int64);
        report.Body.Variables.Add(elapsed);
        void Accumulate(FieldDefinition field, Instruction value, bool peak = false)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldfld, field);
            il.Append(value);
            il.Emit(OpCodes.Conv_I8);
            if (peak) il.Emit(OpCodes.Call, max);
            else il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, field);
        }
        var observe = il.Create(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, start);
        il.Emit(OpCodes.Brtrue, observe);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, start);
        il.Append(observe);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, start);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, elapsed);
        Accumulate(frames, il.Create(OpCodes.Ldc_I4_1));
        Accumulate(dirtyPeak, il.Create(OpCodes.Ldsfld, dirty), true);
        Accumulate(priorityPeak, il.Create(OpCodes.Ldarg_2), true);
        var check = il.Create(OpCodes.Ldloc, elapsed);
        il.Emit(OpCodes.Ldsfld, queued);
        il.Emit(OpCodes.Brfalse, check);
        Accumulate(queuedPeak, il.Create(OpCodes.Ldsfld, queued), true);
        var batch = new VariableDefinition(types.Int64);
        report.Body.Variables.Add(batch);
        il.Emit(OpCodes.Call, timestamp);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, batch);
        Accumulate(batchTime, il.Create(OpCodes.Ldloc, batch));
        Accumulate(batchMax, il.Create(OpCodes.Ldloc, batch), true);
        il.Append(check);
        il.Emit(OpCodes.Ldsfld, frequency);
        il.Emit(OpCodes.Ldc_I8, 10L);
        il.Emit(OpCodes.Mul);
        var exitReport = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Blt, exitReport);

        // Format integer microseconds only once per reporting period. Use a floating
        // intermediate for absolute uptime so long-running devices cannot overflow.
        var write = new MethodReference("WriteLine", types.Void, members.OfType<MethodReference>()
            .First(m => m.FullName == "System.Void System.Console::WriteLine(System.String)").DeclaringType);
        write.Parameters.Add(new ParameterDefinition(types.String));
        write.Parameters.Add(new ParameterDefinition(new ArrayType(types.Object)));
        var format = "VintagePort chunks uptimeMs={0} intervalMs={1} budgetUs={2}" +
            string.Concat(counters.Select((item, index) => $" {item.Label}={{{index + 3}}}"));
        il.Emit(OpCodes.Ldstr, format);
        il.Emit(OpCodes.Ldc_I4, counters.Count + 3);
        il.Emit(OpCodes.Newarr, types.Object);
        void Value(int index, Instruction instruction, int scale)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, index);
            if (instruction.OpCode == OpCodes.Ldfld) il.Emit(OpCodes.Ldarg_0);
            il.Append(instruction);
            if (scale != 0)
            {
                il.Emit(OpCodes.Conv_R8);
                il.Emit(OpCodes.Ldc_R8, (double)scale);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Ldsfld, frequency);
                il.Emit(OpCodes.Conv_R8);
                il.Emit(OpCodes.Div);
                il.Emit(OpCodes.Conv_I8);
            }
            il.Emit(OpCodes.Box, types.Int64);
            il.Emit(OpCodes.Stelem_Ref);
        }
        Value(0, il.Create(OpCodes.Ldarg_1), 1000);
        Value(1, il.Create(OpCodes.Ldloc, elapsed), 1000);
        Value(2, il.Create(OpCodes.Ldsfld, budget), 1000000);
        for (int i = 0; i < counters.Count; i++)
            Value(i + 3, il.Create(OpCodes.Ldfld, counters[i].Field), counters[i].Scale);
        il.Emit(OpCodes.Call, write);
        foreach (var item in counters)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I8, 0L);
            il.Emit(OpCodes.Stfld, item.Field);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, start);
        il.Append(exitReport);
    }
}
