using System.Globalization;
using System.Text;
using KeepInMD.Domain;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KeepInMD.Storage;

/// <summary>
/// Parses and serializes the YAML frontmatter block of note files.
/// Parsing goes through YamlDotNet's stream model (robust against titles
/// containing <c>:</c>, quotes and unicode); serialization is a deterministic
/// hand-rolled emitter so git diffs stay stable: fixed key order matching the
/// brief §4 template, double-quoted scalars, inline arrays, UTC timestamps
/// truncated to seconds.
/// </summary>
public static class FrontmatterParser
{
    private const string Delimiter = "---";

    /// <summary>
    /// Parses a full note file (frontmatter + body). Throws
    /// <see cref="FrontmatterException"/> on structural or validation problems.
    /// Unknown frontmatter keys are ignored (and therefore dropped on rewrite —
    /// see brief changelog v8).
    /// </summary>
    public static (NoteFrontmatter Frontmatter, string Body) Parse(string rawText, string? filePath = null)
    {
        var text = rawText.Replace("\r\n", "\n");
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        if (!text.StartsWith(Delimiter + "\n", StringComparison.Ordinal))
        {
            throw new FrontmatterException("missing opening '---' frontmatter delimiter", filePath);
        }

        var (yamlText, body) = SplitFrontmatterAndBody(text, filePath);
        var map = ParseYamlMapping(yamlText, filePath);
        var frontmatter = BuildFrontmatter(map, filePath);
        return (frontmatter, body);
    }

    /// <summary>
    /// Serializes frontmatter + body to the canonical file text.
    /// Validates invariants (doc_key slug, non-empty title) so every write
    /// path goes through the same checks.
    /// </summary>
    public static string Serialize(NoteFrontmatter frontmatter, string body)
    {
        ArgumentNullException.ThrowIfNull(frontmatter);
        DocKeyValidator.Validate(frontmatter.DocKey);
        if (string.IsNullOrWhiteSpace(frontmatter.Title))
        {
            throw new KeepInMdException(ErrorCode.Validation, "title must not be empty.");
        }

        var sb = new StringBuilder(body.Length + 512);
        sb.Append(Delimiter).Append('\n');
        sb.Append("doc_key: ").Append(Quote(frontmatter.DocKey)).Append('\n');
        sb.Append("title: ").Append(Quote(frontmatter.Title)).Append('\n');
        sb.Append("kind: ").Append(Quote(DocumentEnums.ToDbValue(frontmatter.Kind))).Append('\n');
        sb.Append("status: ").Append(Quote(DocumentEnums.ToDbValue(frontmatter.Status))).Append('\n');
        sb.Append("tags: ").Append(FormatList(frontmatter.Tags)).Append('\n');
        sb.Append("created_at: ").Append(Quote(FormatDate(frontmatter.CreatedAt))).Append('\n');
        sb.Append("updated_at: ").Append(Quote(FormatDate(frontmatter.UpdatedAt))).Append('\n');
        sb.Append("relations:").Append('\n');
        sb.Append("  supersedes: ").Append(FormatList(frontmatter.Relations.Supersedes)).Append('\n');
        sb.Append("  superseded_by: ")
          .Append(frontmatter.Relations.SupersededBy is null ? "null" : Quote(frontmatter.Relations.SupersededBy))
          .Append('\n');
        sb.Append("  related: ").Append(FormatList(frontmatter.Relations.Related)).Append('\n');
        sb.Append("assets: ").Append(FormatList(frontmatter.Assets)).Append('\n');
        sb.Append("summary: ").Append(Quote(frontmatter.Summary)).Append('\n');
        sb.Append(Delimiter).Append('\n');
        sb.Append(body);
        return sb.ToString();
    }

    // ---------- parsing ----------

    private static (string YamlText, string Body) SplitFrontmatterAndBody(string text, string? filePath)
    {
        // Scan for the closing delimiter line after the opening one.
        var searchFrom = Delimiter.Length + 1; // first char after "---\n"
        while (searchFrom <= text.Length)
        {
            var lineEnd = text.IndexOf('\n', searchFrom);
            var end = lineEnd < 0 ? text.Length : lineEnd;
            var lineLength = end - searchFrom;
            var isClosingDelimiter = lineLength == Delimiter.Length &&
                                     string.CompareOrdinal(
                                         text,
                                         searchFrom,
                                         Delimiter,
                                         0,
                                         Delimiter.Length) == 0;
            if (isClosingDelimiter)
            {
                var yamlText = text.Substring(Delimiter.Length + 1, searchFrom - Delimiter.Length - 1);
                var body = text.Substring(end);
                if (body.Length > 0 && body[0] == '\n')
                {
                    body = body.Substring(1);
                }

                return (yamlText, body);
            }

            if (lineEnd < 0)
            {
                break;
            }

            searchFrom = lineEnd + 1;
        }

        throw new FrontmatterException("missing closing '---' frontmatter delimiter", filePath);
    }

    private static YamlMappingNode ParseYamlMapping(string yamlText, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(yamlText))
        {
            throw new FrontmatterException("frontmatter block is empty", filePath);
        }

        YamlStream stream;
        try
        {
            stream = new YamlStream();
            stream.Load(new StringReader(yamlText));
        }
        catch (YamlException ex)
        {
            throw new FrontmatterException($"invalid YAML: {ex.Message}", filePath);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode map)
        {
            throw new FrontmatterException("frontmatter must be a YAML mapping", filePath);
        }

        EnsureUniqueKeys(map, filePath);
        return map;
    }

    private static NoteFrontmatter BuildFrontmatter(YamlMappingNode map, string? filePath)
    {
        var docKey = RequireScalar(map, "doc_key", filePath);
        if (!DocKeyValidator.IsValid(docKey))
        {
            // Parse path: invalid files become scan warnings, not hard failures
            // (the write path uses DocKeyValidator.Validate instead).
            throw new FrontmatterException($"invalid doc_key '{docKey}'", filePath);
        }

        var title = RequireScalar(map, "title", filePath);
        if (string.IsNullOrWhiteSpace(title))
        {
            // Same rule Serialize enforces on write (audit L26): a
            // whitespace-only title must not parse, or an update rewriting
            // the file would fail midway through the mutation.
            throw new FrontmatterException("'title' must not be empty", filePath);
        }

        var kindText = RequireScalar(map, "kind", filePath);
        if (!DocumentEnums.TryParseKind(kindText, out var kind))
        {
            throw new FrontmatterException(
                $"unknown kind '{kindText}' (expected architecture|troubleshooting|guides|sessions)", filePath);
        }

        var statusText = RequireScalar(map, "status", filePath);
        if (!DocumentEnums.TryParseStatus(statusText, out var status))
        {
            throw new FrontmatterException(
                $"unknown status '{statusText}' (expected active|superseded|archived)", filePath);
        }

        var tags = GetScalarList(map, "tags", filePath);
        var createdAt = RequireDate(map, "created_at", filePath);
        var updatedAt = RequireDate(map, "updated_at", filePath);
        var relations = BuildRelations(map, filePath);
        var assets = GetScalarList(map, "assets", filePath);
        foreach (var asset in assets)
        {
            // Assets are store-relative paths (audit M12): rooted or ".."
            // values would point outside the store.
            EnsureRelativeStorePath(asset, "assets", filePath);
        }

        var summary = GetOptionalScalar(map, "summary", filePath) ?? "";

        return new NoteFrontmatter
        {
            DocKey = docKey,
            Title = title,
            Kind = kind,
            Status = status,
            Tags = tags,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            Relations = relations,
            Assets = assets,
            Summary = summary,
        };
    }

    private static NoteRelations BuildRelations(YamlMappingNode map, string? filePath)
    {
        var node = Find(map, "relations");
        if (node is null || IsYamlNull(node))
        {
            return NoteRelations.Empty;
        }

        if (node is not YamlMappingNode relationsMap)
        {
            throw new FrontmatterException("'relations' must be a mapping", filePath);
        }

        EnsureUniqueKeys(relationsMap, filePath);

        var supersedes = GetScalarList(relationsMap, "supersedes", filePath);
        var related = GetScalarList(relationsMap, "related", filePath);

        // Relations hold doc_keys, not paths (audit M12): enforce the slug
        // format instead of storing whatever the file carries.
        foreach (var key in supersedes)
        {
            EnsureDocKeyEntry(key, "relations.supersedes", filePath);
        }

        foreach (var key in related)
        {
            EnsureDocKeyEntry(key, "relations.related", filePath);
        }

        var supersededByNode = Find(relationsMap, "superseded_by");
        string? supersededBy = supersededByNode is null || IsYamlNull(supersededByNode)
            ? null
            : ScalarText(supersededByNode, "relations.superseded_by", filePath);
        if (supersededBy is not null)
        {
            EnsureRelativeStorePath(supersededBy, "relations.superseded_by", filePath);
        }

        return new NoteRelations
        {
            Supersedes = supersedes,
            SupersededBy = supersededBy,
            Related = related,
        };
    }

    private static string RequireScalar(YamlMappingNode map, string key, string? filePath)
    {
        var node = Find(map, key);
        if (node is null)
        {
            throw new FrontmatterException($"missing required field '{key}'", filePath);
        }

        if (IsYamlNull(node))
        {
            throw new FrontmatterException($"field '{key}' must not be null", filePath);
        }

        return ScalarText(node, key, filePath);
    }

    private static string? GetOptionalScalar(YamlMappingNode map, string key, string? filePath)
    {
        var node = Find(map, key);
        if (node is null || IsYamlNull(node))
        {
            return null;
        }

        return ScalarText(node, key, filePath);
    }

    private static IReadOnlyList<string> GetScalarList(YamlMappingNode map, string key, string? filePath)
    {
        var node = Find(map, key);
        if (node is null || IsYamlNull(node))
        {
            return [];
        }

        if (node is not YamlSequenceNode sequence)
        {
            throw new FrontmatterException($"field '{key}' must be a list of strings", filePath);
        }

        var result = new List<string>(sequence.Children.Count);
        foreach (var item in sequence.Children)
        {
            if (IsYamlNull(item))
            {
                continue; // tolerate explicit null entries
            }

            result.Add(ScalarText(item, key, filePath));
        }

        return result;
    }

    private static DateTimeOffset RequireDate(YamlMappingNode map, string key, string? filePath)
    {
        var text = RequireScalar(map, key, filePath);
        try
        {
            // AssumeUniversal|AdjustToUniversal: naive timestamps are read as UTC,
            // offsets are converted to UTC. Output is always normalized.
            return DateTimeOffset.Parse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        }
        catch (FormatException)
        {
            throw new FrontmatterException(
                $"field '{key}' is not a valid ISO-8601 date ('{text}')", filePath);
        }
    }

    /// <summary>Finds a top-level entry by scalar key (avoids YamlScalarNode equality quirks).</summary>
    private static YamlNode? Find(YamlMappingNode map, string key)
    {
        foreach (var entry in map.Children)
        {
            if (entry.Key is YamlScalarNode scalarKey && scalarKey.Value == key)
            {
                return entry.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// Rejects duplicate mapping keys (audit M12): YAML forbids them, and
    /// silent first-win would let a crafted file shadow required fields.
    /// Applied to every mapping level that is read (top level, relations).
    /// </summary>
    private static void EnsureUniqueKeys(YamlMappingNode map, string? filePath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in map.Children)
        {
            if (entry.Key is not YamlScalarNode { Value: { } key })
            {
                continue; // non-scalar keys fail later with a type error
            }

            if (!seen.Add(key))
            {
                throw new FrontmatterException($"duplicate frontmatter key '{key}'", filePath);
            }
        }
    }

    /// <summary>Relation entries must be valid doc_key slugs (audit M12).</summary>
    private static void EnsureDocKeyEntry(string value, string field, string? filePath)
    {
        if (!DocKeyValidator.IsValid(value))
        {
            throw new FrontmatterException($"invalid doc_key '{value}' in {field}", filePath);
        }
    }

    /// <summary>
    /// Rejects values that are not store-relative paths (audit M12): rooted
    /// paths, ~ expansion and ".." segments would point outside the store.
    /// Defense in depth — the resolving layers re-check with PathGuard.
    /// </summary>
    private static void EnsureRelativeStorePath(string value, string field, string? filePath)
    {
        var looksRooted = value.Length > 0
            && (value[0] == '/' || value[0] == '\\' || value[0] == '~'
                || Path.IsPathRooted(value)
                || (value.Length >= 2 && value[1] == ':'));
        if (looksRooted)
        {
            throw new FrontmatterException(
                $"field '{field}' must be a store-relative path (got '{value}')", filePath);
        }

        foreach (var segment in value.Split('/', '\\'))
        {
            if (segment == "..")
            {
                throw new FrontmatterException(
                    $"field '{field}' must not contain '..' segments (got '{value}')", filePath);
            }
        }
    }

    /// <summary>
    /// YAML null detection (audit M12): only UNQUOTED plain scalars —
    /// <c>null</c>, <c>~</c>, empty — count as null. A quoted "null" is the
    /// string "null" (a title of "null" must survive), and quoted styles
    /// likewise keep their literal value.
    /// </summary>
    private static bool IsYamlNull(YamlNode node) =>
        node is YamlScalarNode { Value: null or "" or "null" or "~", Style: ScalarStyle.Plain };

    private static string ScalarText(YamlNode node, string field, string? filePath) =>
        node is YamlScalarNode { Value: { } value }
            ? value
            : throw new FrontmatterException($"field '{field}' must be a string", filePath);

    // ---------- serialization helpers ----------

    /// <summary>Formats a timestamp as UTC with second precision (brief §4 example style).</summary>
    internal static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string FormatList(IReadOnlyList<string> items) =>
        items.Count == 0 ? "[]" : "[" + string.Join(", ", items.Select(Quote)) + "]";

    /// <summary>
    /// Double-quote escaping per YAML 1.2: backslash, quote and control
    /// characters are escaped; everything else (including unicode) is literal.
    /// </summary>
    internal static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ')
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}