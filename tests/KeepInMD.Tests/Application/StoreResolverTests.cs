using KeepInMD.Application;
using KeepInMD.Domain;

namespace KeepInMD.Tests.Application;

/// <summary>
/// Store detection and resolution rules (architecture §3.6, contracts §1.1):
/// project root via git/.memory walk-up, initialization gate, write-target
/// precedence (explicit &gt; auto), read-target ordering (project first).
/// </summary>
public class StoreResolverTests : IDisposable
{
    private readonly TempStore _temp = new("keepinmd-resolver");

    [Fact]
    public void Detect_WalksUpFromNestedDirectoryToGitRoot()
    {
        var repo = Path.Combine(_temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var nested = Path.Combine(repo, "src", "deep", "inside");
        Directory.CreateDirectory(nested);
        var globalRoot = Path.Combine(_temp.Path, "global");

        var resolver = StoreResolver.Detect(nested, globalRoot);

        Assert.Equal(Path.GetFullPath(Path.Combine(repo, ".memory")), Path.GetFullPath(resolver.ProjectRoot!));
        Assert.Equal(globalRoot, resolver.GlobalRoot);
    }

    [Fact]
    public void Detect_FindsMemoryFolderWithoutGit()
    {
        var repo = Path.Combine(_temp.Path, "plain-repo");
        Directory.CreateDirectory(Path.Combine(repo, ".memory"));
        var nested = Path.Combine(repo, "src");
        Directory.CreateDirectory(nested);

        var resolver = StoreResolver.Detect(nested, globalRootOverride: Path.Combine(_temp.Path, "g"));

        Assert.Equal(Path.GetFullPath(Path.Combine(repo, ".memory")), Path.GetFullPath(resolver.ProjectRoot!));
    }

    [Fact]
    public void Detect_NoMarker_UpTheTree_ProjectRootStaysNull()
    {
        // No .git and no .memory anywhere up the tree from the start directory:
        // the walk terminates at the drive root without detecting a project.
        var start = Path.Combine(_temp.Path, "orphan", "dir");
        Directory.CreateDirectory(start);

        var resolver = StoreResolver.Detect(start, globalRootOverride: Path.Combine(_temp.Path, "g"));

        // The temp path may sit under a git-tracked folder in theory; the
        // contract only guarantees "no detection above the temp root", which we
        // assert by checking the resolved root is not inside the temp tree.
        if (resolver.ProjectRoot is not null)
        {
            Assert.False(
                Path.GetFullPath(resolver.ProjectRoot)
                    .StartsWith(Path.GetFullPath(_temp.Path), StringComparison.Ordinal));
        }
    }

    [Fact]
    public void IsInitialized_RequiresFolderAndConfig()
    {
        var root = Path.Combine(_temp.Path, "store");

        Assert.False(StoreResolver.IsInitialized(root));

        Directory.CreateDirectory(root);
        Assert.False(StoreResolver.IsInitialized(root));

        File.WriteAllText(Path.Combine(root, "config.json"), "{}");
        Assert.True(StoreResolver.IsInitialized(root));
        Assert.False(StoreResolver.IsInitialized(null));
    }

    [Fact]
    public void ResolveWriteTarget_ExplicitScopeWins()
    {
        var resolver = NewResolver(projectInitialized: false, globalInitialized: true);

        var global = resolver.ResolveWriteTarget(StoreScope.Global);
        Assert.Equal(StoreResolver.GlobalStoreName, global.Name);
        Assert.Equal(Path.GetFullPath(GlobalRoot), Path.GetFullPath(global.Root));

        // Auto falls back to the only initialized store.
        var auto = resolver.ResolveWriteTarget(StoreScope.Auto);
        Assert.Equal(StoreResolver.GlobalStoreName, auto.Name);

        var ex = Assert.Throws<KeepInMdException>(
            () => resolver.ResolveWriteTarget(StoreScope.Project));
        Assert.Equal(ErrorCode.StoreNotInitialized, ex.Code);
    }

    [Fact]
    public void ResolveWriteTarget_BothIsReadsOnly()
    {
        var resolver = NewResolver(projectInitialized: true, globalInitialized: false);

        var ex = Assert.Throws<KeepInMdException>(() => resolver.ResolveWriteTarget(StoreScope.Both));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public void ResolveWriteTarget_NothingInitialized_Throws()
    {
        var resolver = NewResolver(projectInitialized: false, globalInitialized: false);

        var ex = Assert.Throws<KeepInMdException>(() => resolver.ResolveWriteTarget(StoreScope.Auto));
        Assert.Equal(ErrorCode.StoreNotInitialized, ex.Code);
    }

    [Fact]
    public void ResolveReadTargets_BothListsProjectFirst()
    {
        var resolver = NewResolver(projectInitialized: true, globalInitialized: true);

        var targets = resolver.ResolveReadTargets(StoreScope.Both);

        Assert.Equal(2, targets.Count);
        Assert.Equal(StoreResolver.ProjectStoreName, targets[0].Name);
        Assert.Equal(StoreResolver.GlobalStoreName, targets[1].Name);

        // Auto behaves like Both for reads.
        var autoTargets = resolver.ResolveReadTargets(StoreScope.Auto);
        Assert.Equal(2, autoTargets.Count);
    }

    [Fact]
    public void ResolveReadTargets_NothingInitialized_Throws()
    {
        var resolver = NewResolver(projectInitialized: false, globalInitialized: false);

        var ex = Assert.Throws<KeepInMdException>(() => resolver.ResolveReadTargets(StoreScope.Auto));
        Assert.Equal(ErrorCode.StoreNotInitialized, ex.Code);
    }

    private string ProjectRoot => Path.Combine(_temp.Path, "proj", ".memory");

    private string GlobalRoot => Path.Combine(_temp.Path, "global");

    private StoreResolver NewResolver(bool projectInitialized, bool globalInitialized)
    {
        if (projectInitialized)
        {
            Directory.CreateDirectory(ProjectRoot);
            File.WriteAllText(Path.Combine(ProjectRoot, "config.json"), "{}");
        }

        if (globalInitialized)
        {
            Directory.CreateDirectory(GlobalRoot);
            File.WriteAllText(Path.Combine(GlobalRoot, "config.json"), "{}");
        }

        return new StoreResolver { ProjectRoot = ProjectRoot, GlobalRoot = GlobalRoot };
    }

    public void Dispose() => _temp.Dispose();
}
