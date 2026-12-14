using KeepInMD.Domain;

namespace KeepInMD.Index;

/// <summary>
/// Persistence boundary of the disposable SQLite index (architecture §3.4).
/// Implementations own transactions; the caller owns the underlying
/// <see cref="Microsoft.Data.Sqlite.SqliteConnection"/> lifecycle.
/// </summary>
public interface IIndexRepository
{
    /// <summary>
    /// Inserts or updates the <c>documents</c> row identified by
    /// <see cref="MemoryDocument.FilePath"/>, replacing tags and outgoing
    /// relation arcs from the frontmatter. Returns the doc_id.
    /// </summary>
    long UpsertDocument(MemoryDocument document);

    MemoryDocument? FindActiveByDocKey(string docKey);

    /// <summary>All versions of a doc_key (any status), ordered by created_at.</summary>
    IReadOnlyList<MemoryDocument> FindAllByDocKey(string docKey);

    MemoryDocument? FindByFilePath(string filePath);

    /// <summary>Every indexed row, ordered by doc_id (reindex diffing, INDEX.md).</summary>
    IReadOnlyList<MemoryDocument> ListAll();

    void UpdateStatus(long docId, DocumentStatus status, string? supersededBy = null);

    /// <summary>
    /// Updates file location and lifecycle state after a soft delete moved the
    /// note into <c>.archive/</c>. The doc_id (and therefore chunks and
    /// embeddings) is preserved; only the three row fields change.
    /// </summary>
    void UpdateFileInfo(long docId, string filePath, DocumentStatus status, string contentHash);

    /// <summary>Deletes the row; chunks, tags, embeddings cascade.</summary>
    void DeleteByDocId(long docId);

    /// <summary>Full rebuild entry point: DELETE FROM documents (cascade).</summary>
    void ClearAll();

    /// <summary>
    /// Replaces all chunks of a document (delete + insert) and returns the
    /// new chunk ids ordered by ordinal.
    /// </summary>
    IReadOnlyList<long> ReplaceChunks(long docId, IReadOnlyList<DocumentChunk> chunks);

    void SetDocumentVector(long docId, float[] vector);

    void SetChunkVector(long chunkId, float[] vector);

    /// <summary>Batch load of summary vectors, optionally filtered by document status.</summary>
    IReadOnlyList<(long Id, float[] Vector)> LoadDocumentVectors(DocumentStatus? status = null);

    /// <summary>Batch load of chunk vectors, optionally filtered by owning document status.</summary>
    IReadOnlyList<(long Id, float[] Vector)> LoadChunkVectors(DocumentStatus? status = null);

    /// <summary>
    /// Summary-channel search candidates (schema doc §4 step 2): one row per
    /// document that has a stored document vector, narrowed by the filter.
    /// </summary>
    IReadOnlyList<EmbeddingSearchRow> LoadSummarySearchRows(SearchFilter filter);

    /// <summary>
    /// Chunk-channel search candidates (schema doc §4 step 3): one row per
    /// embedded chunk; the search engine aggregates them to document level.
    /// </summary>
    IReadOnlyList<EmbeddingSearchRow> LoadChunkSearchRows(SearchFilter filter);

    /// <summary>
    /// Full-text channel candidates (schema doc §4 step 4): documents_fts and
    /// chunks_fts MATCH the expression, merged and ordered by bm25 (best first).
    /// </summary>
    IReadOnlyList<FtsSearchRow> SearchFullTextRows(string matchExpression, SearchFilter filter);

    /// <summary>Doc keys holding an explicit relation arc toward <paramref name="targetKey"/>.</summary>
    IReadOnlyList<string> FindLinkingDocKeys(string targetKey);

    string? GetSystemInfo(string key);

    void SetSystemInfo(string key, string value);
}