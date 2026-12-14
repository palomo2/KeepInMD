namespace KeepInMD.Search;

/// <summary>
/// Cosine similarity over float vectors (schema doc §4: brute force in C#,
/// the BLOBs are read in memory — 384 dim × 4 bytes ≈ 1.5 KB per vector).
/// </summary>
public static class Cosine
{
    /// <summary>
    /// Cosine similarity in [-1, 1]. Vectors of different length throw; a
    /// zero-norm vector yields 0 (the similarity is undefined, treated as no
    /// match). Accumulation is double-precision for stability.
    /// </summary>
    public static float Similarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException($"Vector length mismatch: {a.Length} vs {b.Length}.");
        }

        double dot = 0;
        double normA = 0;
        double normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        if (normA == 0 || normB == 0)
        {
            return 0f;
        }

        return (float)(dot / Math.Sqrt(normA * normB));
    }
}
