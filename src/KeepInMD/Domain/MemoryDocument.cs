namespace KeepInMD.Domain;

/// <summary>
/// A note as seen by the index/application layers: frontmatter fields plus
/// file location and content hash. <see cref="Content"/> is populated only
/// when the note was read from disk — the index never stores note bodies
/// (schema doc §1.4).
/// </summary>
public sealed record MemoryDocument
{
    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public required DocumentStatus Status { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public string Summary { get; init; } = "";

    public NoteRelations Relations { get; init; } = NoteRelations.Empty;

    public IReadOnlyList<string> Assets { get; init; } = [];

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>SHA-256 (lowercase hex) of the file bytes; drives reindex diffing.</summary>
    public required string ContentHash { get; init; }

    /// <summary>Path relative to the store root, forward slashes.</summary>
    public required string FilePath { get; init; }

    /// <summary>Markdown body without frontmatter; null when loaded from the index.</summary>
    public string? Content { get; init; }

    /// <summary><c>documents.doc_id</c> row id; 0 when not persisted yet.</summary>
    public long DocId { get; init; }
}