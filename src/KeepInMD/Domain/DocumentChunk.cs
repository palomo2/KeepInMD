namespace KeepInMD.Domain;

/// <summary>A heading-aware section of a note body produced by the chunker.</summary>
public sealed record DocumentChunk
{
    public required int Ordinal { get; init; }

    /// <summary>E.g. <c>"Soluzione &gt; Query SQL"</c>; empty for the pre-heading preamble.</summary>
    public required string HeadingPath { get; init; }

    /// <summary>Raw markdown of the chunk (headings included).</summary>
    public required string Content { get; init; }

    /// <summary>Heuristic estimate (words × factor) until the real tokenizer is fixed (brief §8.3).</summary>
    public required int TokenEstimate { get; init; }

    /// <summary>Embedding vector; populated by the embedding service, not by the chunker.</summary>
    public float[]? Vector { get; init; }
}

/// <summary>
/// Chunking parameters. Brief targets: ~300–500 tokens per chunk, ~50 overlap,
/// heading-aware (H2/H3), atomic code blocks. Values are tuned together with
/// the ONNX model choice (brief §8.3).
/// </summary>
public sealed record ChunkingOptions
{
    public static ChunkingOptions Default { get; } = new();

    /// <summary>Soft target per chunk (the sweet spot of the 300–500 band).</summary>
    public int TargetTokens { get; init; } = 400;

    /// <summary>Trailing-paragraph overlap carried into the next chunk.</summary>
    public int OverlapTokens { get; init; } = 50;

    /// <summary>Words → tokens heuristic used until the model tokenizer is fixed.</summary>
    public double WordsToTokensFactor { get; init; } = 1.3;
}