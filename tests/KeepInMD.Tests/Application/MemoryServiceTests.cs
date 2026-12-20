using KeepInMD.Application;
using KeepInMD.Domain;
using KeepInMD.Index;
using KeepInMD.Search;
using KeepInMD.Storage;
using Microsoft.Data.Sqlite;

namespace KeepInMD.Tests.Application;

/// <summary>
/// End-to-end application-layer tests over REAL stores (MarkdownStore + real
/// migrated SQLite indexes); only the embedding service is a deterministic
/// stand-in. Files stay the source of truth: assertions mix disk state, index
/// rows and returned DTOs.
/// </summary>
public class MemoryServiceTests : IDisposable
{
    private static readonly DateTimeOffset FixedTimestamp = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private readonly ApplicationHarness _harness = new();
    private readonly MemoryService _service;

    public MemoryServiceTests() => _service = _harness.CreateService();

    private MarkdownStore ProjectStore => new(_harness.ProjectRoot);

    // ---------- init ----------

    [Fact]
    public async Task Init_Project_CreatesStoreStructure_AndIsIdempotent()
    {
        var first = await _service.InitializeAsync(new InitRequest { Store = "project" });

        Assert.False(first.AlreadyInitialized);
        Assert.Equal(Path.GetFullPath(_harness.ProjectRoot), Path.GetFullPath(first.StoreRoot));
        Assert.True(File.Exists(first.ConfigPath));
        Assert.True(File.Exists(Path.Combine(_harness.ProjectRoot, "INDEX.md")));
        Assert.True(File.Exists(Path.Combine(_harness.ProjectRoot, "memory.db")));

        var second = await _service.InitializeAsync(new InitRequest { Store = "project" });
        Assert.True(second.AlreadyInitialized);
        Assert.Equal(first.StoreRoot, second.StoreRoot);
    }

    [Fact]
    public async Task Init_Global_WritesToGlobalRoot()
    {
        var result = await _service.InitializeAsync(new InitRequest { Store = "global" });

        Assert.Equal(Path.GetFullPath(_harness.GlobalRoot), Path.GetFullPath(result.StoreRoot));
        Assert.True(File.Exists(result.ConfigPath));
    }

    [Fact]
    public async Task Init_RootOverride_CreatesStoreAtGivenRoot()
    {
        var customRoot = Path.Combine(_harness.ProjectRoot, "..", "custom-store");
        var result = await _service.InitializeAsync(new InitRequest { RootOverride = customRoot });

        Assert.True(File.Exists(result.ConfigPath));
        Assert.Equal(Path.GetFullPath(Path.Combine(_harness.ProjectRoot, "..", "custom-store")), Path.GetFullPath(result.StoreRoot));
    }

    [Fact]
    public async Task Init_InvalidStoreName_ThrowsValidation()
    {
        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.InitializeAsync(new InitRequest { Store = "both" }));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    // ---------- create ----------

    [Fact]
    public async Task Create_WritesFile_IndexRow_AndRegeneratesIndex()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        var result = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "docker-wsl-fix",
            Title = "Docker su WSL non parte",
            Kind = DocumentKind.Troubleshooting,
            Summary = "Fix per il daemon Docker dopo il resume di WSL2",
            Tags = ["docker", "wsl"],
            ContentMd = "## Sintomo\nIl daemon non parte.\n\n## Soluzione\nRiavvia WSL.",
        });

        Assert.Equal("project", result.Store);
        Assert.Equal("docker-wsl-fix", result.DocKey);
        Assert.True(File.Exists(Path.Combine(_harness.ProjectRoot, result.FilePath)));

        // Frontmatter on disk carries what was requested.
        var note = await ProjectStore.ReadFileAsync(result.FilePath);
        Assert.Equal("Docker su WSL non parte", note.Frontmatter.Title);
        Assert.Equal(DocumentStatus.Active, note.Frontmatter.Status);
        Assert.Contains("docker", note.Frontmatter.Tags);

        // INDEX.md regenerated with the new note.
        Assert.Contains("docker-wsl-fix", await File.ReadAllTextAsync(Path.Combine(_harness.ProjectRoot, "INDEX.md")));

        // Index row queryable through search.
        var hits = await _service.SearchAsync(new SearchRequest { Query = "daemon WSL", TopK = 0 });
        Assert.Contains("docker-wsl-fix", hits.Hits.Select(hit => hit.DocKey));
    }

    [Fact]
    public async Task Create_DuplicateKey_ThrowsConflictWithExistingMetadata()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Prima nota",
            Kind = DocumentKind.Guides,
            Summary = "Riassunto originale",
            ContentMd = "Corpo segretissimo da non loggare.",
        });

        var ex = await Assert.ThrowsAsync<CreateConflictException>(
            () => _service.CreateNoteAsync(new CreateNoteRequest
            {
                DocKey = "note-a",
                Title = "Seconda nota",
                Kind = DocumentKind.Guides,
                ContentMd = "Altro corpo.",
            }));

        Assert.Equal(ErrorCode.Conflict, ex.Code);
        Assert.Equal("note-a", ex.Existing.DocKey);
        Assert.Equal("Prima nota", ex.Existing.Title);
        Assert.Equal("Riassunto originale", ex.Existing.Summary);
        Assert.Equal("active", ex.Existing.Status);
        // Error messages never echo note content.
        Assert.False(ex.Message.Contains("Corpo segretissimo", StringComparison.Ordinal));
        Assert.False(ex.Existing.Title.Contains("Corpo segretissimo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_ConflictsEvenWhenOnlySupersededVersionExists()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Versione 1",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo uno.",
        });
        await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-a",
            ContentMd = "Corpo due.",
        });

        var ex = await Assert.ThrowsAsync<CreateConflictException>(
            () => _service.CreateNoteAsync(new CreateNoteRequest
            {
                DocKey = "note-a",
                Title = "Ricreo",
                Kind = DocumentKind.Guides,
                ContentMd = "Corpo tre.",
            }));
        Assert.Equal(ErrorCode.Conflict, ex.Code);
    }

    [Fact]
    public async Task Create_InvalidDocKey_ThrowsValidation()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.CreateNoteAsync(new CreateNoteRequest
            {
                DocKey = "Note A!",
                Title = "Titolo",
                Kind = DocumentKind.Guides,
                ContentMd = "Corpo.",
            }));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task Create_EmptyContent_ThrowsValidation()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.CreateNoteAsync(new CreateNoteRequest
            {
                DocKey = "note-a",
                Title = "Titolo",
                Kind = DocumentKind.Guides,
                ContentMd = "   ",
            }));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task Create_WithRelations_StoresArcsOnDiskAndInIndex()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "Seconda",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });

        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Prima",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
            Relations = new NoteRelations { Related = ["note-b"], Supersedes = [] },
        });

        var note = await ProjectStore.FindActiveAsync("note-a");
        Assert.NotNull(note);
        Assert.Contains("note-b", note!.Frontmatter.Relations.Related);

        using var connection = ConnectionFactory.Open(Path.Combine(_harness.ProjectRoot, "memory.db"));
        var repository = new SqliteIndexRepository(connection);
        Assert.Contains("note-a", repository.FindLinkingDocKeys("note-b"));
    }

    // ---------- update ----------

    [Fact]
    public async Task Update_SupersededMode_MarksOldVersion_AndWritesSuccessor()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Versione 1",
            Kind = DocumentKind.Guides,
            ContentMd = "Testo originale alpha.",
        });

        var update = await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-a",
            Title = "Versione 2",
            ContentMd = "Testo aggiornato beta.",
        });

        Assert.Equal("Versione 1", update.PreviousTitle);
        Assert.Equal("active", update.Status);
        Assert.NotEqual(created.FilePath, update.FilePath);
        Assert.True(File.Exists(Path.Combine(_harness.ProjectRoot, update.FilePath)));

        // Old file: still on disk, status superseded, pointing at the successor.
        var oldNote = await ProjectStore.ReadFileAsync(created.FilePath);
        Assert.Equal(DocumentStatus.Superseded, oldNote.Frontmatter.Status);
        Assert.Equal(update.FilePath, oldNote.Frontmatter.Relations.SupersededBy);

        var allVersions = await ProjectStore.FindAllAsync("note-a");
        Assert.Equal(2, allVersions.Count);

        // Index: the superseded version stays queryable under its own status.
        var supersededHits = await _service.SearchAsync(new SearchRequest
        {
            Query = "originale alpha",
            Status = SearchStatusFilter.Superseded,
            TopK = 0,
        });
        Assert.Contains("note-a", supersededHits.Hits.Select(hit => hit.DocKey));

        var activeHits = await _service.SearchAsync(new SearchRequest
        {
            Query = "aggiornato beta",
            TopK = 0,
        });
        Assert.Contains("note-a", activeHits.Hits.Select(hit => hit.DocKey));
    }

    [Fact]
    public async Task Update_OverwriteMode_TitleOnly_SkipsChunkReindex_ReembedsSummaryVector()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Titolo vecchio",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo stabile gamma.",
        });
        var callsAfterCreate = _harness.Embeddings.EmbedCallCount;
        Assert.True(callsAfterCreate > 0);

        var update = await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-a",
            Title = "Titolo nuovo",
            Mode = UpdateMode.Overwrite,
        });

        // Body unchanged -> stored chunks still valid -> no chunk re-embedding.
        // The summary channel embeds title + summary + tags, so a title change
        // DOES re-embed exactly the summary vector (audit M2): one extra call.
        Assert.Equal(callsAfterCreate + 1, _harness.Embeddings.EmbedCallCount);
        Assert.Equal(created.FilePath, update.FilePath);

        var note = await ProjectStore.FindActiveAsync("note-a");
        Assert.NotNull(note);
        Assert.Equal("Titolo nuovo", note!.Frontmatter.Title);
        Assert.Equal("Corpo stabile gamma.", note.Body);

        // The summary vector now reflects the NEW title.
        var hits = await _service.SearchAsync(new SearchRequest
        {
            Query = "Titolo nuovo",
            TopK = 0,
        });
        Assert.Contains("note-a", hits.Hits.Select(hit => hit.DocKey));
    }

    [Fact]
    public async Task Update_OverwriteMode_ContentChange_Reindexes()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Titolo",
            Kind = DocumentKind.Guides,
            ContentMd = "Testo uno.",
        });
        var callsBefore = _harness.Embeddings.EmbedCallCount;

        await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-a",
            ContentMd = "Testo due, completamente diverso e più lungo del precedente.",
            Mode = UpdateMode.Overwrite,
        });

        Assert.True(_harness.Embeddings.EmbedCallCount > callsBefore);
    }

    [Fact]
    public async Task Update_NothingChanged_ThrowsValidation()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Titolo invariato",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo.",
        });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.UpdateNoteAsync(new UpdateNoteRequest
            {
                DocKey = "note-a",
                Title = "Titolo invariato",
            }));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task Update_MissingNote_ThrowsNotFound()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.UpdateNoteAsync(new UpdateNoteRequest
            {
                DocKey = "note-inesistente",
                Title = "X",
            }));
        Assert.Equal(ErrorCode.NotFound, ex.Code);
    }

    [Fact]
    public async Task Update_ReportsImpactedReferences()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "B",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });
        await _service.LinkNotesAsync(new LinkNoteRequest
        {
            SourceKey = "note-a",
            TargetKey = "note-b",
            Type = RelationType.Related,
        });

        var update = await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-b",
            ContentMd = "Corpo b aggiornato.",
        });

        Assert.Contains("note-a", update.ImpactedReferences);
    }

    [Fact]
    public async Task Update_StaleArcInIndex_NotReportedAsImpacted()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "B",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });
        await _service.LinkNotesAsync(new LinkNoteRequest
        {
            SourceKey = "note-a",
            TargetKey = "note-b",
            Type = RelationType.Related,
        });

        // Sanity: with the arc live in both file and index, the link is reported.
        var live = await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-b",
            ContentMd = "Corpo b v2.",
        });
        Assert.Contains("note-a", live.ImpactedReferences);

        // Edit note-a's frontmatter EXTERNALLY (drop the arc) without
        // reindexing: the arc table still claims note-a -> note-b (audit M10).
        // The impacted check must verify against the current active file.
        var noteA = await ProjectStore.FindActiveAsync("note-a");
        Assert.NotNull(noteA);
        await ProjectStore.OverwriteNoteAsync(
            noteA!.RelativePath,
            noteA.Frontmatter with { Relations = NoteRelations.Empty },
            noteA.Body);

        var stale = await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-b",
            ContentMd = "Corpo b v3.",
        });
        Assert.DoesNotContain("note-a", stale.ImpactedReferences);
    }

    [Fact]
    public async Task Update_WhitespaceTitle_Validation_LeavesActiveNoteUntouched()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "Titolo valido",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });

        // Audit H1 trigger 1 + M7: a whitespace-only title used to reach
        // Serialize AFTER the old file was already rewritten as superseded,
        // stranding the key with zero active versions. Validation must fire
        // before ANY file mutation.
        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.UpdateNoteAsync(new UpdateNoteRequest
            {
                DocKey = "note-a",
                Title = "   ",
                Mode = UpdateMode.Superseded,
            }));
        Assert.Equal(ErrorCode.Validation, ex.Code);

        var note = await ProjectStore.FindActiveAsync("note-a");
        Assert.NotNull(note);
        Assert.Equal(DocumentStatus.Active, note.Frontmatter.Status);
        Assert.Equal("Titolo valido", note.Frontmatter.Title);
        var all = await ProjectStore.FindAllAsync("note-a");
        Assert.Single(all); // no successor file was written either
    }

    // ---------- search ----------

    [Fact]
    public async Task Search_TopKZero_UsesConfiguredDefault()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _harness.WriteProjectConfigAsync("""{ "search": { "topK": 2 } }""");

        for (var i = 1; i <= 3; i++)
        {
            await _service.CreateNoteAsync(new CreateNoteRequest
            {
                DocKey = $"k8s-note-{i}",
                Title = $"Nota {i}",
                Kind = DocumentKind.Guides,
                ContentMd = $"Come usare kubernetes nel cluster {i}.",
            });
        }

        // TopK = 0 (what the surfaces send when the user did not specify one)
        // resolves from config: search.topK = 2.
        var configured = await _service.SearchAsync(new SearchRequest { Query = "kubernetes", TopK = 0 });
        Assert.Equal(2, configured.Count);
        Assert.Equal(2, configured.Hits.Count);

        // An explicit TopK overrides the configuration.
        var explicitTopK = await _service.SearchAsync(new SearchRequest { Query = "kubernetes", TopK = 1 });
        Assert.Single(explicitTopK.Hits);
    }

    [Fact]
    public async Task Search_EmptyQuery_ThrowsArgumentException()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.SearchAsync(new SearchRequest { Query = "   " }));
    }

    [Fact]
    public async Task Search_BothStores_MergesResultsWithStoreLabel()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.InitializeAsync(new InitRequest { Store = "global" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "projetta",
            Title = "Nota progetto",
            Kind = DocumentKind.Guides,
            ContentMd = "Parla di infrastruttura locale.",
            Store = StoreScope.Project,
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "globalona",
            Title = "Nota globale",
            Kind = DocumentKind.Guides,
            ContentMd = "Parla di infrastruttura condivisa.",
            Store = StoreScope.Global,
        });

        var hits = await _service.SearchAsync(new SearchRequest
        {
            Query = "infrastruttura",
            Store = StoreScope.Both,
            TopK = 0,
        });

        var byKey = hits.Hits.ToDictionary(hit => hit.DocKey, hit => hit.Store);
        Assert.Equal("project", byKey["projetta"]);
        Assert.Equal("global", byKey["globalona"]);
    }

    // ---------- get ----------

    [Fact]
    public async Task Get_ReturnsActiveVersionWithRelations()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "B",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Architecture,
            Summary = "Riassunto A",
            Tags = ["alpha"],
            ContentMd = "Corpo a.",
            Relations = new NoteRelations { Related = ["note-b"], Supersedes = [] },
        });

        var result = await _service.GetNoteAsync(new GetNoteRequest { DocKey = "note-a" });

        Assert.Equal("note-a", result.DocKey);
        Assert.Equal("A", result.Title);
        Assert.Equal("architecture", result.Kind);
        Assert.Equal("active", result.Status);
        Assert.Equal("Riassunto A", result.Summary);
        Assert.Contains("alpha", result.Tags);
        Assert.Contains("note-b", result.Relations.Related);
        Assert.Null(result.Versions);
        Assert.Contains("Corpo a.", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_AllVersions_ListsWholeChain()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "V1",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo uno.",
        });
        await _service.UpdateNoteAsync(new UpdateNoteRequest
        {
            DocKey = "note-a",
            ContentMd = "Corpo due.",
        });

        var result = await _service.GetNoteAsync(new GetNoteRequest
        {
            DocKey = "note-a",
            AllVersions = true,
        });

        Assert.NotNull(result.Versions);
        Assert.Equal(2, result.Versions!.Count);
        // Order-independent: the chain holds exactly one superseded and one active version.
        Assert.Contains(result.Versions, version => version.Status == "superseded");
        Assert.Contains(result.Versions, version => version.Status == "active");
    }

    [Fact]
    public async Task Get_MissingNote_ThrowsNotFound()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.GetNoteAsync(new GetNoteRequest { DocKey = "note-inesistente" }));
        Assert.Equal(ErrorCode.NotFound, ex.Code);
    }

    [Fact]
    public async Task Get_BothStores_FindsNoteInEitherStore()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.InitializeAsync(new InitRequest { Store = "global" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "solo-globale",
            Title = "G",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo.",
            Store = StoreScope.Global,
        });

        var result = await _service.GetNoteAsync(new GetNoteRequest
        {
            DocKey = "solo-globale",
            Store = StoreScope.Both,
        });

        Assert.Equal("solo-globale", result.DocKey);
    }

    // ---------- link ----------

    [Fact]
    public async Task Link_Related_UpdatesSourceFrontmatter_AndIndexArc()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "B",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });

        var result = await _service.LinkNotesAsync(new LinkNoteRequest
        {
            SourceKey = "note-a",
            TargetKey = "note-b",
            Type = RelationType.Related,
        });

        Assert.True(result.Ok);
        Assert.Equal(1, result.RelationsUpdated);
        Assert.Equal("related", result.Type);

        var source = await ProjectStore.FindActiveAsync("note-a");
        Assert.NotNull(source);
        Assert.Contains("note-b", source!.Frontmatter.Relations.Related);

        // Target untouched (links are one-way arcs).
        var target = await ProjectStore.FindActiveAsync("note-b");
        Assert.NotNull(target);
        Assert.Empty(target!.Frontmatter.Relations.Related);

        using var connection = ConnectionFactory.Open(Path.Combine(_harness.ProjectRoot, "memory.db"));
        var repository = new SqliteIndexRepository(connection);
        Assert.Contains("note-a", repository.FindLinkingDocKeys("note-b"));
    }

    [Fact]
    public async Task Link_Supersedes_UpdatesSupersedesList()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "B",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });

        await _service.LinkNotesAsync(new LinkNoteRequest
        {
            SourceKey = "note-a",
            TargetKey = "note-b",
            Type = RelationType.Supersedes,
        });

        var source = await ProjectStore.FindActiveAsync("note-a");
        Assert.NotNull(source);
        Assert.Contains("note-b", source!.Frontmatter.Relations.Supersedes);
    }

    [Fact]
    public async Task Link_SelfLink_ThrowsValidation()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.LinkNotesAsync(new LinkNoteRequest
            {
                SourceKey = "note-a",
                TargetKey = "note-a",
                Type = RelationType.Related,
            }));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task Link_MissingSourceOrTarget_ThrowsNotFound()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });

        var missingTarget = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.LinkNotesAsync(new LinkNoteRequest
            {
                SourceKey = "note-a",
                TargetKey = "note-inesistente",
                Type = RelationType.Related,
            }));
        Assert.Equal(ErrorCode.NotFound, missingTarget.Code);

        var missingSource = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.LinkNotesAsync(new LinkNoteRequest
            {
                SourceKey = "note-inesistente",
                TargetKey = "note-a",
                Type = RelationType.Related,
            }));
        Assert.Equal(ErrorCode.NotFound, missingSource.Code);
    }

    // ---------- delete ----------

    [Fact]
    public async Task Delete_Soft_MovesToArchive_KeepsRowDiscoverable()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-x",
            Title = "X",
            Kind = DocumentKind.Guides,
            ContentMd = "Testo da archiviare delta.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });
        await _service.LinkNotesAsync(new LinkNoteRequest
        {
            SourceKey = "note-a",
            TargetKey = "note-x",
            Type = RelationType.Related,
        });

        var result = await _service.DeleteNoteAsync(new DeleteNoteRequest { DocKey = "note-x" });

        Assert.Equal("soft", result.Mode);
        Assert.Contains("note-a", result.ImpactedReferences);

        // Original file gone; archived copy present with status=archived.
        Assert.False(File.Exists(Path.Combine(_harness.ProjectRoot, created.FilePath)));
        var archivedFiles = Directory.GetFiles(
            Path.Combine(_harness.ProjectRoot, ".archive"), "*.md", SearchOption.AllDirectories);
        Assert.Single(archivedFiles);
        var archivedRelative = Path.GetRelativePath(_harness.ProjectRoot, archivedFiles[0]).Replace('\\', '/');
        var archived = await ProjectStore.ReadFileAsync(archivedRelative);
        Assert.Equal(DocumentStatus.Archived, archived.Frontmatter.Status);

        // Index row preserved: findable with status=all, hidden from active search.
        var allHits = await _service.SearchAsync(new SearchRequest
        {
            Query = "archiviare delta",
            Status = SearchStatusFilter.All,
            TopK = 0,
        });
        Assert.Contains("note-x", allHits.Hits.Select(hit => hit.DocKey));

        var activeHits = await _service.SearchAsync(new SearchRequest { Query = "archiviare delta", TopK = 0 });
        Assert.DoesNotContain(activeHits.Hits, hit => hit.DocKey == "note-x");
    }

    [Fact]
    public async Task Delete_Hard_RemovesFileAndRows()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-x",
            Title = "X",
            Kind = DocumentKind.Guides,
            ContentMd = "Testo da cancellare epsilon.",
        });

        var result = await _service.DeleteNoteAsync(new DeleteNoteRequest
        {
            DocKey = "note-x",
            Hard = true,
        });

        Assert.Equal("hard", result.Mode);
        Assert.Empty(result.ImpactedReferences);
        Assert.False(File.Exists(Path.Combine(_harness.ProjectRoot, created.FilePath)));

        var hits = await _service.SearchAsync(new SearchRequest
        {
            Query = "cancellare epsilon",
            Status = SearchStatusFilter.All,
            TopK = 0,
        });
        Assert.Empty(hits.Hits);
    }

    [Fact]
    public async Task Delete_ConfiguredHardMode_HonoursConfig()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _harness.WriteProjectConfigAsync("""{ "deleteMode": "hard" }""");
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-x",
            Title = "X",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo.",
        });

        var result = await _service.DeleteNoteAsync(new DeleteNoteRequest { DocKey = "note-x" });

        Assert.Equal("hard", result.Mode);
        Assert.False(File.Exists(Path.Combine(_harness.ProjectRoot, created.FilePath)));
        // Hard delete never touches .archive/ (the folder exists since init, but stays empty).
        Assert.Empty(Directory.GetFiles(
            Path.Combine(_harness.ProjectRoot, ".archive"), "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Delete_MissingNote_ThrowsNotFound()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _service.DeleteNoteAsync(new DeleteNoteRequest { DocKey = "note-inesistente" }));
        Assert.Equal(ErrorCode.NotFound, ex.Code);
    }

    // ---------- reindex ----------

    [Fact]
    public async Task Reindex_DetectsCreatedUpdatedRemovedAndUnchanged()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Troubleshooting,
            ContentMd = "Corpo a.",
        });

        // Drop a note into the store bypassing the service: reindex must notice.
        var guidesDir = Path.Combine(_harness.ProjectRoot, "guides");
        Directory.CreateDirectory(guidesDir);
        var manualPath = Path.Combine(guidesDir, "2026-12_manual-note.md");
        var manualFrontmatter = new NoteFrontmatter
        {
            DocKey = "manual-note",
            Title = "Manual",
            Kind = DocumentKind.Guides,
            Status = DocumentStatus.Active,
            CreatedAt = FixedTimestamp,
            UpdatedAt = FixedTimestamp,
        };
        await File.WriteAllTextAsync(manualPath, FrontmatterParser.Serialize(manualFrontmatter, "Contenuto manuale epsilon."));

        var first = await _service.ReindexAsync();
        Assert.Equal(1, first.Created);
        Assert.Equal(1, first.Unchanged);
        Assert.Equal(0, first.Updated);
        Assert.Equal(0, first.Removed);
        Assert.False(first.ModelRebuild);
        Assert.Empty(first.Warnings);

        // Modify the manual file.
        await File.WriteAllTextAsync(
            manualPath,
            FrontmatterParser.Serialize(manualFrontmatter with { UpdatedAt = FixedTimestamp.AddHours(1) }, "Contenuto manuale zeta."));
        var second = await _service.ReindexAsync();
        Assert.Equal(0, second.Created);
        Assert.Equal(1, second.Updated);
        Assert.Equal(1, second.Unchanged);

        // Remove it again: the row is orphaned and must go.
        File.Delete(manualPath);
        var third = await _service.ReindexAsync();
        Assert.Equal(0, third.Created);
        Assert.Equal(0, third.Updated);
        Assert.Equal(1, third.Unchanged);
        Assert.Equal(1, third.Removed);
    }

    [Fact]
    public async Task Reindex_InvalidFile_BecomesWarning()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var guidesDir = Path.Combine(_harness.ProjectRoot, "guides");
        Directory.CreateDirectory(guidesDir);
        await File.WriteAllTextAsync(Path.Combine(guidesDir, "broken.md"), "niente frontmatter qui");

        var report = await _service.ReindexAsync();

        Assert.Single(report.Warnings);
        Assert.Contains("broken.md", report.Warnings[0], StringComparison.Ordinal);
        Assert.Equal(0, report.Created);
    }

    [Fact]
    public async Task Reindex_CorruptedFile_KeepsExistingRow()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Testo integro eta.",
        });

        // Something corrupts the file in place after it was indexed.
        await File.WriteAllTextAsync(Path.Combine(_harness.ProjectRoot, created.FilePath), "{{{ rotto");

        var report = await _service.ReindexAsync();
        Assert.Single(report.Warnings);

        // The row survives (the file still exists): old content stays searchable.
        var hits = await _service.SearchAsync(new SearchRequest { Query = "integro eta", TopK = 0 });
        Assert.Contains("note-a", hits.Hits.Select(hit => hit.DocKey));
    }

    [Fact]
    public async Task Reindex_ModelFingerprintChange_RebuildsEverything()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-b",
            Title = "B",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo b.",
        });

        // First reindex persists the current fingerprint (v1) in system_info.
        await _service.ReindexAsync();

        // Model swap: every stored vector is now stale -> full rebuild.
        _harness.Embeddings.ModelFingerprint = "test-model-v2";
        var report = await _service.ReindexAsync();

        Assert.True(report.ModelRebuild);
        Assert.Equal(2, report.Created); // everything re-indexed after ClearAll
        Assert.Equal(0, report.Unchanged);
        Assert.Equal(0, report.Removed);
    }

    [Fact]
    public async Task Reindex_FullFlag_RebuildsWithoutModelChange()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });

        var report = await _service.ReindexAsync(new ReindexRequest { Full = true });

        Assert.True(report.ModelRebuild);
        Assert.Equal(1, report.Created);
        Assert.Equal(0, report.Unchanged);
    }

    [Fact]
    public async Task Reindex_OrphanRow_Removed()
    {
        await _service.InitializeAsync(new InitRequest { Store = "project" });
        var created = await _service.CreateNoteAsync(new CreateNoteRequest
        {
            DocKey = "note-a",
            Title = "A",
            Kind = DocumentKind.Guides,
            ContentMd = "Corpo a.",
        });

        // The file disappears outside the service (manual rm, sync tool, ...).
        File.Delete(Path.Combine(_harness.ProjectRoot, created.FilePath));

        var report = await _service.ReindexAsync();

        Assert.Equal(1, report.Removed);
        Assert.Equal(0, report.Created);
        Assert.Equal(0, report.Updated);
    }

    public void Dispose() => _harness.Dispose();
}
