namespace KeepInMD.Search;

/// <summary>
/// Tunables of the hybrid search pipeline (schema doc §4). The weights apply
/// to RRF ranks, not to raw channel scores; they will be loaded from
/// config.json by the application layer once it exists (deferred).
/// </summary>
public sealed record SearchOptions
{
    public static SearchOptions Default { get; } = new();

    /// <summary>RRF weight of the summary-vector channel.</summary>
    public double SummaryWeight { get; init; } = 0.40;

    /// <summary>RRF weight of the chunk-vector channel.</summary>
    public double ChunkWeight { get; init; } = 0.35;

    /// <summary>RRF weight of the full-text channel.</summary>
    public double FtsWeight { get; init; } = 0.25;

    /// <summary>RRF rank constant k (schema doc §4 step 6); must not be negative.</summary>
    public int RrfK { get; init; } = 60;
}
