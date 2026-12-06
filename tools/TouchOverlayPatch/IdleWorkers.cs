using Mono.Cecil;
using Mono.Cecil.Cil;

// BlockFaces checks the exact 1.22.7 companion hash before applying this patch.
internal static class IdleWorkers
{
    private const string Client = "Vintagestory.Client.NoObf.";
    private const string Server = "Vintagestory.Server.";

    public static void Apply(ModuleDefinition module)
    {
        var stock = StockSwitch(module);
        var deadlines = new Gate(module, "PeriodicWorkers", stock);
        var worldgen = new Gate(module, "GenerationWorkers", stock);
        PatchPeriodic(module, deadlines, stock, client: true);
        PatchPeriodic(module, deadlines, stock, client: false);
        PatchGenerators(module, worldgen, stock);
        SignalAfterStores(module.GetType(Client + "ClientMain"), "threadsShouldExit", deadlines, 1);
        SignalAfterStores(module.GetType(Server + "ServerAPI"), "ShouldPause", deadlines, 2);
        SignalAfterStores(module.GetType(Server + "ServerMain"), "suspended", deadlines, 4);
        SignalAfterStores(module.GetType(Server + "ServerMain"), "shouldExit", deadlines, 2);
        SignalAfterStores(module.GetType(Server + "ServerMain"), "stopped", worldgen, 1);
    }

    private static FieldDefinition StockSwitch(ModuleDefinition module)
    {
        var type = new TypeDefinition("VintagePort", "IdlePolicy", TypeAttributes.Abstract | TypeAttributes.Sealed,
            module.TypeSystem.Object);
        module.Types.Add(type);
        var stock = new FieldDefinition("Stock", FieldAttributes.Assembly | FieldAttributes.Static |
            FieldAttributes.InitOnly, module.TypeSystem.Boolean);
        type.Fields.Add(stock);
        var initializer = new MethodDefinition(".cctor", MethodAttributes.Static | MethodAttributes.Private |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        type.Methods.Add(initializer);
        var il = initializer.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, "VINTAGEPORT_STOCK_WORKERS");
        il.Emit(OpCodes.Call, Framework(module, "System.String System.Environment::GetEnvironmentVariable(System.String)"));
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, Framework(module, "System.Boolean System.String::op_Equality(System.String,System.String)"));
        il.Emit(OpCodes.Stsfld, stock);
        il.Emit(OpCodes.Ret);
        return stock;
    }

    // Snapshot before checking the queue or shutdown flags. The producer publishes its change,
    // increments the generation and wakes all stages. A signal between the check and Wait
    // invalidates the snapshot, so the worker goes around the loop without sleeping.
    private sealed class Gate
    {
        internal readonly FieldDefinition Generation;
        internal readonly MethodDefinition Signal;
        internal readonly MethodDefinition Wait;

        internal Gate(ModuleDefinition module, string name, FieldDefinition stock)
        {
            var type = new TypeDefinition("VintagePort", name, TypeAttributes.Abstract | TypeAttributes.Sealed,
                module.TypeSystem.Object);
            module.Types.Add(type);
            Generation = new FieldDefinition("Generation", FieldAttributes.Assembly | FieldAttributes.Static, module.TypeSystem.Int32);
            type.Fields.Add(Generation);

            // Static synchronized methods lock their declaring RuntimeType. Monitor.Wait atomically
            // releases that lock while parked. No wait handle or per-world thread needs disposal.
            var monitor = module.GetTypeReferences().First(t => t.FullName == "System.Threading.Monitor");
            var pulse = new MethodReference("PulseAll", module.TypeSystem.Void, monitor);
            pulse.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            var wait = new MethodReference("Wait", module.TypeSystem.Boolean, monitor);
            wait.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            wait.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            var typeOf = Framework(module, "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)");

            Signal = new MethodDefinition("Signal", MethodAttributes.Assembly | MethodAttributes.Static, module.TypeSystem.Void);
            Signal.ImplAttributes |= MethodImplAttributes.Synchronized;
            type.Methods.Add(Signal);
            var il = Signal.Body.GetILProcessor();
            var done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, stock);
            il.Emit(OpCodes.Brtrue_S, done);
            il.Emit(OpCodes.Ldsfld, Generation);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Volatile);
            il.Emit(OpCodes.Stsfld, Generation);
            il.Emit(OpCodes.Ldtoken, type);
            il.Emit(OpCodes.Call, typeOf);
            il.Emit(OpCodes.Call, pulse);
            il.Append(done);

            Wait = new MethodDefinition("Wait", MethodAttributes.Assembly | MethodAttributes.Static, module.TypeSystem.Void);
            Wait.ImplAttributes |= MethodImplAttributes.Synchronized;
            Wait.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            Wait.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            type.Methods.Add(Wait);
            il = Wait.Body.GetILProcessor();
            done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, Generation);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Bne_Un_S, done);
            il.Emit(OpCodes.Ldtoken, type);
            il.Emit(OpCodes.Call, typeOf);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, wait);
            il.Emit(OpCodes.Pop);
            il.Append(done);
        }

        internal void NotifyAfter(MethodDefinition method, Instruction instruction)
        {
            var il = method.Body.GetILProcessor();
            il.InsertAfter(instruction, il.Create(OpCodes.Call, Signal));
        }
    }

    private static MethodReference Framework(ModuleDefinition module, string fullName) =>
        module.GetMemberReferences().OfType<MethodReference>().First(m => m.FullName == fullName);

    private static FieldDefinition Field(TypeDefinition type, string name) => type.Fields.Single(f => f.Name == name);

    private static void SignalAfterStores(TypeDefinition owner, string name, Gate gate, int expected)
    {
        var sites = owner.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Stsfld)
                && i.Operand is FieldReference field && field.Name == name).Select(i => (m, i))).ToArray();
        if (sites.Length != expected) throw new InvalidDataException($"Unexpected {owner.Name}.{name} writes.");
        foreach (var (method, store) in sites) gate.NotifyAfter(method, store);
    }

    private static ILProcessor ReplaceSleep(MethodDefinition method, Instruction sleep, Gate gate,
        FieldDefinition stock, out Instruction fallback)
    {
        var type = method.DeclaringType;
        var module = type.Module;
        if (sleep.Operand is not MethodReference { FullName: "System.Void System.Threading.Thread::Sleep(System.Int32)" })
            throw new InvalidDataException("Expected Thread.Sleep in " + method.FullName);
        var helper = new MethodDefinition("VintagePortIdleWait", MethodAttributes.Private, module.TypeSystem.Void);
        type.Methods.Add(helper);
        var il = helper.Body.GetILProcessor();
        helper.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        fallback = sleep.Previous.OpCode == OpCodes.Ldsfld
            ? il.Create(OpCodes.Ldsfld, (FieldReference)sleep.Previous.Operand)
            : il.Create(sleep.Previous.OpCode);
        sleep.Previous.OpCode = OpCodes.Ldarg_0;
        sleep.Previous.Operand = null;
        sleep.Operand = helper;
        il.Emit(OpCodes.Ldsfld, stock);
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, gate.Generation);
        il.Emit(OpCodes.Stloc_0);
        return il;
    }

    private static void FinishWait(ILProcessor il, Gate gate, Instruction fallback)
    {
        il.Emit(OpCodes.Call, gate.Wait);
        il.Emit(OpCodes.Ret);
        il.Append(fallback);
        il.Emit(OpCodes.Call, Framework(il.Body.Method.Module, "System.Void System.Threading.Thread::Sleep(System.Int32)"));
        il.Emit(OpCodes.Ret);
    }

    private static void PatchPeriodic(ModuleDefinition module, Gate gate, FieldDefinition stock, bool client)
    {
        var worker = module.GetType(client ? Client + "ClientThread" : Server + "ServerThread");
        var system = module.GetType(client ? Client + "ClientSystem" : Server + "ServerSystem");
        var systems = Field(worker, client ? "clientsystems" : "serversystems");
        var lastTick = Field(system, client ? "threadMillisecondsSinceStart" : "millisecondsSinceStartSeperateThread");
        var update = worker.Methods.Single(m => m.Name == "Update");
        var process = worker.Methods.Single(m => m.Name == "Process");
        var sleep = process.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "Sleep" });
        var readInterval = update.Body.Instructions.Single(i => i.Operand is MethodReference method
            && method.Name == (client ? "SeperateThreadTickIntervalMs" : "GetUpdateInterval"));
        if (readInterval.Next.OpCode != OpCodes.Stloc_S || readInterval.Next.Operand is not VariableDefinition interval ||
            interval.Index != 4 || sleep.Offset != (client ? 0x16 : 0x82) ||
            !update.Body.Instructions.Any(i => i.Operand == lastTick && i.Next.OpCode == OpCodes.Sub &&
                i.Next.Next.Operand == interval && i.Next.Next.Next.Next.OpCode == OpCodes.Ble_S))
            throw new InvalidDataException("Unexpected worker schedule in " + worker.Name);

        // Reuse the interval already obtained from the system. Never call a mod's scheduler twice.
        var observed = new FieldDefinition("vintagePortInterval", FieldAttributes.Private, module.TypeSystem.Int32);
        worker.Fields.Add(observed);
        var capture = update.Body.GetILProcessor();
        var after = readInterval.Next.Next;
        capture.InsertBefore(after, capture.Create(OpCodes.Ldarg_0));
        capture.InsertBefore(after, capture.Create(OpCodes.Ldloc_S, interval));
        capture.InsertBefore(after, capture.Create(OpCodes.Stfld, observed));

        var il = ReplaceSleep(process, sleep, gate, stock, out var fallback);
        var getType = Framework(module, "System.Type System.Object::GetType()");
        var typeOf = Framework(module, "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)");
        il.Body.Variables.Add(new VariableDefinition(getType.ReturnType));
        il.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int64));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, systems);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, fallback);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, systems);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, getType);
        il.Emit(OpCodes.Stloc_1);

        // Single-system workers whose callbacks ignore dt. Simulation, network, particles, custom
        // systems, dynamically changed intervals and the original negative-interval path stay stock.
        var eligible = il.Create(OpCodes.Ldarg_0);
        var supported = client
            ? new[] { (Client + "SystemCompressChunks", 20), (Client + "ClientSystemRelight", 10), (Client + "SystemChunkVisibilityCalc", 10) }
            : new[] { (Server + "ServerSystemCompressChunks", 10), (Server + "ServerSystemRelight", 10) };
        foreach (var (name, ms) in supported)
        {
            var next = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Ldtoken, module.GetType(name));
            il.Emit(OpCodes.Call, typeOf);
            il.Emit(OpCodes.Bne_Un_S, next);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, observed);
            il.Emit(OpCodes.Ldc_I4, ms);
            il.Emit(OpCodes.Beq, eligible);
            il.Emit(OpCodes.Br, fallback);
            il.Append(next);
        }
        il.Emit(OpCodes.Br, fallback);
        il.Append(eligible);
        if (client)
        {
            il.Emit(OpCodes.Ldfld, Field(worker, "game"));
            il.Emit(OpCodes.Ldfld, Field(module.GetType(Client + "ClientMain"), "threadsShouldExit"));
            il.Emit(OpCodes.Brtrue, fallback);
        }
        else
        {
            var server = module.GetType(Server + "ServerMain");
            il.Emit(OpCodes.Ldfld, Field(worker, "paused"));
            il.Emit(OpCodes.Brtrue, fallback);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Volatile);
            il.Emit(OpCodes.Ldfld, Field(worker, "ShouldPause"));
            il.Emit(OpCodes.Brtrue, fallback);
            il.Emit(OpCodes.Ldsfld, Field(worker, "shouldExit"));
            il.Emit(OpCodes.Brtrue, fallback);
            foreach (var property in new[] { "get_Suspended", "get_IsDedicatedServer" })
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, Field(worker, "server"));
                il.Emit(OpCodes.Callvirt, server.Methods.Single(m => m.Name == property));
                il.Emit(OpCodes.Brtrue, fallback);
            }
        }
        // Update uses elapsed - lastTick > interval. Deduct callback time on its own stopwatch.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, systems);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldfld, lastTick);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, observed);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Field(worker, "totalPassedTime"));
        il.Emit(OpCodes.Callvirt, Framework(module, "System.Int64 System.Diagnostics.Stopwatch::get_ElapsedMilliseconds()"));
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc_2);
        il.Emit(OpCodes.Ldloc_2);
        if (client) il.Emit(OpCodes.Ldc_I4_5);
        else il.Emit(OpCodes.Ldsfld, Field(worker, "SleepMs"));
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ble, fallback);
        il.Emit(OpCodes.Ldloc_2);
        il.Emit(OpCodes.Ldc_I4, 21);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bgt, fallback);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ldloc_2);
        il.Emit(OpCodes.Conv_I4);
        FinishWait(il, gate, fallback);
    }

    private static void PatchGenerators(ModuleDefinition module, Gate gate, FieldDefinition stock)
    {
        var supply = module.GetType(Server + "ServerSystemSupplyChunks");
        var chunk = module.GetType(Server + "ChunkServerThread");
        var server = module.GetType(Server + "ServerMain");
        var loop = supply.Methods.Single(m => m.Name == "GeneratorThreadLoop");
        var count = (MethodReference)loop.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "get_Count" }).Operand;
        var sleep = loop.Body.Instructions.Single(i => i.Offset == 0x87);
        if (sleep.Previous.OpCode != OpCodes.Ldc_I4_1 ||
            sleep.Previous.Previous.Operand is not MethodReference { Name: "PauseWorldgenThreadIfRequired" })
            throw new InvalidDataException("Unexpected world generation worker.");
        var il = ReplaceSleep(loop, sleep, gate, stock, out var fallback);
        var serverField = Field(module.GetType(Server + "ServerSystem"), "server");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, serverField);
        il.Emit(OpCodes.Ldfld, Field(server, "stopped"));
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, serverField);
        il.Emit(OpCodes.Callvirt, server.Methods.Single(m => m.Name == "get_IsDedicatedServer"));
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldfld, Field(supply, "pauseAllWorldgenThreads"));
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Field(supply, "chunkthread"));
        il.Emit(OpCodes.Ldfld, Field(chunk, "requestedChunkColumns"));
        il.Emit(OpCodes.Callvirt, count);
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ldc_I4, 32);
        FinishWait(il, gate, fallback);

        // Requeue can briefly leave Count at zero while moving the last request to the tail.
        var enqueue = new[] { supply, chunk }.SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions.Where(i => i.Operand is MethodReference call &&
                call.DeclaringType.FullName == count.DeclaringType.FullName &&
                call.Name is "Enqueue" or "EnqueueWithoutAddingToIndex" or "Requeue").Select(i => (m, i))).ToArray();
        if (enqueue.Length != 4) throw new InvalidDataException("Unexpected world generation queue writers.");
        foreach (var (method, call) in enqueue) gate.NotifyAfter(method, call);
        var pause = supply.Methods.Single(m => m.Name == "PauseAllWorldgenThreads");
        gate.NotifyAfter(pause, pause.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "CompareExchange" }));
    }
}
