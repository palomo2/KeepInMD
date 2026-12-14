using System.Text;
using System.Text.RegularExpressions;
using KeepInMD.Domain;

namespace KeepInMD.Storage;

/// <summary>
/// Heading-aware chunker for note bodies (schema doc §3, brief §8.3):
/// H2/H3 headings open new chunks and define <c>heading_path</c>
/// ("H2 &gt; H3"), fenced code blocks are atomic (never split, even when
/// oversized), paragraphs are the splitting unit, and up to
/// <see cref="ChunkingOptions.OverlapTokens"/> trailing paragraph tokens are
/// carried into the next chunk. Token counts use a words × factor heuristic
/// until the ONNX model and its tokenizer are fixed (brief §8.3).
/// </summary>
public static class Chunker
{
    private static readonly Regex HeadingPattern = new(
        @"^(#{1,6})\s+(.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<DocumentChunk> Chunk(string body, ChunkingOptions? options = null)
    {
        options ??= ChunkingOptions.Default;
        var units = SplitIntoUnits(body);
        var chunks = new List<DocumentChunk>();

        var current = new ChunkBuilder();
        var overlap = new List<string>();
        string? currentH2 = null;
        string? currentH3 = null;

        foreach (var unit in units)
        {
            if (unit.Kind == UnitKind.Heading)
            {
                // A heading closes the previous section's chunk and opens a new one.
                Finish(current, chunks, options);
                overlap.Clear();
                if (unit.Level == 2)
                {
                    currentH2 = unit.HeadingText;
                    currentH3 = null;
                }
                else
                {
                    currentH3 = unit.HeadingText;
                }

                current.HeadingPath = BuildHeadingPath(currentH2, currentH3);
                current.Add(unit.Line!, null, options);
                continue;
            }

            var tokens = EstimateTokens(unit.Text, options);

            // Oversized atomic units (code blocks, long paragraphs) get their
            // own chunk — they are never split and never receive overlap.
            if (tokens > options.TargetTokens)
            {
                Finish(current, chunks, options);
                overlap.Clear();
                current.Add(unit.Text, unit, options);
                continue;
            }

            if (!current.IsEmpty && current.Tokens + tokens > options.TargetTokens)
            {
                // Select the overlap BEFORE Finish: Finish resets the builder,
                // and the overlap is drawn from the units just closed.
                overlap = SelectOverlap(current.Units, options);
                Finish(current, chunks, options); // HeadingPath persists: same section after overflow
                foreach (var line in overlap)
                {
                    current.Add(line, null, options);
                }

                overlap.Clear();
            }
            else if (current.IsEmpty && overlap.Count > 0)
            {
                foreach (var line in overlap)
                {
                    current.Add(line, null, options);
                }

                overlap.Clear();
            }

            current.Add(unit.Text, unit, options);
        }

        Finish(current, chunks, options);
        return chunks;
    }

    /// <summary>Heuristic token estimate: word count × factor (brief §8.3 placeholder).</summary>
    public static int EstimateTokens(string text, ChunkingOptions? options = null)
    {
        options ??= ChunkingOptions.Default;
        var words = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                words++;
            }
        }

        return (int)Math.Ceiling(words * options.WordsToTokensFactor);
    }

    // ---------- unit splitting ----------

    private enum UnitKind
    {
        Paragraph,
        Code,
        Heading,
    }

    private sealed record Unit(UnitKind Kind, string Text)
    {
        /// <summary>Raw heading line (headings only).</summary>
        public string? Line { get; init; }

        /// <summary>Heading level, 2 or 3 (headings only).</summary>
        public int Level { get; init; }

        /// <summary>Heading text without the '#' markers (headings only).</summary>
        public string? HeadingText { get; init; }
    }

    private static List<Unit> SplitIntoUnits(string body)
    {
        var units = new List<Unit>();
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count > 0)
            {
                units.Add(new Unit(UnitKind.Paragraph, string.Join("\n", paragraph)));
                paragraph.Clear();
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            var fence = GetFenceDelimiter(line);
            if (fence is not null)
            {
                FlushParagraph();
                var code = new StringBuilder();
                code.Append(line).Append('\n');
                i++;
                while (i < lines.Length)
                {
                    var currentLine = lines[i];
                    code.Append(currentLine).Append('\n');
                    var closer = GetFenceDelimiter(currentLine);
                    var closesFence = closer is not null &&
                                      closer.Value.Character == fence.Value.Character &&
                                      closer.Value.Length >= fence.Value.Length;
                    i++;
                    if (closesFence)
                    {
                        break;
                    }
                }

                i--; // the for-loop increment lands on the first line after the fence
                units.Add(new Unit(UnitKind.Code, code.ToString().TrimEnd('\n')));
                continue;
            }

            var heading = HeadingPattern.Match(line);
            if (heading.Success && heading.Groups[1].Length is 2 or 3)
            {
                FlushParagraph();
                units.Add(new Unit(UnitKind.Heading, line)
                {
                    Line = line,
                    Level = heading.Groups[1].Length,
                    HeadingText = heading.Groups[2].Value,
                });
                continue;
            }

            if (line.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            paragraph.Add(line);
        }

        FlushParagraph();
        return units;
    }

    /// <summary>Recognizes a fence line: 3+ backticks or tildes (optionally with info string).</summary>
    private static (char Character, int Length)? GetFenceDelimiter(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
        {
            return null;
        }

        var length = 0;
        while (length < trimmed.Length && trimmed[length] == trimmed[0])
        {
            length++;
        }

        return (trimmed[0], length);
    }

    // ---------- chunk assembly ----------

    private static string BuildHeadingPath(string? h2, string? h3) =>
        h2 is null
            ? h3 ?? ""
            : h3 is null
                ? h2
                : h2 + " > " + h3;

    private sealed class ChunkBuilder
    {
        private readonly List<string> _lines = [];
        private readonly List<Unit> _units = [];

        public string HeadingPath { get; set; } = "";

        public int Tokens { get; private set; }

        public bool IsEmpty => _lines.Count == 0;

        public IReadOnlyList<Unit> Units => _units;

        public void Add(string line, Unit? unit, ChunkingOptions options)
        {
            _lines.Add(line);
            if (unit is not null)
            {
                _units.Add(unit);
            }

            Tokens += EstimateTokens(line, options);
        }

        public void Reset()
        {
            _lines.Clear();
            _units.Clear();
            Tokens = 0;
        }

        public string Content => string.Join("\n", _lines).TrimEnd();
    }

    private static void Finish(ChunkBuilder builder, List<DocumentChunk> chunks, ChunkingOptions options)
    {
        if (builder.IsEmpty)
        {
            return;
        }

        var content = builder.Content;
        if (content.Length > 0)
        {
            chunks.Add(new DocumentChunk
            {
                Ordinal = chunks.Count,
                HeadingPath = builder.HeadingPath,
                Content = content,
                TokenEstimate = EstimateTokens(content, options),
            });
        }

        builder.Reset();
    }

    /// <summary>
    /// Trailing paragraph tokens (≤ overlap budget) from a finished chunk, in
    /// document order. Code blocks and headings are never overlapped.
    /// </summary>
    private static List<string> SelectOverlap(IReadOnlyList<Unit> units, ChunkingOptions options)
    {
        if (options.OverlapTokens <= 0)
        {
            return [];
        }

        var selected = new List<string>();
        var budget = options.OverlapTokens;
        for (var i = units.Count - 1; i >= 0; i--)
        {
            var unit = units[i];
            if (unit.Kind != UnitKind.Paragraph)
            {
                break;
            }

            var tokens = EstimateTokens(unit.Text, options);
            if (tokens > budget)
            {
                break;
            }

            budget -= tokens;
            selected.Insert(0, unit.Text);
        }

        return selected;
    }
}