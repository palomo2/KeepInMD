using KeepInMD.Domain;
using KeepInMD.Index;
using KeepInMD.Search;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Tests.Search;

/// <summary>
/// End-to-end engine tests over real SQLite indexes (schema + repository +
/// FTS triggers are the production ones); only the embedding service is
/// scripted, so channel rankings are deterministic.
/// </summary>
public class HybridSearchEngineTests : IDisposable
{
    private static readonly DateTimeOffset Timestamp = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private readonly TempStore _temp = new();
    private readonly SqliteConnection _connection;
    private readonly SqliteIndexRepository _repo;
    private readonly ScriptedEmbeddingService _embeddings = new();
    private readonly HybridSearchEngine _engine;

    public HybridSearchEngineTests()
    {
        _connection = ConnectionFactory.Open(Path.Combine(_temp.Path, "memory.db"));
        SchemaMigrator.Migrate(_connection);
        _repo = new SqliteIndexRepository(_connection);
        _engine = new HybridSearchEngine([new StoreIndex("project", _repo)], _embeddings);
    }

    public void Dispose()
    {
        _connection.Dispose();
        _temp.Dispose();
    }

    private (long DocId, IReadOnlyList<long> ChunkIds) SeedDocument(
        string docKey,
        string title,
        string summary = "",
        DocumentKind kind = DocumentKind.Troubleshooting,
        DocumentStatus status = DocumentStatus.Active,
        IReadOnlyList<string>? tags = null,
        float[]? documentVector = null,
        params (string Heading, string Content)[] chunks)
    {
        var docId = _repo.UpsertDocument(new MemoryDocument
        {
            DocKey = docKey,
            Title = title,
            Kind = kind,
            Status = status,
            Tags = tags ?? [],
            Summary = summary,
            CreatedAt = Timestamp,
            UpdatedAt = Timestamp,
            ContentHash = "hash-" + docKey,
            FilePath = docKey + ".md",
        });

        if (documentVector is not null)
        {
            _repo.SetDocumentVector(docId, documentVector);
        }

        var chunkIds = _repo.ReplaceChunks(docId, chunks.Select((chunk, ordinal) => new DocumentChunk
        {
            Ordinal = ordinal,
            HeadingPath = chunk.Heading,
            Content = chunk.Content,
            TokenEstimate = 10,
        }).ToList());

        return (docId, chunkIds);
    }

    private static void SeedIn(SqliteIndexRepository repo, string docKey, float[] vector)
    {
        var docId = repo.UpsertDocument(new MemoryDocument
        {
            DocKey = docKey,
            Title = docKey,
            Kind = DocumentKind.Guides,
            Status = DocumentStatus.Active,
            Tags = [],
            Summary = "",
            CreatedAt = Timestamp,
            UpdatedAt = Timestamp,
            ContentHash = "hash-" + docKey,
            FilePath = docKey + ".md",
        });
        repo.SetDocumentVector(docId, vector);
    }

    [Fact]
    public async Task SemanticChannel_RanksDocumentsBySimilarity()
    {
        SeedDocument("doc-a", "Note A", summary: "Summary preview text.", documentVector: [1, 0, 0, 0]);
        SeedDocument("doc-b", "Note B", documentVector: [0, 1, 0, 0]);
        SeedDocument("doc-c", "Note C", documentVector: [0, 0, 1, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "q" });

        Assert.Equal(3, hits.Count);
        Assert.Equal("doc-a", hits[0].DocKey);
        Assert.Equal(1, hits[0].Rank);
        Assert.True(hits[0].ChannelScores.Summary > 0);
        Assert.Equal(0d, hits[0].ChannelScores.Chunk);
        Assert.Equal(0d, hits[0].ChannelScores.Fts);
        Assert.Equal("Summary preview text.", hits[0].Snippet);
        // Ties on similarity keep the deterministic doc_id order.
        Assert.Equal("doc-b", hits[1].DocKey);
        Assert.Equal("doc-c", hits[2].DocKey);
    }

    [Fact]
    public async Task ChunkChannel_BestChunkRepresentsTheDocument()
    {
        var (_, chunkIds) = SeedDocument(
            "doc-x",
            "Note X",
            chunks: [("Intro", "Nothing relevant here."), ("Solution", "The fix is to restart the service.")]);
        _repo.SetChunkVector(chunkIds[0], [0, 1, 0, 0]);
        _repo.SetChunkVector(chunkIds[1], [1, 0, 0, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "q" });

        Assert.Single(hits);
        var hit = hits[0];
        Assert.Equal("doc-x", hit.DocKey);
        Assert.Equal("Solution", hit.HeadingPath);
        Assert.Contains("restart the service", hit.Snippet);
        Assert.True(hit.ChannelScores.Chunk > 0);
        Assert.Equal(0d, hit.ChannelScores.Summary);
        Assert.Equal(0d, hit.ChannelScores.Fts);
    }

    [Fact]
    public async Task FullTextChannel_FindsExactTerm()
    {
        SeedDocument("doc-y", "Probe notes", chunks: [("Fix", "Increase the kubelet probe timeout for kubernetes readiness.")]);
        SeedDocument("doc-z", "Other", chunks: [("Fix", "Docker compose down and up.")]);
        _embeddings.Script("kubernetes", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "kubernetes" });

        Assert.Single(hits);
        Assert.Equal("doc-y", hits[0].DocKey);
        Assert.Equal("Fix", hits[0].HeadingPath);
        Assert.Contains("kubernetes", hits[0].Snippet);
        Assert.True(hits[0].ChannelScores.Fts > 0);
        Assert.Equal(0d, hits[0].ChannelScores.Summary);
        Assert.Equal(0d, hits[0].ChannelScores.Chunk);
    }

    [Fact]
    public async Task FullTextChannel_FoldsDiacritics()
    {
        // unicode61 remove_diacritics 2: "perche" must match "perché".
        SeedDocument("doc-d", "DNS", chunks: [("Causa", "Il resolver non risolve perché il DNS a monte è bloccato.")]);
        _embeddings.Script("perche", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "perche" });

        Assert.Single(hits);
        Assert.Equal("doc-d", hits[0].DocKey);
        Assert.True(hits[0].ChannelScores.Fts > 0);
    }

    [Fact]
    public async Task Fusion_MultiChannelDocumentBeatsSingleChannelDocument()
    {
        var (_, chunkIds) = SeedDocument(
            "doc-m",
            "Multi",
            documentVector: [1, 0, 0, 0],
            chunks: [("Fix", "Apply the alpha patch.")]);
        _repo.SetChunkVector(chunkIds[0], [1, 0, 0, 0]);
        SeedDocument("doc-s", "Single", documentVector: [0, 1, 0, 0]);
        _embeddings.Script("alpha", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "alpha" });

        Assert.Equal(2, hits.Count);
        Assert.Equal("doc-m", hits[0].DocKey);
        Assert.True(hits[0].ChannelScores.Summary > 0);
        Assert.True(hits[0].ChannelScores.Chunk > 0);
        Assert.True(hits[0].ChannelScores.Fts > 0);
        Assert.Equal("Fix", hits[0].HeadingPath);
        Assert.Contains("alpha patch", hits[0].Snippet);
        Assert.Equal("doc-s", hits[1].DocKey);
    }

    [Fact]
    public async Task StatusFilter_DefaultsToActiveOnly()
    {
        SeedDocument("doc-live", "Live", documentVector: [1, 0, 0, 0]);
        SeedDocument("doc-old", "Old", status: DocumentStatus.Superseded, documentVector: [1, 0, 0, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var active = await _engine.SearchAsync(new SearchRequest { Query = "q" });
        Assert.Single(active);
        Assert.Equal("doc-live", active[0].DocKey);

        var all = await _engine.SearchAsync(new SearchRequest { Query = "q", Status = SearchStatusFilter.All });
        Assert.Equal(2, all.Count);
        Assert.All(all, hit => Assert.Contains(hit.DocKey, new[] { "doc-live", "doc-old" }));
    }

    [Fact]
    public async Task KindAndTagsFilters_NarrowCandidates()
    {
        SeedDocument("doc-g", "Guide", kind: DocumentKind.Guides, tags: ["docker"], documentVector: [1, 0, 0, 0]);
        SeedDocument("doc-w", "Wsl", kind: DocumentKind.Guides, tags: ["wsl"], documentVector: [1, 0, 0, 0]);
        SeedDocument("doc-t", "Trouble", kind: DocumentKind.Troubleshooting, documentVector: [1, 0, 0, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var byKind = await _engine.SearchAsync(new SearchRequest { Query = "q", Kind = DocumentKind.Guides });
        Assert.Equal(2, byKind.Count);

        // OR semantics: a document matches when it carries ANY requested tag.
        var byTags = await _engine.SearchAsync(new SearchRequest { Query = "q", Tags = ["docker", "wsl"] });
        Assert.Equal(2, byTags.Count);
        Assert.All(byTags, hit => Assert.NotEqual("doc-t", hit.DocKey));

        var singleTag = await _engine.SearchAsync(new SearchRequest { Query = "q", Tags = ["wsl"] });
        Assert.Single(singleTag);
        Assert.Equal("doc-w", singleTag[0].DocKey);
    }

    [Fact]
    public async Task TopK_LimitsAndRenumberRanks()
    {
        SeedDocument("doc-1", "One", documentVector: [1, 0, 0, 0]);
        SeedDocument("doc-2", "Two", documentVector: [0, 1, 0, 0]);
        SeedDocument("doc-3", "Three", documentVector: [0, 0, 1, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "q", TopK = 2 });

        Assert.Equal(2, hits.Count);
        Assert.Equal(new[] { 1, 2 }, hits.Select(hit => hit.Rank).ToArray());
    }

    [Fact]
    public async Task MultiStore_EveryHitCarriesItsStoreLabel()
    {
        using var projectConnection = ConnectionFactory.Open(Path.Combine(_temp.Path, "project", "memory.db"));
        using var globalConnection = ConnectionFactory.Open(Path.Combine(_temp.Path, "global", "memory.db"));
        SchemaMigrator.Migrate(projectConnection);
        SchemaMigrator.Migrate(globalConnection);
        var projectRepo = new SqliteIndexRepository(projectConnection);
        var globalRepo = new SqliteIndexRepository(globalConnection);

        // Same doc_key in both stores: no collision, hits stay distinct.
        SeedIn(projectRepo, "shared-note", [1, 0, 0, 0]);
        SeedIn(globalRepo, "shared-note", [0, 1, 0, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var engine = new HybridSearchEngine(
            [new StoreIndex("project", projectRepo), new StoreIndex("global", globalRepo)],
            _embeddings);

        var hits = await engine.SearchAsync(new SearchRequest { Query = "q" });

        Assert.Equal(2, hits.Count);
        Assert.All(hits, hit => Assert.Equal("shared-note", hit.DocKey));
        // Equal fused scores: the first-listed store wins the tie.
        Assert.Equal("project", hits[0].Store);
        Assert.Equal("global", hits[1].Store);
    }

    [Fact]
    public async Task EmptyStore_ReturnsNoHits()
    {
        _embeddings.Script("q", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "q" });

        Assert.Empty(hits);
    }

    [Fact]
    public async Task InvalidRequests_Throw()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _engine.SearchAsync(new SearchRequest { Query = "   " }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _engine.SearchAsync(new SearchRequest { Query = "q", TopK = 0 }));
    }

    [Fact]
    public async Task FtsSpecialCharacters_DoNotBreakSearch()
    {
        // Quotes and FTS operators in the query must stay inert (quoted terms).
        SeedDocument("doc-a", "Note", chunks: [("H", "Nothing matched here.")]);
        _embeddings.Script("alpha\" OR NOT beta", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "alpha\" OR NOT beta" });

        // No FTS match anywhere; the semantic channel alone would still work,
        // but this store has no vectors either — empty result, no exception.
        Assert.Empty(hits);
    }

    [Fact]
    public async Task DimensionMismatch_ThrowsInternal()
    {
        SeedDocument("doc-a", "Note A", documentVector: [1, 0, 0, 0]);
        _embeddings.Script("q", [1, 0, 0]); // wrong dimension on purpose

        await Assert.ThrowsAsync<KeepInMdException>(
            () => _engine.SearchAsync(new SearchRequest { Query = "q" }));
    }

    [Fact]
    public async Task VectorChannelSnippet_IsSingleLineAndBounded()
    {
        var longContent = string.Join(" ", Enumerable.Repeat("word", 120)); // ~600 chars
        var (_, chunkIds) = SeedDocument("doc-long", "Long", chunks: [("H", longContent)]);
        _repo.SetChunkVector(chunkIds[0], [1, 0, 0, 0]);
        _embeddings.Script("q", [1, 0, 0, 0]);

        var hits = await _engine.SearchAsync(new SearchRequest { Query = "q" });

        Assert.Single(hits);
        var snippet = hits[0].Snippet;
        Assert.NotNull(snippet);
        Assert.True(snippet!.Length <= 201);
        Assert.EndsWith("…", snippet);
        Assert.DoesNotContain('\n', snippet);
    }

    [Fact]
    public void Constructor_RejectsEmptyOrDuplicateStores()
    {
        Assert.Throws<ArgumentException>(() => new HybridSearchEngine([], _embeddings));
        Assert.Throws<ArgumentException>(() => new HybridSearchEngine(
            [new StoreIndex("project", _repo), new StoreIndex("project", _repo)],
            _embeddings));
    }
}
