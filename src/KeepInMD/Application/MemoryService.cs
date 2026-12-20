using System.Globalization;
using System.Reflection;
using KeepInMD.Domain;
using KeepInMD.Embeddings;
using KeepInMD.Index;
using KeepInMD.Search;
using KeepInMD.Storage;

namespace KeepInMD.Application;

/// <summary>
/// One method per operation (architecture §3.6): validate → resolve store →
/// write the Markdown file atomically → update the disposable index →
/// regenerate INDEX.md → return a DTO. Files are the source of truth: every
/// mutation lands on disk first, so a crash leaves a state that
/// <see cref="ReindexAsync"/> reconciles. The service never logs (note
/// content and query text must never reach logs, contracts §1.4); the CLI
/// and MCP surfaces own logging around these calls.
/// </summary>
public sealed class MemoryService
{
    private readonly StoreResolver _resolver;
    private readonly IEmbeddingService _embeddings;
    private readonly Func<string, IMarkdownStore> _storeFactory;
    private readonly ImpactedReferenceFinder _referenceFinder = new();

    public MemoryService(
        StoreResolver resolver,
        IEmbeddingService embeddings,
        Func<string, IMarkdownStore>? storeFactory = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
        _storeFactory = storeFactory ?? (static root => new MarkdownStore(root));
    }

    // ---------- init ----------

    /// <summary>
    /// Creates (or re-confirms) a store: folder structure, default config,
    /// migrated database schema and INDEX.md (contracts §2.1/§3.1).
    /// Idempotent — an initialized store reports <c>alreadyInitialized</c>.
    /// </summary>
    public async Task<InitResult> InitializeAsync(InitRequest? request = null, CancellationToken cancellationToken = default)
    {
        var storeName = request?.Store?.Trim().ToLowerInvariant();
        if (storeName is not null and not ("project" or "global"))
        {
            throw Validation($"store must be 'project' or 'global' (got '{storeName}').");
        }

        var root = request?.RootOverride;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = storeName == "global"
                ? _resolver.GlobalRoot ?? DefaultGlobalRoot()
                : _resolver.ProjectRoot ?? Path.Combine(Directory.GetCurrentDirectory(), ".memory");
        }

        var alreadyInitialized = StoreResolver.IsInitialized(root);
        var store = _storeFactory(root);
        await store.InitializeAsync(cancellationToken);

        using var context = new StoreContext
        {
            Name = storeName ?? "project",
            Store = store,
        };

        var repository = context.Repository; // opens + migrates the database
        repository.SetSystemInfo("schema_version", SchemaMigrator.LatestVersion.ToString(CultureInfo.InvariantCulture));
        repository.SetSystemInfo(
            "app_version",
            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0");
        if (!alreadyInitialized)
        {
            repository.SetSystemInfo("created_at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }

        await RegenerateIndexAsync(store, repository, cancellationToken);

        return new InitResult
        {
            StoreRoot = store.Root,
            ConfigPath = store.ConfigPath,
            AlreadyInitialized = alreadyInitialized,
        };
    }

    // ---------- create ----------

    /// <summary>
    /// Creates a new active note (contracts §3.2). Refuses when the doc_key
    /// already exists on disk: the <see cref="CreateConflictException"/>
    /// carries the existing metadata so the caller decides between update and
    /// a different key. Disk is checked before the index (a stale database
    /// must never resurrect a deleted key).
    /// </summary>
    public async Task<CreateNoteResult> CreateNoteAsync(CreateNoteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        DocKeyValidator.Validate(request.DocKey);
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw Validation("title must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(request.ContentMd))
        {
            throw Validation("note content must not be empty.");
        }

        var target = _resolver.ResolveWriteTarget(request.Store);
        var store = _storeFactory(target.Root);

        if (await store.ExistsKeyAsync(request.DocKey, cancellationToken))
        {
            throw new CreateConflictException(
                await BuildExistingNoteInfoAsync(store, request.DocKey, cancellationToken));
        }

        var now = DateTimeOffset.UtcNow;
        var frontmatter = new NoteFrontmatter
        {
            DocKey = request.DocKey,
            Title = request.Title,
            Kind = request.Kind,
            Status = DocumentStatus.Active,
            Tags = request.Tags,
            CreatedAt = now,
            UpdatedAt = now,
            Relations = NormalizeRelations(request.Relations),
            Assets = [],
            Summary = request.Summary ?? "",
        };

        var filePath = await store.CreateNoteAsync(frontmatter, request.ContentMd, cancellationToken);
        var note = await store.ReadFileAsync(filePath, cancellationToken);

        using var context = NewContext(target, store);
        var document = ToMemoryDocument(note);

        // Deferred content hash (audit M3): upsert with an EMPTY hash and set
        // the real one only after indexing succeeded. A crash in between
        // leaves the empty hash, which never matches the reindex diff — the
        // file is picked up automatically instead of skipped as unchanged.
        var docId = context.Repository.UpsertDocument(document with { ContentHash = "" });
        await IndexDocumentAsync(context.Repository, docId, document, cancellationToken);
        context.Repository.SetContentHash(docId, document.ContentHash);

        await RegenerateIndexAsync(store, context.Repository, cancellationToken);

        return new CreateNoteResult
        {
            DocKey = document.DocKey,
            Title = document.Title,
            FilePath = filePath,
            Store = target.Name,
            CreatedAt = now,
        };
    }

    // ---------- update ----------

    /// <summary>
    /// Updates an existing note (contracts §3.3). In superseded mode (default)
    /// the old version is marked superseded and a new file with the same
    /// doc_key becomes active, inheriting the v1 relations; in overwrite mode
    /// the same file is rewritten in place. The response carries
    /// previousTitle and the impacted references.
    /// </summary>
    public async Task<UpdateNoteResult> UpdateNoteAsync(UpdateNoteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        DocKeyValidator.Validate(request.DocKey);

        var target = _resolver.ResolveWriteTarget(request.Store);
        var store = _storeFactory(target.Root);
        var settings = ConfigLoader.Load(_resolver.GlobalRoot, _resolver.ProjectRoot);

        var old = await store.FindActiveAsync(request.DocKey, cancellationToken)
            ?? throw NotFound($"no active note with doc_key '{request.DocKey}' in store '{target.Name}'.");

        var title = request.Title ?? old.Frontmatter.Title;
        var summary = request.Summary ?? old.Frontmatter.Summary;
        var tags = request.Tags ?? old.Frontmatter.Tags;
        var content = request.ContentMd ?? old.Body;

        // Mirror create's validation on the MERGED values. Without it a
        // whitespace title/content reaches Serialize only after the old file
        // was already rewritten (superseded mode), stranding the key with
        // zero active versions (audit H1 trigger 1).
        if (string.IsNullOrWhiteSpace(title))
        {
            throw Validation("title must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw Validation("note content must not be empty.");
        }

        var titleChanged = !string.Equals(title, old.Frontmatter.Title, StringComparison.Ordinal);
        var summaryChanged = !string.Equals(summary, old.Frontmatter.Summary, StringComparison.Ordinal);
        var tagsChanged = !tags.SequenceEqual(old.Frontmatter.Tags, StringComparer.Ordinal);
        var contentChanged = request.ContentMd is not null
            && !string.Equals(content, old.Body, StringComparison.Ordinal);
        if (!titleChanged && !summaryChanged && !tagsChanged && !contentChanged)
        {
            throw Validation("update requires at least one changed field (title, summary, tags or content).");
        }

        var mode = request.Mode ?? settings.UpdateMode;
        var previousTitle = old.Frontmatter.Title;
        var now = DateTimeOffset.UtcNow;

        using var context = NewContext(target, store);
        MemoryDocument? previousRow = null;
        string filePath;

        if (mode == UpdateMode.Superseded)
        {
            // Snapshot the old row BEFORE the file mutation for status update.
            previousRow = context.Repository.FindByFilePath(old.RelativePath)
                ?? context.Repository.FindActiveByDocKey(request.DocKey);

            var successorFrontmatter = old.Frontmatter with
            {
                Title = title,
                Summary = summary,
                Tags = tags,
                Status = DocumentStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
                Relations = old.Frontmatter.Relations with { SupersededBy = null },
            };
            filePath = await store.SupersedeAsync(old.RelativePath, successorFrontmatter, content, cancellationToken);

            if (previousRow is { Status: DocumentStatus.Active })
            {
                context.Repository.UpdateStatus(previousRow.DocId, DocumentStatus.Superseded, filePath);
            }
        }
        else
        {
            previousRow = context.Repository.FindByFilePath(old.RelativePath);

            var updatedFrontmatter = old.Frontmatter with
            {
                Title = title,
                Summary = summary,
                Tags = tags,
                UpdatedAt = now,
            };
            filePath = await store.OverwriteNoteAsync(old.RelativePath, updatedFrontmatter, content, cancellationToken);
        }

        var note = await store.ReadFileAsync(filePath, cancellationToken);
        var document = ToMemoryDocument(note);

        // Deferred content hash (audit M3) — see the create path.
        var docId = context.Repository.UpsertDocument(document with { ContentHash = "" });

        // Overwrite with an unchanged body (title/summary/tags-only edit):
        // the stored chunks and their vectors are still valid, so skip
        // re-chunking — unless the row is missing (a stale index needs the
        // backfill). The summary channel, however, embeds
        // "title + summary + tags" — the highest-weight RRF channel (0.40) —
        // so a metadata-only edit still refreshes exactly that vector
        // (audit M2). Superseded always indexes: the successor is a
        // brand-new row.
        var bodyUnchanged = string.Equals(old.Body, note.Body, StringComparison.Ordinal);
        var needsReindex = mode == UpdateMode.Superseded || previousRow is null || !bodyUnchanged;
        if (needsReindex)
        {
            await IndexDocumentAsync(context.Repository, docId, document, cancellationToken);
        }
        else if (titleChanged || summaryChanged || tagsChanged)
        {
            await IndexSummaryVectorAsync(context.Repository, docId, document, cancellationToken);
        }

        context.Repository.SetContentHash(docId, document.ContentHash);

        var impacted = await _referenceFinder.FindActiveImpactedAsync(
            context.Repository, LoadActiveRelations(store), request.DocKey, cancellationToken);
        await RegenerateIndexAsync(store, context.Repository, cancellationToken);

        return new UpdateNoteResult
        {
            DocKey = request.DocKey,
            PreviousTitle = previousTitle,
            FilePath = filePath,
            Status = DocumentEnums.ToDbValue(DocumentStatus.Active),
            UpdatedAt = now,
            ImpactedReferences = impacted,
        };
    }

    // ---------- search ----------

    /// <summary>
    /// Hybrid search over the resolved stores (contracts §3.4). TopK: a
    /// non-positive request value takes the configured <c>search.topK</c>;
    /// the effective value is clamped to 1..50.
    /// </summary>
    public async Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);

        var targets = _resolver.ResolveReadTargets(request.Store);
        var settings = ConfigLoader.Load(_resolver.GlobalRoot, _resolver.ProjectRoot);

        var topK = request.TopK > 0 ? request.TopK : settings.SearchTopK;
        topK = Math.Clamp(topK, 1, 50);

        var contexts = new List<StoreContext>(targets.Count);
        try
        {
            var stores = new List<StoreIndex>(targets.Count);
            foreach (var target in targets)
            {
                var context = NewContext(target, _storeFactory(target.Root));
                contexts.Add(context);
                stores.Add(new StoreIndex(target.Name, context.Repository));
            }

            var engine = new HybridSearchEngine(stores, _embeddings, settings.SearchOptions);
            var hits = await engine.SearchAsync(request with { TopK = topK }, cancellationToken);
            return new SearchResult { Count = hits.Count, Hits = hits };
        }
        finally
        {
            foreach (var context in contexts)
            {
                context.Dispose();
            }
        }
    }

    // ---------- get ----------

    /// <summary>
    /// Reads the active version of a doc_key from disk (no database access).
    /// With multiple candidate stores (both/auto) the first store holding the
    /// key wins; <c>allVersions</c> appends the version chain.
    /// </summary>
    public async Task<GetNoteResult> GetNoteAsync(GetNoteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        DocKeyValidator.Validate(request.DocKey);

        var targets = _resolver.ResolveReadTargets(request.Store);
        foreach (var target in targets)
        {
            var store = _storeFactory(target.Root);
            var note = await store.FindActiveAsync(request.DocKey, cancellationToken);
            if (note is null)
            {
                continue;
            }

            IReadOnlyList<NoteVersionInfo>? versions = null;
            if (request.AllVersions)
            {
                var all = await store.FindAllAsync(request.DocKey, cancellationToken);
                versions =
                [
                    .. all.Select(version => new NoteVersionInfo
                    {
                        Status = DocumentEnums.ToDbValue(version.Frontmatter.Status),
                        FilePath = version.RelativePath,
                        CreatedAt = version.Frontmatter.CreatedAt,
                    }),
                ];
            }

            var frontmatter = note.Frontmatter;
            return new GetNoteResult
            {
                DocKey = frontmatter.DocKey,
                Title = frontmatter.Title,
                Kind = DocumentEnums.ToDbValue(frontmatter.Kind),
                Status = DocumentEnums.ToDbValue(frontmatter.Status),
                Tags = frontmatter.Tags,
                Summary = frontmatter.Summary,
                Relations = new NoteRelationsDto
                {
                    Related = frontmatter.Relations.Related,
                    Supersedes = frontmatter.Relations.Supersedes,
                    SupersededBy = frontmatter.Relations.SupersededBy,
                },
                CreatedAt = frontmatter.CreatedAt,
                UpdatedAt = frontmatter.UpdatedAt,
                FilePath = note.RelativePath,
                Content = note.Body,
                Versions = versions,
            };
        }

        throw NotFound($"no active note with doc_key '{request.DocKey}' in the available stores.");
    }

    // ---------- link ----------

    /// <summary>
    /// Upserts a one-way relation arc source → target (contracts §3.6): the
    /// source note's frontmatter is rewritten and its index row refreshed.
    /// Both keys must exist (any version); self-links are rejected.
    /// </summary>
    public async Task<LinkResult> LinkNotesAsync(LinkNoteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        DocKeyValidator.Validate(request.SourceKey);
        DocKeyValidator.Validate(request.TargetKey);
        if (string.Equals(request.SourceKey, request.TargetKey, StringComparison.Ordinal))
        {
            throw Validation("a note cannot link to itself.");
        }

        var target = _resolver.ResolveWriteTarget(request.Store);
        var store = _storeFactory(target.Root);

        var source = await FindLatestAsync(store, request.SourceKey, cancellationToken)
            ?? throw NotFound($"no note with doc_key '{request.SourceKey}' in store '{target.Name}'.");
        _ = await FindLatestAsync(store, request.TargetKey, cancellationToken)
            ?? throw NotFound($"no note with doc_key '{request.TargetKey}' in store '{target.Name}'.");

        var relations = request.Type == RelationType.Related
            ? source.Frontmatter.Relations with { Related = AddUnique(source.Frontmatter.Relations.Related, request.TargetKey) }
            : source.Frontmatter.Relations with { Supersedes = AddUnique(source.Frontmatter.Relations.Supersedes, request.TargetKey) };

        var updatedFrontmatter = source.Frontmatter with
        {
            Relations = relations,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await store.OverwriteNoteAsync(source.RelativePath, updatedFrontmatter, source.Body, cancellationToken);

        using var context = NewContext(target, store);
        var note = await store.ReadFileAsync(source.RelativePath, cancellationToken);
        context.Repository.UpsertDocument(ToMemoryDocument(note));

        return new LinkResult
        {
            Ok = true,
            SourceKey = request.SourceKey,
            TargetKey = request.TargetKey,
            Type = DocumentEnums.ToDbValue(request.Type),
            RelationsUpdated = 1,
        };
    }

    // ---------- delete ----------

    /// <summary>
    /// Deletes every version of a doc_key (contracts §3.7). Soft (default,
    /// or configured <c>deleteMode</c>): files move to <c>.archive/</c>, rows
    /// keep their doc_id (chunks and embeddings survive) and only
    /// location/status/hash change. Hard: files and rows are removed
    /// (cascade). The response reports the active notes that linked to it.
    /// </summary>
    public async Task<DeleteNoteResult> DeleteNoteAsync(DeleteNoteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        DocKeyValidator.Validate(request.DocKey);

        var target = _resolver.ResolveWriteTarget(request.Store);
        var store = _storeFactory(target.Root);
        var settings = ConfigLoader.Load(_resolver.GlobalRoot, _resolver.ProjectRoot);

        var versions = await store.FindAllAsync(request.DocKey, cancellationToken);
        if (versions.Count == 0)
        {
            throw NotFound($"no note with doc_key '{request.DocKey}' in store '{target.Name}'.");
        }

        using var context = NewContext(target, store);

        // Impacted references BEFORE the rows change (arcs point at the doc_key).
        var impacted = await _referenceFinder.FindActiveImpactedAsync(
            context.Repository, LoadActiveRelations(store), request.DocKey, cancellationToken);

        var hard = request.Hard ?? settings.DeleteMode == DeleteMode.Hard;
        var mode = hard ? DeleteMode.Hard : DeleteMode.Soft;

        foreach (var version in versions)
        {
            if (hard)
            {
                await store.DeleteAsync(version.RelativePath, cancellationToken);
                var row = context.Repository.FindByFilePath(version.RelativePath);
                if (row is not null)
                {
                    context.Repository.DeleteByDocId(row.DocId);
                }
            }
            else
            {
                var archivedPath = await store.MoveToArchiveAsync(version.RelativePath, cancellationToken);
                var archived = await store.ReadFileAsync(archivedPath, cancellationToken);
                var archivedDocument = ToMemoryDocument(archived);

                var row = context.Repository.FindByFilePath(version.RelativePath);
                if (row is not null)
                {
                    // Keep doc_id, chunks and embeddings; only location/state/hash change.
                    context.Repository.UpdateFileInfo(
                        row.DocId,
                        archivedDocument.FilePath,
                        DocumentStatus.Archived,
                        archivedDocument.ContentHash);
                }
                else
                {
                    // Stale index (row missing): insert fresh so the archived
                    // note stays discoverable with status=all. Deferred hash
                    // (audit M3): nothing is indexed here, so the empty hash
                    // lets the next reindex pick the note up instead of
                    // skipping it as unchanged.
                    context.Repository.UpsertDocument(archivedDocument with { ContentHash = "" });
                }
            }
        }

        if (hard)
        {
            // Every version of the key is gone: drop its outgoing arcs so
            // document_relations does not accumulate orphans (audit L2).
            // Incoming arcs from other keys are kept — they mirror those
            // notes' frontmatter until the caller edits them.
            context.Repository.DeleteRelationsBySourceKey(request.DocKey);
        }

        await RegenerateIndexAsync(store, context.Repository, cancellationToken);

        return new DeleteNoteResult
        {
            DocKey = request.DocKey,
            Mode = DocumentEnums.ToDbValue(mode),
            ImpactedReferences = impacted,
        };
    }

    // ---------- reindex ----------

    /// <summary>
    /// Reconciles the disposable index with the .md files (schema doc §5):
    /// optional full rebuild on <c>--full</c> or ONNX model fingerprint
    /// change, SHA-256 diff per file, re-embedding only of created/updated
    /// files, removal of orphan rows, INDEX.md regeneration. Invalid files
    /// become warnings; their rows (if any) are preserved.
    /// </summary>
    public async Task<ReindexReport> ReindexAsync(ReindexRequest? request = null, CancellationToken cancellationToken = default)
    {
        var scope = request?.Store ?? StoreScope.Auto;
        var full = request?.Full ?? false;

        var target = _resolver.ResolveWriteTarget(scope);
        var store = _storeFactory(target.Root);

        using var context = NewContext(target, store);
        var repository = context.Repository;

        // Step 1: model fingerprint check — a different model invalidates every
        // vector. The fingerprint is recorded at every vector WRITE (create,
        // update, reindex), so a missing fingerprint while vectors exist means
        // legacy data from before that recording existed: rebuild to keep one
        // model's vectors per store (audit M3).
        var currentFingerprint = _embeddings.ModelFingerprint;
        var storedFingerprint = repository.GetSystemInfo("embedding_model_hash");
        var modelRebuild = full
            || (storedFingerprint is not null
                && !string.Equals(storedFingerprint, currentFingerprint, StringComparison.Ordinal))
            || (storedFingerprint is null && repository.HasAnyVectors());
        if (modelRebuild)
        {
            repository.ClearAll();
        }

        var scan = await store.ScanAsync(cancellationToken);
        var warnings = new List<string>();
        foreach (var invalid in scan.Invalid)
        {
            warnings.Add($"{invalid.RelativePath}: {invalid.Reason}");
        }

        // Duplicate-active visibility (audit M6): races or crashes can leave
        // more than one active version per doc_key. FindActiveAsync arbitrates
        // deterministically, but the reindex report must make it visible.
        var activeByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in scan.Files)
        {
            if (file.Frontmatter.Status != DocumentStatus.Active)
            {
                continue;
            }

            if (!activeByKey.TryGetValue(file.Frontmatter.DocKey, out var paths))
            {
                paths = [];
                activeByKey[file.Frontmatter.DocKey] = paths;
            }

            paths.Add(file.RelativePath);
        }

        foreach (var (key, paths) in activeByKey)
        {
            if (paths.Count > 1)
            {
                var sorted = paths.Order(StringComparer.Ordinal).ToArray();
                warnings.Add(
                    $"doc_key '{key}' has {paths.Count} active versions ({string.Join(", ", sorted)}); "
                    + $"'{sorted[0]}' wins lookups (lexicographic arbitration)");
            }
        }

        var existingRows = new Dictionary<string, MemoryDocument>(StringComparer.Ordinal);
        foreach (var row in repository.ListAll())
        {
            existingRows[row.FilePath] = row;
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var created = 0;
        var updated = 0;
        var unchanged = 0;

        foreach (var file in scan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            seenPaths.Add(file.RelativePath);

            var contentHash = ContentHasher.Sha256Hex(file.RawBytes);
            if (existingRows.TryGetValue(file.RelativePath, out var existing)
                && string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal))
            {
                unchanged++;
                continue;
            }

            var document = ToMemoryDocument(file);

            // Deferred content hash (audit M3): the hash is written only once
            // the document is fully indexed — an interrupted reindex leaves
            // empty hashes behind, which the next run picks up instead of
            // skipping the file as unchanged.
            var docId = repository.UpsertDocument(document with { ContentHash = "" });
            await IndexDocumentAsync(repository, docId, document, cancellationToken);
            repository.SetContentHash(docId, document.ContentHash);
            if (existing is null)
            {
                created++;
            }
            else
            {
                updated++;
            }
        }

        // Files that could not be parsed keep their rows (the file still
        // exists); only rows whose file is truly gone are removed.
        foreach (var invalid in scan.Invalid)
        {
            seenPaths.Add(invalid.RelativePath);
        }

        var removed = 0;
        foreach (var (filePath, row) in existingRows)
        {
            if (!seenPaths.Contains(filePath))
            {
                repository.DeleteByDocId(row.DocId);
                removed++;
            }
        }

        await RegenerateIndexAsync(store, repository, cancellationToken);

        repository.SetSystemInfo("embedding_model_hash", currentFingerprint);
        repository.SetSystemInfo("last_reindex_at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        return new ReindexReport
        {
            Created = created,
            Updated = updated,
            Unchanged = unchanged,
            Removed = removed,
            ModelRebuild = modelRebuild,
            Warnings = warnings,
        };
    }

    // ---------- internals ----------

    private StoreContext NewContext(StoreTarget target, IMarkdownStore store) => new()
    {
        Name = target.Name,
        Store = store,
    };

    private static string DefaultGlobalRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".keepinmd");

    private static NoteRelations NormalizeRelations(NoteRelations? relations) => relations is null
        ? NoteRelations.Empty
        : new NoteRelations
        {
            Related = relations.Related,
            Supersedes = relations.Supersedes,
            SupersededBy = null, // version chains are derivable from doc_key, never user-set on create
        };

    private static MemoryDocument ToMemoryDocument(NoteFile note) => new()
    {
        DocKey = note.Frontmatter.DocKey,
        Title = note.Frontmatter.Title,
        Kind = note.Frontmatter.Kind,
        Status = note.Frontmatter.Status,
        Tags = note.Frontmatter.Tags,
        Summary = note.Frontmatter.Summary,
        Relations = note.Frontmatter.Relations,
        Assets = note.Frontmatter.Assets,
        CreatedAt = note.Frontmatter.CreatedAt,
        UpdatedAt = note.Frontmatter.UpdatedAt,
        ContentHash = ContentHasher.Sha256Hex(note.RawBytes),
        FilePath = note.RelativePath,
        Content = note.Body,
    };

    private static async Task<ExistingNoteInfo> BuildExistingNoteInfoAsync(
        IMarkdownStore store,
        string docKey,
        CancellationToken cancellationToken)
    {
        var active = await store.FindActiveAsync(docKey, cancellationToken);
        NoteFrontmatter frontmatter;
        if (active is not null)
        {
            frontmatter = active.Frontmatter;
        }
        else
        {
            var versions = await store.FindAllAsync(docKey, cancellationToken);
            if (versions.Count == 0)
            {
                // ExistsKeyAsync said the key exists; a race removed it. Re-check
                // would only paper over it — report the conflict as gone.
                throw NotFound($"doc_key '{docKey}' exists but no readable version was found.");
            }

            frontmatter = versions[^1].Frontmatter;
        }

        return new ExistingNoteInfo
        {
            DocKey = frontmatter.DocKey,
            Title = frontmatter.Title,
            Summary = frontmatter.Summary,
            Status = DocumentEnums.ToDbValue(frontmatter.Status),
            UpdatedAt = frontmatter.UpdatedAt,
        };
    }

    private static async Task<NoteFile?> FindLatestAsync(
        IMarkdownStore store,
        string docKey,
        CancellationToken cancellationToken)
    {
        var versions = await store.FindAllAsync(docKey, cancellationToken);
        return versions.Count == 0 ? null : versions[^1];
    }

    private static IReadOnlyList<string> AddUnique(IReadOnlyList<string> values, string value) =>
        values.Contains(value, StringComparer.Ordinal) ? values : [.. values, value];

    /// <summary>
    /// Chunks the body, stores chunks + per-chunk vectors and the summary-level
    /// vector. Sequential on purpose: correctness first, batching later if
    /// embedding becomes the bottleneck.
    /// </summary>
    private async Task IndexDocumentAsync(
        IIndexRepository repository,
        long docId,
        MemoryDocument document,
        CancellationToken cancellationToken)
    {
        var chunks = Chunker.Chunk(document.Content ?? "");
        var chunkIds = repository.ReplaceChunks(docId, chunks);
        for (var i = 0; i < chunks.Count; i++)
        {
            var vector = await _embeddings
                .EmbedAsync(chunks[i].Content, EmbeddingPurpose.Passage, cancellationToken);
            repository.SetChunkVector(chunkIds[i], vector);
        }

        await IndexSummaryVectorAsync(repository, docId, document, cancellationToken);

        // Record WHICH model produced these vectors (audit M3): reindex
        // compares this fingerprint against the current one to decide on a
        // rebuild. Recording at write time — not only at reindex time —
        // keeps "vectors exist but fingerprint missing" a true legacy-data
        // edge instead of the normal first-reindex state.
        repository.SetSystemInfo("embedding_model_hash", _embeddings.ModelFingerprint);
    }

    /// <summary>
    /// Embeds and stores ONLY the summary-channel vector ("title + summary +
    /// tags", schema doc §3). Used for metadata-only updates in overwrite
    /// mode, where the body — and therefore the chunks — is unchanged
    /// (audit M2).
    /// </summary>
    private async Task IndexSummaryVectorAsync(
        IIndexRepository repository,
        long docId,
        MemoryDocument document,
        CancellationToken cancellationToken)
    {
        var summaryText = BuildSummaryEmbedText(document);
        if (!string.IsNullOrWhiteSpace(summaryText))
        {
            var summaryVector = await _embeddings
                .EmbedAsync(summaryText, EmbeddingPurpose.Passage, cancellationToken);
            repository.SetDocumentVector(docId, summaryVector);

            // See IndexDocumentAsync: every vector write records the model
            // fingerprint that produced it (idempotent when both run).
            repository.SetSystemInfo("embedding_model_hash", _embeddings.ModelFingerprint);
        }
    }

    /// <summary>
    /// File-layer relation loader for <see cref="ImpactedReferenceFinder"/>:
    /// the CURRENT relations of a doc_key's active note (null when there is no
    /// active note). Reading the file is what makes the impacted check immune
    /// to a stale arc table (audit M10).
    /// </summary>
    private static Func<string, CancellationToken, Task<NoteRelations?>> LoadActiveRelations(IMarkdownStore store) =>
        async (docKey, cancellationToken) =>
        {
            var note = await store.FindActiveAsync(docKey, cancellationToken);
            return note?.Frontmatter.Relations;
        };

    /// <summary>Text embedded for the summary channel (schema doc §3: title + summary + tags).</summary>
    private static string BuildSummaryEmbedText(MemoryDocument document)
    {
        var parts = new List<string> { document.Title };
        if (!string.IsNullOrWhiteSpace(document.Summary))
        {
            parts.Add(document.Summary);
        }

        parts.AddRange(document.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)));
        return string.Join("\n", parts);
    }

    private static Task RegenerateIndexAsync(
        IMarkdownStore store,
        IIndexRepository repository,
        CancellationToken cancellationToken) =>
        IndexFileWriter.WriteAsync(store.IndexFilePath, repository.ListAll(), cancellationToken);

    private static KeepInMdException Validation(string message) =>
        new(ErrorCode.Validation, message);

    private static KeepInMdException NotFound(string message) =>
        new(ErrorCode.NotFound, message);
}