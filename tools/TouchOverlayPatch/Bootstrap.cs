using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Bootstrap
{
    // The original Install regenerated the controls-only assembly from stock on every launch,
    // overwriting the packaged terrain patch immediately before Assembly.LoadFrom.
    public static void UsePackagedCompanion(ModuleDefinition module)
    {
        var startup = module.GetType("StartupHook");
        var directory = startup.Fields.Single(field => field.Name == "GameDirectory");
        var bridge = module.GetType("TouchController.StartupHookBridge").Methods.Single(m => m.Name == "InitializeEarly");
        var bootstrap = module.GetType("TouchController.TouchBootstrap");
        var install = bootstrap.Methods.Single(m => m.Name == "Install");
        var installed = bootstrap.Fields.Single(field => field.Name == "installed");
        if (module.EntryPoint.DeclaringType != startup ||
            !module.EntryPoint.Body.Instructions.Any(i => i.Operand == bridge) ||
            !install.Body.Instructions.Any(i => i.Operand is MethodReference
                { Name: "Write", DeclaringType.FullName: "Mono.Cecil.ModuleDefinition" }))
            throw new InvalidDataException("Unexpected VintagePort startup hook.");

        // Keep all runtime signatures in the client's own framework assemblies.
        var methods = module.GetMemberReferences().OfType<MethodReference>().ToList();
        MethodReference Reference(string signature) => methods.First(m => m.FullName == signature);
        var combine = Reference("System.String System.IO.Path::Combine(System.String,System.String)");
        var load = Reference("System.Reflection.Assembly System.Reflection.Assembly::LoadFrom(System.String)");
        var location = Reference("System.String System.Reflection.Assembly::get_Location()");
        var getMethod = Reference("System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Reflection.BindingFlags)");
        var getType = new MethodReference("GetType", getMethod.DeclaringType, load.ReturnType) { HasThis = true };
        getType.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var missing = Reference("System.Void System.MissingMethodException::.ctor(System.String,System.String)");
        var concat = Reference("System.String System.String::Concat(System.String,System.String)");
        var writeLine = Reference("System.Void System.Console::WriteLine(System.String)");

        // StartupHook.Main calls InitializeEarly before loading Vintagestory.dll. Later mod
        // initialization calls Install again, so both paths must use the same verified DLL.
        directory.IsAssembly = true;
        bridge.Body = new MethodBody(bridge);
        var early = bridge.Body.GetILProcessor();
        // Run only at early game entry, after installing the dependency resolver.
        // Use the client module's own core library types in the cross-assembly signature.
        var assembly = AssemblyNameReference.Parse(typeof(VintagePort.MeshBootstrap).Assembly.FullName!);
        module.AssemblyReferences.Add(assembly);
        var helper = new TypeReference("VintagePort", "MeshBootstrap", module, assembly);
        var prepare = new MethodReference("Prepare", module.TypeSystem.Void, helper);
        prepare.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        early.Emit(OpCodes.Ldsfld, directory);
        early.Emit(OpCodes.Call, prepare);
        early.Emit(OpCodes.Call, install);
        early.Emit(OpCodes.Ret);

        const string renderer = "Vintagestory.Client.NoObf.ChunkRenderer";
        const string marker = "VintagePortBeginOpaque";
        install.Body = new MethodBody(install) { InitLocals = true };
        var loaded = new VariableDefinition(load.ReturnType);
        install.Body.Variables.Add(loaded);
        var il = install.Body.GetILProcessor();
        var verified = il.Create(OpCodes.Ldc_I4_1);
        var done = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldsfld, installed);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldsfld, directory);
        il.Emit(OpCodes.Ldstr, "TouchController.VintagestoryLib.dll");
        il.Emit(OpCodes.Call, combine);
        il.Emit(OpCodes.Call, load);
        il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ldstr, renderer);
        il.Emit(OpCodes.Callvirt, getType);
        il.Emit(OpCodes.Ldstr, marker);
        il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic));
        il.Emit(OpCodes.Callvirt, getMethod);
        il.Emit(OpCodes.Brtrue_S, verified);
        il.Emit(OpCodes.Ldstr, renderer);
        il.Emit(OpCodes.Ldstr, marker);
        il.Emit(OpCodes.Newobj, missing);
        il.Emit(OpCodes.Throw);
        il.Append(verified);
        il.Emit(OpCodes.Stsfld, installed);
        il.Emit(OpCodes.Ldstr, "VintagePort verified controls and opaque renderer: ");
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Callvirt, location);
        il.Emit(OpCodes.Call, concat);
        il.Emit(OpCodes.Call, writeLine);
        il.Append(done);
    }
}
