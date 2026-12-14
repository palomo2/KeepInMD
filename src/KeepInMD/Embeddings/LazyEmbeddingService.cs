namespace KeepInMD.Embeddings;

/// <summary>
/// Defers construction of the real embedding service (and its model-file
/// validation) until first use, so surfaces that never embed — <c>init</c> —
/// work on machines without model files. The factory runs at most once
/// (thread-safe lazy semantics); afterwards this is a pass-through proxy.
/// </summary>
public sealed class LazyEmbeddingService : IEmbeddingService
{
    private readonly Lazy<IEmbeddingService> _inner;

    public LazyEmbeddingService(Func<IEmbeddingService> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _inner = new Lazy<IEmbeddingService>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public int Dimensions => Value.Dimensions;

    public string ModelFingerprint => Value.ModelFingerprint;

    public Task<float[]> EmbedAsync(
        string text,
        EmbeddingPurpose purpose = EmbeddingPurpose.Passage,
        CancellationToken cancellationToken = default) =>
        Value.EmbedAsync(text, purpose, cancellationToken);

    private IEmbeddingService Value => _inner.Value;
}
