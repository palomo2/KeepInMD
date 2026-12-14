using KeepInMD.Domain;
using KeepInMD.Index;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Tests.Index;

public class SqliteIndexRepositoryTests : IDisposable
{
    private readonly TempStore _temp = new();
    private readonly SqliteConnection _connection;
    private readonly SqliteIndexRepository _repo;

    public SqliteIndexRepositoryTests()
    {
        _connection = ConnectionFactory.Open(Path.Combine(_temp.Path, "memory.db"));
        SchemaMigrator.Migrate(_connection);
        _repo = new SqliteIndexRepository(_connection);
    }

    public void Dispose()
    {
        _connection.Dispose();
        _temp.Dispose();
    }

    private static MemoryDocument Document(
        string docKey = "doc-a",
        string filePath = "guides/a.md",
        DocumentStatus status = DocumentStatus.Active) => new()
    {
        DocKey = docKey,
        Title = "Note A",
        Kind = DocumentKind.Guides,
        Status = status,
        Tags = ["guide", "sqlite"],
        Summary = "Summary text.",
        CreatedAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero),
        ContentHash = "abc123",
        FilePath = filePath,
    };

    private long Count(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void UpsertInsertsAndReadsBackWithTagsAndRelations()
    {
        var document = Document() with
        {
            Relations = new NoteRelations
            {
                Supersedes = [],
                SupersededBy = null,
                Related = ["doc-b"],
            },
        };

        var docId = _repo.UpsertDocument(document);
        Assert.True(docId > 0);

        var loaded = _repo.FindActiveByDocKey("doc-a");
        Assert.NotNull(loaded);
        Assert.Equal(docId, loaded.DocId);
        Assert.Equal("Note A", loaded.Title);
        Assert.Equal(DocumentKind.Guides, loaded.Kind);
        Assert.Equal(DocumentStatus.Active, loaded.Status);
        Assert.Equal("guides/a.md", loaded.FilePath);
        Assert.Equal(["guide", "sqlite"], loaded.Tags); // ordered by tag
        Assert.Equal(["doc-b"], loaded.Relations.Related);
        Assert.Equal(document.CreatedAt, loaded.CreatedAt);
        Assert.Equal(document.UpdatedAt, loaded.UpdatedAt);
    }

    [Fact]
    public void UpsertWithSameFilePathUpdatesInPlace()
    {
        _repo.UpsertDocument(Document());
        var first = _repo.FindByFilePath("guides/a.md")!;

        var updated = Document() with { Title = "Note A v2", Tags = ["only"] };
        var docId = _repo.UpsertDocument(updated);

        Assert.Equal(first.DocId, docId); // same row, no duplicate
        Assert.Equal(1L, Count("SELECT count(*) FROM documents;"));

        var loaded = _repo.FindByFilePath("guides/a.md");
        Assert.NotNull(loaded);
        Assert.Equal("Note A v2", loaded.Title);
        Assert.Equal(["only"], loaded.Tags);
    }

    [Fact]
    public void TwoActiveVersionsOfSameDocKeyViolatePartialUniqueIndex()
    {
        _repo.UpsertDocument(Document()); // guides/a.md, active

        var ex = Assert.Throws<SqliteException>(
            () => _repo.UpsertDocument(Document(filePath: "guides/b.md"))); // same key, different file
        Assert.NotNull(ex.Message);

        // The failed upsert rolled back: still exactly one row.
        Assert.Equal(1L, Count("SELECT count(*) FROM documents;"));
    }

    [Fact]
    public void SupersededVersionCoexistsWithActiveOne()
    {
        _repo.UpsertDocument(Document(status: DocumentStatus.Superseded, filePath: "guides/old.md"));
        _repo.UpsertDocument(Document(status: DocumentStatus.Active, filePath: "guides/new.md"));

        Assert.Equal(2L, Count("SELECT count(*) FROM documents;"));
        Assert.NotNull(_repo.FindActiveByDocKey("doc-a"));
        Assert.Equal(2, _repo.FindAllByDocKey("doc-a").Count);
    }

    [Fact]
    public void SupersededByRoundTripsThroughRelations()
    {
        var document = Document(status: DocumentStatus.Superseded) with
        {
            Relations = new NoteRelations
            {
                Supersedes = [],
                SupersededBy = "guides/new.md",
                Related = [],
            },
        };
        _repo.UpsertDocument(document);

        var loaded = _repo.FindByFilePath("guides/a.md");
        Assert.NotNull(loaded);
        Assert.Equal("guides/new.md", loaded.Relations.SupersededBy);
    }

    [Fact]
    public void ReplaceChunksReplacesRowsAndFtsEntries()
    {
        var docId = _repo.UpsertDocument(Document());

        var first = new[]
        {
            Chunk(0, "Heading", "sqlite wal mode"),
            Chunk(1, "Other", "fts5 tokenizer"),
            Chunk(2, "Third", "vector blobs"),
        };
        var ids = _repo.ReplaceChunks(docId, first);
        Assert.Equal(3, ids.Count);

        Assert.Equal(
            1L,
            CountFts("chunks_fts", "tokenizer")); // trigger populated FTS on insert

        var second = new[] { Chunk(0, "Heading", "sqlite wal mode") };
        var newIds = _repo.ReplaceChunks(docId, second);

        Assert.Single(newIds);
        Assert.Equal(1L, Count("SELECT count(*) FROM chunks;"));
        // Delete triggers cleaned the stale FTS rows; the survivor is still indexed.
        Assert.Equal(0L, CountFts("chunks_fts", "tokenizer"));
        Assert.Equal(1L, CountFts("chunks_fts", "mode"));
    }

    [Fact]
    public void VectorsRoundTripWithFloat32Precision()
    {
        var docId = _repo.UpsertDocument(Document());
        float[] vector = [0.5f, -1.25f, 3.0f, 0.0f];
        _repo.SetDocumentVector(docId, vector);

        var loaded = _repo.LoadDocumentVectors(DocumentStatus.Active);
        var pair = Assert.Single(loaded);
        Assert.Equal(docId, pair.Id);
        Assert.Equal(vector, pair.Vector);

        // Idempotent: re-setting replaces the row (no duplicate keys).
        _repo.SetDocumentVector(docId, [1f, 2f, 3f, 4f]);
        Assert.Single(_repo.LoadDocumentVectors());
    }

    [Fact]
    public void StatusFilterExcludesNonActiveVectors()
    {
        var activeId = _repo.UpsertDocument(Document(docKey: "doc-active", filePath: "guides/a.md"));
        var supersededId = _repo.UpsertDocument(
            Document(docKey: "doc-superseded", filePath: "guides/b.md", status: DocumentStatus.Superseded));

        _repo.SetDocumentVector(activeId, [1f, 0f]);
        _repo.SetDocumentVector(supersededId, [0f, 1f]);

        var activeOnly = _repo.LoadDocumentVectors(DocumentStatus.Active);
        Assert.Single(activeOnly);
        Assert.Equal(activeId, activeOnly[0].Id);

        Assert.Equal(2, _repo.LoadDocumentVectors().Count); // unfiltered
    }

    [Fact]
    public void UpdateStatusMovesDocumentOutOfActive()
    {
        var docId = _repo.UpsertDocument(Document());

        _repo.UpdateStatus(docId, DocumentStatus.Superseded, "guides/b.md");

        Assert.Null(_repo.FindActiveByDocKey("doc-a"));
        var loaded = _repo.FindByFilePath("guides/a.md");
        Assert.NotNull(loaded);
        Assert.Equal(DocumentStatus.Superseded, loaded.Status);

        Assert.Throws<KeepInMdException>(() => _repo.UpdateStatus(9999, DocumentStatus.Active));
    }

    [Fact]
    public void DeleteByDocIdCascadesToChunksTagsAndVectors()
    {
        var docId = _repo.UpsertDocument(Document());
        _repo.ReplaceChunks(docId, [Chunk(0, "H", "content")]);
        _repo.SetDocumentVector(docId, [1f]);

        _repo.DeleteByDocId(docId);

        Assert.Equal(0L, Count("SELECT count(*) FROM documents;"));
        Assert.Equal(0L, Count("SELECT count(*) FROM chunks;"));
        Assert.Equal(0L, Count("SELECT count(*) FROM document_tags;"));
        Assert.Equal(0L, Count("SELECT count(*) FROM document_embeddings;"));
        Assert.Equal(0L, CountFts("documents_fts", "summary"));
    }

    [Fact]
    public void RelationsIndexFindsIncomingArcs()
    {
        _repo.UpsertDocument(Document(docKey: "source-a") with
        {
            Relations = new NoteRelations
            {
                Supersedes = ["target-b"],
                SupersededBy = null,
                Related = ["target-c"],
            },
        });

        Assert.Equal(["source-a"], _repo.FindLinkingDocKeys("target-b"));
        Assert.Equal(["source-a"], _repo.FindLinkingDocKeys("target-c"));
        Assert.Empty(_repo.FindLinkingDocKeys("target-d"));
    }

    [Fact]
    public void SelfSupersedeArcsAreNotStored()
    {
        // Same-topic chains are derivable from doc_key rows, never arcs.
        _repo.UpsertDocument(Document(docKey: "topic") with
        {
            Relations = new NoteRelations
            {
                Supersedes = ["topic"], // self-reference: skipped by the repository
                SupersededBy = null,
                Related = [],
            },
        });

        Assert.Empty(_repo.FindLinkingDocKeys("topic"));
        Assert.Equal(0L, Count("SELECT count(*) FROM document_relations;"));
    }

    [Fact]
    public void ClearAllEmptiesDocuments()
    {
        _repo.UpsertDocument(Document());
        _repo.ClearAll();

        Assert.Equal(0L, Count("SELECT count(*) FROM documents;"));
        Assert.Empty(_repo.ListAll());
    }

    [Fact]
    public void SystemInfoRoundTrips()
    {
        Assert.Null(_repo.GetSystemInfo("missing"));

        _repo.SetSystemInfo("embedding_model_hash", "deadbeef");
        _repo.SetSystemInfo("embedding_model_hash", "cafebabe"); // upsert

        Assert.Equal("cafebabe", _repo.GetSystemInfo("embedding_model_hash"));
    }

    [Fact]
    public void ListAllOrdersByDocIdAndLoadsRelations()
    {
        _repo.UpsertDocument(Document(docKey: "second", filePath: "guides/b.md"));
        _repo.UpsertDocument(Document(docKey: "first", filePath: "guides/a.md"));

        var all = _repo.ListAll();

        Assert.Equal(2, all.Count);
        Assert.True(all[0].DocId < all[1].DocId);
    }

    private static DocumentChunk Chunk(int ordinal, string headingPath, string content) => new()
    {
        Ordinal = ordinal,
        HeadingPath = headingPath,
        Content = content,
        TokenEstimate = 10,
    };

    private long CountFts(string table, string term)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE {table} MATCH $term;";
        command.Parameters.AddWithValue("$term", term);
        return (long)command.ExecuteScalar()!;
    }
}