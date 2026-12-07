namespace VintagePort;

// A chunk worker reuses large scratch meshes. Only clone the live prefix of
// their per-vertex attributes for transfer to the render thread. No source
// buffer is modified, shared with the upload, or retained after the clone.
public static class TerrainBuffers
{
    [ThreadStatic] private static object? ints, floats, shorts;
    [ThreadStatic] private static int vertices;
    [ThreadStatic] private static long pendingBytes;
    private static int savedMiB;
    public static int SavedMiB => Volatile.Read(ref savedMiB);

    // Publish only whole MiB from each worker. Keep ordinary copies free of
    // synchronization and never ask the GC to measure the savings.
    private static T[] Prefix<T>(T[] source, int count, int elementBytes)
    {
        T[] copy = source.AsSpan(0, count).ToArray();
        pendingBytes += (long)(source.Length - count) * elementBytes;
        if (pendingBytes >= 1 << 20)
        {
            Interlocked.Add(ref savedMiB, (int)(pendingBytes >> 20));
            pendingBytes &= (1 << 20) - 1;
        }
        return copy;
    }

    public static bool Begin(object? intPart, object? floatPart, object? shortPart, int count)
    {
        if (vertices != 0 || count <= 0 || count > int.MaxValue / 2 || intPart == null) return false;
        ints = intPart;
        floats = floatPart;
        shorts = shortPart;
        vertices = count;
        return true;
    }

    public static void End()
    {
        ints = floats = shorts = null;
        vertices = 0;
    }

    public static object Copy(object source, object part, int count)
    {
        var values = (Array)source;
        if (vertices > 0 && count > 0 && count < values.Length)
        {
            // Ordinary terrain stores one int per vertex. Water stores two
            // ints and two floats. Topsoil has two additional packed shorts.
            if (part == ints && source is int[] i && count == (floats == null ? vertices : 2 * vertices))
                return Prefix(i, count, sizeof(int));
            if (part == floats && source is float[] f && count == 2 * vertices)
                return Prefix(f, count, sizeof(float));
            if (part == shorts && source is short[] s && count == 2 * vertices)
                return Prefix(s, count, sizeof(short));
        }
        return values.Clone();
    }
}
