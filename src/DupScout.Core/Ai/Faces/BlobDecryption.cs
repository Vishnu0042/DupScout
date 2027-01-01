namespace DupScout.Core.Ai.Faces;

/// <summary>
/// Reading the stored face blobs means a DPAPI decryption per photo (measured about 0.15 ms each). Pages that touch every photo (People, Photos catalog, face summary) therefore parallelise the
/// reads: they are independent, and a few threads cut 100,000 photos from about 15 s to a few seconds without taking the whole CPU from the UI.
/// </summary>
internal static class BlobDecryption
{
    public static int Threads => Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    /// <summary>Applies <paramref name="read"/> to every blob on a few threads; results keep the order of the input (null where a blob was unreadable).</summary>
    public static T?[] ReadAll<T>(IReadOnlyList<byte[]> blobs, Func<byte[], T?> read) where T : class
    {
        var res = new T?[blobs.Count];
        if (blobs.Count < 64) { for (int i = 0; i < blobs.Count; i++) res[i] = read(blobs[i]); return res; }
        Parallel.For(0, blobs.Count, new ParallelOptions { MaxDegreeOfParallelism = Threads }, i => res[i] = read(blobs[i]));
        return res;
    }
}
