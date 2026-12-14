using System.Text;

namespace KeepInMD.Embeddings;

/// <summary>
/// Faithful C# port of the optimized Unigram segmentation from the Rust
/// `tokenizers` crate 0.22.2 (`src/models/unigram/model.rs` + `trie.rs`):
/// byte-level trie over the vocabulary pieces plus the `encode_optimized`
/// dynamic program (sentencepiece-style best-path backtracking with unk
/// fusion). `fuse_unk` and `is_optimized` are hardcoded true in the Rust
/// `Unigram::from`, so only that path is ported.
/// <para>
/// The trie walk yields vocabulary terminals in increasing prefix-length
/// order and stops at the first byte with no trie child — exactly what
/// Rust's `TrieIterator` does. Candidate updates use strict `&gt;` while
/// start positions are processed in increasing order, so exact-score ties
/// resolve to the same piece as the Rust original.
/// </para>
/// <para>
/// Deviations (documented): no result cache (Rust caches under
/// `MAX_LENGTH`), no offsets (ids only), and no byte-fallback encoding —
/// neither candidate model sets `byte_fallback`, so a piece missing from
/// the vocabulary maps to `unk_id` (see <see cref="PieceToId"/>).
/// Immutable after construction, therefore thread-safe.
/// </para>
/// </summary>
public sealed class UnigramModel
{
    /// <summary>Rust: `static K_UNK_PENALTY: f64 = 10.0`.</summary>
    private const double KUnkPenalty = 10.0;

    private readonly int[] _childStart; // CSR: children of node p in [_childStart[p], _childStart[p+1])
    private readonly byte[] _childKey;  // child bytes, ascending within each parent
    private readonly int[] _childNode;  // child node ids, parallel to _childKey
    private readonly int[] _nodeVocabId; // vocabulary id terminating the node, -1 otherwise

    private readonly Dictionary<string, int> _pieceToId;
    private readonly double[] _scores;
    private readonly double _minScore;
    private readonly int _unkId;

    /// <param name="vocabPieces">Vocabulary pieces in id order (index == id).</param>
    /// <param name="scores">Per-piece log-probability scores (f64, as in tokenizer.json).</param>
    /// <param name="unkId">Index of the unknown token in the vocabulary.</param>
    public UnigramModel(string[] vocabPieces, double[] scores, int unkId)
    {
        ArgumentNullException.ThrowIfNull(vocabPieces);
        ArgumentNullException.ThrowIfNull(scores);
        if (vocabPieces.Length == 0)
        {
            throw new InvalidDataException("The vocabulary is empty but at least <unk> is needed.");
        }

        if (scores.Length != vocabPieces.Length)
        {
            throw new InvalidDataException("Vocab and scores have different lengths.");
        }

        if (unkId < 0 || unkId >= vocabPieces.Length)
        {
            throw new InvalidDataException("The unk_id is larger than vocabulary size.");
        }

        _scores = scores;
        _unkId = unkId;

        var map = new Dictionary<string, int>(vocabPieces.Length, StringComparer.Ordinal);
        var minScore = double.PositiveInfinity;
        for (var i = 0; i < vocabPieces.Length; i++)
        {
            // Rust uses HashMap::insert: a duplicate piece keeps the LAST id.
            map[vocabPieces[i]] = i;
            if (scores[i] < minScore)
            {
                minScore = scores[i];
            }
        }

        _pieceToId = map;
        _minScore = minScore;
        (_childStart, _childKey, _childNode, _nodeVocabId) = BuildTrie(vocabPieces);
    }

    /// <summary>Number of vocabulary entries.</summary>
    public int VocabSize => _scores.Length;

    /// <summary>
    /// Vocabulary id of a piece produced by <see cref="Encode"/>. A miss
    /// maps to the unk id (Rust `Model::tokenize` with byte_fallback=false).
    /// </summary>
    public int PieceToId(string piece)
        => _pieceToId.TryGetValue(piece, out var id) ? id : _unkId;

    /// <summary>
    /// Segments <paramref name="sentence"/> into the best-scoring sequence
    /// of vocabulary pieces (Rust `Unigram::encode` → `encode_optimized`).
    /// Pieces may include unk-fused runs of characters that have no
    /// single-character vocabulary entry.
    /// </summary>
    public IReadOnlyList<string> Encode(string sentence)
    {
        if (string.IsNullOrEmpty(sentence))
        {
            return Array.Empty<string>();
        }

        var bytes = Encoding.UTF8.GetBytes(sentence);
        var size = bytes.Length;

        // Character boundaries in bytes: the Rust loop steps by the UTF-8
        // length of the character at each start position. Two statements on
        // purpose: `bounds[bn++] = bounds[bn - 1] + n` would read the
        // already-incremented (empty) cell, because C# evaluates the
        // assignment's left-hand side — index side effects included — before
        // the right-hand side.
        var bounds = new int[sentence.Length + 1];
        bounds[0] = 0;
        var bn = 1;
        var cumulative = 0;
        foreach (var rune in sentence.EnumerateRunes())
        {
            cumulative += Utf8ByteCount(rune);
            bounds[bn++] = cumulative;
        }

        var unkScore = _minScore - KUnkPenalty;

        // best_path_ends_at[starts_at].{id, best_path_score, starts_at}
        var bestScore = new double[size + 1];
        var bestStart = new int[size + 1];
        var bestId = new int[size + 1];
        Array.Fill(bestStart, -1); // Rust: Option::None

        for (var i = 0; i < bn - 1; i++)
        {
            var startsAt = bounds[i];
            var mblen = bounds[i + 1] - startsAt;
            var bestPathScoreTillHere = bestScore[startsAt];
            var hasSingleNode = false;

            // Trie walk: descending children in input-byte order, emitting
            // terminals in increasing length (Rust TrieIterator).
            var node = 0;
            for (var pos = startsAt; pos < size; pos++)
            {
                var b = bytes[pos];
                var child = FindChild(node, b);
                if (child < 0)
                {
                    break;
                }

                node = child;
                var keyPos = pos + 1;
                var id = _nodeVocabId[node];
                if (id >= 0)
                {
                    var candidate = _scores[id] + bestPathScoreTillHere;
                    if (bestStart[keyPos] < 0 || candidate > bestScore[keyPos])
                    {
                        bestScore[keyPos] = candidate;
                        bestStart[keyPos] = startsAt;
                        bestId[keyPos] = id;
                    }

                    // Rust sets has_single_node inside the loop over the
                    // trie's LEAF terminals only: a node the walk passes
                    // through without a vocab id is a strict prefix of some
                    // piece, not a segmentation candidate, and must NOT
                    // suppress the unk fallback below.
                    if (!hasSingleNode && keyPos - startsAt == mblen)
                    {
                        hasSingleNode = true;
                    }
                }
            }

            if (!hasSingleNode)
            {
                // No single-character piece covers this position: offer unk.
                var keyPos = startsAt + mblen;
                var candidate = unkScore + bestPathScoreTillHere;
                if (bestStart[keyPos] < 0 || candidate > bestScore[keyPos])
                {
                    bestScore[keyPos] = candidate;
                    bestStart[keyPos] = startsAt;
                    bestId[keyPos] = _unkId;
                }
            }
        }

        // Backtrack from the end, fusing runs of unk nodes (fuse_unk=true).
        var results = new List<string>();
        var token = new List<string>();
        var endsAt = size;
        while (endsAt > 0)
        {
            var startsAt = bestStart[endsAt];
            if (startsAt < 0)
            {
                // Unreachable in a well-formed DP (every character boundary
                // receives a candidate); Rust would panic on unwrap.
                throw new InvalidDataException(
                    $"Unigram DP produced an unreachable position at byte {endsAt} of {size}.");
            }

            if (bestId[endsAt] == _unkId)
            {
                token.Add(Encoding.UTF8.GetString(bytes, startsAt, endsAt - startsAt));
            }
            else
            {
                if (token.Count > 0)
                {
                    token.Reverse();
                    results.Add(string.Concat(token));
                    token.Clear();
                }

                results.Add(Encoding.UTF8.GetString(bytes, startsAt, endsAt - startsAt));
            }

            endsAt = startsAt;
        }

        if (token.Count > 0)
        {
            token.Reverse();
            results.Add(string.Concat(token));
        }

        results.Reverse();
        return results;
    }

    /// <summary>
    /// Builds the byte trie with a Dictionary of packed (parent, byte) edges,
    /// then flattens it to sorted CSR arrays for binary-search lookups.
    /// </summary>
    private static (int[] ChildStart, byte[] ChildKey, int[] ChildNode, int[] NodeVocabId)
        BuildTrie(string[] vocabPieces)
    {
        var edges = new Dictionary<ulong, int>();
        var nodeVocab = new List<int> { -1 }; // node 0 is the root

        for (var i = 0; i < vocabPieces.Length; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(vocabPieces[i]);
            var node = 0;
            for (var j = 0; j < bytes.Length; j++)
            {
                var key = ((ulong)node << 8) | bytes[j];
                if (!edges.TryGetValue(key, out var child))
                {
                    child = nodeVocab.Count;
                    nodeVocab.Add(-1);
                    edges[key] = child;
                }

                node = child;
            }

            // Rust sets is_leaf on the full-piece node; an empty piece marks
            // the root, which the search never observes (it descends first).
            nodeVocab[node] = i;
        }

        var nodeCount = nodeVocab.Count;
        var keys = new ulong[edges.Count];
        edges.Keys.CopyTo(keys, 0);
        Array.Sort(keys); // ascending (parent, byte)

        var childStart = new int[nodeCount + 1];
        foreach (var k in keys)
        {
            childStart[(int)(k >> 8) + 1]++;
        }

        for (var p = 1; p <= nodeCount; p++)
        {
            childStart[p] += childStart[p - 1];
        }

        var childKey = new byte[keys.Length];
        var childNode = new int[keys.Length];
        var cursor = (int[])childStart.Clone();
        foreach (var k in keys)
        {
            var parent = (int)(k >> 8);
            var idx = cursor[parent]++;
            childKey[idx] = (byte)k;
            childNode[idx] = edges[k];
        }

        return (childStart, childKey, childNode, nodeVocab.ToArray());
    }

    /// <summary>UTF-8 byte length of a scalar value (Rust: `char::len_utf8`).</summary>
    private static int Utf8ByteCount(Rune rune) => rune.Value switch
    {
        < 0x80 => 1,
        < 0x800 => 2,
        < 0x10000 => 3,
        _ => 4,
    };

    /// <summary>Child node of <paramref name="node"/> on byte <paramref name="b"/>, or -1.</summary>
    private int FindChild(int node, byte b)
    {
        var lo = _childStart[node];
        var hi = _childStart[node + 1];
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var cmp = _childKey[mid].CompareTo(b);
            if (cmp < 0)
            {
                lo = mid + 1;
            }
            else if (cmp > 0)
            {
                hi = mid;
            }
            else
            {
                return _childNode[mid];
            }
        }

        return -1;
    }
}
