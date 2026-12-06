using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class BlockFaces
{
    private const string SourceSha256 = "F0DA61FE71A5FF49FF1D52FE0CA99D1B674B9D04FF94A6B987BBA1D5B17D6E46";

    public static byte[] Patch(byte[] source, string clientDirectory)
    {
        if (Convert.ToHexString(SHA256.HashData(source)) != SourceSha256)
            throw new InvalidDataException("Expected the exact VintagePort 1.22.7 settings companion.");

        using var original = new MemoryStream(source);
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(clientDirectory);
        resolver.AddSearchDirectory(Path.Combine(clientDirectory, "Lib"));
        using var module = ModuleDefinition.ReadModule(original, new ReaderParameters { AssemblyResolver = resolver });
        var renderer = module.GetType("Vintagestory.Client.NoObf.ChunkRenderer");
        var platform = renderer.Fields.Single(f => f.Name == "platform");
        var render = renderer.Methods.Single(m => m.Name == "RenderOpaque" && m.Parameters.Count == 1);
        var code = render.Body.Instructions;
        var enables = code.Where(i => IsCall(i, "ClientPlatformAbstract", "GlEnableCullFace")).ToArray();
        var disable = code.Single(i => IsCall(i, "ClientPlatformAbstract", "GlDisableCullFace"));
        var uses = code.Where(i => IsCall(i, "ShaderProgramBase", "Use")).ToArray();
        var stops = code.Where(i => IsCall(i, "ShaderProgramBase", "Stop")).ToArray();
        var draws = code.Where(i => IsCall(i, "MeshDataPoolManager", "Render")).ToArray();
        var passOrder = code.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "poolsByRenderPass" })
            .Select(i => i.Next.OpCode.Code);
        if (!enables.Select(i => i.Offset).SequenceEqual(new[] { 0x004a, 0x0489 }) ||
            enables[0].Previous.Operand != platform || disable.Offset != 0x0328 ||
            !uses.Select(i => i.Offset).SequenceEqual(new[] { 0x0087, 0x0214, 0x032e }) ||
            !stops.Select(i => i.Offset).SequenceEqual(new[] { 0x0208, 0x031d, 0x0507 }) ||
            stops[0].Next.Operand is not FieldReference { Name: "Chunktopsoil" } ||
            !draws.Select(i => i.Offset).SequenceEqual(new[] { 0x01e4, 0x02f6, 0x0401, 0x046c, 0x04e2 }) ||
            !passOrder.SequenceEqual(new[] { Code.Ldc_I4_0, Code.Ldc_I4_5, Code.Ldc_I4_2, Code.Ldc_I4_1, Code.Ldc_I4_8 }))
            throw new InvalidDataException("Unexpected terrain pass order or culling boundaries.");

        var enable = enables[0];
        var twoSided = new FieldDefinition("vintagePortTwoSided", FieldAttributes.Private | FieldAttributes.Static,
            module.TypeSystem.Boolean);
        renderer.Fields.Add(twoSided);
        var enableCull = (MethodReference)enable.Operand;
        var configure = CreatePassSetup(renderer, platform, twoSided, enableCull, (MethodReference)disable.Operand);
        // The stock setup covers opaque (0) and topsoil (5). Leave its subsequent disable
        // for passes 2 and 1 and the matching re-enable for decor (8) exactly where they are.
        enable.OpCode = OpCodes.Call;
        enable.Operand = configure;
        var il = render.Body.GetILProcessor();
        il.InsertAfter(uses[1], il.Create(OpCodes.Call, CreateTopsoilProbe(renderer)));

        ChunkUploads.Apply(module);
        IdleWorkers.Apply(module);
        GroundDrops.Apply(module);
        RenderWork.Apply(module);
        PhaseHooks.Apply(module);

        using var output = new MemoryStream();
        module.Write(output, new WriterParameters { DeterministicMvid = true, Timestamp = 0 });
        return output.ToArray();
    }

    private static bool IsCall(Instruction op, string type, string name) =>
        op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference method &&
        method.DeclaringType.Name == type && method.Name == name;

    private static MethodDefinition CreatePassSetup(TypeDefinition renderer, FieldDefinition platform,
        FieldDefinition twoSided, MethodReference enableCull, MethodReference disableCull)
    {
        var module = renderer.Module;
        // Use the client's own .NET 10 references, even when this build tool runs on a different .NET version.
        var methods = module.GetMemberReferences().OfType<MethodReference>().ToList();
        var getEnvironment = methods.First(m => m.FullName == "System.String System.Environment::GetEnvironmentVariable(System.String)");
        var equals = methods.First(m => m.FullName == "System.Boolean System.String::op_Equality(System.String,System.String)");
        var writeLine = methods.First(m => m.FullName == "System.Void System.Console::WriteLine(System.String)");

        var initialized = new FieldDefinition("vintagePortFacesInitialized",
            FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Boolean);
        renderer.Fields.Add(initialized);
        var setup = new MethodDefinition("VintagePortBeginOpaque",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        setup.Parameters.Add(new ParameterDefinition(platform.FieldType));
        renderer.Methods.Add(setup);
        var il = setup.Body.GetILProcessor();
        var apply = il.Create(OpCodes.Ldsfld, twoSided);
        var original = il.Create(OpCodes.Ldstr, "VintagePort block faces: original (opaque 0 and topsoil 5)");
        var log = il.Create(OpCodes.Call, writeLine);
        var enable = il.Create(OpCodes.Ldarg_0);
        var checkLogged = il.Create(OpCodes.Ldsfld, initialized);
        var firstFrame = il.Create(OpCodes.Ldc_I4_1);

        // Read the launcher preference and log once, on the first actual terrain frame.
        il.Emit(OpCodes.Ldsfld, initialized);
        il.Emit(OpCodes.Brtrue_S, apply);
        il.Emit(OpCodes.Ldstr, "VINTAGEPORT_BLOCK_FACES");
        il.Emit(OpCodes.Call, getEnvironment);
        il.Emit(OpCodes.Ldstr, "original");
        il.Emit(OpCodes.Call, equals);
        il.Emit(OpCodes.Brtrue_S, original);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stsfld, twoSided);
        il.Emit(OpCodes.Ldstr, "VintagePort block faces: two-sided (opaque 0 and topsoil 5)");
        il.Emit(OpCodes.Br_S, log);
        il.Append(original);
        il.Append(log);

        il.Append(apply);
        il.Emit(OpCodes.Brfalse_S, enable);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, disableCull);
        il.Emit(OpCodes.Br_S, checkLogged);
        il.Append(enable);
        il.Emit(OpCodes.Callvirt, enableCull);

        // Capture the real GL state once, after applying the selected mode, without stalling subsequent frames.
        il.Append(checkLogged);
        il.Emit(OpCodes.Brfalse_S, firstFrame);
        il.Emit(OpCodes.Ret);
        il.Append(firstFrame);
        il.Emit(OpCodes.Stsfld, initialized);
        EmitState(il, module, "opaque");
        il.Emit(OpCodes.Ret);
        return setup;
    }

    private static MethodDefinition CreateTopsoilProbe(TypeDefinition renderer)
    {
        var module = renderer.Module;
        var logged = new FieldDefinition("vintagePortTopsoilLogged", FieldAttributes.Private | FieldAttributes.Static,
            module.TypeSystem.Boolean);
        renderer.Fields.Add(logged);
        var probe = new MethodDefinition("VintagePortObserveTopsoil",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        renderer.Methods.Add(probe);
        var il = probe.Body.GetILProcessor();
        var done = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldsfld, logged);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stsfld, logged);
        EmitState(il, module, "topsoil");
        il.Append(done);
        return probe;
    }

    private static void EmitState(ILProcessor il, ModuleDefinition module, string pass)
    {
        var methods = module.GetMemberReferences().OfType<MethodReference>().ToList();
        var getInteger = methods.First(m => m.FullName == "System.Int32 OpenTK.Graphics.OpenGL.GL::GetInteger(OpenTK.Graphics.OpenGL.GetPName)");
        var logValue = methods.First(m => m.FullName == "System.Void System.Console::WriteLine(System.String,System.Object)");
        foreach (var (name, token) in new (string, int)[] {
            ("GL_CULL_FACE", 0x0B44), ("GL_CULL_FACE_MODE", 0x0B45), ("GL_FRONT_FACE", 0x0B46),
            ("GL_DEPTH_TEST", 0x0B71), ("GL_DEPTH_FUNC", 0x0B74), ("GL_DEPTH_WRITEMASK", 0x0B72),
            ("GL_DEPTH_BITS", 0x0D56), ("GL_DRAW_FRAMEBUFFER_BINDING", 0x8CA6)
        })
        {
            il.Emit(OpCodes.Ldstr, "VintagePort " + pass + " " + name + "={0}");
            il.Emit(OpCodes.Ldc_I4, token);
            il.Emit(OpCodes.Call, getInteger);
            il.Emit(OpCodes.Box, module.TypeSystem.Int32);
            il.Emit(OpCodes.Call, logValue);
        }
    }
}
