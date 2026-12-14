using KeepInMD.Domain;

namespace KeepInMD.Application;

/// <summary>One resolved memory store: its wire name ("project"/"global") and root.</summary>
public sealed record StoreTarget
{
    public required string Name { get; init; }

    public required string Root { get; init; }
}

/// <summary>
/// Resolves which stores exist and which one an operation may touch
/// (architecture §3.6, contracts §1.1). The project root is detected by
/// walking up from a start directory until a <c>.memory/</c> folder or a git
/// root (<c>.git</c>) is found; the global root defaults to
/// <c>~/.keepinmd</c>. A store counts as initialized when its root holds a
/// <c>config.json</c> (written by <c>init</c>).
/// </summary>
public sealed record StoreResolver
{
    public const string ProjectStoreName = "project";
    public const string GlobalStoreName = "global";

    /// <summary>Global store root; null when the resolver was built without one.</summary>
    public string? GlobalRoot { get; init; }

    /// <summary>Project store root (<c>&lt;project&gt;/.memory</c>); null when no project was detected. The folder itself need not exist yet.</summary>
    public string? ProjectRoot { get; init; }

    /// <summary>
    /// Detects the resolver from the environment: walks up from
    /// <paramref name="startDirectory"/> (default: current directory) looking
    /// for <c>.memory/</c> or <c>.git</c>; the global root defaults to
    /// <c>~/.keepinmd</c> unless overridden.
    /// </summary>
    public static StoreResolver Detect(string? startDirectory = null, string? globalRootOverride = null)
    {
        var globalRoot = globalRootOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".keepinmd");

        string? projectRoot = null;
        var directory = new DirectoryInfo(startDirectory ?? Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            var memory = Path.Combine(directory.FullName, ".memory");
            if (Directory.Exists(memory)
                || Directory.Exists(Path.Combine(directory.FullName, ".git"))
                || File.Exists(Path.Combine(directory.FullName, ".git")))
            {
                projectRoot = memory;
                break;
            }

            directory = directory.Parent;
        }

        return new StoreResolver { GlobalRoot = globalRoot, ProjectRoot = projectRoot };
    }

    /// <summary>True when the root looks like an initialized store (folder + config.json).</summary>
    public static bool IsInitialized(string? root) =>
        root is not null && Directory.Exists(root) && File.Exists(Path.Combine(root, "config.json"));

    /// <summary>
    /// Write targets (create/update/link/delete) and single-store operations
    /// (reindex, contracts §1.1): explicit scope wins; <c>auto</c> prefers the
    /// project store and falls back to the global one.
    /// </summary>
    public StoreTarget ResolveWriteTarget(StoreScope scope) => scope switch
    {
        StoreScope.Project => RequireInitialized(ProjectRoot, ProjectStoreName),
        StoreScope.Global => RequireInitialized(GlobalRoot, GlobalStoreName),
        StoreScope.Auto => ResolveWriteTargetFallback(),
        StoreScope.Both => throw new KeepInMdException(
            ErrorCode.Validation,
            "'both' is only valid for read operations; writes target a single store."),
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown store scope."),
    };

    /// <summary>
    /// Read targets (search/get): explicit project/global resolve to that
    /// store; <c>both</c>/<c>auto</c> list every initialized store, project
    /// first. Throws when no store is available at all.
    /// </summary>
    public IReadOnlyList<StoreTarget> ResolveReadTargets(StoreScope scope)
    {
        switch (scope)
        {
            case StoreScope.Project:
                return [RequireInitialized(ProjectRoot, ProjectStoreName)];
            case StoreScope.Global:
                return [RequireInitialized(GlobalRoot, GlobalStoreName)];
            case StoreScope.Both:
            case StoreScope.Auto:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown store scope.");
        }

        var targets = new List<StoreTarget>(2);
        if (IsInitialized(ProjectRoot))
        {
            targets.Add(new StoreTarget { Name = ProjectStoreName, Root = ProjectRoot! });
        }

        if (IsInitialized(GlobalRoot))
        {
            targets.Add(new StoreTarget { Name = GlobalStoreName, Root = GlobalRoot! });
        }

        if (targets.Count == 0)
        {
            throw NotInitializedError();
        }

        return targets;
    }

    private StoreTarget ResolveWriteTargetFallback()
    {
        if (IsInitialized(ProjectRoot))
        {
            return new StoreTarget { Name = ProjectStoreName, Root = ProjectRoot! };
        }

        if (IsInitialized(GlobalRoot))
        {
            return new StoreTarget { Name = GlobalStoreName, Root = GlobalRoot! };
        }

        throw NotInitializedError();
    }

    private static StoreTarget RequireInitialized(string? root, string name) =>
        IsInitialized(root)
            ? new StoreTarget { Name = name, Root = root! }
            : throw new KeepInMdException(
                ErrorCode.StoreNotInitialized,
                $"the '{name}' memory store is not initialized; run `keepinmd init` (CLI) or `memory_init` (MCP) first.");

    private static KeepInMdException NotInitializedError() =>
        new(
            ErrorCode.StoreNotInitialized,
            "no initialized memory store found; run `keepinmd init` (CLI) or `memory_init` (MCP) first.");
}