namespace KeepInMD.Domain;

/// <summary>
/// Ensures caller-supplied relative paths resolve inside a store root
/// (no directory traversal, no absolute escapes).
/// </summary>
public static class PathGuard
{
    /// <summary>
    /// Resolves <paramref name="relativePath"/> against <paramref name="root"/>
    /// and throws <see cref="ErrorCode.Validation"/> when the result escapes the root.
    /// Returns the fully qualified path.
    /// </summary>
    public static string EnsureInside(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new KeepInMdException(ErrorCode.Validation, "Path is required.");
        }

        var fullRoot = Path.GetFullPath(root);
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar)
                                     .Replace('\\', Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, normalized));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(rootWithSeparator, comparison) &&
            !combined.Equals(fullRoot, comparison))
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"path '{relativePath}' escapes the store root.");
        }

        return combined;
    }
}