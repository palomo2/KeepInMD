using Microsoft.Data.Sqlite;

namespace KeepInMD.Tests;

/// <summary>
/// Day-one infrastructure check: the SQLitePCLRaw bundle shipped with
/// Microsoft.Data.Sqlite must include FTS5, because the disposable index
/// relies on FTS5 virtual tables (see doc/sqlite-schema-design-v1.md).
/// </summary>
public class Fts5AvailabilityTests
{
    [Fact]
    public void BundledSqliteSupportsFts5()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "CREATE VIRTUAL TABLE fts_probe USING fts5(body);";
        command.ExecuteNonQuery();

        command.CommandText = "INSERT INTO fts_probe(body) VALUES ('hello world');";
        command.ExecuteNonQuery();

        command.CommandText = "SELECT count(*) FROM fts_probe WHERE fts_probe MATCH 'hello';";
        var matches = Convert.ToInt64(command.ExecuteScalar());

        Assert.Equal(1L, matches);
    }
}
