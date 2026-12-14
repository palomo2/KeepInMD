using KeepInMD.Domain;

namespace KeepInMD.Tests.Cli;

/// <summary>
/// CLI-layer tests over the REAL command graph (System.CommandLine + the real
/// MemoryService over real stores); only the embedding service is the
/// deterministic stand-in and the host I/O is captured. Asserts the contract
/// surface: exit codes (contracts §1.3), stdout payloads vs stderr logs
/// (§1.4), <c>--json</c> wire shapes (§4) and the never-log-content rule.
/// </summary>
public class CliAppTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private Task<int> InitAsync() => _h.RunAsync(["init"]);

    private async Task<int> CreateNoteAsync(
        string key,
        string body = "The billing service failed because the HTTP client timeout was too short; we raised it to sixty seconds.",
        string title = "Timeout fix",
        string kind = "troubleshooting")
    {
        var file = _h.WriteContentFile($"{key}.md", body);
        return await _h.RunAsync(["create", "--doc-key", key, "--title", title, "--kind", kind, "--content-file", file]);
    }

    // ---------- init ----------

    [Fact]
    public async Task Init_Project_Exit0_CreatesStoreFiles()
    {
        var exit = await InitAsync();

        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, "config.json")));
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, "INDEX.md")));
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, "memory.db")));
        Assert.Contains("initialized store", _h.Stdout.ToString());
    }

    [Fact]
    public async Task Init_Json_EmitsCamelCaseDto()
    {
        var exit = await _h.RunAsync(["init", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        var storeRoot = doc.RootElement.GetProperty("storeRoot").GetString();
        Assert.Equal(Path.GetFullPath(_h.ProjectRoot), Path.GetFullPath(storeRoot!));
        Assert.False(doc.RootElement.GetProperty("alreadyInitialized").GetBoolean());

        // Second init: idempotent, alreadyInitialized=true.
        exit = await _h.RunAsync(["init", "--json"]);
        Assert.Equal(0, exit);
        using var doc2 = _h.ParseStdoutJson();
        Assert.True(doc2.RootElement.GetProperty("alreadyInitialized").GetBoolean());
    }

    [Fact]
    public async Task Init_Global_WritesGlobalRoot()
    {
        var exit = await _h.RunAsync(["init", "--global", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        var storeRoot = doc.RootElement.GetProperty("storeRoot").GetString();
        Assert.Equal(Path.GetFullPath(_h.GlobalRoot), Path.GetFullPath(storeRoot!));
        Assert.True(File.Exists(Path.Combine(_h.GlobalRoot, "config.json")));
    }

    [Fact]
    public async Task Init_RootOverride_CreatesStoreAtGivenRoot()
    {
        var custom = Path.Combine(_h.TempPath, "custom-store");

        var exit = await _h.RunAsync(["init", "--root", custom]);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(custom, "config.json")));
    }

    // ---------- exit codes & surface basics ----------

    [Fact]
    public async Task Get_BeforeInit_Exit5_StoreNotInitialized()
    {
        var exit = await _h.RunAsync(["get", "nope", "--json"]);

        Assert.Equal((int)ErrorCode.StoreNotInitialized, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("store_not_initialized", doc.RootElement.GetProperty("code").GetString());
        Assert.Matches("^[0-9a-f]{8}$", doc.RootElement.GetProperty("opId").GetString());
        Assert.NotEmpty(doc.RootElement.GetProperty("message").GetString()!);
    }

    [Fact]
    public async Task Search_BeforeInit_Exit5()
    {
        var exit = await _h.RunAsync(["search", "anything"]);

        Assert.Equal((int)ErrorCode.StoreNotInitialized, exit);
    }

    [Fact]
    public async Task UnknownOption_Exit1_ParseError()
    {
        // System.CommandLine parse errors exit 1 with the message on stderr
        // (probe-confirmed); domain validation stays exit 4 (next test).
        var exit = await _h.RunAsync(["search", "--bogus", "x"]);

        Assert.Equal(1, exit);
        Assert.NotEmpty(_h.Stderr.ToString());
    }

    [Fact]
    public async Task Help_Exit0_ListsVerbs()
    {
        var exit = await _h.RunAsync(["--help"]);

        Assert.Equal(0, exit);
        var help = _h.Stdout.ToString();
        foreach (var verb in new[] { "init", "create", "update", "search", "get", "link", "delete", "reindex", "mcp" })
        {
            Assert.Contains(verb, help);
        }
    }

    [Fact]
    public async Task Version_Exit0_PrintsSemVer()
    {
        // SCL's auto --version reads the ENTRY assembly: keepinmd.exe in
        // production (0.1.0 via csproj <Version>), the test host under
        // `dotnet test` — assert the shape, not the value.
        var exit = await _h.RunAsync(["--version"]);

        Assert.Equal(0, exit);
        Assert.Matches(@"\d+\.\d+\.\d+", _h.Stdout.ToString());
    }

    // ---------- create ----------

    [Fact]
    public async Task Create_HappyPath_Exit0_HumanOutput_AndFileOnDisk()
    {
        await InitAsync();

        var exit = await CreateNoteAsync("acme-timeout");

        Assert.Equal(0, exit);
        var stdout = _h.Stdout.ToString();
        Assert.Contains("created acme-timeout", stdout);
        Assert.Contains("'project' store", stdout);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_h.ProjectRoot, "troubleshooting"), "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Create_Json_EmitsPayload_WithResolvedFilePath()
    {
        await InitAsync();
        var file = _h.WriteContentFile("body.md", "piped-free body with tags");

        var exit = await _h.RunAsync(
            ["create", "--doc-key", "acme-timeout", "--title", "Timeout fix", "--kind", "troubleshooting",
             "--summary", "one-liner", "--tags", "acme,timeout", "--content-file", file, "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("acme-timeout", doc.RootElement.GetProperty("docKey").GetString());
        Assert.Equal("project", doc.RootElement.GetProperty("store").GetString());
        var filePath = doc.RootElement.GetProperty("filePath").GetString();
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, filePath!)));
        Assert.True(doc.RootElement.TryGetProperty("createdAt", out _));
    }

    [Fact]
    public async Task Create_FromStdin_Exit0_UsesPipedContent()
    {
        await InitAsync();

        var exit = await _h.RunAsync(
            ["create", "--doc-key", "from-stdin", "--title", "Stdin note", "--kind", "guides",
             "--content-file", "-", "--json"],
            stdin: "body piped from stdin");

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        var filePath = doc.RootElement.GetProperty("filePath").GetString();
        Assert.Contains("body piped from stdin", await File.ReadAllTextAsync(Path.Combine(_h.ProjectRoot, filePath!)));
    }

    [Fact]
    public async Task Create_MissingContentFile_Exit4()
    {
        await InitAsync();

        var exit = await _h.RunAsync(["create", "--doc-key", "k", "--title", "t", "--kind", "guides"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    [Fact]
    public async Task Create_InvalidKind_Exit4_NotParseError1()
    {
        // Domain enums are parsed manually so bad values exit 4 (validation),
        // not 1 (System.CommandLine parse error).
        await InitAsync();
        var file = _h.WriteContentFile("b.md", "body");

        var exit = await _h.RunAsync(["create", "--doc-key", "k", "--title", "t", "--kind", "bogus", "--content-file", file]);

        Assert.Equal((int)ErrorCode.Validation, exit);
        Assert.Contains("--kind", _h.Stderr.ToString());
    }

    [Fact]
    public async Task Create_InvalidSlug_Exit4()
    {
        await InitAsync();
        var file = _h.WriteContentFile("b.md", "body");

        var exit = await _h.RunAsync(["create", "--doc-key", "Bad Slug!", "--title", "t", "--kind", "guides", "--content-file", file]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    [Fact]
    public async Task Create_Duplicate_Exit3_JsonErrorCarriesExistingMetadata()
    {
        await InitAsync();
        await CreateNoteAsync("acme-timeout", title: "First title");
        var file = _h.WriteContentFile("b2.md", "a different body");

        var exit = await _h.RunAsync(
            ["create", "--doc-key", "acme-timeout", "--title", "Second title", "--kind", "troubleshooting",
             "--content-file", file, "--json"]);

        Assert.Equal((int)ErrorCode.Conflict, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("conflict", doc.RootElement.GetProperty("code").GetString());
        var existing = doc.RootElement.GetProperty("existing");
        Assert.Equal("acme-timeout", existing.GetProperty("docKey").GetString());
        Assert.Equal("First title", existing.GetProperty("title").GetString());
        Assert.Matches("^[0-9a-f]{8}$", doc.RootElement.GetProperty("opId").GetString());
    }

    // ---------- search ----------

    [Fact]
    public async Task Search_FindsCreatedNote_HumanOutput()
    {
        await InitAsync();
        await CreateNoteAsync("acme-timeout");

        var exit = await _h.RunAsync(["search", "billing timeout"]);

        Assert.Equal(0, exit);
        Assert.Contains("acme-timeout", _h.Stdout.ToString());
    }

    [Fact]
    public async Task Search_Json_EmitsCountAndHits()
    {
        await InitAsync();
        await CreateNoteAsync("acme-timeout");

        var exit = await _h.RunAsync(["search", "billing timeout", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.True(doc.RootElement.GetProperty("count").GetInt32() >= 1);
        var hit = doc.RootElement.GetProperty("hits")[0];
        Assert.Equal("acme-timeout", hit.GetProperty("docKey").GetString());
        Assert.Equal("troubleshooting", hit.GetProperty("kind").GetString());
        Assert.Equal("active", hit.GetProperty("status").GetString());
        Assert.Equal("project", hit.GetProperty("store").GetString());
        Assert.True(hit.TryGetProperty("channelScores", out _));
    }

    [Fact]
    public async Task Search_NeverLogsQueryText_OnlyLengthAndHash()
    {
        await InitAsync();
        await CreateNoteAsync("acme-timeout");

        // Distinctive query text: it must appear in NO log line, even at
        // debug level (contracts §1.4).
        var exit = await _h.RunAsync(["search", "zebrastreasure-quokka", "--verbose"]);

        Assert.Equal(0, exit);
        var stderr = _h.Stderr.ToString();
        Assert.DoesNotContain("zebrastreasure-quokka", stderr);
        Assert.Contains("queryLength=", stderr);
        Assert.Contains("querySha=", stderr);
    }

    [Fact]
    public async Task Search_InvalidStatus_Exit4()
    {
        await InitAsync();

        var exit = await _h.RunAsync(["search", "x", "--status", "bogus"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    [Fact]
    public async Task Search_MissingModelFiles_FailFast_Exit4()
    {
        // No embedding override: the real ONNX path pre-validates model files
        // before touching the store (cheap existence checks only).
        using var h = new CliHarness(withEmbeddingOverride: false);
        var emptyModels = Path.Combine(h.TempPath, "empty-models");
        Directory.CreateDirectory(emptyModels);

        var exit = await h.RunAsync(["search", "x", "--models-dir", emptyModels, "--json"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
        Assert.Contains("not found", h.Stdout.ToString());
    }

    // ---------- get ----------

    [Fact]
    public async Task Get_Exit0_PrintsMetadataAndContent()
    {
        await InitAsync();
        await CreateNoteAsync("acme-timeout", body: "unique body content here", title: "Timeout fix");

        var exit = await _h.RunAsync(["get", "acme-timeout"]);

        Assert.Equal(0, exit);
        var stdout = _h.Stdout.ToString();
        Assert.Contains("doc_key: acme-timeout", stdout);
        Assert.Contains("Timeout fix", stdout);
        Assert.Contains("unique body content here", stdout);
    }

    [Fact]
    public async Task Get_Json_EmitsContentAndRelations()
    {
        await InitAsync();
        await CreateNoteAsync("acme-timeout");

        var exit = await _h.RunAsync(["get", "acme-timeout", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal(
            "The billing service failed because the HTTP client timeout was too short; we raised it to sixty seconds.",
            doc.RootElement.GetProperty("content").GetString());
        Assert.Equal("troubleshooting", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("active", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("relations").TryGetProperty("related", out _));
    }

    [Fact]
    public async Task Get_MissingKey_Exit2_NotFound()
    {
        await InitAsync();

        var exit = await _h.RunAsync(["get", "ghost-note", "--json"]);

        Assert.Equal((int)ErrorCode.NotFound, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("not_found", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Get_AllVersions_AfterSupersededUpdate_ListsVersions()
    {
        await InitAsync();
        await CreateNoteAsync("k", body: "version one body");
        var file2 = _h.WriteContentFile("v2.md", "version two body");
        await _h.RunAsync(["update", "k", "--title", "v2 title", "--content-file", file2]);

        var exit = await _h.RunAsync(["get", "k", "--all-versions", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        var versions = doc.RootElement.GetProperty("versions");
        Assert.True(versions.GetArrayLength() >= 2);
        Assert.Equal("active", versions[0].GetProperty("status").GetString());
    }

    // ---------- update ----------

    [Fact]
    public async Task Update_Title_Exit0_PreviousTitleInResult()
    {
        await InitAsync();
        await CreateNoteAsync("k", title: "Old title");

        var exit = await _h.RunAsync(["update", "k", "--title", "New title", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("Old title", doc.RootElement.GetProperty("previousTitle").GetString());
        Assert.Equal("active", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.TryGetProperty("impactedReferences", out _));
    }

    [Fact]
    public async Task Update_NoFields_Exit4()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["update", "k"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    [Fact]
    public async Task Update_InvalidMode_Exit4()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["update", "k", "--title", "x", "--mode", "bogus"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    // ---------- link ----------

    [Fact]
    public async Task Link_Related_Exit0_JsonPayload()
    {
        await InitAsync();
        await CreateNoteAsync("a");
        await CreateNoteAsync("b");

        var exit = await _h.RunAsync(["link", "a", "b", "--type", "related", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("a", doc.RootElement.GetProperty("sourceKey").GetString());
        Assert.Equal("b", doc.RootElement.GetProperty("targetKey").GetString());
        Assert.Equal("related", doc.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Link_Self_Exit4()
    {
        await InitAsync();
        await CreateNoteAsync("a");

        var exit = await _h.RunAsync(["link", "a", "a", "--type", "related"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    [Fact]
    public async Task Link_InvalidType_Exit4()
    {
        await InitAsync();
        await CreateNoteAsync("a");
        await CreateNoteAsync("b");

        var exit = await _h.RunAsync(["link", "a", "b", "--type", "bogus"]);

        Assert.Equal((int)ErrorCode.Validation, exit);
    }

    // ---------- delete ----------

    [Fact]
    public async Task Delete_DefaultMode_Soft()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["delete", "k", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("soft", doc.RootElement.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task Delete_HardFlag_ModeHard()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["delete", "k", "--hard", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.Equal("hard", doc.RootElement.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task Delete_MissingKey_Exit2()
    {
        await InitAsync();

        var exit = await _h.RunAsync(["delete", "ghost-note"]);

        Assert.Equal((int)ErrorCode.NotFound, exit);
    }

    // ---------- reindex ----------

    [Fact]
    public async Task Reindex_Exit0_EmitsCounts()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["reindex", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        foreach (var key in new[] { "created", "updated", "unchanged", "removed", "modelRebuild", "warnings" })
        {
            Assert.True(doc.RootElement.TryGetProperty(key, out _), $"missing '{key}' in reindex payload");
        }

        Assert.Equal(1, doc.RootElement.GetProperty("unchanged").GetInt32());
        Assert.False(doc.RootElement.GetProperty("modelRebuild").GetBoolean());
    }

    [Fact]
    public async Task Reindex_Full_ForceModelRebuild()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["reindex", "--full", "--json"]);

        Assert.Equal(0, exit);
        using var doc = _h.ParseStdoutJson();
        Assert.True(doc.RootElement.GetProperty("modelRebuild").GetBoolean());
    }

    // ---------- logging (contracts §1.4) ----------

    [Fact]
    public async Task DefaultLevel_Warning_NoInfoLinesOnStderr()
    {
        var saved = Environment.GetEnvironmentVariable("KEEPINMD_LOG_LEVEL");
        try
        {
            Environment.SetEnvironmentVariable("KEEPINMD_LOG_LEVEL", null);
            await InitAsync();
            await CreateNoteAsync("k");

            var exit = await _h.RunAsync(["get", "k"]);

            Assert.Equal(0, exit);
            Assert.DoesNotContain("op=", _h.Stderr.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("KEEPINMD_LOG_LEVEL", saved);
        }
    }

    [Fact]
    public async Task Verbose_DebugLines_ContractFormat()
    {
        await InitAsync();
        await CreateNoteAsync("k");

        var exit = await _h.RunAsync(["get", "k", "--verbose"]);

        Assert.Equal(0, exit);
        var stderr = _h.Stderr.ToString();
        Assert.Contains("[DEBUG]", stderr);
        Assert.Contains("duration=", stderr);
        // Contract line shape: ISO-8601 timestamp, level tag, op=<8 hex>.
        Assert.Matches(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}[+-]\d{2}:\d{2} \[\w+ ?\] op=[0-9a-f]{8} ", stderr);
    }

    [Fact]
    public async Task EnvironmentLogLevel_OverridesSurfaceDefault()
    {
        var saved = Environment.GetEnvironmentVariable("KEEPINMD_LOG_LEVEL");
        try
        {
            Environment.SetEnvironmentVariable("KEEPINMD_LOG_LEVEL", "debug");
            await InitAsync();
            await CreateNoteAsync("k");

            // No --verbose: the env var alone must lift the level to debug.
            var exit = await _h.RunAsync(["get", "k"]);

            Assert.Equal(0, exit);
            Assert.Contains("[DEBUG]", _h.Stderr.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("KEEPINMD_LOG_LEVEL", saved);
        }
    }

    [Fact]
    public async Task ConfigLoggingLevel_AppliesToCli()
    {
        await InitAsync();
        await CreateNoteAsync("k");
        await File.WriteAllTextAsync(
            Path.Combine(_h.ProjectRoot, "config.json"),
            """{"logging":{"level":"debug"}}""");

        var exit = await _h.RunAsync(["get", "k"]);

        Assert.Equal(0, exit);
        Assert.Contains("[DEBUG]", _h.Stderr.ToString());
    }
}
