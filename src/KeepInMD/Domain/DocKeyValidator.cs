using System.Text.RegularExpressions;

namespace KeepInMD.Domain;

/// <summary>
/// Validates <c>doc_key</c> slugs: <c>^[a-z0-9]+(-[a-z0-9]+)*$</c>.
/// The doc_key is the immutable topic identity inside a store (brief §4).
/// </summary>
public static class DocKeyValidator
{
    /// <summary>
    /// Practical upper bound so generated file names
    /// (<c>&lt;YYYY-MM&gt;_&lt;doc_key&gt;.md</c>) stay within common filesystem limits.
    /// </summary>
    public const int MaxLength = 128;

    private static readonly Regex Pattern = new(
        @"^[a-z0-9]+(-[a-z0-9]+)*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    public static bool IsValid(string? docKey) =>
        docKey is { Length: > 0 and <= MaxLength } && Pattern.IsMatch(docKey);

    /// <summary>
    /// Throws <see cref="KeepInMdException"/> with <see cref="ErrorCode.Validation"/>
    /// when <paramref name="docKey"/> is not a valid slug. The value is echoed in
    /// the message: doc_keys are identifiers, never note content, so they may be
    /// logged and shown.
    /// </summary>
    public static void Validate(string? docKey)
    {
        if (string.IsNullOrEmpty(docKey))
        {
            throw new KeepInMdException(ErrorCode.Validation, "doc_key is required.");
        }

        if (docKey.Length > MaxLength)
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"doc_key exceeds the maximum length of {MaxLength} characters.");
        }

        if (!Pattern.IsMatch(docKey))
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"invalid doc_key '{docKey}': must match ^[a-z0-9]+(-[a-z0-9]+)*$ (lowercase letters, digits and single hyphens).");
        }
    }
}