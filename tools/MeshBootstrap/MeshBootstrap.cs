using System.Reflection;
using System.Security.Cryptography;
using Mono.Cecil;

namespace VintagePort;

public static class MeshBootstrap
{
    private const string Stock = "034283E7E9D98EAE45EE63005576FD89BADC3C995B531CC4C3FE46F3EB2D3296";
    private const string Optimized = "BBE1F915E43368472FBEE0A65CD5FC91AFF74F0B0F0FFFB949172000E7A001D1";

    // The startup hook has installed the game's assembly resolver, but has not loaded the
    // game yet. Preserve the original API file for mods, updates and a reversible opt-out.
    public static void Prepare(string directory)
    {
        if (Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_MESH") == "1")
        {
            Console.WriteLine("VintagePort mesh accounting disabled");
            return;
        }

        try
        {
            string source = Path.Combine(directory, "VintagestoryAPI.dll");
            string cache = Path.Combine(directory, "VintagePort.VintagestoryAPI.dll");
            if (!Matches(source, Stock))
            {
                Console.WriteLine("VintagePort mesh accounting skipped for unrecognized API");
                return;
            }

            bool reuse = Matches(cache, Optimized);
            if (!reuse) Generate(source, cache);
            var active = Assembly.LoadFrom(cache);
            Console.WriteLine(active.Location == cache
                ? "VintagePort mesh accounting active " + (reuse ? "cached" : "generated")
                : "VintagePort mesh accounting skipped because API was already loaded");
        }
        catch (Exception error)
        {
            // The unmodified game API is still in the normal search path.
            Console.WriteLine("VintagePort mesh accounting unavailable " + error.GetType().Name);
        }
    }

    private static bool Matches(string path, string hash)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return file.Length < 4 * 1024 * 1024 && Convert.ToHexString(SHA256.HashData(file)) == hash;
    }

    private static void Generate(string source, string cache)
    {
        // One build per exact source/patch pair. A crash during the write never leaves
        // a half-written module at the path used by Assembly.LoadFrom.
        using var module = ModuleDefinition.ReadModule(source);
        MeshAccounting.Apply(module);
        string temp = Path.Combine(Path.GetDirectoryName(cache)!, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                module.Write(output, new WriterParameters { DeterministicMvid = true, Timestamp = 0 });
            if (!Matches(temp, Optimized)) throw new InvalidDataException("Unexpected mesh API output");
            File.Move(temp, cache, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
