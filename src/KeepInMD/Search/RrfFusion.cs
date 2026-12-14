using KeepInMD.Domain;

namespace KeepInMD.Search;

/// <summary>
/// One fusion candidate: a document with its per-channel ranks (0 = absent
/// from that channel) and the representative heading/snippet data collected
/// from the channels that matched it.
/// </summary>
public sealed record RrfCandidate
{
    public required string Store { get; init; }

    /// <summary>
    /// Position of the store in the engine's store list; the first
    /// tie-breaker after the fused score.
    /// </summary>
    public required int StoreOrder { get; init; }

    public required long DocId { get; init; }

    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public required DocumentStatus Status { get; init; }

    /// <summary>1-based rank in the summary-vector channel; 0 when absent.</summary>
    public int SummaryRank { get; set; }

    /// <summary>1-based rank in the chunk-vector channel; 0 when absent.</summary>
    public int ChunkRank { get; set; }

    /// <summary>1-based rank in the full-text channel; 0 when absent.</summary>
    public int FtsRank { get; set; }

    public string? SummarySnippet { get; set; }

    public string? ChunkHeading { get; set; }

    public string? ChunkSnippet { get; set; }

    public string? FtsHeading { get; set; }

    public string? FtsSnippet { get; set; }
}

/// <summary>
/// Weighted Reciprocal Rank Fusion (schema doc §4 step 6):
/// <c>score(d) = Σ w_c / (k + rank_c(d))</c>, k = 60 by default. Weights
/// apply to ranks, never to raw channel scores, so channels with
/// incomparable scales (cosine vs bm25) fuse cleanly.
/// </summary>
public static class RrfFusion
{
    /// <summary>
    /// Fuses candidates and returns them ordered by descending score; ties
    /// break by store order, then by doc_key ordinal (deterministic output).
    /// </summary>
    public static IReadOnlyList<RrfCandidate> Fuse(IEnumerable<RrfCandidate> candidates, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(options);

        return candidates
            .OrderByDescending(candidate => Score(candidate, options))
            .ThenBy(candidate => candidate.StoreOrder)
            .ThenBy(candidate => candidate.DocKey, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Total RRF score of one candidate.</summary>
    public static double Score(RrfCandidate candidate, SearchOptions options)
    {
        var contributions = ChannelContributions(candidate, options);
        return contributions.Summary + contributions.Chunk + contributions.Fts;
    }

    /// <summary>
    /// Per-channel contributions <c>w_c / (k + rank_c)</c>; a channel the
    /// document is absent from contributes 0.
    /// </summary>
    public static ChannelScores ChannelContributions(RrfCandidate candidate, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(options);

        return new ChannelScores(
            Summary: candidate.SummaryRank > 0 ? options.SummaryWeight / (options.RrfK + candidate.SummaryRank) : 0,
            Chunk: candidate.ChunkRank > 0 ? options.ChunkWeight / (options.RrfK + candidate.ChunkRank) : 0,
            Fts: candidate.FtsRank > 0 ? options.FtsWeight / (options.RrfK + candidate.FtsRank) : 0);
    }
}
