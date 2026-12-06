// Rebuild the controller overlay and scoped opaque-face workaround from VintagePort's 1.22.7-0.2.2a touch bundle.
// git show 61991400fcaab0b2e424341a362baf4f802895cd:app/src/main/assets/touchcontroller.tgz > upstream.tgz
// dotnet run -c Release --project tools/TouchOverlayPatch -- upstream.tgz app/src/main/assets/touchcontroller.tgz /path/to/vintagestory
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length != 3 || Path.GetFullPath(args[0]) == Path.GetFullPath(args[1]) ||
    !File.Exists(Path.Combine(args[2], "VintagestoryAPI.dll")))
    throw new ArgumentException("Provide the upstream archive, a separate output archive and the 1.22.7 client directory.");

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
    // Ship the patch code only. The API itself comes from the user's 1.22.7 import.
    using var helper = File.OpenRead(typeof(VintagePort.MeshBootstrap).Assembly.Location);
    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "VintagePort.Mesh.dll") {
        DataStream = helper, ModificationTime = DateTimeOffset.UnixEpoch
    });
    while (tar.GetNextEntry(copyData: true) is { } entry)
    {
        if (entry.Name.StartsWith("VintagePort.Mesh.", StringComparison.Ordinal))
            throw new InvalidDataException("Expected the upstream archive without a mesh shim.");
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
        else if (entry.Name == "TouchController.deps.json")
        {
            // A runtime entry makes the host prefer the stock sibling, even for an explicit
            // LoadFrom(cache). Leave its dependencies intact. The early hook chooses the API.
            var manifest = JsonNode.Parse(entry.DataStream!)!;
            var target = manifest["runtimeTarget"]!["name"]!.GetValue<string>();
            var api = manifest["targets"]![target]!["VintagestoryAPI/1.0.0"]!.AsObject();
            if (!seen.Add(entry.Name) || api["runtime"]?["VintagestoryAPI.dll"]?["assemblyVersion"]?.GetValue<string>() != "1.22.7.0"
                || !api.Remove("runtime"))
                throw new InvalidDataException("Unexpected API dependency.");
            entry.DataStream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest), writable: false);
        }
        else if (entry.Name == "TouchController.VintagestoryLib.dll")
        {
            if (!seen.Add(entry.Name)) throw new InvalidDataException("Duplicate renderer assembly.");
            using var original = new MemoryStream();
            entry.DataStream!.CopyTo(original);
            entry.DataStream = new MemoryStream(BlockFaces.Patch(original.ToArray(), args[2]), writable: false);
        }
        // Both entry points use identical dependency resolution and runtime settings.
        // Only the top-level manifests are duplicated. The mod keeps its own metadata.
        if (entry.Name == "TouchController.runtimeconfig.json" && !seen.Add(entry.Name))
            throw new InvalidDataException("Duplicate controller runtime configuration.");
        if (entry.Name is "TouchController.deps.json" or "TouchController.runtimeconfig.json")
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile,
                entry.Name.Replace("TouchController", "VintagePort.Mesh")) {
                DataStream = entry.DataStream, ModificationTime = DateTimeOffset.UnixEpoch
            });
            entry.DataStream!.Position = 0;
        }
        writer.WriteEntry(new UstarTarEntry(entry));
        entry.DataStream?.Dispose();
    }
}
if (seen.Count != 5)
    throw new InvalidDataException("Expected both touch assemblies, startup manifests and the 1.22.7 renderer companion.");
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
