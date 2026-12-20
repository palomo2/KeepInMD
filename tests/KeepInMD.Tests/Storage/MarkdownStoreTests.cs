using System.Globalization;
using KeepInMD.Domain;
using KeepInMD.Storage;

namespace KeepInMD.Tests.Storage;

public class MarkdownStoreTests : IDisposable
{
    private readonly TempStore _temp = new();
    private readonly MarkdownStore _store;

    public MarkdownStoreTests()
    {
        _store = new MarkdownStore(_temp.Path);
    }

    public void Dispose() => _temp.Dispose();

    private static NoteFrontmatter Frontmatter(
        string docKey = "my-key",
        DocumentStatus status = DocumentStatus.Active) => new()
    {
        DocKey = docKey,
        Title = "My Note",
        Kind = DocumentKind.Guides,
        Status = status,
        Tags = ["guide"],
        CreatedAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero),
    };

    private static string MonthPrefix => DateTime.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    [Fact]
    public async Task InitializeCreatesFolderStructureAndConfig()
    {
        await _store.InitializeAsync();

        foreach (DocumentKind kind in Enum.GetValues<DocumentKind>())
        {
            Assert.True(Directory.Exists(_store.KindDirectory(kind)), $"missing {kind} folder");
        }

        Assert.True(Directory.Exists(_store.AssetsDirectory));
        Assert.True(Directory.Exists(_store.ArchiveDirectory));
        Assert.True(File.Exists(_store.ConfigPath));
        Assert.Contains("globalMemoryRoot", await File.ReadAllTextAsync(_store.ConfigPath));
    }

    [Fact]
    public async Task InitializeIsIdempotent()
    {
        await _store.InitializeAsync();
        await _store.InitializeAsync(); // no throw
        Assert.True(File.Exists(_store.ConfigPath));
    }

    [Fact]
    public async Task CreateNoteWritesMonthPrefixedFileUnderKindFolder()
    {
        await _store.InitializeAsync();

        var relativePath = await _store.CreateNoteAsync(Frontmatter(), "First body.");

        Assert.Equal($"guides/{MonthPrefix}_my-key.md", relativePath);
        Assert.True(File.Exists(Path.Combine(_temp.Path, relativePath.Replace('/', Path.DirectorySeparatorChar))));

        var note = await _store.ReadFileAsync(relativePath);
        Assert.Equal("my-key", note.Frontmatter.DocKey);
        Assert.Equal("First body.", note.Body);
    }

    [Fact]
    public async Task CreateNoteRejectsNonActiveStatusAndEmptyContent()
    {
        await _store.InitializeAsync();

        await Assert.ThrowsAsync<KeepInMdException>(
            () => _store.CreateNoteAsync(Frontmatter(status: DocumentStatus.Archived), "body"));
        await Assert.ThrowsAsync<KeepInMdException>(
            () => _store.CreateNoteAsync(Frontmatter(), "   "));
    }

    [Fact]
    public async Task CreateNote_SecondActiveForSameKey_ThrowsConflict_LoserCleansUp()
    {
        await _store.InitializeAsync();
        await _store.CreateNoteAsync(Frontmatter(), "v1");

        // At most one ACTIVE version per doc_key (audit M6): a second direct
        // create for the same key is rejected instead of landing a duplicate
        // active file. The suffix mechanism (v1/v2 filenames) still serves
        // supersede — see SupersedeMarksOldVersionAndWritesSuccessor.
        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _store.CreateNoteAsync(Frontmatter(), "v2"));
        Assert.Equal(ErrorCode.Conflict, ex.Code);

        // The loser removes ITS OWN file only: the original survives untouched.
        var scan = await _store.ScanAsync();
        Assert.Single(scan.Files);
        Assert.Equal($"guides/{MonthPrefix}_my-key.md", scan.Files[0].RelativePath);
    }

    [Fact]
    public async Task FindActive_DuplicateActives_LexicographicallySmallestWins()
    {
        await _store.InitializeAsync();

        // Plant two active files for the same key (a state races/crashes can
        // leave behind): readers must agree deterministically on the
        // lexicographically smallest path (audit M6).
        var content = FrontmatterParser.Serialize(Frontmatter(), "pianizzato.");
        var smaller = $"guides/{MonthPrefix}_my-key-0.md";
        var larger = $"guides/{MonthPrefix}_my-key.md";
        await File.WriteAllTextAsync(Path.Combine(_temp.Path, smaller.Replace('/', Path.DirectorySeparatorChar)), content);
        await File.WriteAllTextAsync(Path.Combine(_temp.Path, larger.Replace('/', Path.DirectorySeparatorChar)), content);

        var active = await _store.FindActiveAsync("my-key");
        Assert.NotNull(active);
        Assert.Equal(smaller, active.RelativePath);
    }

    [Fact]
    public async Task SupersedeMarksOldVersionAndWritesSuccessor()
    {
        await _store.InitializeAsync();
        var oldPath = await _store.CreateNoteAsync(Frontmatter(), "Old body.");

        var successor = Frontmatter() with
        {
            Title = "My Note v2",
            CreatedAt = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero),
        };
        var newPath = await _store.SupersedeAsync(oldPath, successor, "New body.");

        Assert.NotEqual(oldPath, newPath);
        Assert.Equal($"guides/{MonthPrefix}_my-key-2.md", newPath);

        var oldNote = await _store.ReadFileAsync(oldPath);
        Assert.Equal(DocumentStatus.Superseded, oldNote.Frontmatter.Status);
        Assert.Equal(newPath, oldNote.Frontmatter.Relations.SupersededBy);
        Assert.Equal("Old body.", oldNote.Body); // content untouched

        var newNote = await _store.ReadFileAsync(newPath);
        Assert.Equal(DocumentStatus.Active, newNote.Frontmatter.Status);
        Assert.Equal("My Note v2", newNote.Frontmatter.Title);

        var active = await _store.FindActiveAsync("my-key");
        Assert.NotNull(active);
        Assert.Equal(newPath, active.RelativePath);
    }

    [Fact]
    public async Task SupersedeRejectsDocKeyChange()
    {
        await _store.InitializeAsync();
        var oldPath = await _store.CreateNoteAsync(Frontmatter(), "Old body.");

        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _store.SupersedeAsync(oldPath, Frontmatter(docKey: "other-key"), "New body."));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task OverwriteRewritesSameFileAndKeepsDocKey()
    {
        await _store.InitializeAsync();
        var path = await _store.CreateNoteAsync(Frontmatter(), "v1 body");

        var updated = Frontmatter() with
        {
            Title = "Renamed",
            UpdatedAt = new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero),
        };
        var result = await _store.OverwriteNoteAsync(path, updated, "v2 body");

        Assert.Equal(path, result);
        var note = await _store.ReadFileAsync(path);
        Assert.Equal("Renamed", note.Frontmatter.Title);
        Assert.Equal("v2 body", note.Body);

        // doc_key is immutable across updates.
        var ex = await Assert.ThrowsAsync<KeepInMdException>(
            () => _store.OverwriteNoteAsync(path, updated with { DocKey = "another-key" }, "v3"));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task MoveToArchiveRewritesStatusAndRelocatesFile()
    {
        await _store.InitializeAsync();
        var path = await _store.CreateNoteAsync(Frontmatter(), "Body to archive.");

        var archivedPath = await _store.MoveToArchiveAsync(path);

        Assert.StartsWith(".archive/", archivedPath, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_temp.Path, path.Replace('/', Path.DirectorySeparatorChar))));
        Assert.True(File.Exists(Path.Combine(_temp.Path, archivedPath.Replace('/', Path.DirectorySeparatorChar))));

        var archived = await _store.ReadFileAsync(archivedPath);
        Assert.Equal(DocumentStatus.Archived, archived.Frontmatter.Status);
        Assert.Equal("Body to archive.", archived.Body);
    }

    [Fact]
    public async Task DeleteRemovesFileAndSecondDeleteThrowsNotFound()
    {
        await _store.InitializeAsync();
        var path = await _store.CreateNoteAsync(Frontmatter(), "Bye.");

        await _store.DeleteAsync(path);
        Assert.False(File.Exists(Path.Combine(_temp.Path, path.Replace('/', Path.DirectorySeparatorChar))));
        Assert.False(await _store.ExistsKeyAsync("my-key"));

        var ex = await Assert.ThrowsAsync<KeepInMdException>(() => _store.DeleteAsync(path));
        Assert.Equal(ErrorCode.NotFound, ex.Code);
    }

    [Fact]
    public async Task ScanSeparatesValidFromInvalidFiles()
    {
        await _store.InitializeAsync();
        await _store.CreateNoteAsync(Frontmatter(), "Valid body.");
        await File.WriteAllTextAsync(
            Path.Combine(_temp.Path, "guides", "broken.md"),
            "This is not a note with frontmatter.");

        var scan = await _store.ScanAsync();

        Assert.Single(scan.Files);
        Assert.Single(scan.Invalid);
        Assert.Equal("guides/broken.md", scan.Invalid[0].RelativePath);
    }

    [Fact]
    public async Task ScanFindsArchivedNotesToo()
    {
        await _store.InitializeAsync();
        var path = await _store.CreateNoteAsync(Frontmatter(), "Body.");
        await _store.MoveToArchiveAsync(path);

        var scan = await _store.ScanAsync();

        Assert.Single(scan.Files);
        Assert.StartsWith(".archive/", scan.Files[0].RelativePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadFileRejectsPathTraversal()
    {
        await _store.InitializeAsync();

        var ex = await Assert.ThrowsAsync<KeepInMdException>(() => _store.ReadFileAsync("../evil.md"));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public async Task ExistsKeyAndFindAllTrackVersions()
    {
        await _store.InitializeAsync();
        Assert.False(await _store.ExistsKeyAsync("my-key"));

        await _store.CreateNoteAsync(Frontmatter(), "v1");
        Assert.True(await _store.ExistsKeyAsync("my-key"));

        var all = await _store.FindAllAsync("my-key");
        Assert.Single(all);

        // An archived version still counts for the key (history is preserved).
        await _store.MoveToArchiveAsync(all[0].RelativePath);
        Assert.True(await _store.ExistsKeyAsync("my-key"));
        all = await _store.FindAllAsync("my-key");
        Assert.Single(all);
        Assert.Equal(DocumentStatus.Archived, all[0].Frontmatter.Status);
    }

    [Fact]
    public async Task LookupByInvalidDocKeyThrowsValidation()
    {
        await _store.InitializeAsync();

        await Assert.ThrowsAsync<KeepInMdException>(() => _store.ExistsKeyAsync("Bad Key"));
    }
}