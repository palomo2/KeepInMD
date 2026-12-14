using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace KeepInMD.Embeddings;

/// <summary>
/// Faithful C# port of the `spm_precompiled` crate — the `Precompiled`
/// normalizer embedded in XLM-R-family tokenizer.json files as a base64
/// `precompiled_charsmap` blob. Interprets sentencepiece's binary format:
/// <c>[u32 LE trie_size in bytes][trie_size/4 u32 LE DoubleArray cells]
/// [normalized replacement table, '\0'-terminated UTF-8 entries]</c>.
/// <para>
/// Reference implementation: https://github.com/huggingface/spm_precompiled
/// (src/lib.rs, master branch). Immutable after construction, therefore
/// thread-safe.
/// </para>
/// </summary>
public sealed class PrecompiledCharsmap
{
    private const uint ValueMask = (1u << 31) - 1;

    private readonly uint[] _trie;
    private readonly byte[] _normalized;

    public PrecompiledCharsmap(byte[] blob)
    {
        if (blob.Length < 4)
        {
            throw new InvalidDataException("charsmap blob is too short for a header.");
        }

        var trieSize = BinaryPrimitives.ReadUInt32LittleEndian(blob);
        var cellCount = trieSize / 4;
        var normalizedStart = 4L + trieSize;
        if (cellCount == 0 || blob.Length < normalizedStart)
        {
            throw new InvalidDataException(
                $"charsmap blob is malformed: header claims {trieSize} trie bytes " +
                $"but the blob holds {blob.Length}.");
        }

        _trie = new uint[cellCount];
        for (var i = 0; i < cellCount; i++)
        {
            _trie[i] = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(4 + i * 4));
        }

        _normalized = blob.AsSpan((int)normalizedStart).ToArray();
        try
        {
            // The reference implementation validates the table as UTF-8 up
            // front (String::from_utf8); mirror that.
            _ = Encoding.UTF8.GetString(_normalized);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("charsmap replacement table is not valid UTF-8.", ex);
        }
    }

    /// <summary>
    /// Builds the normalizer from the base64 payload stored in
    /// tokenizer.json under <c>precompiled_charsmap</c>.
    /// </summary>
    public static PrecompiledCharsmap FromBase64(string base64) =>
        new(Convert.FromBase64String(base64));

    /// <summary>
    /// sentencepiece-compatible normalization. Iterates UAX#29 grapheme
    /// clusters; tries the whole grapheme against the trie first (only when
    /// it is shorter than 6 UTF-8 bytes — a sentencepiece quirk kept for
    /// byte-level fidelity), then falls back to per-scalar-value lookup,
    /// keeping unmatched scalars as-is.
    /// </summary>
    public string Normalize(string input)
    {
        if (input.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(input.Length);
        var stringInfo = new StringInfo(input);
        Span<byte> buffer = stackalloc byte[8];

        for (var g = 0; g < stringInfo.LengthInTextElements; g++)
        {
            var grapheme = stringInfo.SubstringByTextElements(g, 1);
            var graphemeByteCount = Encoding.UTF8.GetByteCount(grapheme);

            if (graphemeByteCount < 6)
            {
                var written = Encoding.UTF8.GetBytes(grapheme, buffer);
                var replacement = Transform(buffer[..written]);
                if (replacement != null)
                {
                    builder.Append(replacement);
                    continue;
                }
            }

            // Per-scalar-value fallback (also the only path for graphemes of
            // 6+ UTF-8 bytes). Iterating scalar values explicitly — instead
            // of chars — matches the Rust reference, which iterates `char`s:
            // a surrogate pair must be looked up as one unit, or its halves
            // would corrupt each other.
            for (var i = 0; i < grapheme.Length; i++)
            {
                var c = grapheme[i];
                int codePoint = c;
                var consumed = 1;
                if (char.IsHighSurrogate(c) && i + 1 < grapheme.Length
                    && char.IsLowSurrogate(grapheme[i + 1]))
                {
                    codePoint = char.ConvertToUtf32(c, grapheme[i + 1]);
                    consumed = 2;
                }
                else if (char.IsSurrogate(c))
                {
                    // Lone surrogate: unrepresentable in the Rust reference
                    // (valid UTF-8 only). Keep it as-is, no trie lookup.
                    builder.Append(c);
                    continue;
                }

                var written = EncodeUtf8(codePoint, buffer);
                var replacement = Transform(buffer[..written]);
                if (replacement != null)
                {
                    builder.Append(replacement);
                }
                else
                {
                    builder.Append(grapheme, i, consumed);
                }

                i += consumed - 1;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Looks up <paramref name="key"/> (a UTF-8 byte sequence) in the trie
    /// and returns the replacement it maps to, or null when there is no
    /// match. Taking <c>results[0]</c> reproduces the sentencepiece quirk:
    /// the first leaf hit wins, i.e. the shortest matching prefix.
    /// </summary>
    private string? Transform(ReadOnlySpan<byte> key)
    {
        var results = CommonPrefixSearch(key);
        if (results.Count == 0)
        {
            return null;
        }

        var index = results[0];
        var end = index;
        while (end < _normalized.Length && _normalized[end] != 0)
        {
            end++;
        }

        return Encoding.UTF8.GetString(_normalized, index, end - index);
    }

    /// <summary>
    /// Port of <c>DoubleArray::common_prefix_search</c>: walks the
    /// DoubleArray trie byte by byte using XOR position arithmetic,
    /// collecting replacement-table offsets of every leaf reached.
    /// </summary>
    private List<int> CommonPrefixSearch(ReadOnlySpan<byte> key)
    {
        var results = new List<int>();
        var nodePos = 0;
        var unit = _trie[nodePos];
        nodePos ^= (int)Offset(unit);

        foreach (var c in key)
        {
            if (c == 0)
            {
                break;
            }

            nodePos ^= c;
            if ((uint)nodePos >= (uint)_trie.Length)
            {
                // Defensive: the Rust reference panics here on a malformed
                // trie; we stop instead. Unreachable for well-formed blobs.
                return results;
            }

            unit = _trie[nodePos];
            if (Label(unit) != c)
            {
                return results;
            }

            nodePos ^= (int)Offset(unit);
            if (HasLeaf(unit))
            {
                if ((uint)nodePos >= (uint)_trie.Length)
                {
                    return results;
                }

                results.Add((int)(_trie[nodePos] & ValueMask));
            }
        }

        return results;
    }

    // Bit layout of a double-array cell, exactly as in the reference:
    // has_leaf = (unit >> 8) & 1; value = unit & 0x7FFFFFFF;
    // label = unit & ((1 << 31) | 0xFF); offset = (unit >> 10) << ((unit >> 9) & 1).
    private static bool HasLeaf(uint unit) => ((unit >> 8) & 1) == 1;

    private static uint Label(uint unit) => unit & ((1u << 31) | 0xFF);

    private static uint Offset(uint unit) =>
        (unit >> 10) << (int)((unit & (1u << 9)) >> 6);

    /// <summary>Standard UTF-8 encoding of a scalar value (1 to 4 bytes).</summary>
    private static int EncodeUtf8(int codePoint, Span<byte> destination)
    {
        if (codePoint < 0x80)
        {
            destination[0] = (byte)codePoint;
            return 1;
        }

        if (codePoint < 0x800)
        {
            destination[0] = (byte)(0xC0 | (codePoint >> 6));
            destination[1] = (byte)(0x80 | (codePoint & 0x3F));
            return 2;
        }

        if (codePoint < 0x10000)
        {
            destination[0] = (byte)(0xE0 | (codePoint >> 12));
            destination[1] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            destination[2] = (byte)(0x80 | (codePoint & 0x3F));
            return 3;
        }

        destination[0] = (byte)(0xF0 | (codePoint >> 18));
        destination[1] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
        destination[2] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
        destination[3] = (byte)(0x80 | (codePoint & 0x3F));
        return 4;
    }
}
