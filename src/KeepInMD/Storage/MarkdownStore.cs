using System.Globalization;
using System.Text;
using KeepInMD.Domain;

namespace KeepInMD.Storage;

/// <summary>
/// File-level operations on a memory store (the source of truth). The
/// disposable SQLite index is NOT touched here: file-first means every
/// mutation lands on disk atomically before anything else happens.
/// </summary>
public interface IMarkdownStore
{
    /// <summary>Store root (absolute).</summary>
    string Root { get; }

    string ConfigPath { get; }

    string IndexFilePath { get; }

    string DatabasePath { get; }

    string ArchiveDirectory { get; }

    string AssetsDirectory { get; }

    /// <summary>Folder of a note kind under the store root (e.g. <c>troubleshooting/</c>).</summary>
    string KindDirectory(DocumentKind kind);

    /// <summary>Creates the folder structure and the default config.json. Idempotent.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans all note files (kind folders + .archive, recursive; assets and
    /// root-level files excluded). Invalid frontmatter is collected as
    /// warnings, never thrown.
    /// </summary>
    Task<StoreScan> ScanAsync(CancellationToken cancellationToken = default);

    /// <summary>True when any file in the store carries this doc_key (any status).</summary>
    Task<bool> ExistsKeyAsync(string docKey, CancellationToken cancellationToken = default);

    /// <summary>The active version of a doc_key, or null.</summary>
    Task<NoteFile?> FindActiveAsync(string docKey, CancellationToken cancellationToken = default);

    /// <summary>All versions of a doc_key (any status), ordered by created_at.</summary>
    Task<IReadOnlyList<NoteFile>> FindAllAsync(string docKey, CancellationToken cancellationToken = default);

    /// <summary>Reads and parses one note file by store-relative path.</summary>
    Task<NoteFile> ReadFileAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Next available file name <c>&lt;YYYY-MM&gt;_&lt;doc_key&gt;[-N].md</c> under the
    /// kind folder (N disambiguates same-month versions). Does not create the file.
    /// </summary>
    Task<string> ResolveFilePathAsync(DocumentKind kind, string docKey, CancellationToken cancellationToken = default);

    /// <summary>Creates a NEW note file (active). Returns the store-relative path.</summary>
    Task<string> CreateNoteAsync(NoteFrontmatter frontmatter, string contentMd, CancellationToken cancellationToken = default);

    /// <summary>Rewrites an existing file in place (overwrite update mode). Returns the path.</summary>
    Task<string> OverwriteNoteAsync(string relativePath, NoteFrontmatter frontmatter, string contentMd, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the old file superseded (status + relations.superseded_by) and
    /// writes the successor as a new file with the same doc_key. Returns the
    /// new store-relative path.
    /// </summary>
    Task<string> SupersedeAsync(string oldRelativePath, NoteFrontmatter newFrontmatter, string newContentMd, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-delete: rewrites status=archived and moves the file into .archive/.
    /// Returns the new store-relative path.
    /// </summary>
    Task<string> MoveToArchiveAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>Hard-deletes a note file.</summary>
    Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>Generic atomic write of full file content (store-relative path).</summary>
    Task WriteAtomicAsync(string relativePath, string content, CancellationToken cancellationToken = default);
}

/// <summary>Default filesystem implementation of <see cref="IMarkdownStore"/>.</summary>
public sealed class MarkdownStore : IMarkdownStore
{
    /// <summary>Default config.json content (brief §5).</summary>
    internal const string DefaultConfigJson = """
    {
      "globalMemoryRoot": "~/.keepinmd",
      "updateMode": "superseded",
      "deleteMode": "soft",
      "embedding": {
        "provider": "onnx",
        "modelPath": "multilingual-e5-small.onnx",
        "tokenizerPath": "multilingual-e5-small.tokenizer.json",
        "dimension": 384,
        "maxTokens": 512
      },
      "search": {
        "topK": 6,
        "rrf": {
          "k": 60,
          "weights": { "summary": 0.40, "chunk": 0.35, "fts": 0.25 }
        }
      }
    }
    """;

    public string Root { get; }

    public MarkdownStore(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        Root = Path.GetFullPath(root);
    }

    public string ConfigPath => Path.Combine(Root, "config.json");

    public string IndexFilePath => Path.Combine(Root, "INDEX.md");

    public string DatabasePath => Path.Combine(Root, "memory.db");

    public string ArchiveDirectory => Path.Combine(Root, ".archive");

    public string AssetsDirectory => Path.Combine(Root, "assets");

    public string KindDirectory(DocumentKind kind) => Path.Combine(Root, DocumentEnums.ToDbValue(kind));

    // ---------- initialization ----------

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Root);
        foreach (DocumentKind kind in Enum.GetValues<DocumentKind>())
        {
            Directory.CreateDirectory(KindDirectory(kind));
        }

        Directory.CreateDirectory(AssetsDirectory);
        Directory.CreateDirectory(ArchiveDirectory);

        if (!File.Exists(ConfigPath))
        {
            // Atomic like every other write (audit L26): a crash mid-write
            // must not leave a truncated config.json behind.
            await AtomicFileWriter.WriteAllTextAsync(ConfigPath, DefaultConfigJson + "\n", cancellationToken);
        }
    }

    // ---------- scanning & lookup ----------

    public async Task<StoreScan> ScanAsync(CancellationToken cancellationToken = default)
    {
        var files = new List<NoteFile>();
        var invalid = new List<InvalidNoteFile>();

        foreach (var candidate in EnumerateCandidateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = ToRelative(candidate);
            try
            {
                var noteFile = await ReadFileCoreAsync(candidate, relative, cancellationToken);
                files.Add(noteFile);
            }
            catch (FrontmatterException ex)
            {
                invalid.Add(new InvalidNoteFile(relative, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable files (transient AV locks, permission problems)
                // must not abort the whole scan: they surface as warnings on
                // the same channel as invalid frontmatter, so reindex still
                // reconciles everything else.
                invalid.Add(new InvalidNoteFile(relative, $"file could not be read: {ex.Message}"));
            }
        }

        files.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        invalid.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return new StoreScan(files, invalid);
    }

    public async Task<bool> ExistsKeyAsync(string docKey, CancellationToken cancellationToken = default)
    {
        DocKeyValidator.Validate(docKey);
        foreach (var candidate in EnumerateCandidateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frontmatter = await TryReadFrontmatterAsync(candidate, cancellationToken);
            if (frontmatter is { DocKey: var key } && string.Equals(key, docKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<NoteFile?> FindActiveAsync(string docKey, CancellationToken cancellationToken = default)
    {
        DocKeyValidator.Validate(docKey);
        NoteFile? active = null;
        foreach (var candidate in EnumerateCandidateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var noteFile = await TryReadNoteAsync(candidate, cancellationToken);
            if (noteFile is null || !MatchesKey(noteFile, docKey))
            {
                continue;
            }

            if (noteFile.Frontmatter.Status != DocumentStatus.Active)
            {
                continue;
            }

            // Deterministic arbitration on duplicates (which the invariants
            // forbid but races or crashes can leave behind): the
            // lexicographically smallest path always wins, so concurrent
            // readers agree on which active version is canonical.
            if (active is null || string.CompareOrdinal(noteFile.RelativePath, active.RelativePath) < 0)
            {
                active = noteFile;
            }
        }

        return active;
    }

    public async Task<IReadOnlyList<NoteFile>> FindAllAsync(string docKey, CancellationToken cancellationToken = default)
    {
        DocKeyValidator.Validate(docKey);
        var matches = new List<NoteFile>();
        foreach (var candidate in EnumerateCandidateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var noteFile = await TryReadNoteAsync(candidate, cancellationToken);
            if (noteFile is not null && MatchesKey(noteFile, docKey))
            {
                matches.Add(noteFile);
            }
        }

        matches.Sort(static (a, b) => a.Frontmatter.CreatedAt.CompareTo(b.Frontmatter.CreatedAt));
        return matches;
    }

    public async Task<NoteFile> ReadFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var fullPath = PathGuard.EnsureInside(Root, relativePath);
        if (!File.Exists(fullPath))
        {
            throw new KeepInMdException(ErrorCode.NotFound, $"note file '{relativePath}' not found.");
        }

        return await ReadFileCoreAsync(fullPath, ToRelative(fullPath), cancellationToken);
    }

    // ---------- path resolution ----------

    public Task<string> ResolveFilePathAsync(DocumentKind kind, string docKey, CancellationToken cancellationToken = default)
    {
        DocKeyValidator.Validate(docKey);
        var directory = KindDirectory(kind);
        Directory.CreateDirectory(directory);
        var baseName = CurrentMonthPrefix() + "_" + docKey;
        return Task.FromResult(ToRelative(ResolveAvailablePath(directory, baseName)));
    }

    // ---------- mutations ----------

    public async Task<string> CreateNoteAsync(NoteFrontmatter frontmatter, string contentMd, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frontmatter);
        DocKeyValidator.Validate(frontmatter.DocKey);
        EnsureValidWrite(frontmatter, contentMd, requireActive: true);

        // Pre-check (audit M6): an active version already on disk means this
        // create would duplicate it — fail before writing anything. Races
        // that pass this check are still arbitrated after the write below.
        var existing = await FindActiveAsync(frontmatter.DocKey, cancellationToken);
        if (existing is not null)
        {
            throw new KeepInMdException(
                ErrorCode.Conflict,
                $"an active note for doc_key '{frontmatter.DocKey}' already exists ('{existing.RelativePath}').");
        }

        var fullPath = await ResolveFilePathAsync(frontmatter.Kind, frontmatter.DocKey, cancellationToken);
        var content = FrontmatterParser.Serialize(frontmatter, contentMd);
        await AtomicFileWriter.WriteAllTextAsync(Path.Combine(Root, fullPath), content, cancellationToken);

        // Concurrent creates can pass the caller's "key is free" check before
        // either write lands, leaving two active files for the same doc_key.
        // Arbitrate after the fact: the lexicographically smallest path wins
        // and the loser removes ITS OWN file, then reports the conflict —
        // each writer only ever deletes what it created, so the arbitration
        // can never destroy either note.
        var winner = await FindActiveAsync(frontmatter.DocKey, cancellationToken);
        if (winner is not null && !string.Equals(winner.RelativePath, fullPath, StringComparison.Ordinal))
        {
            await AtomicFileWriter.DeleteAsync(Path.Combine(Root, fullPath), cancellationToken);
            throw new KeepInMdException(
                ErrorCode.Conflict,
                $"an active note for doc_key '{frontmatter.DocKey}' already exists ('{winner.RelativePath}'); concurrent create lost arbitration.");
        }

        return fullPath;
    }

    public async Task<string> OverwriteNoteAsync(string relativePath, NoteFrontmatter frontmatter, string contentMd, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frontmatter);
        var fullPath = PathGuard.EnsureInside(Root, relativePath);
        var existing = await TryReadNoteAsync(fullPath, cancellationToken)
            ?? throw new KeepInMdException(ErrorCode.NotFound, $"note file '{relativePath}' not found.");

        if (!string.Equals(existing.Frontmatter.DocKey, frontmatter.DocKey, StringComparison.Ordinal))
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"doc_key cannot change on update (file holds '{existing.Frontmatter.DocKey}', got '{frontmatter.DocKey}').");
        }

        EnsureValidWrite(frontmatter, contentMd, requireActive: false);

        var content = FrontmatterParser.Serialize(frontmatter, contentMd);
        await AtomicFileWriter.WriteAllTextAsync(fullPath, content, cancellationToken);
        return relativePath;
    }

    public async Task<string> SupersedeAsync(string oldRelativePath, NoteFrontmatter newFrontmatter, string newContentMd, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newFrontmatter);
        var oldFullPath = PathGuard.EnsureInside(Root, oldRelativePath);
        var oldNote = await TryReadNoteAsync(oldFullPath, cancellationToken)
            ?? throw new KeepInMdException(ErrorCode.NotFound, $"note file '{oldRelativePath}' not found.");

        if (oldNote.Frontmatter.Status != DocumentStatus.Active)
        {
            throw new KeepInMdException(
                ErrorCode.Conflict,
                $"note file '{oldRelativePath}' is '{DocumentEnums.ToDbValue(oldNote.Frontmatter.Status)}'; only an active note can be superseded.");
        }

        if (!string.Equals(oldNote.Frontmatter.DocKey, newFrontmatter.DocKey, StringComparison.Ordinal))
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                "supersede keeps the doc_key: the successor must reuse the existing one.");
        }

        EnsureValidWrite(newFrontmatter, newContentMd, requireActive: true);

        var newRelativePath = await ResolveFilePathAsync(newFrontmatter.Kind, newFrontmatter.DocKey, cancellationToken);

        // Serialize BOTH versions before writing either one. If the successor
        // write fails (disk full, locked folder), the old file is still the
        // untouched active note — the update simply did not happen and a retry
        // converges. The successor is then written FIRST and the old file
        // marked superseded second: a crash in between leaves two active
        // versions on disk, which FindActiveAsync arbitrates deterministically
        // and reindex reports — recoverable. The reverse order would leave the
        // old file superseded while the successor never lands, and an update
        // needs an active note to proceed: an unrecoverable orphan.
        var supersededOld = oldNote.Frontmatter with
        {
            Status = DocumentStatus.Superseded,
            Relations = oldNote.Frontmatter.Relations with { SupersededBy = newRelativePath },
        };
        var oldContent = FrontmatterParser.Serialize(supersededOld, oldNote.Body);
        var newContent = FrontmatterParser.Serialize(newFrontmatter, newContentMd);

        await AtomicFileWriter.WriteAllTextAsync(Path.Combine(Root, newRelativePath), newContent, cancellationToken);
        await AtomicFileWriter.WriteAllTextAsync(oldFullPath, oldContent, cancellationToken);
        return newRelativePath;
    }

    public async Task<string> MoveToArchiveAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var fullPath = PathGuard.EnsureInside(Root, relativePath);
        var note = await TryReadNoteAsync(fullPath, cancellationToken)
            ?? throw new KeepInMdException(ErrorCode.NotFound, $"note file '{relativePath}' not found.");

        // Defense in depth (audit L26): only an active note can be archived.
        // The service only ever passes the active version; this keeps a
        // double archive (or archiving a superseded file) from silently
        // rewriting lifecycle state.
        if (note.Frontmatter.Status != DocumentStatus.Active)
        {
            throw new KeepInMdException(
                ErrorCode.Conflict,
                $"note file '{relativePath}' is '{DocumentEnums.ToDbValue(note.Frontmatter.Status)}'; only an active note can be archived.");
        }

        Directory.CreateDirectory(ArchiveDirectory);
        var baseName = Path.GetFileNameWithoutExtension(fullPath);
        var destination = ResolveAvailablePath(ArchiveDirectory, baseName);

        // Rewrite status=archived into the archived copy (updated_at untouched:
        // the content did not change, only the lifecycle state), then remove
        // the original. A crash in between leaves two copies — reindex and the
        // DB reconcile them; losing the note would not.
        var archived = note.Frontmatter with { Status = DocumentStatus.Archived };
        var content = FrontmatterParser.Serialize(archived, note.Body);
        await AtomicFileWriter.WriteAllTextAsync(destination, content, cancellationToken);
        await AtomicFileWriter.DeleteAsync(fullPath, cancellationToken);
        return ToRelative(destination);
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var fullPath = PathGuard.EnsureInside(Root, relativePath);
        if (!File.Exists(fullPath))
        {
            throw new KeepInMdException(ErrorCode.NotFound, $"note file '{relativePath}' not found.");
        }

        return AtomicFileWriter.DeleteAsync(fullPath, cancellationToken);
    }

    public async Task WriteAtomicAsync(string relativePath, string content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var fullPath = PathGuard.EnsureInside(Root, relativePath);
        await AtomicFileWriter.WriteAllTextAsync(fullPath, content, cancellationToken);
    }

    // ---------- internals ----------

    private static void EnsureValidWrite(NoteFrontmatter frontmatter, string contentMd, bool requireActive)
    {
        if (requireActive && frontmatter.Status != DocumentStatus.Active)
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"new notes must be active (got '{DocumentEnums.ToDbValue(frontmatter.Status)}').");
        }

        if (string.IsNullOrWhiteSpace(contentMd))
        {
            throw new KeepInMdException(ErrorCode.Validation, "note content must not be empty.");
        }
    }

    private static bool MatchesKey(NoteFile note, string docKey) =>
        string.Equals(note.Frontmatter.DocKey, docKey, StringComparison.Ordinal);

    private async Task<NoteFile> ReadFileCoreAsync(string fullPath, string relativePath, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var text = Encoding.UTF8.GetString(bytes);
        var (frontmatter, body) = FrontmatterParser.Parse(text, relativePath);
        return new NoteFile
        {
            RelativePath = relativePath,
            RawBytes = bytes,
            Frontmatter = frontmatter,
            Body = body,
        };
    }

    private async Task<NoteFile?> TryReadNoteAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadFileCoreAsync(fullPath, ToRelative(fullPath), cancellationToken);
        }
        catch (FrontmatterException)
        {
            return null; // invalid files surface through ScanAsync, not through lookups
        }
    }

    private async Task<NoteFrontmatter?> TryReadFrontmatterAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            // Same decoding as ReadFileCoreAsync (audit M12): bytes → UTF-8
            // with replacement fallback. The old ReadAllTextAsync also decoded
            // UTF-16 BOM files, so ExistsKeyAsync could see keys that no
            // lookup or reindex would ever resolve — inconsistent views of
            // the same store.
            var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
            var text = Encoding.UTF8.GetString(bytes);
            var (frontmatter, _) = FrontmatterParser.Parse(text, ToRelative(fullPath));
            return frontmatter;
        }
        catch (FrontmatterException)
        {
            return null;
        }
    }

    /// <summary>
    /// All note files: kind folders + .archive, recursive. Root-level files
    /// (INDEX.md), assets/ and the database are excluded by construction.
    /// </summary>
    private IEnumerable<string> EnumerateCandidateFiles()
    {
        foreach (DocumentKind kind in Enum.GetValues<DocumentKind>())
        {
            foreach (var file in EnumerateMdFiles(KindDirectory(kind)))
            {
                yield return file;
            }
        }

        foreach (var file in EnumerateMdFiles(ArchiveDirectory))
        {
            yield return file;
        }
    }

    private static IEnumerable<string> EnumerateMdFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories))
        {
            yield return file;
        }
    }

    private static string ResolveAvailablePath(string directory, string baseName)
    {
        var candidate = Path.Combine(directory, baseName + ".md");
        var suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName}-{suffix}.md");
            suffix++;
        }

        return candidate;
    }

    private static string CurrentMonthPrefix() =>
        DateTime.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private string ToRelative(string fullPath) =>
        Path.GetFullPath(fullPath)[Root.Length..].TrimStart(Path.DirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
}