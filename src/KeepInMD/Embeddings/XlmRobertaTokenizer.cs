using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KeepInMD.Embeddings;

/// <summary>
/// Faithful C# port of the XLM-RoBERTa fast-tokenizer pipeline as defined by
/// the `tokenizer.json` files of the two candidate models, following the
/// semantics of the Rust `tokenizers` crate 0.22.2:
/// <list type="bullet">
/// <item>added-token extraction on the raw text (two-step
/// `AddedVocabulary::extract_and_normalize`),</item>
/// <item>per-split normalization (charsmap / Replace chain),</item>
/// <item>pre-tokenization (Metaspace ± WhitespaceSplit) with the
/// `MergedWithNext` split rule and empty-piece filtering,</item>
/// <item>Unigram segmentation per piece (<see cref="UnigramModel"/>),</item>
/// <item>template processing: <c>[&lt;s&gt;, ...pieces..., &lt;/s&gt;]</c>.</item>
/// </list>
/// <para>
/// The pipeline parser supports exactly the node types present in the two
/// candidate tokenizer.json files and throws on anything else. Documented
/// deviations: no offset tracking (ids only); truncation keeps the first
/// `MaxSequenceLength - 2` pieces before the template is applied (the
/// tokenizer.json truncation nodes are null/stale and `model_max_length`
/// from tokenizer_config.json governs); added tokens with
/// `normalized=true` are rejected at load time; non-BMP Unicode White_Space
/// characters are treated as non-whitespace in the lstrip/WhitespaceSplit
/// scans.
/// </para>
/// Immutable after construction, therefore thread-safe.
/// </summary>
public sealed class XlmRobertaTokenizer : ITokenizer
{
    /// <summary>Fallback when tokenizer_config.json does not declare `model_max_length`.</summary>
    public const int DefaultMaxSequenceLength = 512;

    private static readonly Regex LeftmostSpaceAtEnd = new(@"\s*$", RegexOptions.Compiled);
    private static readonly Regex RightmostSpaceAtStart = new(@"^\s*", RegexOptions.Compiled);
    private static readonly Regex EndsWithWord = new(@"\w$", RegexOptions.Compiled);
    private static readonly Regex StartsWithWord = new(@"^\w", RegexOptions.Compiled);

    private readonly UnigramModel _model;
    private readonly Func<string, string> _normalizer;
    private readonly List<Func<string, List<string>>> _preTokenizerStages;
    private readonly List<AddedTokenSpec> _addedTokens; // longest content first
    private readonly int _bosId;
    private readonly int _eosId;

    /// <inheritdoc />
    public int MaxSequenceLength { get; }

    private XlmRobertaTokenizer(
        UnigramModel model,
        Func<string, string> normalizer,
        List<Func<string, List<string>>> preTokenizerStages,
        List<AddedTokenSpec> addedTokens,
        int bosId,
        int eosId,
        int maxSequenceLength)
    {
        _model = model;
        _normalizer = normalizer;
        _preTokenizerStages = preTokenizerStages;
        _addedTokens = addedTokens;
        _bosId = bosId;
        _eosId = eosId;
        MaxSequenceLength = maxSequenceLength;
    }

    /// <summary>
    /// Loads the tokenizer from a `tokenizer.json` file. When
    /// <paramref name="tokenizerConfigPath"/> is given, `model_max_length`
    /// from it overrides <see cref="DefaultMaxSequenceLength"/>.
    /// </summary>
    public static XlmRobertaTokenizer Load(string tokenizerJsonPath, string? tokenizerConfigPath = null)
    {
        ArgumentNullException.ThrowIfNull(tokenizerJsonPath);

        var maxSequenceLength = DefaultMaxSequenceLength;
        if (tokenizerConfigPath is not null)
        {
            using var configDoc = JsonDocument.Parse(File.OpenRead(tokenizerConfigPath));
            if (configDoc.RootElement.TryGetProperty("model_max_length", out var maxLen)
                && maxLen.TryGetInt32(out var declared))
            {
                maxSequenceLength = declared;
            }
        }

        if (maxSequenceLength < 3)
        {
            throw new InvalidDataException(
                $"model_max_length ({maxSequenceLength}) is too small for the template special tokens.");
        }

        using var doc = JsonDocument.Parse(File.OpenRead(tokenizerJsonPath));
        var root = doc.RootElement;

        var model = ParseModel(root.GetProperty("model"));
        var normalizer = root.TryGetProperty("normalizer", out var normalizerNode)
            ? ParseNormalizer(normalizerNode)
            : static s => s;
        var preTokenizerStages = new List<Func<string, List<string>>>();
        if (root.TryGetProperty("pre_tokenizer", out var preTokenizerNode))
        {
            ParsePreTokenizer(preTokenizerNode, preTokenizerStages);
        }

        var addedTokens = ParseAddedTokens(root.GetProperty("added_tokens"));
        var (bosId, eosId) = ParseTemplate(root.GetProperty("post_processor"));

        return new XlmRobertaTokenizer(
            model, normalizer, preTokenizerStages, addedTokens, bosId, eosId, maxSequenceLength);
    }

    /// <inheritdoc />
    public IReadOnlyList<int> Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var ids = new List<int>();

        foreach (var split in ExtractAddedTokens(text))
        {
            if (split.TokenId is int addedTokenId)
            {
                ids.Add(addedTokenId);
                continue;
            }

            // Step 2 of extract_and_normalize: normalize each text split
            // individually, dropping splits that normalize to empty.
            var normalized = _normalizer(split.Text);
            if (normalized.Length == 0)
            {
                continue;
            }

            // Pre-tokenization: every stage maps each piece to 0..n pieces;
            // empty pieces are dropped after each stage (PreTokenizedString::split).
            var pieces = new List<string> { normalized };
            foreach (var stage in _preTokenizerStages)
            {
                var next = new List<string>(pieces.Count);
                foreach (var piece in pieces)
                {
                    foreach (var part in stage(piece))
                    {
                        if (part.Length > 0)
                        {
                            next.Add(part);
                        }
                    }
                }

                pieces = next;
                if (pieces.Count == 0)
                {
                    break;
                }
            }

            // Unigram segmentation per piece, then piece -> id.
            foreach (var piece in pieces)
            {
                foreach (var segment in _model.Encode(piece))
                {
                    ids.Add(_model.PieceToId(segment));
                }
            }
        }

        // Truncation: keep the first pieces that fit alongside the two
        // template special tokens.
        var budget = MaxSequenceLength - 2;
        if (ids.Count > budget)
        {
            ids.RemoveRange(budget, ids.Count - budget);
        }

        var result = new int[ids.Count + 2];
        result[0] = _bosId;
        ids.CopyTo(0, result, 1, ids.Count);
        result[^1] = _eosId;
        return result;
    }

    /// <summary>
    /// Unicode White_Space property over the BMP — the set behind Rust's
    /// `char::is_whitespace` and the regex crate's `\s`. Non-BMP White_Space
    /// characters (a sparse handful, e.g. U+101FD) count as non-whitespace:
    /// documented deviation.
    /// </summary>
    private static bool IsWhitespace(char c) =>
        c is (>= '\u0009' and <= '\u000D')
            or '\u0020'
            or '\u0085'
            or '\u00A0'
            or '\u1680'
            or (>= '\u2000' and <= '\u200A')
            or '\u2028'
            or '\u2029'
            or '\u202F'
            or '\u205F'
            or '\u3000';

    private readonly record struct Split(string Text, int? TokenId);

    private sealed record AddedTokenSpec(int Id, string Content, bool SingleWord, bool LStrip, bool RStrip);

    /// <summary>
    /// Step 1 of `AddedVocabulary::extract_and_normalize`: greedy
    /// leftmost-longest literal scan over the added-token contents
    /// (equivalent to the Aho-Corasick LeftmostLongest matching set for a
    /// literal token set), with the `single_word` / `lstrip` / `rstrip`
    /// flags of `find_matches`. Empty text yields no splits (Rust returns a
    /// single empty gap, dropped by the empty filter).
    /// </summary>
    private List<Split> ExtractAddedTokens(string text)
    {
        var splits = new List<Split>();
        if (text.Length == 0)
        {
            return splits;
        }

        var startOffset = 0;
        var pos = 0;
        while (pos < text.Length)
        {
            // Leftmost position with any match; longest token wins there.
            AddedTokenSpec? matched = null;
            var matchStart = -1;
            for (var p = pos; p < text.Length && matched is null; p++)
            {
                foreach (var token in _addedTokens)
                {
                    if (text.AsSpan(p).StartsWith(token.Content))
                    {
                        matched = token;
                        matchStart = p;
                        break;
                    }
                }
            }

            if (matched is null)
            {
                break; // no further matches; the tail becomes a gap below
            }

            var start = matchStart;
            var stop = matchStart + matched.Content.Length;

            if (matched.SingleWord)
            {
                var startSpace = start == 0 || EndsWithWord.IsMatch(text[..start]);
                var stopSpace = stop == text.Length || StartsWithWord.IsMatch(text[stop..]);
                if (!stopSpace || !startSpace)
                {
                    pos = stop; // discard: the region stays ordinary text
                    continue;
                }
            }

            if (matched.LStrip)
            {
                // Rust: space_leftmost_at_end(sentence[..start]), clamped so
                // already-consumed spaces are not re-matched.
                while (start > startOffset && IsWhitespace(text[start - 1]))
                {
                    start--;
                }
            }

            if (matched.RStrip)
            {
                // Rust: space_rightmost_at_start(sentence[stop..]).
                while (stop < text.Length && IsWhitespace(text[stop]))
                {
                    stop++;
                }
            }

            if (startOffset < start)
            {
                splits.Add(new Split(text[startOffset..start], null));
            }

            splits.Add(new Split(text[start..stop], matched.Id));
            startOffset = stop;
            pos = stop;
        }

        if (startOffset < text.Length)
        {
            splits.Add(new Split(text[startOffset..], null));
        }

        return splits;
    }

    /// <summary>
    /// `NormalizedString::split` with the `MergedWithNext` rule for a single
    /// character delimiter: each delimiter merges with the non-empty part
    /// that follows it; a delimiter followed by nothing (or another
    /// delimiter) stands alone; a non-empty part before the first delimiter
    /// stays on its own. Equivalent to the Rust reverse-fold over the
    /// pattern segments (verified against the crate's metaspace tests).
    /// </summary>
    private static List<string> SplitMergedWithNext(string s, char delimiter)
    {
        var result = new List<string>();
        var pos = 0;
        while (true)
        {
            var idx = s.IndexOf(delimiter, pos);
            if (idx < 0)
            {
                if (pos < s.Length)
                {
                    result.Add(s[pos..]);
                }

                break;
            }

            if (idx > pos)
            {
                result.Add(s[pos..idx]); // non-match part before the delimiter
            }

            var next = s.IndexOf(delimiter, idx + 1);
            if (next < 0)
            {
                // Last delimiter: merge with the trailing part, or stand alone.
                result.Add(idx + 1 < s.Length ? s[idx..] : delimiter.ToString());
                pos = s.Length;
            }
            else if (next > idx + 1)
            {
                result.Add(s[idx..next]); // delimiter + following part
                pos = next;
            }
            else
            {
                result.Add(delimiter.ToString()); // adjacent delimiter: standalone
                pos = next;
            }
        }

        return result;
    }

    /// <summary>
    /// `WhitespaceSplit`: split on <see cref="IsWhitespace"/> with the
    /// `Removed` behavior — the non-whitespace runs, in order.
    /// </summary>
    private static List<string> SplitRemovedByWhitespace(string s)
    {
        var result = new List<string>();
        var start = -1;
        for (var i = 0; i < s.Length; i++)
        {
            if (IsWhitespace(s[i]))
            {
                if (start >= 0)
                {
                    result.Add(s[start..i]);
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
        }

        if (start >= 0)
        {
            result.Add(s[start..]);
        }

        return result;
    }

    // ---- tokenizer.json parsing ----

    private static UnigramModel ParseModel(JsonElement model)
    {
        RequireType(model, "Unigram");
        if (model.TryGetProperty("byte_fallback", out var byteFallback) && byteFallback.GetBoolean())
        {
            throw new NotSupportedException("Unigram models with byte_fallback are not supported.");
        }

        var unkId = model.GetProperty("unk_id").GetInt32();
        var vocabElement = model.GetProperty("vocab");
        var length = vocabElement.GetArrayLength();
        var pieces = new string[length];
        var scores = new double[length];
        var i = 0;
        foreach (var entry in vocabElement.EnumerateArray())
        {
            pieces[i] = entry[0].GetString()
                ?? throw new InvalidDataException("Vocab entry without a piece string.");
            scores[i] = entry[1].GetDouble();
            i++;
        }

        return new UnigramModel(pieces, scores, unkId);
    }

    private static Func<string, string> ParseNormalizer(JsonElement node)
    {
        var type = RequireType(node);
        switch (type)
        {
            case "Precompiled":
                var charsmap = PrecompiledCharsmap.FromBase64(
                    node.GetProperty("precompiled_charsmap").GetString()
                        ?? throw new InvalidDataException("Precompiled normalizer without charsmap."));
                return charsmap.Normalize;

            case "Replace":
                var pattern = node.GetProperty("pattern");
                string regexPattern;
                if (pattern.TryGetProperty("String", out var literal))
                {
                    regexPattern = Regex.Escape(literal.GetString()
                        ?? throw new InvalidDataException("Replace pattern String is null."));
                }
                else if (pattern.TryGetProperty("Regex", out var regex))
                {
                    regexPattern = regex.GetString()
                        ?? throw new InvalidDataException("Replace pattern Regex is null.");
                }
                else
                {
                    throw new InvalidDataException("Replace pattern must be String or Regex.");
                }

                var compiled = new Regex(regexPattern, RegexOptions.CultureInvariant);
                var content = node.GetProperty("content").GetString()
                    ?? throw new InvalidDataException("Replace normalizer without content.");
                // MatchEvaluator keeps the replacement literal (no `$` group
                // references), matching the Rust replace_all semantics.
                return s => compiled.Replace(s, _ => content);

            case "Sequence":
                Func<string, string> chain = static s => s;
                foreach (var child in node.GetProperty("normalizers").EnumerateArray())
                {
                    var inner = ParseNormalizer(child);
                    var outer = chain;
                    chain = s => inner(outer(s));
                }

                return chain;

            default:
                throw new NotSupportedException($"Unsupported normalizer type '{type}'.");
        }
    }

    /// <summary>
    /// Appends one stage per pre-tokenizer to <paramref name="stages"/>;
    /// `Sequence` nodes flatten into their children, in order.
    /// </summary>
    private static void ParsePreTokenizer(JsonElement node, List<Func<string, List<string>>> stages)
    {
        var type = RequireType(node);
        switch (type)
        {
            case "Metaspace":
                stages.Add(ParseMetaspace(node));
                break;

            case "WhitespaceSplit":
                stages.Add(SplitRemovedByWhitespace);
                break;

            case "Sequence":
                foreach (var child in node.GetProperty("pretokenizers").EnumerateArray())
                {
                    ParsePreTokenizer(child, stages);
                }

                break;

            default:
                throw new NotSupportedException($"Unsupported pre-tokenizer type '{type}'.");
        }
    }

    private static Func<string, List<string>> ParseMetaspace(JsonElement node)
    {
        var replacementText = node.GetProperty("replacement").GetString()
            ?? throw new InvalidDataException("Metaspace without replacement.");
        var runes = replacementText.EnumerateRunes().ToArray();
        if (runes.Length != 1)
        {
            throw new InvalidDataException("Metaspace replacement must be a single character.");
        }

        if (runes[0].Value > 0xFFFF)
        {
            throw new NotSupportedException(
                "Metaspace replacements outside the BMP are not supported "
                + "(the split delimiter is handled as a UTF-16 char).");
        }

        var replacementChar = (char)runes[0].Value;
        var replacement = runes[0].ToString();

        var scheme = node.TryGetProperty("prepend_scheme", out var schemeNode)
            ? schemeNode.GetString() ?? "always"
            : "always";
        var addPrefixSpace = node.TryGetProperty("add_prefix_space", out var aps)
            ? aps.GetBoolean()
            : (bool?)null;
        if (addPrefixSpace == false && scheme != "never")
        {
            throw new InvalidDataException("add_prefix_space does not match declared prepend_scheme");
        }

        if (addPrefixSpace == false)
        {
            scheme = "never";
        }

        if (scheme == "first")
        {
            throw new NotSupportedException(
                "prepend_scheme 'first' requires offset tracking, which this port does not implement.");
        }

        var splitEnabled = !node.TryGetProperty("split", out var splitNode) || splitNode.GetBoolean();
        var always = scheme == "always";

        return piece =>
        {
            // replace(' ' -> str_rep), then prepend per scheme, then split.
            var s = piece.Replace(" ", replacement);
            if (always && !s.StartsWith(replacement, StringComparison.Ordinal))
            {
                s = replacement + s;
            }

            return splitEnabled
                ? SplitMergedWithNext(s, replacementChar)
                : new List<string> { s };
        };
    }

    private static List<AddedTokenSpec> ParseAddedTokens(JsonElement addedTokens)
    {
        var specs = new List<AddedTokenSpec>();
        foreach (var element in addedTokens.EnumerateArray())
        {
            if (element.TryGetProperty("normalized", out var normalized) && normalized.GetBoolean())
            {
                throw new NotSupportedException(
                    "Added tokens with normalized=true are not supported "
                    + "(they require the split_normalized_trie extraction path).");
            }

            var content = element.GetProperty("content").GetString()
                ?? throw new InvalidDataException("Added token without content.");
            if (content.Length == 0)
            {
                throw new InvalidDataException("Added token content is empty.");
            }

            specs.Add(new AddedTokenSpec(
                element.GetProperty("id").GetInt32(),
                content,
                element.TryGetProperty("single_word", out var sw) && sw.GetBoolean(),
                element.TryGetProperty("lstrip", out var ls) && ls.GetBoolean(),
                element.TryGetProperty("rstrip", out var rs) && rs.GetBoolean()));
        }

        // Longest-first so the greedy scan picks the longest match at each
        // position; ordinal tie-break keeps the result deterministic.
        specs.Sort((a, b) =>
        {
            var byLength = b.Content.Length.CompareTo(a.Content.Length);
            return byLength != 0 ? byLength : string.CompareOrdinal(a.Content, b.Content);
        });
        return specs;
    }

    /// <summary>
    /// Parses the `TemplateProcessing` single-sequence template, expected to
    /// be exactly `[SpecialToken, Sequence "A", SpecialToken]`; returns the
    /// (bos, eos) ids resolved through the `special_tokens` map.
    /// </summary>
    private static (int BosId, int EosId) ParseTemplate(JsonElement postProcessor)
    {
        RequireType(postProcessor, "TemplateProcessing");

        var specialTokenIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var property in postProcessor.GetProperty("special_tokens").EnumerateObject())
        {
            var ids = property.Value.GetProperty("ids").EnumerateArray()
                .Select(e => e.GetInt32())
                .ToArray();
            if (ids.Length != 1)
            {
                throw new InvalidDataException(
                    $"Special token '{property.Name}' does not have exactly one id.");
            }

            specialTokenIds[property.Name] = ids[0];
        }

        var single = postProcessor.GetProperty("single");
        if (single.GetArrayLength() != 3
            || !single[0].TryGetProperty("SpecialToken", out var first)
            || !single[1].TryGetProperty("Sequence", out var sequence)
            || !single[2].TryGetProperty("SpecialToken", out var last)
            || sequence.GetProperty("id").GetString() != "A")
        {
            throw new NotSupportedException(
                "Only the single template [SpecialToken, Sequence A, SpecialToken] is supported.");
        }

        var bosId = ResolveSpecialTokenId(specialTokenIds, first.GetProperty("id").GetString());
        var eosId = ResolveSpecialTokenId(specialTokenIds, last.GetProperty("id").GetString());
        return (bosId, eosId);
    }

    private static int ResolveSpecialTokenId(Dictionary<string, int> map, string? name)
        => map.TryGetValue(name ?? throw new InvalidDataException("SpecialToken without id."), out var id)
            ? id
            : throw new InvalidDataException($"Special token '{name}' is missing from special_tokens.");

    private static string RequireType(JsonElement node, string? expected = null)
    {
        if (!node.TryGetProperty("type", out var type))
        {
            throw new InvalidDataException("Pipeline node without a 'type' field.");
        }

        var value = type.GetString()
            ?? throw new InvalidDataException("Pipeline node 'type' is not a string.");
        if (expected is not null && value != expected)
        {
            throw new NotSupportedException($"Expected a '{expected}' node but found '{value}'.");
        }

        return value;
    }
}
