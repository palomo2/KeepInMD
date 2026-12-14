namespace KeepInMD.Tests;

/// <summary>
/// Creates a disposable temporary directory for store/index tests and
/// removes it (best effort) on dispose. Each test instance gets its own
/// directory, so parallel test classes never interfere.
/// </summary>
internal sealed class TempStore : IDisposable
{
    public string Path { get; }

    public TempStore(string prefix = "keepinmd-test")
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; a leaked temp dir must not fail the test run.
        }
    }
}