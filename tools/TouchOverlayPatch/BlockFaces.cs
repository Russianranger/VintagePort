using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class BlockFaces
{
    private const string SourceSha256 = "F0DA61FE71A5FF49FF1D52FE0CA99D1B674B9D04FF94A6B987BBA1D5B17D6E46";

    public static byte[] Patch(byte[] source)
    {
        if (Convert.ToHexString(SHA256.HashData(source)) != SourceSha256)
            throw new InvalidDataException("Expected the exact VintagePort 1.22.7 settings companion.");

        using var original = new MemoryStream(source);
        using var module = ModuleDefinition.ReadModule(original);
        var renderer = module.GetType("Vintagestory.Client.NoObf.ChunkRenderer");
        var platform = renderer.Fields.Single(f => f.Name == "platform");
        var render = renderer.Methods.Single(m => m.Name == "RenderOpaque" && m.Parameters.Count == 1);
        var code = render.Body.Instructions;
        var enable = code.First(i => IsCall(i, "ClientPlatformAbstract", "GlEnableCullFace"));
        var disable = code.First(i => IsCall(i, "ClientPlatformAbstract", "GlDisableCullFace"));
        var stop = code.First(i => IsCall(i, "ShaderProgramBase", "Stop"));
        var topsoil = stop.Next;
        if (enable.Offset != 0x004a || enable.Previous.Operand != platform || stop.Offset != 0x0208 ||
            topsoil.OpCode != OpCodes.Ldsfld || topsoil.Operand is not FieldReference { Name: "Chunktopsoil" } ||
            code.Count(i => i.Offset < stop.Offset && IsCall(i, "MeshDataPoolManager", "Render")) != 1)
            throw new InvalidDataException("Unexpected opaque / topsoil pass boundary.");

        var twoSided = new FieldDefinition("vintagePortTwoSided", FieldAttributes.Private | FieldAttributes.Static,
            module.TypeSystem.Boolean);
        renderer.Fields.Add(twoSided);
        var enableCull = (MethodReference)enable.Operand;
        var configure = CreatePassSetup(renderer, platform, twoSided, enableCull, (MethodReference)disable.Operand);
        // Replace only the setup call for pass 0. Its original platform argument is already on the stack.
        enable.OpCode = OpCodes.Call;
        enable.Operand = configure;
        var il = render.Body.GetILProcessor();
        il.InsertBefore(topsoil, il.Create(OpCodes.Ldsfld, twoSided));
        il.InsertBefore(topsoil, il.Create(OpCodes.Brfalse_S, topsoil));
        il.InsertBefore(topsoil, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(topsoil, il.Create(OpCodes.Ldfld, platform));
        il.InsertBefore(topsoil, il.Create(OpCodes.Callvirt, enableCull));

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

        var getInteger = methods.First(m => m.FullName == "System.Int32 OpenTK.Graphics.OpenGL.GL::GetInteger(OpenTK.Graphics.OpenGL.GetPName)");
        var logValue = methods.First(m => m.FullName == "System.Void System.Console::WriteLine(System.String,System.Object)");

        var initialized = new FieldDefinition("vintagePortFacesInitialized",
            FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Boolean);
        renderer.Fields.Add(initialized);
        var setup = new MethodDefinition("VintagePortBeginOpaque",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        setup.Parameters.Add(new ParameterDefinition(platform.FieldType));
        renderer.Methods.Add(setup);
        var il = setup.Body.GetILProcessor();
        var apply = il.Create(OpCodes.Ldsfld, twoSided);
        var original = il.Create(OpCodes.Ldstr, "VintagePort block faces: original (opaque pass 0)");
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
        il.Emit(OpCodes.Ldstr, "VintagePort block faces: two-sided (opaque pass 0)");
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
        foreach (var (name, token) in new (string, int)[] {
            ("GL_CULL_FACE", 0x0B44), ("GL_CULL_FACE_MODE", 0x0B45), ("GL_FRONT_FACE", 0x0B46),
            ("GL_DEPTH_TEST", 0x0B71), ("GL_DEPTH_FUNC", 0x0B74), ("GL_DEPTH_WRITEMASK", 0x0B72),
            ("GL_DEPTH_BITS", 0x0D56), ("GL_DRAW_FRAMEBUFFER_BINDING", 0x8CA6)
        })
        {
            il.Emit(OpCodes.Ldstr, "VintagePort opaque " + name + "={0}");
            il.Emit(OpCodes.Ldc_I4, token);
            il.Emit(OpCodes.Call, getInteger);
            il.Emit(OpCodes.Box, module.TypeSystem.Int32);
            il.Emit(OpCodes.Call, logValue);
        }
        il.Emit(OpCodes.Ret);
        return setup;
    }
}
