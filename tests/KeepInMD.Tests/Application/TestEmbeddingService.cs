using System.Security.Cryptography;
using System.Text;
using KeepInMD.Embeddings;

namespace KeepInMD.Tests.Application;

/// <summary>
/// Deterministic stand-in for the ONNX service: every distinct text maps to
/// the same pseudo-random unit vector (stable across runs and processes), so
/// application tests can count embedding calls and simulate model changes
/// without loading a model. Vector quality is irrelevant at this layer:
/// lexical behaviour in tests comes from the FTS channel.
/// </summary>
internal sealed class TestEmbeddingService : IEmbeddingService
{
    public int Dimensions => 4;

    /// <summary>Settable to simulate an ONNX model swap (reindex fingerprint check).</summary>
    public string ModelFingerprint { get; set; } = "test-model-v1";

    /// <summary>Total <see cref="EmbedAsync"/> calls since construction.</summary>
    public int EmbedCallCount;

    public Task<float[]> EmbedAsync(
        string text,
        EmbeddingPurpose purpose = EmbeddingPurpose.Passage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EmbedCallCount++;
        return Task.FromResult(UnitVectorFrom(text));
    }

    private float[] UnitVectorFrom(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var vector = new float[Dimensions];
        var sumSquares = 0d;
        for (var i = 0; i < Dimensions; i++)
        {
            var bits = hash[i % hash.Length] ^ (byte)(i * 37);
            vector[i] = bits / 255f * 2f - 1f;
            sumSquares += vector[i] * vector[i];
        }

        var norm = Math.Sqrt(sumSquares);
        if (norm < 1e-6)
        {
            return [1f, 0f, 0f, 0f];
        }

        for (var i = 0; i < Dimensions; i++)
        {
            vector[i] = (float)(vector[i] / norm);
        }

        return vector;
    }
}
