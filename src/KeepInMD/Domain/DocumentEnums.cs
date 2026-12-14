namespace KeepInMD.Domain;

/// <summary>Note topic classification (frontmatter <c>kind</c>, DB check constraint).</summary>
public enum DocumentKind
{
    Architecture,
    Troubleshooting,
    Guides,
    Sessions,
}

/// <summary>Lifecycle state of a note file (frontmatter <c>status</c>).</summary>
public enum DocumentStatus
{
    Active,
    Superseded,
    Archived,
}

/// <summary>Relation arc types stored in <c>document_relations</c>.</summary>
public enum RelationType
{
    Related,
    Supersedes,
}

/// <summary>How <c>memory_update</c> applies changes to an existing note.</summary>
public enum UpdateMode
{
    Superseded,
    Overwrite,
}

/// <summary>How <c>memory_delete</c> removes a note.</summary>
public enum DeleteMode
{
    Soft,
    Hard,
}

/// <summary>Which store(s) an operation targets (CLI/MCP <c>store</c> parameter).</summary>
public enum StoreScope
{
    Project,
    Global,
    Both,
    Auto,
}

/// <summary>Status filter for search requests (<c>all</c> clears the status filter).</summary>
public enum SearchStatusFilter
{
    Active,
    Superseded,
    Archived,
    All,
}

/// <summary>
/// Mapping between enums and their on-disk/on-DB string values
/// (frontmatter YAML + SQLite check constraints use the same vocabulary).
/// </summary>
public static class DocumentEnums
{
    public static string ToDbValue(this DocumentKind kind) => kind switch
    {
        DocumentKind.Architecture => "architecture",
        DocumentKind.Troubleshooting => "troubleshooting",
        DocumentKind.Guides => "guides",
        DocumentKind.Sessions => "sessions",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string ToDbValue(this DocumentStatus status) => status switch
    {
        DocumentStatus.Active => "active",
        DocumentStatus.Superseded => "superseded",
        DocumentStatus.Archived => "archived",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static string ToDbValue(this RelationType type) => type switch
    {
        RelationType.Related => "related",
        RelationType.Supersedes => "supersedes",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static string ToDbValue(this UpdateMode mode) => mode switch
    {
        UpdateMode.Superseded => "superseded",
        UpdateMode.Overwrite => "overwrite",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static string ToDbValue(this DeleteMode mode) => mode switch
    {
        DeleteMode.Soft => "soft",
        DeleteMode.Hard => "hard",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static string ToDbValue(this StoreScope scope) => scope switch
    {
        StoreScope.Project => "project",
        StoreScope.Global => "global",
        StoreScope.Both => "both",
        StoreScope.Auto => "auto",
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

    public static string ToDbValue(this SearchStatusFilter filter) => filter switch
    {
        SearchStatusFilter.Active => "active",
        SearchStatusFilter.Superseded => "superseded",
        SearchStatusFilter.Archived => "archived",
        SearchStatusFilter.All => "all",
        _ => throw new ArgumentOutOfRangeException(nameof(filter)),
    };

    /// <summary>Case-insensitive parse of <c>kind</c>; unknown values return false.</summary>
    public static bool TryParseKind(string? value, out DocumentKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "architecture": kind = DocumentKind.Architecture; return true;
            case "troubleshooting": kind = DocumentKind.Troubleshooting; return true;
            case "guides": kind = DocumentKind.Guides; return true;
            case "sessions": kind = DocumentKind.Sessions; return true;
            default: kind = default; return false;
        }
    }

    /// <summary>Case-insensitive parse of <c>status</c>; unknown values return false.</summary>
    public static bool TryParseStatus(string? value, out DocumentStatus status)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "active": status = DocumentStatus.Active; return true;
            case "superseded": status = DocumentStatus.Superseded; return true;
            case "archived": status = DocumentStatus.Archived; return true;
            default: status = default; return false;
        }
    }
}