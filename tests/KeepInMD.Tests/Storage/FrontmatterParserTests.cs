using KeepInMD.Domain;
using KeepInMD.Storage;

namespace KeepInMD.Tests.Storage;

public class FrontmatterParserTests
{
    private static NoteFrontmatter Sample(
        string title = "Soluzione: query \"SQL\" — áéí",
        IReadOnlyList<string>? tags = null) => new()
    {
        DocKey = "sqlite-fts5-troubleshooting",
        Title = title,
        Kind = DocumentKind.Troubleshooting,
        Status = DocumentStatus.Active,
        Tags = tags ?? ["sqlite", "fts5", "con:corrente"],
        CreatedAt = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 12, 14, 11, 45, 30, TimeSpan.Zero),
        Relations = new NoteRelations
        {
            Supersedes = ["old-note"],
            SupersededBy = null,
            Related = ["schema-design", "search-hybrid"],
        },
        Assets = ["assets/2026-12_diagramma.png"],
        Summary = "Fix per MATCH su colonne con accenti.",
    };

    [Fact]
    public void RoundTripPreservesTrickyValues()
    {
        var frontmatter = Sample();
        var body = "## Soluzione\n\nTesto con `code` e áéí.\n";

        var serialized = FrontmatterParser.Serialize(frontmatter, body);
        var (parsed, parsedBody) = FrontmatterParser.Parse(serialized, "troubleshooting/x.md");

        Assert.Equal(frontmatter.DocKey, parsed.DocKey);
        Assert.Equal(frontmatter.Title, parsed.Title);
        Assert.Equal(frontmatter.Kind, parsed.Kind);
        Assert.Equal(frontmatter.Status, parsed.Status);
        Assert.Equal(frontmatter.Tags, parsed.Tags);
        Assert.Equal(frontmatter.CreatedAt, parsed.CreatedAt);
        Assert.Equal(frontmatter.UpdatedAt, parsed.UpdatedAt);
        Assert.Equal(frontmatter.Relations.Supersedes, parsed.Relations.Supersedes);
        Assert.Equal(frontmatter.Relations.Related, parsed.Relations.Related);
        Assert.Null(parsed.Relations.SupersededBy);
        Assert.Equal(frontmatter.Assets, parsed.Assets);
        Assert.Equal(frontmatter.Summary, parsed.Summary);
        Assert.Equal(body, parsedBody);
    }

    [Fact]
    public void SerializationIsDeterministic()
    {
        var frontmatter = Sample();
        var first = FrontmatterParser.Serialize(frontmatter, "body");
        var second = FrontmatterParser.Serialize(Sample(), "body");
        Assert.Equal(first, second);
    }

    [Fact]
    public void SerializationUsesTemplateKeyOrder()
    {
        var serialized = FrontmatterParser.Serialize(Sample(), "body");
        var lines = serialized.Split('\n');
        Assert.Equal("---", lines[0]);
        Assert.StartsWith("doc_key: ", lines[1]);
        Assert.StartsWith("title: ", lines[2]);
        Assert.StartsWith("kind: ", lines[3]);
        Assert.StartsWith("status: ", lines[4]);
        Assert.StartsWith("tags: ", lines[5]);
        Assert.StartsWith("created_at: ", lines[6]);
        Assert.StartsWith("updated_at: ", lines[7]);
        Assert.Equal("relations:", lines[8]);
        Assert.StartsWith("  supersedes: ", lines[9]);
        Assert.StartsWith("  superseded_by: ", lines[10]);
        Assert.StartsWith("  related: ", lines[11]);
        Assert.StartsWith("assets: ", lines[12]);
        Assert.StartsWith("summary: ", lines[13]);
        Assert.Equal("---", lines[14]);
    }

    [Fact]
    public void RoundTripNormalizesOffsetsToUtcSecondPrecision()
    {
        var frontmatter = Sample() with
        {
            CreatedAt = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.FromHours(2)),
        };
        var serialized = FrontmatterParser.Serialize(frontmatter, "body");
        var (parsed, _) = FrontmatterParser.Parse(serialized);

        // 10:30+02:00 == 08:30Z; serialization truncates to seconds.
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 8, 30, 0, TimeSpan.Zero), parsed.CreatedAt);
        Assert.Contains("created_at: \"2026-12-14T08:30:00Z\"", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseRejectsMissingOpeningDelimiter()
    {
        var ex = Assert.Throws<FrontmatterException>(
            () => FrontmatterParser.Parse("title: x\n---\nbody\n---\n", "a.md"));
        Assert.Equal("a.md", ex.FilePath);
    }

    [Fact]
    public void ParseRejectsMissingClosingDelimiter()
    {
        Assert.Throws<FrontmatterException>(
            () => FrontmatterParser.Parse("---\ndoc_key: x\n", "a.md"));
    }

    [Fact]
    public void ParseRejectsInvalidYaml()
    {
        Assert.Throws<FrontmatterException>(
            () => FrontmatterParser.Parse("---\nbroken: [unclosed\n---\nbody\n", "a.md"));
    }

    [Theory]
    [InlineData("kind", "weird")]
    [InlineData("status", "deleted")]
    public void ParseRejectsUnknownEnumValues(string field, string badValue)
    {
        var kindValue = field == "kind" ? badValue : "architecture";
        var statusValue = field == "status" ? badValue : "active";
        var yaml = $"""
            ---
            doc_key: "x"
            title: "X"
            kind: "{kindValue}"
            status: "{statusValue}"
            tags: []
            created_at: "2026-12-14T10:00:00Z"
            updated_at: "2026-12-14T10:00:00Z"
            ---
            body
            """;
        Assert.Throws<FrontmatterException>(() => FrontmatterParser.Parse(yaml, "a.md"));
    }

    [Fact]
    public void ParseRejectsInvalidDocKey()
    {
        var yaml = """
            ---
            doc_key: "Not A Slug"
            title: "X"
            kind: "guides"
            status: "active"
            tags: []
            created_at: "2026-12-14T10:00:00Z"
            updated_at: "2026-12-14T10:00:00Z"
            ---
            body
            """;
        var ex = Assert.Throws<FrontmatterException>(() => FrontmatterParser.Parse(yaml, "a.md"));
        Assert.Contains("invalid doc_key", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseRejectsEmptyTitle()
    {
        var yaml = """
            ---
            doc_key: "x"
            title: ""
            kind: "guides"
            status: "active"
            tags: []
            created_at: "2026-12-14T10:00:00Z"
            updated_at: "2026-12-14T10:00:00Z"
            ---
            body
            """;
        Assert.Throws<FrontmatterException>(() => FrontmatterParser.Parse(yaml, "a.md"));
    }

    [Fact]
    public void ParseIgnoresUnknownKeys()
    {
        var yaml = """
            ---
            doc_key: "x"
            title: "X"
            kind: "guides"
            status: "active"
            tags: []
            created_at: "2026-12-14T10:00:00Z"
            updated_at: "2026-12-14T10:00:00Z"
            custom_field: "ignored"
            ---
            body
            """;
        var (frontmatter, _) = FrontmatterParser.Parse(yaml);
        Assert.Equal("x", frontmatter.DocKey);
    }

    [Fact]
    public void SerializeRejectsInvalidDocKeyAndEmptyTitle()
    {
        Assert.Throws<KeepInMdException>(
            () => FrontmatterParser.Serialize(Sample() with { DocKey = "Bad" }, "body"));
        Assert.Throws<KeepInMdException>(
            () => FrontmatterParser.Serialize(Sample() with { Title = "  " }, "body"));
    }

    [Fact]
    public void ParseStripsBomAndNormalizesCrlf()
    {
        var serialized = FrontmatterParser.Serialize(Sample(), "body line\nsecond\n");
        var withBom = "\uFEFF" + serialized.Replace("\n", "\r\n");
        var (frontmatter, body) = FrontmatterParser.Parse(withBom);
        Assert.Equal("sqlite-fts5-troubleshooting", frontmatter.DocKey);
        // Parsing canonicalizes line endings to LF; RawBytes keeps the original.
        Assert.Equal("body line\nsecond\n", body);
    }
}