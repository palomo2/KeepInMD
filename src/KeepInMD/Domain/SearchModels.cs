namespace KeepInMD.Domain;

/// <summary>Per-channel contributions of a search hit (transparency for the calling agent).</summary>
public sealed record ChannelScores(double Summary, double Chunk, double Fts);

/// <summary>One fused (RRF) search result.</summary>
public sealed record SearchHit
{
    public required int Rank { get; init; }

    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public required DocumentStatus Status { get; init; }

    /// <summary><c>"project"</c> or <c>"global"</c>: which store the hit came from.</summary>
    public required string Store { get; init; }

    public required double Score { get; init; }

    public required ChannelScores ChannelScores { get; init; }

    public string? HeadingPath { get; init; }

    public string? Snippet { get; init; }
}

/// <summary>Normalized search parameters shared by the CLI and MCP surfaces.</summary>
public sealed record SearchRequest
{
    public required string Query { get; init; }

    public DocumentKind? Kind { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Default: only active notes (contracts §3.4).</summary>
    public SearchStatusFilter Status { get; init; } = SearchStatusFilter.Active;

    /// <summary>
    /// Result cap. CLI/MCP surfaces pass 0 when the user did not specify one:
    /// the application layer then substitutes the configured default
    /// (<c>search.topK</c>, default 6) and clamps to 1..50 (contracts §3.4).
    /// </summary>
    public int TopK { get; init; } = 6;

    public StoreScope Store { get; init; } = StoreScope.Auto;
}

/// <summary>
/// The filter subset of a <see cref="SearchRequest"/> applied to index
/// candidate sets (schema doc §4 step 5). Tag matching uses OR semantics:
/// a document matches when it carries ANY of the requested tags.
/// </summary>
public sealed record SearchFilter
{
    public DocumentKind? Kind { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public SearchStatusFilter Status { get; init; } = SearchStatusFilter.Active;

    public static SearchFilter From(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new SearchFilter
        {
            Kind = request.Kind,
            Tags = request.Tags,
            Status = request.Status,
        };
    }
}