using Microsoft.Data.Sqlite;

namespace KeepInMD.Index;

/// <summary>
/// Opens SQLite connections with the concurrency pragmas required from day
/// one (schema doc §1.6): WAL journal, 5 s busy timeout, foreign keys on.
/// Pragmas are re-applied on every open because <c>busy_timeout</c> and
/// <c>foreign_keys</c> are per-connection settings.
/// </summary>
public static class ConnectionFactory
{
    public static SqliteConnection Open(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            // Pooling is ON by default in Microsoft.Data.Sqlite, but a pooled
            // connection keeps the underlying file handle alive after
            // Dispose() (the handle goes back to the pool). That would block
            // store deletion/moves while the process lives — and the MCP
            // server is long-running — so every open/close here is a real
            // handle. Operations are low-frequency; the cost is negligible.
            Pooling = false,
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        connection.Open();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode = WAL;";
            command.ExecuteScalar(); // returns the active journal mode
        }

        Execute(connection, "PRAGMA busy_timeout = 5000;");
        Execute(connection, "PRAGMA foreign_keys = ON;");

        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}