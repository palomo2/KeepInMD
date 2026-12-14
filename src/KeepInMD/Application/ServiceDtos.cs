using KeepInMD.Domain;

namespace KeepInMD.Application;

// Request/response DTOs of the application layer (contracts §3): the CLI
// "--json" output and the MCP tool results serialize THESE types (single
// serialization path, contracts §4). Enum-like fields are plain strings so
// the wire format does not depend on the surface's converter setup; the
// domain SearchHit is reused as-is for search results (its Kind/Status
// enums require JsonStringEnumConverter at the surface — CLI/MCP own that).

// ---------- init ----------

/// <summary>Input of <c>memory_init</c> / <c>keepinmd init</c>.</summary>
public sealed record InitRequest
{
    /// <summary>"project" or "global"; null defaults to project.</summary>
    public string? Store { get; init; }

    /// <summary>Explicit store root (<c>--root</c>); overrides detection.</summary>
    public string? RootOverride { get; init; }
}

/// <summary>Output of <c>memory_init</c> (contracts §3.1).</summary>
public sealed record InitResult
{
    public required string StoreRoot { get; init; }

    public required string ConfigPath { get; init; }

    public required bool AlreadyInitialized { get; init; }
}

// ---------- create ----------

/// <summary>Input of <c>memory_create</c> (contracts §3.2).</summary>
public sealed record CreateNoteRequest
{
    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required DocumentKind Kind { get; init; }

    public string? Summary { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Optional relation arcs (related / supersedes); SupersededBy is ignored.</summary>
    public NoteRelations? Relations { get; init; }

    public required string ContentMd { get; init; }

    public StoreScope Store { get; init; } = StoreScope.Auto;
}

/// <summary>Output of <c>memory_create</c> (contracts §3.2).</summary>
public sealed record CreateNoteResult
{
    public required string DocKey { get; init; }

    public required string Title { get; init; }

    /// <summary>Store-root-relative path (forward slashes).</summary>
    public required string FilePath { get; init; }

    public required string Store { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Existing-note metadata carried by <see cref="CreateConflictException"/> (contracts §3.2).</summary>
public sealed record ExistingNoteInfo
{
    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required string Summary { get; init; }

    public required string Status { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Raised when <c>create</c> hits an existing doc_key (exit code 3). The
/// message never echoes note content; the existing metadata rides along in
/// <see cref="Existing"/> so the caller decides between update and a new key.
/// </summary>
public sealed class CreateConflictException : KeepInMdException
{
    public ExistingNoteInfo Existing { get; }

    public CreateConflictException(ExistingNoteInfo existing)
        : base(
            ErrorCode.Conflict,
            $"doc_key '{existing.DocKey}' already exists in this store; use update to modify it or choose a different doc_key.")
    {
        Existing = existing;
    }
}

// ---------- update ----------

/// <summary>Input of <c>memory_update</c> (contracts §3.3). Null fields stay unchanged.</summary>
public sealed record UpdateNoteRequest
{
    public required string DocKey { get; init; }

    public string? Title { get; init; }

    public string? Summary { get; init; }

    public IReadOnlyList<string>? Tags { get; init; }

    public string? ContentMd { get; init; }

    /// <summary>Null takes the configured <c>updateMode</c> (default superseded).</summary>
    public UpdateMode? Mode { get; init; }

    public StoreScope Store { get; init; } = StoreScope.Auto;
}

/// <summary>Output of <c>memory_update</c> (contracts §3.3).</summary>
public sealed record UpdateNoteResult
{
    public required string DocKey { get; init; }

    /// <summary>Anti-errore reminder: the title the note had before this update.</summary>
    public required string PreviousTitle { get; init; }

    public required string FilePath { get; init; }

    /// <summary>Status of the resulting active version ("active").</summary>
    public required string Status { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Doc keys of active notes with a relation arc toward this doc_key.</summary>
    public required IReadOnlyList<string> ImpactedReferences { get; init; }
}

// ---------- search ----------

/// <summary>Output of <c>memory_search</c> (contracts §3.4). Hits reuse the domain <see cref="SearchHit"/>.</summary>
public sealed record SearchResult
{
    public required int Count { get; init; }

    public required IReadOnlyList<SearchHit> Hits { get; init; }
}

// ---------- get ----------

/// <summary>Input of <c>memory_get</c> (contracts §3.5).</summary>
public sealed record GetNoteRequest
{
    public required string DocKey { get; init; }

    public StoreScope Store { get; init; } = StoreScope.Auto;

    public bool AllVersions { get; init; }
}

/// <summary>Output of <c>memory_get</c> (contracts §3.5); <see cref="Versions"/> only with allVersions.</summary>
public sealed record GetNoteResult
{
    public required string DocKey { get; init; }

    public required string Title { get; init; }

    public required string Kind { get; init; }

    public required string Status { get; init; }

    public required IReadOnlyList<string> Tags { get; init; }

    public required string Summary { get; init; }

    public required NoteRelationsDto Relations { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public required string FilePath { get; init; }

    public required string Content { get; init; }

    public IReadOnlyList<NoteVersionInfo>? Versions { get; init; }
}

/// <summary>Relations block of <see cref="GetNoteResult"/>.</summary>
public sealed record NoteRelationsDto
{
    public required IReadOnlyList<string> Related { get; init; }

    public required IReadOnlyList<string> Supersedes { get; init; }

    public string? SupersededBy { get; init; }
}

/// <summary>One version entry of <see cref="GetNoteResult.Versions"/>.</summary>
public sealed record NoteVersionInfo
{
    public required string Status { get; init; }

    public required string FilePath { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

// ---------- link ----------

/// <summary>Input of <c>memory_link</c> (contracts §3.6).</summary>
public sealed record LinkNoteRequest
{
    public required string SourceKey { get; init; }

    public required string TargetKey { get; init; }

    public required RelationType Type { get; init; }

    public StoreScope Store { get; init; } = StoreScope.Auto;
}

/// <summary>Output of <c>memory_link</c> (contracts §3.6).</summary>
public sealed record LinkResult
{
    public required bool Ok { get; init; }

    public required string SourceKey { get; init; }

    public required string TargetKey { get; init; }

    public required string Type { get; init; }

    /// <summary>Notes whose frontmatter/relations changed (always 1: links are one-way arcs).</summary>
    public required int RelationsUpdated { get; init; }
}

// ---------- delete ----------

/// <summary>Input of <c>memory_delete</c> (contracts §3.7).</summary>
public sealed record DeleteNoteRequest
{
    public required string DocKey { get; init; }

    /// <summary>Null takes the configured <c>deleteMode</c> (default soft).</summary>
    public bool? Hard { get; init; }

    public StoreScope Store { get; init; } = StoreScope.Auto;
}

/// <summary>Output of <c>memory_delete</c> (contracts §3.7).</summary>
public sealed record DeleteNoteResult
{
    public required string DocKey { get; init; }

    /// <summary>"soft" or "hard".</summary>
    public required string Mode { get; init; }

    public required IReadOnlyList<string> ImpactedReferences { get; init; }
}

// ---------- reindex ----------

/// <summary>Input of <c>memory_reindex</c> (contracts §3.8).</summary>
public sealed record ReindexRequest
{
    public bool Full { get; init; }

    /// <summary>One store per invocation: project when resolvable, else global.</summary>
    public StoreScope Store { get; init; } = StoreScope.Auto;
}

/// <summary>Output of <c>memory_reindex</c> (contracts §3.8).</summary>
public sealed record ReindexReport
{
    public required int Created { get; init; }

    public required int Updated { get; init; }

    public required int Unchanged { get; init; }

    public required int Removed { get; init; }

    /// <summary>True when the ONNX model fingerprint changed (or --full): everything was rebuilt.</summary>
    public required bool ModelRebuild { get; init; }

    /// <summary>Per-file problems (invalid frontmatter, ...); store-relative paths only.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }
}