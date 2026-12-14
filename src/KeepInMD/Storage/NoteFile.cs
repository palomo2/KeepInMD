using KeepInMD.Domain;

namespace KeepInMD.Storage;

/// <summary>
/// A note file read from disk: raw bytes (for SHA-256 hashing), parsed
/// frontmatter and body. <see cref="RelativePath"/> uses forward slashes
/// and is relative to the store root.
/// </summary>
public sealed record NoteFile
{
    public required string RelativePath { get; init; }

    public required byte[] RawBytes { get; init; }

    public required NoteFrontmatter Frontmatter { get; init; }

    /// <summary>Markdown after the closing <c>---</c> delimiter, without a leading newline.</summary>
    public required string Body { get; init; }
}

/// <summary>A note file whose frontmatter could not be parsed (reindex turns these into warnings).</summary>
public sealed record InvalidNoteFile(string RelativePath, string Reason);

/// <summary>Result of a full store scan: parsable files plus invalid ones.</summary>
public sealed record StoreScan(IReadOnlyList<NoteFile> Files, IReadOnlyList<InvalidNoteFile> Invalid);