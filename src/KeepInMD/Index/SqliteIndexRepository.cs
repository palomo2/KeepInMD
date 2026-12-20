using KeepInMD.Domain;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Index;

/// <summary>
/// SQLite implementation of <see cref="IIndexRepository"/> over the v1 schema.
/// The connection is supplied by the caller (normally
/// <see cref="ConnectionFactory.Open"/>), which keeps ownership of its
/// lifecycle; every multi-statement operation runs in a transaction.
/// </summary>
public sealed class SqliteIndexRepository : IIndexRepository
{
    private readonly SqliteConnection _connection;

    public SqliteIndexRepository(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    // ---------- documents ----------

    public long UpsertDocument(MemoryDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        using var transaction = _connection.BeginTransaction();
        try
        {
            long docId;
            var existingId = FindDocIdByFilePath(document.FilePath, transaction);
            if (existingId is null)
            {
                docId = InsertDocument(document, transaction);
            }
            else
            {
                docId = existingId.Value;
                UpdateDocumentRow(document, docId, transaction);
            }

            ReplaceTags(docId, document.Tags, transaction);
            ReplaceRelations(document.DocKey, document.Relations, transaction);

            transaction.Commit();
            return docId;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public MemoryDocument? FindActiveByDocKey(string docKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(docKey);
        using var command = Prepare("""
            SELECT doc_id, doc_key, kind, title, summary, status, file_path, content_hash,
                   assets_json, created_at, updated_at, superseded_by
            FROM documents
            WHERE doc_key = $docKey AND status = 'active'
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$docKey", docKey);
        return ReadSingleDocument(command);
    }

    public IReadOnlyList<MemoryDocument> FindAllByDocKey(string docKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(docKey);
        using var command = Prepare("""
            SELECT doc_id, doc_key, kind, title, summary, status, file_path, content_hash,
                   assets_json, created_at, updated_at, superseded_by
            FROM documents
            WHERE doc_key = $docKey
            ORDER BY created_at, doc_id
            """);
        command.Parameters.AddWithValue("$docKey", docKey);
        return ReadDocuments(command);
    }

    public MemoryDocument? FindByFilePath(string filePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        using var command = Prepare("""
            SELECT doc_id, doc_key, kind, title, summary, status, file_path, content_hash,
                   assets_json, created_at, updated_at, superseded_by
            FROM documents
            WHERE file_path = $filePath
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$filePath", filePath);
        return ReadSingleDocument(command);
    }

    public IReadOnlyList<MemoryDocument> ListAll()
    {
        using var command = Prepare("""
            SELECT doc_id, doc_key, kind, title, summary, status, file_path, content_hash,
                   assets_json, created_at, updated_at, superseded_by
            FROM documents
            ORDER BY doc_id
            """);
        return ReadDocuments(command);
    }

    public void UpdateStatus(long docId, DocumentStatus status, string? supersededBy = null)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare("""
                UPDATE documents
                SET status = $status, superseded_by = $supersededBy
                WHERE doc_id = $docId
                """, transaction);
            command.Parameters.AddWithValue("$status", DocumentEnums.ToDbValue(status));
            command.Parameters.AddWithValue("$supersededBy", (object?)supersededBy ?? DBNull.Value);
            command.Parameters.AddWithValue("$docId", docId);
            var affected = command.ExecuteNonQuery();
            if (affected == 0)
            {
                throw new KeepInMdException(ErrorCode.NotFound, $"document row {docId} not found.");
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void DeleteByDocId(long docId)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare("DELETE FROM documents WHERE doc_id = $docId;", transaction);
            command.Parameters.AddWithValue("$docId", docId);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void UpdateFileInfo(long docId, string filePath, DocumentStatus status, string contentHash)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentException.ThrowIfNullOrEmpty(contentHash);

        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare("""
                UPDATE documents
                SET file_path = $filePath, status = $status, content_hash = $contentHash
                WHERE doc_id = $docId
                """, transaction);
            command.Parameters.AddWithValue("$filePath", filePath);
            command.Parameters.AddWithValue("$status", DocumentEnums.ToDbValue(status));
            command.Parameters.AddWithValue("$contentHash", contentHash);
            command.Parameters.AddWithValue("$docId", docId);
            var affected = command.ExecuteNonQuery();
            if (affected == 0)
            {
                throw new KeepInMdException(ErrorCode.NotFound, $"document row {docId} not found.");
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void SetContentHash(long docId, string contentHash)
    {
        ArgumentNullException.ThrowIfNull(contentHash);

        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare(
                "UPDATE documents SET content_hash = $contentHash WHERE doc_id = $docId;",
                transaction);
            command.Parameters.AddWithValue("$contentHash", contentHash);
            command.Parameters.AddWithValue("$docId", docId);
            // Lenient on purpose: a concurrent delete may have removed the row,
            // and failing here would abort an operation whose file write and
            // indexing already succeeded.
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void ClearAll()
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare("DELETE FROM documents;", transaction);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // ---------- chunks ----------

    public IReadOnlyList<long> ReplaceChunks(long docId, IReadOnlyList<DocumentChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        using var transaction = _connection.BeginTransaction();
        try
        {
            using (var delete = Prepare("DELETE FROM chunks WHERE doc_id = $docId;", transaction))
            {
                delete.Parameters.AddWithValue("$docId", docId);
                delete.ExecuteNonQuery();
            }

            foreach (var chunk in chunks)
            {
                using var insert = Prepare("""
                    INSERT INTO chunks (doc_id, ordinal, heading_path, content, content_hash, token_estimate)
                    VALUES ($docId, $ordinal, $headingPath, $content, $contentHash, $tokenEstimate)
                    """, transaction);
                insert.Parameters.AddWithValue("$docId", docId);
                insert.Parameters.AddWithValue("$ordinal", chunk.Ordinal);
                insert.Parameters.AddWithValue("$headingPath", chunk.HeadingPath);
                insert.Parameters.AddWithValue("$content", chunk.Content);
                insert.Parameters.AddWithValue("$contentHash", ContentHasher.Sha256Hex(chunk.Content));
                insert.Parameters.AddWithValue("$tokenEstimate", chunk.TokenEstimate);
                insert.ExecuteNonQuery();
            }

            var ids = new List<long>(chunks.Count);
            using (var select = Prepare(
                       "SELECT chunk_id FROM chunks WHERE doc_id = $docId ORDER BY ordinal;",
                       transaction))
            {
                select.Parameters.AddWithValue("$docId", docId);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    ids.Add(reader.GetInt64(0));
                }
            }

            transaction.Commit();
            return ids;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // ---------- vectors ----------

    public bool HasAnyVectors()
    {
        using var command = Prepare("""
            SELECT EXISTS(SELECT 1 FROM document_embeddings)
                OR EXISTS(SELECT 1 FROM chunk_embeddings);
            """);
        return Convert.ToInt64(command.ExecuteScalar()) == 1L;
    }

    public void SetDocumentVector(long docId, float[] vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare("""
                INSERT INTO document_embeddings (doc_id, dim, vector)
                VALUES ($docId, $dim, $vector)
                ON CONFLICT(doc_id) DO UPDATE SET dim = excluded.dim, vector = excluded.vector
                """, transaction);
            command.Parameters.AddWithValue("$docId", docId);
            command.Parameters.AddWithValue("$dim", vector.Length);
            command.Parameters.AddWithValue("$vector", VectorCodec.Encode(vector));
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void SetChunkVector(long chunkId, float[] vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare("""
                INSERT INTO chunk_embeddings (chunk_id, dim, vector)
                VALUES ($chunkId, $dim, $vector)
                ON CONFLICT(chunk_id) DO UPDATE SET dim = excluded.dim, vector = excluded.vector
                """, transaction);
            command.Parameters.AddWithValue("$chunkId", chunkId);
            command.Parameters.AddWithValue("$dim", vector.Length);
            command.Parameters.AddWithValue("$vector", VectorCodec.Encode(vector));
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public IReadOnlyList<(long Id, float[] Vector)> LoadDocumentVectors(DocumentStatus? status = null)
    {
        var sql = """
            SELECT e.doc_id, e.vector
            FROM document_embeddings e
            """;
        if (status is not null)
        {
            sql += """

            JOIN documents d ON d.doc_id = e.doc_id
            WHERE d.status = $status
            """;
        }

        sql += " ORDER BY e.doc_id;";

        using var command = Prepare(sql);
        if (status is not null)
        {
            command.Parameters.AddWithValue("$status", DocumentEnums.ToDbValue(status.Value));
        }

        return ReadVectorPairs(command);
    }

    public IReadOnlyList<(long Id, float[] Vector)> LoadChunkVectors(DocumentStatus? status = null)
    {
        var sql = """
            SELECT e.chunk_id, e.vector
            FROM chunk_embeddings e
            JOIN chunks c ON c.chunk_id = e.chunk_id
            """;
        if (status is not null)
        {
            sql += """

            JOIN documents d ON d.doc_id = c.doc_id
            WHERE d.status = $status
            """;
        }

        sql += " ORDER BY e.chunk_id;";

        using var command = Prepare(sql);
        if (status is not null)
        {
            command.Parameters.AddWithValue("$status", DocumentEnums.ToDbValue(status.Value));
        }

        return ReadVectorPairs(command);
    }

    // ---------- search channels (schema doc §4) ----------

    /// <summary>FTS5 snippet length (in tokens) used by the full-text channel.</summary>
    private const int FtsSnippetTokens = 32;

    public IReadOnlyList<EmbeddingSearchRow> LoadSummarySearchRows(SearchFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var (filterBody, filterParameters) = BuildSearchFilter(filter);
        var sql = $"""
            SELECT d.doc_id, d.doc_key, d.title, d.kind, d.status, e.dim, e.vector, d.summary
            FROM document_embeddings e
            JOIN documents d ON d.doc_id = e.doc_id
            {(filterBody.Length > 0 ? "WHERE " + filterBody + " " : "")}ORDER BY e.doc_id;
            """;

        using var command = Prepare(sql);
        AddFilterParameters(command, filterParameters);
        return ReadEmbeddingRows(command, summaryChannel: true);
    }

    public IReadOnlyList<EmbeddingSearchRow> LoadChunkSearchRows(SearchFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var (filterBody, filterParameters) = BuildSearchFilter(filter);
        var sql = $"""
            SELECT d.doc_id, d.doc_key, d.title, d.kind, d.status, e.dim, e.vector,
                   c.heading_path, c.content
            FROM chunk_embeddings e
            JOIN chunks c ON c.chunk_id = e.chunk_id
            JOIN documents d ON d.doc_id = c.doc_id
            {(filterBody.Length > 0 ? "WHERE " + filterBody + " " : "")}ORDER BY e.chunk_id;
            """;

        using var command = Prepare(sql);
        AddFilterParameters(command, filterParameters);
        return ReadEmbeddingRows(command, summaryChannel: false);
    }

    public IReadOnlyList<FtsSearchRow> SearchFullTextRows(string matchExpression, SearchFilter filter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(matchExpression);
        ArgumentNullException.ThrowIfNull(filter);

        var (filterBody, filterParameters) = BuildSearchFilter(filter);
        var extra = filterBody.Length > 0 ? " AND " + filterBody : "";
        // Both FTS tables share the documents vocabulary; merging them in one
        // UNION keeps a single bm25-ordered candidate stream for the engine.
        // bm25 values across the two tables are not strictly comparable, but
        // the channel only contributes ranks to the RRF fusion.
        var sql = $"""
            SELECT d.doc_id, d.doc_key, d.title, d.kind, d.status,
                   NULL AS heading_path,
                   COALESCE(
                       NULLIF(snippet(documents_fts, 1, '', '', ' … ', {FtsSnippetTokens}), ''),
                       d.title) AS snippet,
                   documents_fts.rank AS bm25
            FROM documents_fts
            JOIN documents d ON d.doc_id = documents_fts.rowid
            WHERE documents_fts MATCH $match{extra}
            UNION ALL
            SELECT d.doc_id, d.doc_key, d.title, d.kind, d.status,
                   c.heading_path,
                   snippet(chunks_fts, 1, '', '', ' … ', {FtsSnippetTokens}) AS snippet,
                   chunks_fts.rank AS bm25
            FROM chunks_fts
            JOIN chunks c ON c.chunk_id = chunks_fts.rowid
            JOIN documents d ON d.doc_id = c.doc_id
            WHERE chunks_fts MATCH $match{extra}
            ORDER BY bm25;
            """;

        using var command = Prepare(sql);
        command.Parameters.AddWithValue("$match", matchExpression);
        AddFilterParameters(command, filterParameters);
        return ReadFtsRows(command);
    }

    /// <summary>
    /// Builds the shared WHERE body of the search channels (schema doc §4
    /// step 5) plus the parameters it references. Enum values reach SQL only
    /// through their DB vocabulary; tag values are parameterized. Tags use OR
    /// semantics: a document matches when it carries ANY requested tag.
    /// </summary>
    private static (string Body, Dictionary<string, object> Parameters) BuildSearchFilter(SearchFilter filter)
    {
        var clauses = new List<string>();
        var parameters = new Dictionary<string, object>();

        if (filter.Status != SearchStatusFilter.All)
        {
            clauses.Add("d.status = $status");
            parameters["$status"] = filter.Status.ToDbValue();
        }

        if (filter.Kind is { } kind)
        {
            clauses.Add("d.kind = $kind");
            parameters["$kind"] = kind.ToDbValue();
        }

        if (filter.Tags.Count > 0)
        {
            var tagNames = new List<string>(filter.Tags.Count);
            for (var i = 0; i < filter.Tags.Count; i++)
            {
                var name = "$tag" + i;
                tagNames.Add(name);
                parameters[name] = filter.Tags[i];
            }

            clauses.Add(
                "d.doc_id IN (SELECT doc_id FROM document_tags WHERE tag IN ("
                + string.Join(", ", tagNames) + "))");
        }

        return (string.Join(" AND ", clauses), parameters);
    }

    private static void AddFilterParameters(SqliteCommand command, Dictionary<string, object> parameters)
    {
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
    }

    private static IReadOnlyList<EmbeddingSearchRow> ReadEmbeddingRows(SqliteCommand command, bool summaryChannel)
    {
        var rows = new List<EmbeddingSearchRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var docKey = reader.GetString(reader.GetOrdinal("doc_key"));
            var (kind, status) = ReadDocTypeColumns(reader, docKey);
            var blob = (byte[])reader.GetValue(reader.GetOrdinal("vector"));

            rows.Add(new EmbeddingSearchRow
            {
                DocId = reader.GetInt64(reader.GetOrdinal("doc_id")),
                DocKey = docKey,
                Title = reader.GetString(reader.GetOrdinal("title")),
                Kind = kind,
                Status = status,
                Dim = reader.GetInt32(reader.GetOrdinal("dim")),
                Vector = VectorCodec.Decode(blob),
                HeadingPath = summaryChannel ? null : NullIfEmpty(ReadString(reader, "heading_path")),
                SnippetSource = reader.GetString(reader.GetOrdinal(summaryChannel ? "summary" : "content")),
            });
        }

        return rows;
    }

    private static IReadOnlyList<FtsSearchRow> ReadFtsRows(SqliteCommand command)
    {
        var rows = new List<FtsSearchRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var docKey = reader.GetString(reader.GetOrdinal("doc_key"));
            var (kind, status) = ReadDocTypeColumns(reader, docKey);

            rows.Add(new FtsSearchRow
            {
                DocId = reader.GetInt64(reader.GetOrdinal("doc_id")),
                DocKey = docKey,
                Title = reader.GetString(reader.GetOrdinal("title")),
                Kind = kind,
                Status = status,
                HeadingPath = NullIfEmpty(ReadString(reader, "heading_path")),
                Snippet = reader.GetString(reader.GetOrdinal("snippet")),
                Bm25 = reader.GetDouble(reader.GetOrdinal("bm25")),
            });
        }

        return rows;
    }

    private static (DocumentKind Kind, DocumentStatus Status) ReadDocTypeColumns(
        Microsoft.Data.Sqlite.SqliteDataReader reader,
        string docKey)
    {
        if (!DocumentEnums.TryParseKind(ReadString(reader, "kind"), out var kind))
        {
            throw CorruptedRow($"documents.kind for doc_key '{docKey}'");
        }

        if (!DocumentEnums.TryParseStatus(ReadString(reader, "status"), out var status))
        {
            throw CorruptedRow($"documents.status for doc_key '{docKey}'");
        }

        return (kind, status);
    }

    private static string ReadString(Microsoft.Data.Sqlite.SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static KeepInMdException CorruptedRow(string detail) =>
        new(ErrorCode.Internal, $"index row is corrupted: {detail}");

    // ---------- relations ----------

    public IReadOnlyList<string> FindLinkingDocKeys(string targetKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetKey);
        using var command = Prepare("""
            SELECT DISTINCT source_key
            FROM document_relations
            WHERE target_key = $targetKey
            ORDER BY source_key
            """);
        command.Parameters.AddWithValue("$targetKey", targetKey);

        var result = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    // ---------- system_info ----------

    public string? GetSystemInfo(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        using var command = Prepare("SELECT value FROM system_info WHERE key = $key;");
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() is string value ? value : null;
    }

    public void SetSystemInfo(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        using var command = Prepare("""
            INSERT INTO system_info (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    // ---------- internals ----------

    private SqliteCommand Prepare(string sql, SqliteTransaction? transaction = null)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        return command;
    }

    private long? FindDocIdByFilePath(string filePath, SqliteTransaction transaction)
    {
        using var command = Prepare("SELECT doc_id FROM documents WHERE file_path = $filePath;", transaction);
        command.Parameters.AddWithValue("$filePath", filePath);
        return command.ExecuteScalar() is long id ? id : null;
    }

    private long InsertDocument(MemoryDocument document, SqliteTransaction transaction)
    {
        using var command = Prepare("""
            INSERT INTO documents
                (doc_key, kind, title, summary, status, file_path, content_hash,
                 assets_json, created_at, updated_at, superseded_by)
            VALUES
                ($docKey, $kind, $title, $summary, $status, $filePath, $contentHash,
                 $assetsJson, $createdAt, $updatedAt, $supersededBy);
            SELECT last_insert_rowid();
            """, transaction);
        AddDocumentParameters(command, document);
        return (long)(command.ExecuteScalar() ?? throw new KeepInMdException(
            ErrorCode.Internal, "insert into documents returned no rowid."));
    }

    private void UpdateDocumentRow(MemoryDocument document, long docId, SqliteTransaction transaction)
    {
        using var command = Prepare("""
            UPDATE documents SET
                kind = $kind,
                title = $title,
                summary = $summary,
                status = $status,
                content_hash = $contentHash,
                assets_json = $assetsJson,
                created_at = $createdAt,
                updated_at = $updatedAt,
                superseded_by = $supersededBy
            WHERE doc_id = $docId
            """, transaction);
        AddDocumentParameters(command, document);
        command.Parameters.AddWithValue("$docId", docId);
        command.ExecuteNonQuery();
    }

    private void AddDocumentParameters(SqliteCommand command, MemoryDocument document)
    {
        command.Parameters.AddWithValue("$docKey", document.DocKey);
        command.Parameters.AddWithValue("$kind", DocumentMapper.ToDb(document.Kind));
        command.Parameters.AddWithValue("$title", document.Title);
        command.Parameters.AddWithValue("$summary", document.Summary);
        command.Parameters.AddWithValue("$status", DocumentMapper.ToDb(document.Status));
        command.Parameters.AddWithValue("$filePath", document.FilePath);
        command.Parameters.AddWithValue("$contentHash", document.ContentHash);
        command.Parameters.AddWithValue("$assetsJson", DocumentMapper.EncodeAssets(document.Assets));
        command.Parameters.AddWithValue("$createdAt", DocumentMapper.ToIso(document.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", DocumentMapper.ToIso(document.UpdatedAt));
        command.Parameters.AddWithValue(
            "$supersededBy",
            (object?)document.Relations.SupersededBy ?? DBNull.Value);
    }

    private void ReplaceTags(long docId, IReadOnlyList<string> tags, SqliteTransaction transaction)
    {
        using var delete = Prepare("DELETE FROM document_tags WHERE doc_id = $docId;", transaction);
        delete.Parameters.AddWithValue("$docId", docId);
        delete.ExecuteNonQuery();

        foreach (var tag in tags.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using var insert = Prepare(
                "INSERT OR IGNORE INTO document_tags (doc_id, tag) VALUES ($docId, $tag);",
                transaction);
            insert.Parameters.AddWithValue("$docId", docId);
            insert.Parameters.AddWithValue("$tag", tag);
            insert.ExecuteNonQuery();
        }
    }

    private void ReplaceRelations(
        string docKey,
        NoteRelations relations,
        SqliteTransaction transaction)
    {
        using var delete = Prepare(
            "DELETE FROM document_relations WHERE source_key = $docKey;",
            transaction);
        delete.Parameters.AddWithValue("$docKey", docKey);
        delete.ExecuteNonQuery();

        var createdAt = DocumentMapper.ToIso(DateTimeOffset.UtcNow);
        foreach (var target in relations.Related)
        {
            InsertRelation(docKey, target, RelationType.Related, createdAt, transaction);
        }

        foreach (var target in relations.Supersedes)
        {
            // Same-topic arcs (target == docKey) are version-chain steps,
            // derivable from documents rows — not stored (schema doc §2).
            if (string.Equals(target, docKey, StringComparison.Ordinal))
            {
                continue;
            }

            InsertRelation(docKey, target, RelationType.Supersedes, createdAt, transaction);
        }
    }

    private void InsertRelation(
        string sourceKey,
        string targetKey,
        RelationType type,
        string createdAt,
        SqliteTransaction transaction)
    {
        using var command = Prepare("""
            INSERT OR IGNORE INTO document_relations (source_key, target_key, relation_type, created_at)
            VALUES ($sourceKey, $targetKey, $type, $createdAt)
            """, transaction);
        command.Parameters.AddWithValue("$sourceKey", sourceKey);
        command.Parameters.AddWithValue("$targetKey", targetKey);
        command.Parameters.AddWithValue("$type", DocumentEnums.ToDbValue(type));
        command.Parameters.AddWithValue("$createdAt", createdAt);
        command.ExecuteNonQuery();
    }

    private MemoryDocument? ReadSingleDocument(SqliteCommand command)
    {
        MemoryDocument? document = null;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                document = DocumentMapper.FromReader(reader);
            }
        }

        // The reader must be closed before loading tags/relations: Microsoft.Data.Sqlite
        // does not allow a second active reader on the same connection.
        return document is null ? null : AttachRelations(document);
    }

    private IReadOnlyList<MemoryDocument> ReadDocuments(SqliteCommand command)
    {
        var rows = new List<MemoryDocument>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add(DocumentMapper.FromReader(reader));
            }
        }

        var result = new List<MemoryDocument>(rows.Count);
        foreach (var row in rows)
        {
            result.Add(AttachRelations(row));
        }

        return result;
    }

    /// <summary>Loads tags and outgoing relation arcs for a mapped row.</summary>
    private MemoryDocument AttachRelations(MemoryDocument document) =>
        document with
        {
            Tags = LoadTags(document.DocId),
            Relations = LoadRelations(document),
        };

    private IReadOnlyList<string> LoadTags(long docId)
    {
        using var command = Prepare(
            "SELECT tag FROM document_tags WHERE doc_id = $docId ORDER BY tag;");
        command.Parameters.AddWithValue("$docId", docId);

        var tags = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            tags.Add(reader.GetString(0));
        }

        return tags;
    }

    /// <summary>
    /// Outgoing arcs are keyed by doc_key and shared across all versions of
    /// the key; <c>superseded_by</c> is per ROW — the mapped value already
    /// comes from this version's own documents row, and replacing it with a
    /// key-level lookup would hand every version the oldest superseded row's
    /// pointer (audit L1).
    /// </summary>
    private NoteRelations LoadRelations(MemoryDocument document)
    {
        var supersedes = new List<string>();
        var related = new List<string>();

        using var command = Prepare("""
            SELECT target_key, relation_type
            FROM document_relations
            WHERE source_key = $docKey
            ORDER BY relation_type, target_key
            """);
        command.Parameters.AddWithValue("$docKey", document.DocKey);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var target = reader.GetString(0);
            var type = reader.GetString(1);
            if (type == "related")
            {
                related.Add(target);
            }
            else if (type == "supersedes")
            {
                supersedes.Add(target);
            }
        }

        return new NoteRelations
        {
            Supersedes = supersedes,
            SupersededBy = document.Relations.SupersededBy,
            Related = related,
        };
    }

    public void DeleteRelationsBySourceKey(string docKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(docKey);
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var command = Prepare(
                "DELETE FROM document_relations WHERE source_key = $docKey;",
                transaction);
            command.Parameters.AddWithValue("$docKey", docKey);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static IReadOnlyList<(long Id, float[] Vector)> ReadVectorPairs(SqliteCommand command)
    {
        var result = new List<(long, float[])>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var blob = (byte[])reader.GetValue(1);
            result.Add((id, VectorCodec.Decode(blob)));
        }

        return result;
    }
}