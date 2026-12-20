namespace KeepInMD.Embeddings;

/// <summary>
/// Defers construction of the real embedding service (and its model-file
/// validation) until first use, so surfaces that never embed — <c>init</c> —
/// work on machines without model files. The factory runs at most once
/// (thread-safe lazy semantics; a factory failure is cached and rethrown on
/// every later access — deterministic, surfaces report it once per call);
/// afterwards this is a pass-through proxy.
/// <para>
/// Disposal (audit M1/L5): <see cref="Dispose"/> releases the wrapped
/// service when it was created, so the owning surface (the MCP server, which
/// shares ONE instance across all tool calls) frees the ONNX session at
/// shutdown instead of leaking native memory.
/// </para>
/// </summary>
public sealed class LazyEmbeddingService : IEmbeddingService, IDisposable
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

    /// <summary>
    /// Disposes the wrapped service if it was created (idempotent). Use the
    /// wrapper only while it is alive; after disposal the ONNX session is
    /// gone and further calls fail.
    /// </summary>
    public void Dispose()
    {
        if (_inner.IsValueCreated && _inner.Value is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private IEmbeddingService Value => _inner.Value;
}
