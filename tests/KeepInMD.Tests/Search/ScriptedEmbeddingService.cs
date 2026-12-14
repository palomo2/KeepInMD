using KeepInMD.Embeddings;

namespace KeepInMD.Tests.Search;

/// <summary>
/// Deterministic <see cref="IEmbeddingService"/> for engine tests: queries
/// map to canned vectors, so channel rankings are fully predictable without
/// loading an ONNX model.
/// </summary>
internal sealed class ScriptedEmbeddingService : IEmbeddingService
{
    private readonly Dictionary<string, float[]> _scripted = new(StringComparer.Ordinal);

    public int Dimensions => 4;

    public string ModelFingerprint => "scripted-test-model";

    public void Script(string text, float[] vector) => _scripted[text] = vector;

    public Task<float[]> EmbedAsync(
        string text,
        EmbeddingPurpose purpose = EmbeddingPurpose.Passage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            _scripted.TryGetValue(text, out var vector)
                ? vector
                : throw new InvalidOperationException($"No scripted vector for text '{text}'."));
    }
}
