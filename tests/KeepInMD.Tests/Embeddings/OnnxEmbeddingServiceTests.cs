using KeepInMD.Embeddings;

namespace KeepInMD.Tests.Embeddings;

/// <summary>
/// End-to-end checks of <see cref="OnnxEmbeddingService"/> against the real
/// model files in models/ (gitignored; the tests skip when absent). Services
/// are static and lazy so each ~448 MB model loads once per test run.
/// </summary>
public class OnnxEmbeddingServiceTests
{
    private static readonly Lazy<OnnxEmbeddingService> E5 = new(
        () => new OnnxEmbeddingService(
            ModelFiles.Resolve(ModelFiles.E5Onnx),
            ModelFiles.Resolve(ModelFiles.E5Tokenizer),
            ModelFiles.Resolve(ModelFiles.E5TokenizerConfig),
            applyTaskPrefixes: true),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<OnnxEmbeddingService> MiniLm = new(
        () => new OnnxEmbeddingService(
            ModelFiles.Resolve(ModelFiles.MiniLmOnnx),
            ModelFiles.Resolve(ModelFiles.MiniLmTokenizer),
            ModelFiles.Resolve(ModelFiles.MiniLmTokenizerConfig),
            applyTaskPrefixes: false),
        LazyThreadSafetyMode.ExecutionAndPublication);

    [Fact]
    public async Task E5ProducesUnitNorm384DimensionVector()
    {
        RequireModels();

        var service = E5.Value;
        Assert.Equal(384, service.Dimensions);

        var vector = await service.EmbedAsync("Il memory di KeepInMD usa Markdown come fonte di verita.");

        Assert.Equal(384, vector.Length);
        AssertNearOne(Math.Sqrt(NormSquared(vector)));
    }

    [Fact]
    public async Task MiniLmProducesUnitNorm384DimensionVector()
    {
        RequireModels();

        var service = MiniLm.Value;
        Assert.Equal(384, service.Dimensions);

        var vector = await service.EmbedAsync("Il memory di KeepInMD usa Markdown come fonte di verita.");

        Assert.Equal(384, vector.Length);
        AssertNearOne(Math.Sqrt(NormSquared(vector)));
    }

    [Fact]
    public async Task EmbeddingsAreDeterministic()
    {
        RequireModels();

        var service = E5.Value;
        var first = await service.EmbedAsync("determinismo verificato due volte");
        var second = await service.EmbedAsync("determinismo verificato due volte");

        Assert.True(first.SequenceEqual(second), "The same input produced different vectors.");
    }

    [Fact]
    public async Task E5AppliesTaskPrefixes()
    {
        RequireModels();

        var service = E5.Value;
        var text = "come si configura lo store globale";
        var asQuery = await service.EmbedAsync(text, EmbeddingPurpose.Query);
        var asPassage = await service.EmbedAsync(text, EmbeddingPurpose.Passage);

        Assert.False(asQuery.SequenceEqual(asPassage),
            "e5 must produce different vectors for query: and passage: prefixes.");
    }

    [Fact]
    public async Task MiniLmIgnoresPurpose()
    {
        RequireModels();

        var service = MiniLm.Value;
        var text = "come si configura lo store globale";
        var asQuery = await service.EmbedAsync(text, EmbeddingPurpose.Query);
        var asPassage = await service.EmbedAsync(text, EmbeddingPurpose.Passage);

        Assert.True(asQuery.SequenceEqual(asPassage),
            "MiniLM has no task prefixes; purpose must not change the vector.");
    }

    [Fact]
    public async Task RelatedTextsScoreHigherThanUnrelated()
    {
        RequireModels();

        var service = E5.Value;
        var anchor = await service.EmbedAsync("Il gatto dorme sul divano in salotto.");
        var related = await service.EmbedAsync("Un felino riposa sul divano.");
        var unrelated = await service.EmbedAsync("La borsa di Milano ha chiuso la seduta in forte ribasso.");

        var relatedScore = Cosine(anchor, related);
        var unrelatedScore = Cosine(anchor, unrelated);

        Assert.True(relatedScore > unrelatedScore,
            $"Expected related ({relatedScore:F4}) > unrelated ({unrelatedScore:F4}).");
    }

    [Fact]
    public async Task FingerprintIsStableLowercaseHex()
    {
        RequireModels();

        var service = E5.Value;
        var fingerprint = service.ModelFingerprint;

        Assert.Equal(64, fingerprint.Length);
        Assert.Matches("^[0-9a-f]{64}$", fingerprint);
        Assert.Equal(fingerprint, service.ModelFingerprint);
    }

    private static void RequireModels()
    {
        if (ModelFiles.ModelsDirectory is null)
        {
            Assert.Skip(
                "models/ directory not found; ONNX embedding tests require the downloaded model files.");
        }
    }

    private static double NormSquared(float[] vector)
    {
        var sum = 0.0;
        foreach (var value in vector)
        {
            sum += (double)value * value;
        }

        return sum;
    }

    private static double Cosine(float[] a, float[] b)
    {
        var dot = 0.0;
        var normA = 0.0;
        var normB = 0.0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        return dot / Math.Sqrt(normA * normB);
    }

    private static void AssertNearOne(double norm) =>
        Assert.True(Math.Abs(norm - 1.0) < 1e-4, $"L2 norm was {norm}, expected ~1.");
}