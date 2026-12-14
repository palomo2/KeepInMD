using KeepInMD.Index;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Tests.Index;

public class ConnectionFactoryTests : IDisposable
{
    private readonly TempStore _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void OpensWithRequiredPragmasAndCreatesParentDirectory()
    {
        var dbPath = Path.Combine(_temp.Path, "nested", "dir", "memory.db");
        using var connection = ConnectionFactory.Open(dbPath);

        using var command = connection.CreateCommand();

        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", Assert.IsType<string>(command.ExecuteScalar()));

        command.CommandText = "PRAGMA busy_timeout;";
        Assert.Equal(5000L, (long)command.ExecuteScalar()!);

        command.CommandText = "PRAGMA foreign_keys;";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }
}

public class SchemaMigratorTests : IDisposable
{
    private readonly TempStore _temp = new();

    public void Dispose() => _temp.Dispose();

    private SqliteConnection OpenMigrated()
    {
        var connection = ConnectionFactory.Open(Path.Combine(_temp.Path, "memory.db"));
        SchemaMigrator.Migrate(connection);
        return connection;
    }

    private static object ExecuteScalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void MigrateBuildsSchemaV1AndSeedsSystemInfo()
    {
        using var connection = OpenMigrated();

        Assert.Equal(1L, (long)ExecuteScalar(connection, "PRAGMA user_version;"));

        // 7 base tables + 2 FTS virtual tables.
        Assert.Equal(
            9L,
            (long)ExecuteScalar(connection, """
                SELECT count(*) FROM sqlite_master
                WHERE type = 'table' AND name IN (
                    'system_info', 'documents', 'document_tags', 'document_relations',
                    'document_embeddings', 'chunks', 'chunk_embeddings',
                    'documents_fts', 'chunks_fts');
                """));

        // 3 FTS sync triggers per content table.
        Assert.Equal(6L, (long)ExecuteScalar(connection,
            "SELECT count(*) FROM sqlite_master WHERE type = 'trigger';"));

        Assert.Equal("1", ExecuteScalar(connection,
            "SELECT value FROM system_info WHERE key = 'schema_version';"));
    }

    [Fact]
    public void MigrateIsIdempotent()
    {
        using var connection = OpenMigrated();
        SchemaMigrator.Migrate(connection); // second run: no-op
        SchemaMigrator.Migrate(connection); // third run: no-op

        Assert.Equal(1L, (long)ExecuteScalar(connection, "PRAGMA user_version;"));
    }

    [Fact]
    public void MigratePreservesExistingData()
    {
        using (var connection = OpenMigrated())
        {
            Execute(connection, """
                INSERT INTO documents (doc_key, kind, title, file_path, content_hash, created_at, updated_at)
                VALUES ('kept-key', 'guides', 'Kept', 'guides/x.md', 'abc', '2026-12-14T00:00:00Z', '2026-12-14T00:00:00Z');
                """);
        }

        using (var reopened = ConnectionFactory.Open(Path.Combine(_temp.Path, "memory.db")))
        {
            SchemaMigrator.Migrate(reopened);
            Assert.Equal(
                1L,
                (long)ExecuteScalar(reopened, "SELECT count(*) FROM documents WHERE doc_key = 'kept-key';"));
        }
    }

    [Fact]
    public void PartialUniqueIndexAllowsAtMostOneActivePerDocKey()
    {
        using var connection = OpenMigrated();

        Execute(connection, """
            INSERT INTO documents (doc_key, kind, title, file_path, content_hash, created_at, updated_at, status)
            VALUES ('dup-key', 'guides', 'One', 'guides/one.md', 'a', '2026-12-14T00:00:00Z', '2026-12-14T00:00:00Z', 'active');
            """);
        Execute(connection, """
            INSERT INTO documents (doc_key, kind, title, file_path, content_hash, created_at, updated_at, status)
            VALUES ('dup-key', 'guides', 'Two (superseded)', 'guides/two.md', 'b', '2026-12-13T00:00:00Z', '2026-12-13T00:00:00Z', 'superseded');
            """);

        // A second active version violates ux_documents_active.
        Assert.Throws<SqliteException>(() => Execute(connection, """
            INSERT INTO documents (doc_key, kind, title, file_path, content_hash, created_at, updated_at, status)
            VALUES ('dup-key', 'guides', 'Three', 'guides/three.md', 'c', '2026-12-14T00:00:00Z', '2026-12-14T00:00:00Z', 'active');
            """));
    }

    [Fact]
    public void DocumentFtsTriggersStayInSync()
    {
        using var connection = OpenMigrated();

        Execute(connection, """
            INSERT INTO documents (doc_id, doc_key, kind, title, summary, file_path, content_hash, created_at, updated_at)
            VALUES (1, 'fts-key', 'troubleshooting', 'Configurazione WAL', 'pragma example', 'troubleshooting/x.md', 'h', '2026-12-14T00:00:00Z', '2026-12-14T00:00:00Z');
            """);

        // Diacritic folding: 'configurazione' matches 'Configurazione' (remove_diacritics 2).
        Assert.Equal(1L, CountFts(connection, "documents_fts", "configurazione"));

        Execute(connection, "UPDATE documents SET title = 'Journal mode' WHERE doc_id = 1;");
        Assert.Equal(0L, CountFts(connection, "documents_fts", "configurazione"));
        Assert.Equal(1L, CountFts(connection, "documents_fts", "journal"));

        Execute(connection, "DELETE FROM documents WHERE doc_id = 1;");
        Assert.Equal(0L, CountFts(connection, "documents_fts", "journal"));
    }

    [Fact]
    public void ChunkFtsTriggersStayInSync()
    {
        using var connection = OpenMigrated();

        Execute(connection, """
            INSERT INTO documents (doc_id, doc_key, kind, title, file_path, content_hash, created_at, updated_at)
            VALUES (1, 'chunk-key', 'guides', 'T', 'guides/x.md', 'h', '2026-12-14T00:00:00Z', '2026-12-14T00:00:00Z');
            INSERT INTO chunks (doc_id, ordinal, heading_path, content, content_hash)
            VALUES (1, 0, 'H', 'sqlite database engine', 'h1');
            """);

        Assert.Equal(1L, CountFts(connection, "chunks_fts", "engine"));

        Execute(connection, "DELETE FROM chunks WHERE doc_id = 1;");
        Assert.Equal(0L, CountFts(connection, "chunks_fts", "engine"));
    }

    private static long CountFts(SqliteConnection connection, string table, string term)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE {table} MATCH $term;";
        command.Parameters.AddWithValue("$term", term);
        return (long)command.ExecuteScalar()!;
    }
}