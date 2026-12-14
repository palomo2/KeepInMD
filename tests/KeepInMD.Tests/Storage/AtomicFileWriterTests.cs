using KeepInMD.Storage;

namespace KeepInMD.Tests.Storage;

/// <summary>
/// AtomicFileWriter contract tests: the swap step tolerates transient locks
/// (antivirus/indexer — routine on Windows) via a bounded retry, and a
/// persistent lock fails loudly without leaving temp files or half-written
/// content behind.
/// </summary>
public class AtomicFileWriterTests : IDisposable
{
    private readonly TempStore _temp = new("keepinmd-atomic");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Write_CreatesFile_WhenAbsent()
    {
        var path = Path.Combine(_temp.Path, "new.md");

        await AtomicFileWriter.WriteAllTextAsync(path, "content");

        Assert.Equal("content", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Write_ReplacesExistingFile()
    {
        var path = Path.Combine(_temp.Path, "note.md");
        await AtomicFileWriter.WriteAllTextAsync(path, "v1");

        await AtomicFileWriter.WriteAllTextAsync(path, "v2");

        Assert.Equal("v2", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp-*"));
    }

    [Fact]
    public async Task Write_TransientLockOnTarget_RetriesAndSucceeds()
    {
        var path = Path.Combine(_temp.Path, "note.md");
        await AtomicFileWriter.WriteAllTextAsync(path, "v1");

        // Exclusive lock released after 150ms — inside the retry schedule.
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                blocker.Dispose();
            });

            await AtomicFileWriter.WriteAllTextAsync(path, "v2");
        }

        Assert.Equal("v2", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp-*"));
    }

    [Fact]
    public async Task Write_PersistentLockOnTarget_Throws_KeepsOriginal_CleansTemp()
    {
        var path = Path.Combine(_temp.Path, "note.md");
        await AtomicFileWriter.WriteAllTextAsync(path, "original");

        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Retry budget exhausted (~600ms) → the failure surfaces.
            await Assert.ThrowsAsync<IOException>(
                () => AtomicFileWriter.WriteAllTextAsync(path, "replacement"));
        }

        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp-*"));
    }
}
