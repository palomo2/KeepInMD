using System.Text.Json;
using Xunit;

namespace KeepInMD.Tests.Mcp;

/// <summary>
/// Tool-level behavior of the MCP surface (contracts §3): the eight
/// <c>memory_*</c> tools over a real server session and a real MCP client,
/// asserting listing/schemas/annotations, the full note lifecycle, the error
/// payloads (same codes and messages as the CLI <c>--json</c> output) and
/// the logging rules (stderr only, never note content or query text).
/// </summary>
public sealed class McpToolTests
{
    // ---------- listing / schemas / annotations ----------

    [Fact]
    public async Task Tools_Listed_WithExactSchemasAndAnnotations()
    {
        await using var h = await McpHarness.CreateAsync();
        var tools = await h.Client.ListToolsAsync();

        var names = tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            ["memory_create", "memory_delete", "memory_get", "memory_init", "memory_link", "memory_reindex", "memory_search", "memory_update"],
            names);

        var byName = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);

        // ReadOnly / destructive hints (contracts §3) — the SDK maps the
        // creation flags onto ProtocolTool.Annotations (probe-verified).
        Assert.True(byName["memory_search"].ProtocolTool.Annotations?.ReadOnlyHint ?? false);
        Assert.True(byName["memory_get"].ProtocolTool.Annotations?.ReadOnlyHint ?? false);
        Assert.True(byName["memory_delete"].ProtocolTool.Annotations?.DestructiveHint ?? false);
        Assert.False(byName["memory_create"].ProtocolTool.Annotations?.ReadOnlyHint ?? false);
        Assert.False(byName["memory_create"].ProtocolTool.Annotations?.DestructiveHint ?? false);

        // Exact contracts §3 schemas: required lists and enums verbatim.
        var create = byName["memory_create"].ProtocolTool;
        Assert.Equal(
            new[] { "contentMd", "docKey", "kind", "title" },
            RequiredOf(create.InputSchema));
        Assert.Contains("architecture", EnumOf(create.InputSchema, "kind"));
        Assert.Equal("^[a-z0-9]+(-[a-z0-9]+)*$", PatternOf(create.InputSchema, "docKey"));

        Assert.Equal(new[] { "docKey" }, RequiredOf(byName["memory_update"].ProtocolTool.InputSchema));
        Assert.Contains("superseded", EnumOf(byName["memory_update"].ProtocolTool.InputSchema, "mode"));

        var search = byName["memory_search"].ProtocolTool;
        Assert.Equal(new[] { "query" }, RequiredOf(search.InputSchema));
        Assert.Contains("active", EnumOf(search.InputSchema, "status"));
        Assert.Equal(50, MaximumOf(search.InputSchema, "topK"));

        Assert.Equal(new[] { "docKey" }, RequiredOf(byName["memory_get"].ProtocolTool.InputSchema));
        Assert.Equal(new[] { "sourceKey", "targetKey", "type" }, RequiredOf(byName["memory_link"].ProtocolTool.InputSchema));
        Assert.Equal(new[] { "docKey" }, RequiredOf(byName["memory_delete"].ProtocolTool.InputSchema));

        // All descriptions present (usage guidance for the calling agent).
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"tool '{tool.Name}' has no description");
        }
    }

    // ---------- init ----------

    [Fact]
    public async Task Init_Project_DefaultAndIdempotent()
    {
        await using var h = await McpHarness.CreateAsync();

        var first = await h.CallOkAsync("memory_init");
        Assert.False(first.GetProperty("alreadyInitialized").GetBoolean()); // first call initializes
        Assert.True(Directory.Exists(h.ProjectRoot));

        var second = await h.CallOkAsync("memory_init", new() { ["store"] = "project" });
        Assert.True(second.GetProperty("alreadyInitialized").GetBoolean());
        Assert.Equal(first.GetProperty("storeRoot").GetString(), second.GetProperty("storeRoot").GetString());
    }

    // ---------- create / get round trip ----------

    [Fact]
    public async Task Create_Then_Get_RoundTrip()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        var created = await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "dotnet-range-indexing",
            ["title"] = "Range indexing copies arrays",
            ["kind"] = "troubleshooting",
            ["summary"] = "bytes[i..] returns a copy on arrays",
            ["tags"] = new List<string> { "csharp", "gotcha" },
            ["contentMd"] = "# Range indexing\n\n`bytes[i..]` on an array returns a COPY: writes are lost.",
        });

        Assert.Equal("dotnet-range-indexing", created.GetProperty("docKey").GetString());
        Assert.Equal("project", created.GetProperty("store").GetString());
        Assert.False(string.IsNullOrWhiteSpace(created.GetProperty("filePath").GetString()));
        Assert.True(File.Exists(Path.Combine(h.ProjectRoot, created.GetProperty("filePath").GetString()!.Replace('/', Path.DirectorySeparatorChar))));

        var got = await h.CallOkAsync("memory_get", new() { ["docKey"] = "dotnet-range-indexing" });
        Assert.Equal("Range indexing copies arrays", got.GetProperty("title").GetString());
        Assert.Equal("troubleshooting", got.GetProperty("kind").GetString());
        Assert.Equal("active", got.GetProperty("status").GetString());
        Assert.Contains("COPY", got.GetProperty("content").GetString());
        Assert.Equal(
            new[] { "csharp", "gotcha" },
            got.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray());
        Assert.True(got.TryGetProperty("versions", out _) is false, "versions must be absent without allVersions");
    }

    [Fact]
    public async Task Create_WithRelations_Object_BindsNestedInput()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-a",
            ["title"] = "A",
            ["kind"] = "guides",
            ["contentMd"] = "A content",
        });

        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-b",
            ["title"] = "B",
            ["kind"] = "guides",
            ["contentMd"] = "B content",
            ["relations"] = new Dictionary<string, object?> { ["related"] = new List<string> { "note-a" } },
        });

        var got = await h.CallOkAsync("memory_get", new() { ["docKey"] = "note-b" });
        var related = got.GetProperty("relations").GetProperty("related").EnumerateArray().Select(t => t.GetString()).ToArray();
        Assert.Equal(["note-a"], related);
    }

    [Fact]
    public async Task Create_Conflict_CarriesExistingMetadata()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "dupe-key",
            ["title"] = "First",
            ["kind"] = "guides",
            ["contentMd"] = "first",
        });

        var error = await h.CallErrorAsync("memory_create", new()
        {
            ["docKey"] = "dupe-key",
            ["title"] = "Second",
            ["kind"] = "guides",
            ["contentMd"] = "second",
        });

        Assert.Equal("conflict", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("opId").GetString()));
        var existing = error.GetProperty("existing");
        Assert.Equal("dupe-key", existing.GetProperty("docKey").GetString());
        Assert.Equal("First", existing.GetProperty("title").GetString());
        Assert.Equal("active", existing.GetProperty("status").GetString());
    }

    // ---------- update ----------

    [Fact]
    public async Task Update_SupersededByDefault_ReturnsPreviousTitleAndImpacted()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-a",
            ["title"] = "Original title",
            ["kind"] = "guides",
            ["contentMd"] = "v1",
        });
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-b",
            ["title"] = "Watcher",
            ["kind"] = "guides",
            ["contentMd"] = "links to a",
            ["relations"] = new Dictionary<string, object?> { ["related"] = new List<string> { "note-a" } },
        });

        var updated = await h.CallOkAsync("memory_update", new()
        {
            ["docKey"] = "note-a",
            ["contentMd"] = "v2",
        });

        Assert.Equal("Original title", updated.GetProperty("previousTitle").GetString());
        Assert.Equal("active", updated.GetProperty("status").GetString());
        Assert.Contains("note-b", updated.GetProperty("impactedReferences").EnumerateArray().Select(t => t.GetString()));

        var versions = (await h.CallOkAsync("memory_get", new()
        {
            ["docKey"] = "note-a",
            ["allVersions"] = true,
        })).GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("status").GetString()).ToArray();
        Assert.Contains("active", versions);
        Assert.Contains("superseded", versions);
        Assert.Equal(2, versions.Length);
    }

    [Fact]
    public async Task Update_NoFieldsToChange_IsValidationError()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-a",
            ["title"] = "A",
            ["kind"] = "guides",
            ["contentMd"] = "content",
        });

        var error = await h.CallErrorAsync("memory_update", new() { ["docKey"] = "note-a" });
        Assert.Equal("validation", error.GetProperty("code").GetString());
    }

    // ---------- search ----------

    [Fact]
    public async Task Search_FindsNote_WithDefaultTopK()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "wal-journal",
            ["title"] = "SQLite WAL mode",
            ["kind"] = "architecture",
            ["summary"] = "write-ahead logging with busy_timeout",
            ["contentMd"] = "# WAL\n\nSQLite WAL allows concurrent readers while a writer commits.",
        });

        var result = await h.CallOkAsync("memory_search", new() { ["query"] = "SQLite WAL concurrent readers" });
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        var hit = result.GetProperty("hits")[0];
        Assert.Equal("wal-journal", hit.GetProperty("docKey").GetString());
        Assert.Equal("architecture", hit.GetProperty("kind").GetString());
        Assert.Equal("active", hit.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Search_TopK_ClampsToOne()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        for (var i = 0; i < 3; i++)
        {
            await h.CallOkAsync("memory_create", new()
            {
                ["docKey"] = $"note-{i}",
                ["title"] = $"Note {i}",
                ["kind"] = "guides",
                ["contentMd"] = $"shared vocabulary token-{i}",
            });
        }

        var result = await h.CallOkAsync("memory_search", new() { ["query"] = "shared vocabulary", ["topK"] = 1 });
        Assert.Equal(1, result.GetProperty("count").GetInt32());
    }

    // ---------- link / delete ----------

    [Fact]
    public async Task Link_Related_UpdatesRelations()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new() { ["docKey"] = "note-a", ["title"] = "A", ["kind"] = "guides", ["contentMd"] = "a" });
        await h.CallOkAsync("memory_create", new() { ["docKey"] = "note-b", ["title"] = "B", ["kind"] = "guides", ["contentMd"] = "b" });

        var linked = await h.CallOkAsync("memory_link", new()
        {
            ["sourceKey"] = "note-a",
            ["targetKey"] = "note-b",
            ["type"] = "related",
        });
        Assert.Equal(1, linked.GetProperty("relationsUpdated").GetInt32());

        var got = await h.CallOkAsync("memory_get", new() { ["docKey"] = "note-a" });
        Assert.Contains("note-b", got.GetProperty("relations").GetProperty("related").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task Delete_Soft_ArchivesAndReportsImpacted()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new() { ["docKey"] = "note-a", ["title"] = "A", ["kind"] = "guides", ["contentMd"] = "a" });
        var created = (await h.CallOkAsync("memory_get", new() { ["docKey"] = "note-a" })).GetProperty("filePath").GetString()!;
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-b",
            ["title"] = "B",
            ["kind"] = "guides",
            ["contentMd"] = "b",
            ["relations"] = new Dictionary<string, object?> { ["related"] = new List<string> { "note-a" } },
        });

        var deleted = await h.CallOkAsync("memory_delete", new() { ["docKey"] = "note-a" });
        Assert.Equal("soft", deleted.GetProperty("mode").GetString());
        Assert.Contains("note-b", deleted.GetProperty("impactedReferences").EnumerateArray().Select(t => t.GetString()));

        var activePath = Path.Combine(h.ProjectRoot, created.Replace('/', Path.DirectorySeparatorChar));
        Assert.False(File.Exists(activePath), "soft delete must remove the active file");
        Assert.True(Directory.Exists(Path.Combine(h.ProjectRoot, ".archive")));

        // Archived notes are excluded from default search (status=active filter).
        var search = await h.CallOkAsync("memory_search", new() { ["query"] = "note a" });
        Assert.DoesNotContain("note-a", search.GetProperty("hits").EnumerateArray().Select(x => x.GetProperty("docKey").GetString()));
    }

    [Fact]
    public async Task Delete_Hard_RemovesFileEntirely()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new() { ["docKey"] = "note-a", ["title"] = "A", ["kind"] = "guides", ["contentMd"] = "a" });
        var filePath = (await h.CallOkAsync("memory_get", new() { ["docKey"] = "note-a" })).GetProperty("filePath").GetString()!;

        var deleted = await h.CallOkAsync("memory_delete", new() { ["docKey"] = "note-a", ["hard"] = true });
        Assert.Equal("hard", deleted.GetProperty("mode").GetString());

        Assert.False(File.Exists(Path.Combine(h.ProjectRoot, filePath.Replace('/', Path.DirectorySeparatorChar))));
        var archive = Path.Combine(h.ProjectRoot, ".archive");
        Assert.False(Directory.Exists(archive) && Directory.EnumerateFiles(archive, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Get_NotFound_ReturnsErrorPayload()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        var error = await h.CallErrorAsync("memory_get", new() { ["docKey"] = "no-such-note" });
        Assert.Equal("not_found", error.GetProperty("code").GetString());
        Assert.Contains("no-such-note", error.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("opId").GetString()));
    }

    // ---------- reindex ----------

    [Fact]
    public async Task Reindex_AfterDbDeleted_RebuildsFromMarkdown()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-a",
            ["title"] = "A",
            ["kind"] = "guides",
            ["contentMd"] = "content that stays on disk",
        });

        File.Delete(Path.Combine(h.ProjectRoot, "memory.db"));

        var report = await h.CallOkAsync("memory_reindex");
        Assert.Equal(1, report.GetProperty("created").GetInt32());
        Assert.Equal(0, report.GetProperty("removed").GetInt32());

        // The rebuilt index serves the note again.
        var search = await h.CallOkAsync("memory_search", new() { ["query"] = "content stays on disk" });
        Assert.Equal(1, search.GetProperty("count").GetInt32());
    }

    // ---------- validation payloads (our shape, not the SDK's generic one) ----------

    [Theory]
    [InlineData("memory_create", null)]
    [InlineData("memory_update", new[] { "title" })]
    [InlineData("memory_get", null)]
    [InlineData("memory_link", new[] { "targetKey", "type" })]
    [InlineData("memory_delete", null)]
    public async Task Validation_MissingRequiredParam_OurPayload(string tool, string[]? present)
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "note-a",
            ["title"] = "A",
            ["kind"] = "guides",
            ["contentMd"] = "a",
        });

        var args = new Dictionary<string, object?>();
        if (present is not null)
        {
            foreach (var key in present)
            {
                args[key] = "note-a";
            }
        }

        var error = await h.CallErrorAsync(tool, args);
        Assert.Equal("validation", error.GetProperty("code").GetString());
        Assert.Contains("missing required parameter", error.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("opId").GetString()));
    }

    [Fact]
    public async Task Validation_UnknownStore_SameMessageAsCli()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        var error = await h.CallErrorAsync("memory_create", new()
        {
            ["docKey"] = "note-a",
            ["title"] = "A",
            ["kind"] = "guides",
            ["contentMd"] = "a",
            ["store"] = "bogus",
        });

        Assert.Equal("validation", error.GetProperty("code").GetString());
        Assert.Equal("'store' must be one of: project | global | both | auto (got 'bogus').", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Validation_BadEnumValue_SameMessageFormatAsCli()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        var error = await h.CallErrorAsync("memory_search", new() { ["query"] = "x", ["kind"] = "nope" });
        Assert.Equal("validation", error.GetProperty("code").GetString());
        Assert.Equal(
            "'kind' must be one of: architecture | troubleshooting | guides | sessions (got 'nope').",
            error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Validation_InvalidDocKey_IsValidationError()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        var error = await h.CallErrorAsync("memory_create", new()
        {
            ["docKey"] = "Not Valid",
            ["title"] = "A",
            ["kind"] = "guides",
            ["contentMd"] = "a",
        });
        Assert.Equal("validation", error.GetProperty("code").GetString());
    }

    // ---------- logging rules (contracts §1.4) ----------

    [Fact]
    public async Task Logs_GoToStderr_Only_AndNeverCarryContentOrQuery()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");
        await h.CallOkAsync("memory_create", new()
        {
            ["docKey"] = "secret-note",
            ["title"] = "T",
            ["kind"] = "guides",
            ["contentMd"] = "SENSITIVE-MCP-CREATION-MARKER-9f3",
        });
        await h.CallOkAsync("memory_search", new() { ["query"] = "SENSITIVE-MCP-QUERY-MARKER-7c1" });
        await h.CallOkAsync("memory_get", new() { ["docKey"] = "secret-note" });

        var logs = h.Stderr.ToString();

        // Operational trace present at the default level (information).
        Assert.Contains("memory_create start", logs);
        Assert.Contains("memory_create ok", logs);
        Assert.Contains("memory_search start", logs);
        Assert.Contains("querySha=", logs);

        // Never note content, never query text — not even hashed in full.
        Assert.DoesNotContain("SENSITIVE-MCP-CREATION-MARKER-9f3", logs);
        Assert.DoesNotContain("SENSITIVE-MCP-QUERY-MARKER-7c1", logs);

        // Per-call opId present in the trace.
        Assert.Matches("op=[0-9a-f]{8} memory_create ok", logs);
    }

    [Fact]
    public async Task Logs_FailedCall_CorrelatesOpIdWithPayload()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        var error = await h.CallErrorAsync("memory_get", new() { ["docKey"] = "missing-key" });
        var opId = error.GetProperty("opId").GetString()!;

        var logs = h.Stderr.ToString();
        Assert.Contains($"op={opId} memory_get failed", logs);
        Assert.Contains("code=not_found", logs);
    }

    // ---------- wrong-typed arguments (audit M9: accepted divergence) ----------

    [Fact]
    public async Task Validation_WrongTypedArgument_SdkGenericError_PinnedDivergence()
    {
        await using var h = await McpHarness.CreateAsync();
        await h.CallOkAsync("memory_init");

        // Audit M9, confirmed against SDK 2.4.1: argument-type binding happens
        // inside the SDK (AIFunction parameter binding) BEFORE the tool method
        // runs, so a wrong-typed value never reaches our manual validation and
        // the client gets the SDK's generic error instead of our
        // {code,message,opId} payload. Documented in McpTools as an accepted
        // divergence; this test pins the behavior so an SDK bump that changes
        // it (for better or worse) is caught.
        var wrongTypeTopK = await h.CallAsync("memory_search", new() { ["query"] = "x", ["topK"] = "abc" });
        Assert.True(wrongTypeTopK.IsError is true);
        Assert.Contains("An error occurred invoking", McpHarness.TextOf(wrongTypeTopK));
        Assert.DoesNotContain("opId", McpHarness.TextOf(wrongTypeTopK));

        var wrongTypeDocKey = await h.CallAsync("memory_get", new() { ["docKey"] = 123 });
        Assert.True(wrongTypeDocKey.IsError is true);
        Assert.Contains("An error occurred invoking", McpHarness.TextOf(wrongTypeDocKey));

        var wrongTypeTags = await h.CallAsync("memory_create", new()
        {
            ["docKey"] = "note-x",
            ["title"] = "X",
            ["kind"] = "guides",
            ["contentMd"] = "x",
            ["tags"] = "not-a-list",
        });
        Assert.True(wrongTypeTags.IsError is true);

        // What DOES work: numerically lossless JSON values bind to the
        // parameter type (10 serializes from double 10.0 and binds to int).
        var coerced = await h.CallAsync("memory_search", new() { ["query"] = "x", ["topK"] = 10.0 });
        Assert.True(coerced.IsError is not true, McpHarness.TextOf(coerced));
    }

    // ---------- schema helpers ----------

    private static string[] RequiredOf(JsonElement schema) =>
        schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(e => e.GetString()!).OrderBy(s => s, StringComparer.Ordinal).ToArray()
            : [];

    private static string[] EnumOf(JsonElement schema, string property) =>
        schema.GetProperty("properties").GetProperty(property).GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string? PatternOf(JsonElement schema, string property) =>
        schema.GetProperty("properties").GetProperty(property).TryGetProperty("pattern", out var pattern)
            ? pattern.GetString()
            : null;

    private static int MaximumOf(JsonElement schema, string property) =>
        schema.GetProperty("properties").GetProperty(property).GetProperty("maximum").GetInt32();
}