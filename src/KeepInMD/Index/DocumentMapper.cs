using System.Globalization;
using System.Text.Json;
using KeepInMD.Domain;

namespace KeepInMD.Index;

/// <summary>
/// Row ↔ domain mapping for the index tables. No business logic here
/// (architecture §3.4): values are constrained by the schema CHECK clauses,
/// so unparseable rows mean a corrupted database (ErrorCode.Internal).
/// </summary>
internal static class DocumentMapper
{
    public static MemoryDocument FromReader(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var docKey = GetString(reader, "doc_key");
        if (!DocumentEnums.TryParseKind(GetString(reader, "kind"), out var kind))
        {
            throw Corrupted($"documents.kind '{GetString(reader, "kind")}' for doc_key '{docKey}'");
        }

        if (!DocumentEnums.TryParseStatus(GetString(reader, "status"), out var status))
        {
            throw Corrupted($"documents.status '{GetString(reader, "status")}' for doc_key '{docKey}'");
        }

        return new MemoryDocument
        {
            DocId = reader.GetInt64(reader.GetOrdinal("doc_id")),
            DocKey = docKey,
            Kind = kind,
            Title = GetString(reader, "title"),
            Summary = GetString(reader, "summary"),
            Status = status,
            FilePath = GetString(reader, "file_path"),
            ContentHash = GetString(reader, "content_hash"),
            Assets = ParseAssets(GetString(reader, "assets_json"), docKey),
            CreatedAt = ParseDate(GetString(reader, "created_at"), "created_at", docKey),
            UpdatedAt = ParseDate(GetString(reader, "updated_at"), "updated_at", docKey),
            // superseded_by is per ROW (this version's own successor pointer);
            // the outgoing arcs are filled by the repository when needed.
            Relations = reader.IsDBNull(reader.GetOrdinal("superseded_by"))
                ? NoteRelations.Empty
                : new NoteRelations
                {
                    Supersedes = [],
                    Related = [],
                    SupersededBy = reader.GetString(reader.GetOrdinal("superseded_by")),
                },
        };
    }

    public static string ToDb(DocumentKind kind) => DocumentEnums.ToDbValue(kind);

    public static string ToDb(DocumentStatus status) => DocumentEnums.ToDbValue(status);

    public static string ToIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string EncodeAssets(IReadOnlyList<string> assets) =>
        JsonSerializer.Serialize(assets);

    private static IReadOnlyList<string> ParseAssets(string json, string docKey)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            // Corrupted value, not an absent one (audit L8): mask it as []
            // and the note silently loses its assets; raise instead.
            throw Corrupted($"documents.assets_json '{json}' for doc_key '{docKey}'");
        }
    }

    private static DateTimeOffset ParseDate(string value, string field, string docKey)
    {
        if (!DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            throw Corrupted($"documents.{field} '{value}' for doc_key '{docKey}'");
        }

        return parsed.ToUniversalTime();
    }

    private static string GetString(Microsoft.Data.Sqlite.SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);
    }

    private static KeepInMdException Corrupted(string detail) =>
        new(ErrorCode.Internal, $"index row is corrupted: {detail}");
}