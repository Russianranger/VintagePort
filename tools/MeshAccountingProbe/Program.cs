// Run once per API assembly. Only the rendering backend is stubbed. Allocation,
// placement, vertex and index offsets, visibility, and removal run in the real client API.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Security.Cryptography;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

public class RendererStub : DispatchProxy
{
    public static IRenderAPI Render;
    protected override object Invoke(MethodInfo method, object[] args) => method.Name switch
    {
        "get_Render" => Render,
        "get_ElapsedMilliseconds" => 1L,
        "AllocateEmptyMesh" or "UpdateChunkMesh" or "DeleteMesh" => null,
        _ => throw new NotSupportedException(method.Name)
    };
}

internal static class Program
{
    private static readonly List<ModelDataPoolLocation> active = new();
    private static readonly Vec3i origin = new();
    private static MeshDataPool pool;
    private static BinaryWriter trace;
    private static ICoreClientAPI api;
    private static int checks, holes, rejected;

    public static void Main(string[] args)
    {
        var assembly = typeof(MeshDataPool).Assembly;
        string path = assembly.Location;
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        if (!hash.Equals(args[0], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Wrong API loaded from {path}: {hash}");

        bool optimized = args[1] == "optimized";
        var expectedId = new Guid(optimized ? "96045dd5-de54-436f-b492-76c2055f2459" : "83c0addd-72c9-42ba-a23e-5e05fe098ba0");
        bool update = typeof(MeshDataPool).GetMethod("VintagePortUpdateFragmentation",
            BindingFlags.Instance | BindingFlags.NonPublic) != null;
        if (assembly.ManifestModule.ModuleVersionId != expectedId || update != optimized || Assembly.Load("VintagestoryAPI") != assembly)
            throw new InvalidDataException("Game did not bind the expected API identity and implementation.");

        if (optimized)
        {
            var logger = assembly.GetType("Vintagestory.API.Common.LoggerBase", true);
            var source = logger.GetField("SourcePath");
            var clean = logger.GetMethod("CleanStackTrace");
            string line = "/sample/root/" + new string('x', 160);
            object initial = source.GetValue(null);
            try
            {
                foreach (string prefix in new[] { "", null, "/sample/root/" })
                {
                    source.SetValue(null, prefix);
                    var expected = string.IsNullOrEmpty(prefix) ? line : line.Substring(prefix.Length);
                    if (!Equals(clean.Invoke(null, new object[] { line }), expected))
                        throw new InvalidDataException("Logger corrupted a long trace.");
                }
            }
            finally { source.SetValue(null, initial); }
        }

        if (args.Length > 2)
        {
            var entry = Assembly.GetEntryAssembly();
            if (entry.GetName().Name != "VintagePort.Mesh" || entry.GetReferencedAssemblies().Any(reference =>
                reference.Name.StartsWith("Vintagestory") || reference.Name == "TouchController"))
                throw new InvalidDataException("The launcher must be independent of the game API.");
            if (args[2] == "order" && AppContext.GetData("Probe.ApiBeforeController") is not true)
                throw new InvalidDataException("TouchController loaded before selecting the API.");
            TerrainClones.Check(optimized && Environment.GetEnvironmentVariable("VINTAGEPORT_STOCK_RENDER") != "1");
            if (Vintagestory.API.Config.GamePaths.Binaries != AppContext.BaseDirectory)
                throw new InvalidDataException("Game binaries moved outside the application directory.");
        }

        RendererStub.Render = DispatchProxy.Create<IRenderAPI, RendererStub>();
        api = DispatchProxy.Create<ICoreClientAPI, RendererStub>();
        using var output = new BinaryWriter(File.Create("trace.bin"));
        trace = output;
        DirectedCases();
        RandomizedCases();
        Console.WriteLine($"{Path.GetFileName(path)}: {checks} states, {holes} gap inserts, {rejected} rejected meshes");
        MeasureAppends();
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException($"Unexpected pool state after snapshot {checks}");
    }

    private static void Reset(int capacity, int parts)
    {
        active.Clear();
        pool = MeshDataPool.AllocateNewPool(api, capacity, 2 * capacity, parts);
        Snapshot();
    }

    private static void Snapshot()
    {
        checks++;
        trace.Write(pool.UsedVertices);
        trace.Write(BitConverter.SingleToInt32Bits(pool.GetFragmentation()));
        trace.Write(pool.verticesPosition);
        trace.Write(pool.indicesPosition);
        trace.Write(pool.IsEmpty());
        trace.Write(active.Count);
        Require(pool.IsEmpty() == (active.Count == 0));
    }

    private static ModelDataPoolLocation Add(int vertices, int indices = -1, int dimension = 0)
    {
        if (indices < 0) indices = vertices / 4 * 6;
        var mesh = new MeshData(false) { Indices = new int[indices], IndicesCount = indices, VerticesCount = vertices };
        int previous = pool.verticesPosition;
        var location = pool.TryAdd(api, mesh, origin, dimension, default);
        trace.Write(location != null);
        if (location == null) rejected++;
        else
        {
            active.Add(location);
            if (location.VerticesStart < previous) holes++;
            trace.Write(location.VerticesStart);
            trace.Write(location.VerticesEnd);
            trace.Write(location.IndicesStart);
            trace.Write(location.IndicesEnd);
        }
        Snapshot();
        return location;
    }

    private static ModelDataPoolLocation Remove(int at)
    {
        var location = active[at];
        pool.RemoveLocation(location);
        active.RemoveAt(at);
        Snapshot();
        return location;
    }

    private static void Recalculate()
    {
        pool.CalcFragmentation();
        Snapshot();
    }

    private static void DirectedCases()
    {
        Reset(8192, 128);
        Add(64);
        Require(pool.UsedVertices == 0 && pool.GetFragmentation() == 0);
        Add(64);
        Require(pool.UsedVertices == 128);
        Add(128);
        var removed = Remove(1);
        Require(pool.UsedVertices == 192 && pool.GetFragmentation() == .25f);
        var small = Add(32);
        Require(small.VerticesStart == 64 && pool.GetFragmentation() == .125f);

        // During append, the stock denominator is still the previous cursor.
        Add(1024);
        Require(pool.GetFragmentation() == .125f && pool.UsedVertices == 1248);
        Recalculate();
        Require(pool.GetFragmentation() == 32f / 1280);
        Remove(3);
        Require(pool.verticesPosition == 256 && pool.GetFragmentation() == .125f);

        try { pool.RemoveLocation(removed); throw new Exception("Double removal succeeded"); }
        catch (InvalidOperationException) { }
        Snapshot();
        removed.PoolId = 47;
        try { pool.RemoveLocation(removed); throw new Exception("Foreign location removed"); }
        catch (Exception e) when (e.Message == "invalid call") { }
        Snapshot();
        Require(Add(64, 96, 1) == null && Add(10000) == null);
        Remove(1);
        Remove(1);
        Remove(0);
        Require(pool.IsEmpty() && pool.UsedVertices == 0);

        Add(0, 0);
        Add(0, 3);
        Add(20, 30);
        Remove(2);
        Remove(0);
        Remove(0);
        Recalculate();

        // Emulate a mod adjusting a location and explicitly requesting a full rescan.
        Add(128);
        Add(128);
        active[0].VerticesStart = 32;
        Recalculate();
        Add(64);
        Require(pool.UsedVertices == 288 && pool.GetFragmentation() == .125f);
        Remove(2);
        Remove(1);
        Remove(0);
        Reset(4096, 2);
        Add(32);
        Add(32);
        Require(Add(64) == null);
    }

    private static void RandomizedCases()
    {
        var random = new Random(71389);
        for (int scenario = 0; scenario < 40; scenario++)
        {
            Reset(2048 + scenario * 512, 16 + scenario * 4);
            for (int i = 0; i < 2500; i++)
            {
                int choice = random.Next(100);
                if (choice < 2) Recalculate();
                else if (active.Count == 0 || choice < 58) Add(random.Next(48) * 4, random.Next(90) * 3);
                else Remove(random.Next(active.Count));
                if (i % 151 != 0) continue;

                pool.SetFullyVisible();
                trace.Write(pool.indicesGroupsCount);
                trace.Write(pool.AllocatedTris);
                for (int j = 0; j < pool.indicesGroupsCount; j++)
                {
                    trace.Write(pool.indicesStartsByte[2 * j]);
                    trace.Write(pool.indicesSizes[j]);
                }
            }
            while (active.Count > 0) Remove(random.Next(active.Count));
            Recalculate();
        }
    }

    // Informational CPU microbenchmark, deliberately no wall-clock pass threshold.
    private static void MeasureAppends()
    {
        const int count = 8192;
        var mesh = new MeshData(false) { Indices = new int[6], IndicesCount = 6, VerticesCount = 4 };
        var times = new double[5];
        for (int rep = 0; rep < times.Length; rep++)
        {
            pool = MeshDataPool.AllocateNewPool(api, count * 4, count * 6, count);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < count; i++) Require(pool.TryAdd(api, mesh, origin, 0, default) != null);
            watch.Stop();
            times[rep] = watch.Elapsed.TotalMilliseconds;
            Require(pool.UsedVertices == count * 4 && pool.GetFragmentation() == 0);
        }
        Array.Sort(times);
        Console.WriteLine($"Median for {count} sequential appends with stub renderer: {times[2]:F3} ms");
    }
}
