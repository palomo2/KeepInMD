using System.Text;

namespace KeepInMD.Storage;

/// <summary>
/// Crash-safe file writes: temp file in the same directory, flushed to disk,
/// then <see cref="File.Replace(string, string, string?)"/> or
/// <see cref="File.Move(string, string)"/> — never in-place writes. A crash
/// can only leave the old content or the new content, never a half-written
/// file (schema doc §5). The final swap retries briefly on IOException:
/// antivirus/indexer transient locks on freshly written files are routine on
/// Windows and would otherwise surface as spurious write failures.
/// </summary>
public static class AtomicFileWriter
{
    /// <summary>Backoff schedule (ms) for the atomic swap; last entry is the final attempt.</summary>
    private static readonly int[] SwapDelaysMs = [0, 50, 150, 400];

    public static async Task WriteAllTextAsync(
        string fullPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            await using (var stream = new FileStream(
                               tempPath,
                               FileMode.CreateNew,
                               FileAccess.Write,
                               FileShare.None,
                               4096,
                               useAsync: true))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true); // durable before the rename
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Re-checked each attempt: the destination may appear or
                    // disappear between tries (a concurrent process touched it).
                    if (File.Exists(fullPath))
                    {
                        File.Replace(tempPath, fullPath, destinationBackupFileName: null);
                    }
                    else
                    {
                        File.Move(tempPath, fullPath);
                    }

                    break;
                }
                catch (IOException) when (attempt < SwapDelaysMs.Length - 1)
                {
                    await Task.Delay(SwapDelaysMs[attempt], cancellationToken);
                }
            }
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Moves a file and creates the destination directory. Fails when the
    /// destination exists (callers pre-resolve name collisions).
    /// </summary>
    public static Task MoveAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Move(sourcePath, destinationPath, overwrite: false);
        return Task.CompletedTask;
    }

    /// <summary>Deletes a file if present (idempotent).</summary>
    public static Task DeleteAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        return Task.CompletedTask;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup; the original exception is what matters.
        }
    }
}