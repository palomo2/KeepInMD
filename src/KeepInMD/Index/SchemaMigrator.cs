using System.Globalization;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Index;

/// <summary>
/// Applies DDL migrations based on <c>PRAGMA user_version</c> (schema doc
/// §3). Idempotent: running twice is a no-op. Each step runs inside a
/// transaction, so a failed migration never leaves a half-built schema with
/// a bumped version.
/// </summary>
public static class SchemaMigrator
{
    /// <summary>Highest schema version this build knows how to apply.</summary>
    public const int LatestVersion = 1;

    public static int Migrate(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var current = ReadUserVersion(connection);
        if (current < 1)
        {
            ApplyV1(connection);
        }

        return ReadUserVersion(connection);
    }

    private static int ReadUserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var value = command.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static void ApplyV1(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var ddl = connection.CreateCommand())
            {
                ddl.Transaction = transaction;
                ddl.CommandText = V1Sql;
                ddl.ExecuteNonQuery();
            }

            using (var seed = connection.CreateCommand())
            {
                seed.Transaction = transaction;
                seed.CommandText = """
                    INSERT INTO system_info (key, value) VALUES ('schema_version', @version)
                        ON CONFLICT(key) DO NOTHING;
                    INSERT INTO system_info (key, value) VALUES ('created_at', @createdAt)
                        ON CONFLICT(key) DO NOTHING;
                    """;
                seed.Parameters.AddWithValue("@version", LatestVersion.ToString(CultureInfo.InvariantCulture));
                seed.Parameters.AddWithValue(
                    "@createdAt",
                    DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                seed.ExecuteNonQuery();
            }

            using (var version = connection.CreateCommand())
            {
                version.Transaction = transaction;
                version.CommandText = "PRAGMA user_version = 1;";
                version.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Schema v1, verbatim from <c>doc/sqlite-schema-design-v1.md</c> §3 minus
    /// the connection pragmas (ConnectionFactory owns those).
    /// </summary>
    internal const string V1Sql = """
        -- ============================================================
        -- KeepInMD derived index — schema v1
        -- The source of truth is the .md files; this database is
        -- disposable and fully rebuildable via `keepinmd reindex`.
        -- One database per store (global or project): scope is implicit.
        -- ============================================================

        -- Key/value metadata for app- and model-level information.
        -- Expected keys: schema_version, app_version, embedding_model_path,
        -- embedding_model_hash, embedding_dim, created_at, last_reindex_at.
        CREATE TABLE system_info (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        -- One row per note FILE (i.e. per version), not per topic.
        -- Versions of the same topic share doc_key; at most one row with
        -- status='active' per doc_key (partial unique index below).
        CREATE TABLE documents (
            doc_id        INTEGER PRIMARY KEY AUTOINCREMENT,
            doc_key       TEXT    NOT NULL,               -- stable topic identity, slug
            kind          TEXT    NOT NULL CHECK (kind IN ('architecture', 'troubleshooting', 'guides', 'sessions')),
            title         TEXT    NOT NULL,
            summary       TEXT    NOT NULL DEFAULT '',
            status        TEXT    NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'superseded', 'archived')),
            file_path     TEXT    NOT NULL,               -- path relative to the store root
            content_hash  TEXT    NOT NULL,               -- SHA-256 of the file bytes
            assets_json   TEXT    NOT NULL DEFAULT '[]',  -- JSON array of asset paths (frontmatter)
            created_at    TEXT    NOT NULL,               -- ISO-8601 (frontmatter)
            updated_at    TEXT    NOT NULL,               -- ISO-8601 (frontmatter)
            superseded_by TEXT,                           -- file_path of the successor version, if any
            UNIQUE (file_path)
        );

        -- At most one active version per topic.
        CREATE UNIQUE INDEX ux_documents_active
            ON documents (doc_key) WHERE status = 'active';
        CREATE INDEX idx_documents_status ON documents (status);
        CREATE INDEX idx_documents_kind   ON documents (kind);

        CREATE TABLE document_tags (
            doc_id INTEGER NOT NULL REFERENCES documents (doc_id) ON DELETE CASCADE,
            tag    TEXT    NOT NULL COLLATE NOCASE,
            PRIMARY KEY (doc_id, tag)
        );
        CREATE INDEX idx_document_tags_tag ON document_tags (tag);

        -- Explicit relations from frontmatter (intra-store only).
        -- Same-topic version chains are derivable from documents rows
        -- sharing doc_key and are NOT stored here.
        CREATE TABLE document_relations (
            source_key    TEXT NOT NULL,
            target_key    TEXT NOT NULL,
            relation_type TEXT NOT NULL CHECK (relation_type IN ('related', 'supersedes')),
            created_at    TEXT NOT NULL,
            PRIMARY KEY (source_key, target_key, relation_type)
        );
        CREATE INDEX idx_relations_target ON document_relations (target_key, relation_type);

        -- Summary-level embedding over "title + summary + tags" text.
        -- Vector format: float32 little-endian, dim * 4 bytes.
        CREATE TABLE document_embeddings (
            doc_id INTEGER PRIMARY KEY REFERENCES documents (doc_id) ON DELETE CASCADE,
            dim    INTEGER NOT NULL,
            vector BLOB    NOT NULL
        );

        -- Section-level chunks produced by heading-aware chunking.
        -- Code blocks (LINQPad scripts, SQL queries) are atomic chunks:
        -- they may be truncated for embedding, never split.
        CREATE TABLE chunks (
            chunk_id       INTEGER PRIMARY KEY AUTOINCREMENT,
            doc_id         INTEGER NOT NULL REFERENCES documents (doc_id) ON DELETE CASCADE,
            ordinal        INTEGER NOT NULL,             -- position within the document
            heading_path   TEXT    NOT NULL DEFAULT '',  -- e.g. "Soluzione > Query SQL"
            content        TEXT    NOT NULL,             -- raw markdown of the chunk
            content_hash   TEXT    NOT NULL,             -- SHA-256 of chunk content
            token_estimate INTEGER NOT NULL DEFAULT 0,
            UNIQUE (doc_id, ordinal)
        );

        CREATE TABLE chunk_embeddings (
            chunk_id INTEGER PRIMARY KEY REFERENCES chunks (chunk_id) ON DELETE CASCADE,
            dim      INTEGER NOT NULL,
            vector   BLOB    NOT NULL                    -- float32 little-endian
        );

        -- Full-text search. unicode61 with diacritic folding and NO stemming:
        -- the corpus is mixed Italian/English/code, where stemmers do more harm
        -- than good; morphology is handled by the embedding channels.
        CREATE VIRTUAL TABLE documents_fts USING fts5 (
            title,
            summary,
            content       = 'documents',
            content_rowid = 'doc_id',
            tokenize      = 'unicode61 remove_diacritics 2'
        );

        CREATE VIRTUAL TABLE chunks_fts USING fts5 (
            heading_path,
            content,
            content       = 'chunks',
            content_rowid = 'chunk_id',
            tokenize      = 'unicode61 remove_diacritics 2'
        );

        -- FTS5 sync triggers (external-content pattern).
        CREATE TRIGGER documents_fts_ai AFTER INSERT ON documents BEGIN
            INSERT INTO documents_fts (rowid, title, summary)
            VALUES (new.doc_id, new.title, new.summary);
        END;

        CREATE TRIGGER documents_fts_ad AFTER DELETE ON documents BEGIN
            INSERT INTO documents_fts (documents_fts, rowid, title, summary)
            VALUES ('delete', old.doc_id, old.title, old.summary);
        END;

        -- Only title/summary feed this FTS table; status/metadata changes
        -- do not require a re-sync.
        CREATE TRIGGER documents_fts_au AFTER UPDATE OF title, summary ON documents BEGIN
            INSERT INTO documents_fts (documents_fts, rowid, title, summary)
            VALUES ('delete', old.doc_id, old.title, old.summary);
            INSERT INTO documents_fts (rowid, title, summary)
            VALUES (new.doc_id, new.title, new.summary);
        END;

        CREATE TRIGGER chunks_fts_ai AFTER INSERT ON chunks BEGIN
            INSERT INTO chunks_fts (rowid, heading_path, content)
            VALUES (new.chunk_id, new.heading_path, new.content);
        END;

        CREATE TRIGGER chunks_fts_ad AFTER DELETE ON chunks BEGIN
            INSERT INTO chunks_fts (chunks_fts, rowid, heading_path, content)
            VALUES ('delete', old.chunk_id, old.heading_path, old.content);
        END;

        CREATE TRIGGER chunks_fts_au AFTER UPDATE OF heading_path, content ON chunks BEGIN
            INSERT INTO chunks_fts (chunks_fts, rowid, heading_path, content)
            VALUES ('delete', old.chunk_id, old.heading_path, old.content);
            INSERT INTO chunks_fts (rowid, heading_path, content)
            VALUES (new.chunk_id, new.heading_path, new.content);
        END;
        """;
}