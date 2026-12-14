using KeepInMD.Domain;
using KeepInMD.Embeddings;
using KeepInMD.Index;

namespace KeepInMD.Search;

/// <summary>A searchable store: the label carried by its hits plus the store's index repository.</summary>
public sealed record StoreIndex(string Name, IIndexRepository Repository);

/// <summary>
/// Hybrid search engine (schema doc §4). Per store it runs three candidate
/// channels — summary vectors, chunk vectors, merged FTS5 — aggregates each
/// to document level and fuses the ranks with weighted RRF. Similarity is
/// brute-force cosine in C#, sufficient to ~50-100k chunks (schema doc §4
/// note). A multi-store search (<c>store=both</c>) simply lists both stores
/// in the constructor; every hit carries its store label. The <c>Store</c>
/// field of a <see cref="SearchRequest"/> is resolved by the caller
/// (CLI/MCP/application layer), not here.
/// </summary>
public sealed class HybridSearchEngine
{
    /// <summary>Maximum length (characters) of a vector-channel hit snippet.</summary>
    private const int SnippetMaxLength = 200;

    private readonly IReadOnlyList<StoreIndex> _stores;
    private readonly IEmbeddingService _embeddings;
    private readonly SearchOptions _options;

    public HybridSearchEngine(
        IReadOnlyList<StoreIndex> stores,
        IEmbeddingService embeddings,
        SearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stores);
        if (stores.Count == 0)
        {
            throw new ArgumentException("At least one store is required.", nameof(stores));
        }

        if (stores.Select(store => store.Name).Distinct(StringComparer.Ordinal).Count() != stores.Count)
        {
            throw new ArgumentException("Store names must be unique.", nameof(stores));
        }

        _stores = stores;
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
        _options = options ?? SearchOptions.Default;
        if (_options.RrfK < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.RrfK, "RrfK must not be negative.");
        }
    }

    /// <summary>
    /// Runs the three channels over every store, fuses them with RRF and
    /// returns at most <see cref="SearchRequest.TopK"/> hits, best first.
    /// </summary>
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(
        SearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);
        if (request.TopK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.TopK, "TopK must be at least 1.");
        }

        // One embedding serves both vector channels: e5 applies the same
        // "query: " prefix to summary and chunk queries (EmbeddingPurpose.Query).
        var queryVector = await _embeddings
            .EmbedAsync(request.Query, EmbeddingPurpose.Query, cancellationToken)
            .ConfigureAwait(false);

        var filter = SearchFilter.From(request);
        var match = BuildMatchExpression(request.Query);
        var candidates = new Dictionary<(string Store, long DocId), RrfCandidate>();

        for (var order = 0; order < _stores.Count; order++)
        {
            var store = _stores[order];
            AddVectorChannel(store, order, filter, queryVector, candidates, summaryChannel: true);
            AddVectorChannel(store, order, filter, queryVector, candidates, summaryChannel: false);
            AddFullTextChannel(store, order, filter, match, candidates);
        }

        var hits = new List<SearchHit>();
        var rank = 1;
        foreach (var candidate in RrfFusion.Fuse(candidates.Values, _options).Take(request.TopK))
        {
            hits.Add(new SearchHit
            {
                Rank = rank++,
                DocKey = candidate.DocKey,
                Title = candidate.Title,
                Kind = candidate.Kind,
                Status = candidate.Status,
                Store = candidate.Store,
                Score = RrfFusion.Score(candidate, _options),
                ChannelScores = RrfFusion.ChannelContributions(candidate, _options),
                // Representative data priority: chunk (heading + content)
                // beats FTS (snippet around the match) beats summary preview.
                HeadingPath = candidate.ChunkHeading ?? candidate.FtsHeading,
                Snippet = candidate.ChunkSnippet ?? candidate.FtsSnippet ?? candidate.SummarySnippet,
            });
        }

        return hits;
    }

    private void AddVectorChannel(
        StoreIndex store,
        int storeOrder,
        SearchFilter filter,
        float[] queryVector,
        Dictionary<(string Store, long DocId), RrfCandidate> candidates,
        bool summaryChannel)
    {
        var rows = summaryChannel
            ? store.Repository.LoadSummarySearchRows(filter)
            : store.Repository.LoadChunkSearchRows(filter);

        // Keep the best chunk per document, then rank documents by similarity
        // (descending; doc_id ascending breaks ties deterministically).
        var bestPerDocument = new Dictionary<long, (EmbeddingSearchRow Row, float Similarity)>();
        foreach (var row in rows)
        {
            if (row.Dim != queryVector.Length)
            {
                throw new KeepInMdException(
                    ErrorCode.Internal,
                    $"stored vector dim {row.Dim} for doc_key '{row.DocKey}' does not match model dim "
                    + $"{queryVector.Length}; the index must be rebuilt with the current model.");
            }

            var similarity = Cosine.Similarity(row.Vector, queryVector);
            if (!bestPerDocument.TryGetValue(row.DocId, out var current) || similarity > current.Similarity)
            {
                bestPerDocument[row.DocId] = (row, similarity);
            }
        }

        var rank = 1;
        foreach (var (docId, entry) in bestPerDocument
                     .OrderByDescending(pair => pair.Value.Similarity)
                     .ThenBy(pair => pair.Key))
        {
            var candidate = candidates.TryGetValue((store.Name, docId), out var existing)
                ? existing
                : candidates[(store.Name, docId)] = new RrfCandidate
                {
                    Store = store.Name,
                    StoreOrder = storeOrder,
                    DocId = docId,
                    DocKey = entry.Row.DocKey,
                    Title = entry.Row.Title,
                    Kind = entry.Row.Kind,
                    Status = entry.Row.Status,
                };

            if (summaryChannel)
            {
                candidate.SummaryRank = rank;
                candidate.SummarySnippet = Truncate(entry.Row.SnippetSource);
            }
            else
            {
                candidate.ChunkRank = rank;
                candidate.ChunkHeading = NullIfEmpty(entry.Row.HeadingPath);
                candidate.ChunkSnippet = Truncate(entry.Row.SnippetSource);
            }

            rank++;
        }
    }

    private void AddFullTextChannel(
        StoreIndex store,
        int storeOrder,
        SearchFilter filter,
        string match,
        Dictionary<(string Store, long DocId), RrfCandidate> candidates)
    {
        var rows = store.Repository.SearchFullTextRows(match, filter);

        // Rows arrive ordered by bm25 (best first); a document can match
        // through several chunks, so the first (best) row per document wins.
        var seen = new HashSet<long>();
        var rank = 1;
        foreach (var row in rows)
        {
            if (!seen.Add(row.DocId))
            {
                continue;
            }

            var candidate = candidates.TryGetValue((store.Name, row.DocId), out var existing)
                ? existing
                : candidates[(store.Name, row.DocId)] = new RrfCandidate
                {
                    Store = store.Name,
                    StoreOrder = storeOrder,
                    DocId = row.DocId,
                    DocKey = row.DocKey,
                    Title = row.Title,
                    Kind = row.Kind,
                    Status = row.Status,
                };

            candidate.FtsRank = rank++;
            candidate.FtsHeading = NullIfEmpty(row.HeadingPath);
            candidate.FtsSnippet = row.Snippet;
        }
    }

    /// <summary>
    /// Builds the FTS5 MATCH expression: every whitespace-separated term is
    /// quoted (internal quotes doubled) and the terms are joined with OR. OR
    /// keeps the channel recall-oriented — the vector channels carry
    /// precision, and bm25 still ranks multi-term matches higher — while
    /// quoting makes arbitrary user text (quotes, FTS operators) safe.
    /// </summary>
    internal static string BuildMatchExpression(string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var quoted = terms.Select(term => '"' + term.Replace("\"", "\"\"") + '"');
        return string.Join(" OR ", quoted);
    }

    /// <summary>Single-line preview of chunk/summary text for hit snippets.</summary>
    private static string? Truncate(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= SnippetMaxLength
            ? collapsed
            : collapsed[..SnippetMaxLength] + '…';
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
