using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;

internal static class TerrainClones
{
    private static void Require(bool ok, string message)
    {
        if (!ok) { Console.Error.WriteLine(message); throw new Exception(message); }
    }

    public static void Check(bool trim)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var worker = Assembly.Load("VintagestoryLib").GetType("Vintagestory.Client.NoObf.ChunkTesselator", true);
        var target = RuntimeHelpers.GetUninitializedObject(worker);
        worker.GetField("quantityAtlasses", flags).SetValue(target, 1);
        var init = worker.GetMethod("InitialiseRenderPassPools", flags);
        var clone = worker.GetMethod("VintagePortCloneTerrain", flags).CreateDelegate<Func<MeshData, MeshData>>();
        RuntimeHelpers.PrepareMethod(worker.GetMethod("populateTesselatedChunkPart", flags).MethodHandle);
        MeshData Scratch(int pass)
        {
            var meshes = new MeshData[1];
            var category = Enum.ToObject(init.GetParameters()[1].ParameterType, pass);
            init.Invoke(target, new object[] { meshes, category, 1024 });
            var mesh = meshes[0];
            mesh.VerticesCount = 4;
            mesh.IndicesCount = 6;
            mesh.xyz[0] = 17;
            mesh.Indices[2] = 2;
            for (int i = 0; i < 4; i++)
            {
                mesh.CustomInts.Add(10 + i);
                if (pass == 4)
                {
                    mesh.CustomInts.Add(20 + i);
                    mesh.CustomFloats.Add(1f + i);
                    mesh.CustomFloats.Add(2f + i);
                }
                if (pass == 5)
                {
                    mesh.CustomShorts.Add((short)(30 + i));
                    mesh.CustomShorts.Add((short)(40 + i));
                }
            }
            return mesh;
        }

        foreach (int pass in new[] { 0, 4, 5 })
        {
            var mesh = Scratch(pass);
            var source = mesh.CustomInts.Values;
            var ordinary = mesh.CloneUsingRecycler();
            Require(ordinary.CustomInts.Values.Length == source.Length, "mod clone lost spare capacity");
            var copy = clone(mesh);
            Require(copy.xyz[0] == 17 && copy.Indices[2] == 2, "base geometry changed");
            Require(copy.CustomInts.Count == mesh.CustomInts.Count && copy.CustomInts.Values.Length ==
                (trim ? mesh.CustomInts.Count : source.Length), $"pass {pass} custom integer length");
            Require(copy.CustomInts.Values.SequenceEqual(source.Take(copy.CustomInts.Values.Length)), "integer data changed");
            if (pass == 4)
            {
                Require(copy.CustomFloats.Values.Length == (trim ? 8 : 2048), "water attributes");
                Require(copy.CustomFloats.Values.SequenceEqual(mesh.CustomFloats.Values.Take(copy.CustomFloats.Values.Length)), "float data");
            }
            if (pass == 5)
            {
                Require(copy.CustomShorts.Values.Length == (trim ? 8 : 2048), "topsoil attributes");
                Require(copy.CustomShorts.Values.SequenceEqual(mesh.CustomShorts.Values.Take(copy.CustomShorts.Values.Length)), "short data");
            }
            copy.CustomInts.Values[0] = 100;
            copy.CustomInts.Add(88);
            Require(copy.CustomInts.Values[mesh.CustomInts.Count] == 88 && source[0] == 10, "grow or independence");
            copy.Dispose();
            Require(copy.CustomInts == null && mesh.CustomInts.Values == source && source.Length >= 1024, "source changed after dispose");
        }

        // Large meshes take the recycler path. Return one through the real
        // queue and reuse it for a different pass, with fresh attributes.
        var recycler = typeof(MeshData).GetField("Recycler", flags);
        var previous = recycler.GetValue(null);
        var pool = new MeshDataRecycler(DispatchProxy.Create<IClientWorldAccessor, RendererStub>());
        try
        {
            recycler.SetValue(null, pool);
            MeshData Large(int pass)
            {
                var source = Scratch(pass);
                source.VerticesCount = 128;
                source.IndicesCount = 192;
                source.CustomInts.Count = 128;
                source.CustomInts.Values[127] = 57;
                if (pass == 5) source.CustomShorts.Count = 256;
                return clone(source);
            }
            var large = Large(5);
            Require(large.CustomShorts.Values.Length == (trim ? 256 : 2048), "large topsoil attributes");
            large.Dispose();
            pool.DoRecycling();
            var reused = Large(0);
            Require(ReferenceEquals(reused, large) && reused.CustomShorts == null, "stale recycler attributes");
            Require(reused.CustomInts.Values.Length == (trim ? 128 : 1024) && reused.CustomInts.Values[127] == 57,
                "recycled integer attributes");
            reused.Dispose();
        }
        finally
        {
            pool.Dispose();
            recycler.SetValue(null, previous);
        }

        var m = Scratch(0);
        void Full(string scenario) => Require(clone(m).CustomInts.Values.Length == 1024, scenario);
        m.CustomInts.SetAllocationSize(1024);
        Full("explicit capacity");
        m.CustomInts.AutoAllocationSize();
        m.CustomInts.InterleaveStride = 8;
        Full("custom stride");
        m.CustomInts.InterleaveStride = 0;
        m.CustomInts.Count = 0;
        Full("empty buffer");
        m.CustomInts.Count = 3;
        Full("short count");
        m.CustomInts.Count = 4;
        m.CustomInts.Values = null;
        Require(clone(m).CustomInts.Values == null, "null values");
        m = Scratch(0);
        m.xyz = null;
        try { clone(m); throw new Exception("expected a malformed source to throw"); }
        catch (NullReferenceException) { }
        m = Scratch(0);
        Require(clone(m).CustomInts.Values.Length == (trim ? 4 : 1024), "leaked scope after exception");

        long Measure(bool terrain)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 512; i++) (terrain ? clone(m) : m.CloneUsingRecycler()).Dispose();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        long stock = Math.Min(Measure(false), Measure(false)), actual = Math.Min(Measure(true), Measure(true));
        Require(trim ? stock - actual >= 512L * 4000 : actual == stock, "unexpected terrain allocation");
        var saved = Assembly.GetEntryAssembly().GetType("VintagePort.TerrainBuffers").GetProperty("SavedMiB");
        Require((int)saved.GetValue(null) == (trim ? 4 : 0), "incorrect accumulated savings");
        Console.WriteLine($"PASS  512 four-vertex terrain clones: {actual:N0} B vs {stock:N0} B unscoped.");
    }
}
