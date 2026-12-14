namespace KeepInMD.Embeddings;

/// <summary>
/// Embeds text into L2-normalized vectors, in-process via ONNX Runtime
/// (no external inference services; brief §8).
/// </summary>
public interface IEmbeddingService
{
    /// <summary>
    /// Embedding dimensionality of the loaded model (384 for both candidates).
    /// </summary>
    int Dimensions { get; }

    /// <summary>
    /// SHA-256 (hex, lowercase) of the ONNX model file. Reported by
    /// <c>system_info</c> and used to trigger a full index rebuild when the
    /// model changes.
    /// </summary>
    string ModelFingerprint { get; }

    /// <summary>
    /// L2-normalized embedding of <paramref name="text"/>. Models in the e5
    /// family apply an asymmetric prefix depending on <paramref name="purpose"/>;
    /// other models ignore it.
    /// </summary>
    Task<float[]> EmbedAsync(
        string text,
        EmbeddingPurpose purpose = EmbeddingPurpose.Passage,
        CancellationToken cancellationToken = default);
}
