namespace KeepInMD.Storage;

/// <summary>
/// Thrown when a <c>.md</c> file has missing or invalid frontmatter.
/// Callers (reindex) turn these into per-file warnings instead of failing
/// the whole operation.
/// </summary>
public sealed class FrontmatterException : Exception
{
    /// <summary>Store-root-relative path of the offending file, when known.</summary>
    public string? FilePath { get; }

    public FrontmatterException(string message, string? filePath = null)
        : base(filePath is null ? message : $"{filePath}: {message}")
    {
        FilePath = filePath;
    }
}