using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Mono.Cecil;

namespace VintagePort;

public static class MeshBootstrap
{
    private const string Stock = "034283E7E9D98EAE45EE63005576FD89BADC3C995B531CC4C3FE46F3EB2D3296";
    private const string Optimized = "12813D6B52B0DA828242844DEFB190E742280DD85719103EE7FEA9953F79BB4E";
    private static readonly Guid OptimizedId = new("7066be3d-4e4d-4623-a145-24ed7ddd6f88");
    private static bool prepared;

    // TouchController is also a game mod. Even its assembly attributes reference
    // VintagestoryAPI, so select the API before the runtime opens that assembly.
    public static int Main(string[] args)
    {
        string stage = "api";
        try
        {
            string directory = AppContext.BaseDirectory;
            Prepare(directory);
            stage = "controller";
            var controller = Assembly.LoadFrom(Path.Combine(directory, "TouchController.dll"));
            var main = controller.EntryPoint ?? throw new MissingMethodException("TouchController", "Main");
            var run = main.CreateDelegate<Action<string[]>>();
            using var sampler = GcSampling.Start();
            stage = "client";
            run(args);
            return Environment.ExitCode;
        }
        catch (Exception failure)
        {
            // The client's own crash reporter depends on LoggerBase. Capture failures
            // before it is available, without exporting arbitrary messages or arguments.
            try
            {
                Exception? cause = failure;
                for (int i = 0; i < 6 && cause != null; i++, cause = cause.InnerException)
                {
                    var site = cause.TargetSite;
                    Console.Error.WriteLine($"VintagePort startup failed stage={stage} error={cause.GetType().Name} site={site?.DeclaringType?.Name}.{site?.Name}");
                }
            }
            catch (Exception) { /* The Java launcher still gets a failure status. */ }
            return 1;
        }
    }

    // The controller's early hook also calls Prepare for legacy direct launches.
    public static void Prepare(string directory)
    {
        if (prepared) return;
        prepared = true;
        string source = Path.Combine(directory, "VintagestoryAPI.dll");
        string cache = Path.Combine(directory, "VintagePort.VintagestoryAPI.dll");
        string reason;
        try
        {
            if (AssemblyLoadContext.Default.Assemblies.Any(a => a.GetName().Name == "VintagestoryAPI"))
            {
                // A default-context binding cannot be replaced in a running process.
                ReportBinding("preloaded");
                return;
            }

            if (Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_MESH") == "1")
                reason = "disabled";
            else if (!Matches(source, Stock))
                reason = "unrecognized API";
            else
            {
                bool reuse = Matches(cache, Optimized);
                if (!reuse)
                {
                    // StartupHook's dependency resolver is not registered yet. The
                    // game provides Cecil under Lib, outside the default search path.
                    Assembly.LoadFrom(Path.Combine(directory, "Lib", "Mono.Cecil.dll"));
                    Generate(source, cache);
                }
                Assembly.LoadFrom(cache);
                ReportBinding(reuse ? "cached" : "generated");
                return;
            }
        }
        catch (Exception error)
        {
            reason = "unavailable " + error.GetType().Name;
        }

        // A disabled optimization or a bad cache must not prevent the game from
        // starting. Never rename or overwrite the original imported API.
        try
        {
            Assembly.LoadFrom(source);
            ReportBinding(reason);
        }
        catch (Exception error)
        {
            Console.WriteLine($"VintagePort mesh accounting {reason}, deferring to game resolver: {error.GetType().Name}");
        }
    }

    private static void ReportBinding(string reason)
    {
        // Verify the assembly chosen by name, as the game does. Path strings can
        // differ on Android when /data/user/0 and /data/data refer to the same file.
        var active = Assembly.Load("VintagestoryAPI");
        var id = active.ManifestModule.ModuleVersionId;
        var pool = active.GetType("Vintagestory.API.Client.MeshDataPool");
        bool method = pool?.GetMethod("VintagePortUpdateFragmentation",
            BindingFlags.Instance | BindingFlags.NonPublic) != null;
        bool optimized = id == OptimizedId && method;
        string status = optimized ? "active " + reason : reason is "generated" or "cached" ? "binding conflict" : reason;
        Console.WriteLine($"VintagePort mesh accounting {status} file={Path.GetFileName(active.Location)} mvid={id} update={method}");
    }

    private static bool Matches(string path, string hash)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return file.Length < 4 * 1024 * 1024 && Convert.ToHexString(SHA256.HashData(file)) == hash;
    }

    // Keep the JIT from resolving any Cecil types before its explicit preload.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Generate(string source, string cache)
    {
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
