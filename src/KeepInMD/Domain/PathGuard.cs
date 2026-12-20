namespace KeepInMD.Domain;

/// <summary>
/// Ensures caller-supplied relative paths resolve inside a store root
/// (no directory traversal, no absolute escapes).
/// <para>
/// The check is LEXICAL only (audit M11): <c>.</c>/<c>..</c> segments and
/// rooted paths are rejected, but reparse points are NOT resolved — a
/// symlink or junction planted INSIDE the store could still point outside
/// it. Deliberate trade-off: this is a local single-user tool, so an escape
/// would require an attacker with write access to the store itself, who
/// could equally corrupt the notes directly. If hardening is ever needed,
/// resolve link targets per path segment before the containment check.
/// </para>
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