using KeepInMD.Domain;
using KeepInMD.Search;

namespace KeepInMD.Application;

/// <summary>
/// Effective store settings after merging the global and project
/// <c>config.json</c> files (project wins; architecture §7). Values missing
/// from both files keep their defaults (brief §5, contracts §2).
/// </summary>
public sealed record StoreSettings
{
    /// <summary>Configured global store root (<c>globalMemoryRoot</c>); null when unset.</summary>
    public string? GlobalMemoryRoot { get; init; }

    /// <summary>Default update mode (<c>updateMode</c>).</summary>
    public UpdateMode UpdateMode { get; init; } = UpdateMode.Superseded;

    /// <summary>Default delete mode (<c>deleteMode</c>).</summary>
    public DeleteMode DeleteMode { get; init; } = DeleteMode.Soft;

    /// <summary>Default search result cap (<c>search.topK</c>).</summary>
    public int SearchTopK { get; init; } = 6;

    /// <summary>RRF tunables loaded from <c>search.rrf</c>.</summary>
    public SearchOptions SearchOptions { get; init; } = SearchOptions.Default;

    /// <summary>Log level override (<c>logging.level</c>); null keeps the surface default.</summary>
    public string? LoggingLevel { get; init; }

    public string? EmbeddingModelPath { get; init; }

    public string? EmbeddingTokenizerPath { get; init; }

    public int EmbeddingDimension { get; init; } = 384;

    public int EmbeddingMaxTokens { get; init; } = 512;
}