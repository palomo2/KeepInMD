namespace KeepInMD.Domain;

/// <summary>
/// The YAML frontmatter block of a note file — the source-of-truth metadata
/// (brief §4). Note bodies live outside this record.
/// </summary>
public sealed record NoteFrontmatter
{
    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public required DocumentStatus Status { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public NoteRelations Relations { get; init; } = NoteRelations.Empty;

    /// <summary>Store-root-relative asset paths (forward slashes), e.g. <c>assets/2026-12_x.png</c>.</summary>
    public IReadOnlyList<string> Assets { get; init; } = [];

    public string Summary { get; init; } = "";
}

/// <summary>The frontmatter <c>relations</c> block.</summary>
public sealed record NoteRelations
{
    public static readonly NoteRelations Empty = new()
    {
        Supersedes = [],
        SupersededBy = null,
        Related = [],
    };

    /// <summary>Cross-topic <c>supersedes</c> arcs (same-topic version chains are derivable from doc_key).</summary>
    public required IReadOnlyList<string> Supersedes { get; init; }

    /// <summary>Store-root-relative file path of the successor version, when this version was superseded.</summary>
    public string? SupersededBy { get; init; }

    public required IReadOnlyList<string> Related { get; init; }
}