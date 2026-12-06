// Rebuild the controller overlay and scoped opaque-face workaround from VintagePort's 1.22.7-0.2.2a touch bundle.
// git show 61991400fcaab0b2e424341a362baf4f802895cd:app/src/main/assets/touchcontroller.tgz > upstream.tgz
// dotnet run --project tools/TouchOverlayPatch -- upstream.tgz app/src/main/assets/touchcontroller.tgz
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length != 2 || Path.GetFullPath(args[0]) == Path.GetFullPath(args[1]))
    throw new ArgumentException("Provide the upstream input archive and a separate output archive.");

const string originalHash = "DD101439658E60AB338DE018B7C01BB0813EACAFA91CE76D7C17C57DA8C60605";
byte[]? patched = null;
var seen = new HashSet<string>();
using var output = new MemoryStream();
using (var inputFile = File.OpenRead(args[0]))
using (var inputZip = new GZipStream(inputFile, CompressionMode.Decompress))
using (var tar = new TarReader(inputZip))
using (var zipped = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
using (var writer = new TarWriter(zipped, leaveOpen: true))
{
    while (tar.GetNextEntry(copyData: true) is { } entry)
    {
        if (entry.Name == "TouchController.dll" || entry.Name == "Mods/TouchController.dll")
        {
            using var original = new MemoryStream();
            entry.DataStream!.CopyTo(original);
            byte[] bytes = original.ToArray();
            if (!seen.Add(entry.Name) || !Convert.ToHexString(SHA256.HashData(bytes))
                .Equals(originalHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected touch assembly: " + entry.Name);
            patched ??= Patch(bytes);
            entry.DataStream = new MemoryStream(patched, writable: false);
        }
        else if (entry.Name == "TouchController.VintagestoryLib.dll")
        {
            if (!seen.Add(entry.Name)) throw new InvalidDataException("Duplicate renderer assembly.");
            using var original = new MemoryStream();
            entry.DataStream!.CopyTo(original);
            entry.DataStream = new MemoryStream(BlockFaces.Patch(original.ToArray()), writable: false);
        }
        writer.WriteEntry(new UstarTarEntry(entry));
        entry.DataStream?.Dispose();
    }
}
if (seen.Count != 3)
    throw new InvalidDataException("Expected both touch assemblies and the 1.22.7 renderer companion.");
File.WriteAllBytes(args[1], output.ToArray());

static byte[] Patch(byte[] original)
{
    using var source = new MemoryStream(original);
    using var module = ModuleDefinition.ReadModule(source);
    Bootstrap.UsePackagedCompanion(module);
    var bridge = module.GetType("TouchController.NativeTouchBridge");
    var poll = bridge.Methods.Single(method => method.Name == "vsTouchPoll");
    var isHidden = new MethodDefinition("vsControllerOverlayHidden",
        MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig |
        MethodAttributes.PInvokeImpl, module.TypeSystem.Int32);
    isHidden.PInvokeInfo = new PInvokeInfo(poll.PInvokeInfo.Attributes, isHidden.Name, poll.PInvokeInfo.Module);
    isHidden.ImplAttributes = MethodImplAttributes.PreserveSig;
    bridge.Methods.Add(isHidden);

    // Only skip widget drawing. Input polling, GUI clicks and touch cleanup still run.
    var render = module.GetType("TouchController.TouchOverlayRenderer").Methods
        .Single(method => method.Name == "OnRenderGUI" && method.ReturnType.MetadataType == MetadataType.Void);
    var il = render.Body.GetILProcessor();
    var start = render.Body.Instructions[0];
    il.InsertBefore(start, il.Create(OpCodes.Call, isHidden));
    il.InsertBefore(start, il.Create(OpCodes.Brfalse_S, start));
    il.InsertBefore(start, il.Create(OpCodes.Ret));

    using var destination = new MemoryStream();
    module.Write(destination, new WriterParameters { DeterministicMvid = true, Timestamp = 0 });
    return destination.ToArray();
}
