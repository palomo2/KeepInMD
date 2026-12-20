using KeepInMD.Domain;
using KeepInMD.Index;

namespace KeepInMD.Application;

/// <summary>
/// Finds the notes that would notice a mutation of a given doc_key: active
/// notes holding an explicit relation arc (<c>related</c> or <c>supersedes</c>)
/// toward it (architecture §3.6). Candidates come from <c>document_relations</c>
/// (cheap and indexed), but every candidate is then verified against its
/// ACTIVE FILE: the arc table reflects the last upsert, not the current file,
/// so frontmatter edited externally without a reindex would otherwise produce
/// false positives (audit M10). The result drives the <c>impactedReferences</c>
/// field of update/delete responses — a heads-up for the calling agent, never
/// a cascade mutation.
/// </summary>
public sealed class ImpactedReferenceFinder
{
    /// <summary>
    /// Doc keys whose CURRENT active note links toward <paramref name="docKey"/>,
    /// ordinal-sorted and deduplicated. Self-arcs are excluded.
    /// </summary>
    /// <param name="repository">Supplies the candidate source keys.</param>
    /// <param name="loadActiveRelations">
    /// Loads the current relations of a doc_key's active note from the file
    /// layer (null when no active note exists) — the authoritative check.
    /// </param>
    public async Task<IReadOnlyList<string>> FindActiveImpactedAsync(
        IIndexRepository repository,
        Func<string, CancellationToken, Task<NoteRelations?>> loadActiveRelations,
        string docKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(loadActiveRelations);
        ArgumentException.ThrowIfNullOrEmpty(docKey);

        var impacted = new List<string>();
        foreach (var sourceKey in repository.FindLinkingDocKeys(docKey))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(sourceKey, docKey, StringComparison.Ordinal)
                || impacted.Contains(sourceKey, StringComparer.Ordinal))
            {
                continue;
            }

            // Stale-index guard: keep the candidate only while the source's
            // current file still carries the arc.
            var relations = await loadActiveRelations(sourceKey, cancellationToken);
            if (relations is not null
                && (relations.Related.Contains(docKey, StringComparer.Ordinal)
                    || relations.Supersedes.Contains(docKey, StringComparer.Ordinal)))
            {
                impacted.Add(sourceKey);
            }
        }

        impacted.Sort(StringComparer.Ordinal);
        return impacted;
    }
}