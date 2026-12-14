using KeepInMD.Index;

namespace KeepInMD.Application;

/// <summary>
/// Finds the notes that would notice a mutation of a given doc_key: active
/// notes holding an explicit relation arc (<c>related</c> or <c>supersedes</c>)
/// toward it, read from <c>document_relations</c> (architecture §3.6). The
/// result drives the <c>impactedReferences</c> field of update/delete
/// responses — a heads-up for the calling agent, never a cascade mutation.
/// </summary>
public sealed class ImpactedReferenceFinder
{
    /// <summary>
    /// Doc keys of ACTIVE notes linking toward <paramref name="docKey"/>,
    /// ordinal-sorted and deduplicated. Self-arcs are excluded.
    /// </summary>
    public IReadOnlyList<string> FindActiveImpacted(IIndexRepository repository, string docKey)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrEmpty(docKey);

        var impacted = new List<string>();
        foreach (var sourceKey in repository.FindLinkingDocKeys(docKey))
        {
            if (string.Equals(sourceKey, docKey, StringComparison.Ordinal)
                || impacted.Contains(sourceKey, StringComparer.Ordinal))
            {
                continue;
            }

            if (repository.FindActiveByDocKey(sourceKey) is not null)
            {
                impacted.Add(sourceKey);
            }
        }

        impacted.Sort(StringComparer.Ordinal);
        return impacted;
    }
}