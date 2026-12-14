namespace KeepInMD.Application;

/// <summary>
/// Store detection shared by both surfaces (CLI verbs and MCP tool calls):
/// walks up from the start directory looking for <c>.memory/</c> or
/// <c>.git</c>, loads the merged config (project over global) and applies
/// the <c>globalMemoryRoot</c> relocation (architecture §7): when the config
/// moves the global store, both roots are reloaded once. An explicit
/// global-root override (tests) always wins and skips the relocation.
/// </summary>
public static class StoreBootstrap
{
    public static (StoreResolver Resolver, StoreSettings Settings) Resolve(
        string? startDirectory,
        string? globalRootOverride)
    {
        var resolver = StoreResolver.Detect(startDirectory, globalRootOverride);
        var settings = ConfigLoader.Load(resolver.GlobalRoot, resolver.ProjectRoot);

        if (globalRootOverride is null
            && settings.GlobalMemoryRoot is not null
            && !PathsEqual(settings.GlobalMemoryRoot, resolver.GlobalRoot))
        {
            resolver = resolver with { GlobalRoot = settings.GlobalMemoryRoot };
            settings = ConfigLoader.Load(resolver.GlobalRoot, resolver.ProjectRoot);
        }

        return (resolver, settings);
    }

    private static bool PathsEqual(string left, string? right) =>
        right is not null
        && string.Equals(
            Path.GetFullPath(ConfigLoader.ExpandHomePath(left)),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}