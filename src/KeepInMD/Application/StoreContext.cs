using KeepInMD.Index;
using KeepInMD.Storage;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Application;

/// <summary>
/// Per-store runtime bundle for one operation: the file store plus a lazily
/// opened (and migrated) SQLite index. Disk-only operations (e.g. <c>get</c>)
/// never touch the database; the connection is opened on first
/// <see cref="Repository"/> access and closed with the context. Callers own
/// the lifecycle: build one per operation and dispose it.
/// </summary>
public sealed class StoreContext : IDisposable
{
    private SqliteConnection? _connection;
    private SqliteIndexRepository? _repository;

    /// <summary>Wire name of the store ("project"/"global").</summary>
    public required string Name { get; init; }

    public required IMarkdownStore Store { get; init; }

    /// <summary>Opens (once) and migrates the database, then wraps it in the repository.</summary>
    public IIndexRepository Repository => _repository ??= new SqliteIndexRepository(OpenMigratedConnection());

    private SqliteConnection OpenMigratedConnection()
    {
        _connection = ConnectionFactory.Open(Store.DatabasePath);
        SchemaMigrator.Migrate(_connection);
        return _connection;
    }

    public void Dispose() => _connection?.Dispose();
}