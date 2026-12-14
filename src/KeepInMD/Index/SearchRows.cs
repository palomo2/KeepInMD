using KeepInMD.Domain;

namespace KeepInMD.Index;

/// <summary>
/// One candidate row of a vector channel (summary or chunk): document
/// identity plus the stored vector and the text a hit snippet is cut from
/// (schema doc §4 steps 2-3).
/// </summary>
public sealed record EmbeddingSearchRow
{
    public required long DocId { get; init; }

    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public required DocumentStatus Status { get; init; }

    public required int Dim { get; init; }

    public required float[] Vector { get; init; }

    /// <summary>Chunk heading path; null for the summary channel.</summary>
    public string? HeadingPath { get; init; }

    /// <summary>
    /// Snippet source text: <c>documents.summary</c> for the summary channel,
    /// <c>chunks.content</c> for the chunk channel.
    /// </summary>
    public required string SnippetSource { get; init; }
}

/// <summary>
/// One candidate row of the merged full-text channel: documents_fts and
/// chunks_fts MATCH results joined back to their document (schema doc §4
/// step 4).
/// </summary>
public sealed record FtsSearchRow
{
    public required long DocId { get; init; }

    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public required DocumentStatus Status { get; init; }

    /// <summary>
    /// Chunk heading path; null when the match came from documents_fts
    /// (title/summary) or the chunk has no heading.
    /// </summary>
    public string? HeadingPath { get; init; }

    /// <summary>FTS5 snippet() output around the matched terms.</summary>
    public required string Snippet { get; init; }

    /// <summary>
    /// Raw bm25 value (lower is better); used for ordering within the channel
    /// only — never fused directly (RRF works on ranks).
    /// </summary>
    public required double Bm25 { get; init; }
}
