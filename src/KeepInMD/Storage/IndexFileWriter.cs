using System.Text;
using KeepInMD.Domain;

namespace KeepInMD.Storage;

/// <summary>
/// Deterministic regeneration of <c>INDEX.md</c> (brief §4, schema doc §7.3):
/// one line per note version, ordered kind → title → doc_key (ordinal),
/// no volatile timestamps, written only on mutations. Line format (fixed
/// 2026-12-14): <c>- kind | doc_key | title | tags | status</c>.
/// </summary>
public static class IndexFileWriter
{
    public static async Task WriteAsync(
        string indexPath,
        IReadOnlyList<MemoryDocument> documents,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexPath);
        ArgumentNullException.ThrowIfNull(documents);

        var ordered = documents
            .OrderBy(static d => d.Kind) // enum order: architecture, troubleshooting, guides, sessions
            .ThenBy(static d => d.Title, StringComparer.Ordinal)
            .ThenBy(static d => d.DocKey, StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.Append("# INDEX").Append('\n');
        sb.Append('\n');
        sb.Append("Auto-generated map of the memory notes. Do not edit by hand; ");
        sb.Append("regenerate with `keepinmd reindex`.").Append('\n');
        sb.Append('\n');

        foreach (var document in ordered)
        {
            var tags = string.Join(", ", document.Tags);
            sb.Append("- ")
              .Append(DocumentEnums.ToDbValue(document.Kind))
              .Append(" | ")
              .Append(document.DocKey)
              .Append(" | ")
              .Append(document.Title)
              .Append(" | ")
              .Append(tags)
              .Append(" | ")
              .Append(DocumentEnums.ToDbValue(document.Status))
              .Append('\n');
        }

        await AtomicFileWriter.WriteAllTextAsync(indexPath, sb.ToString(), cancellationToken);
    }
}