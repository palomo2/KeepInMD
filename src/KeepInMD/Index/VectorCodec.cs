using System.Buffers.Binary;

namespace KeepInMD.Index;

/// <summary>
/// Embedding vectors as float32 little-endian BLOBs (schema doc §1.5).
/// Cosine similarity is computed in C# over the decoded arrays — no SQLite
/// extension involved.
/// </summary>
public static class VectorCodec
{
    public static byte[] Encode(ReadOnlySpan<float> vector)
    {
        var bytes = new byte[vector.Length * 4];
        for (var i = 0; i < vector.Length; i++)
        {
            // AsSpan, NOT bytes[(i * 4)..]: range indexing on an array copies
            // the slice (RuntimeHelpers.GetSubArray), which would silently
            // discard every write.
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), vector[i]);
        }

        return bytes;
    }

    public static float[] Decode(ReadOnlySpan<byte> blob)
    {
        if (blob.Length % 4 != 0)
        {
            throw new ArgumentException(
                $"vector blob length {blob.Length} is not a multiple of 4 (float32).",
                nameof(blob));
        }

        var vector = new float[blob.Length / 4];
        for (var i = 0; i < vector.Length; i++)
        {
            // Slice, not blob[(i * 4)..]: ranges on spans slice (blob is a
            // span parameter); spelled out here so the two codecs read alike.
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.Slice(i * 4));
        }

        return vector;
    }
}