using System.Security.Cryptography;
using System.Text;

namespace KeepInMD.Domain;

/// <summary>
/// SHA-256 helpers used for reindex diffing (<c>documents.content_hash</c>)
/// and chunk hashing. Hex output is lowercase.
/// </summary>
public static class ContentHasher
{
    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256Hex(string text) =>
        Sha256Hex(Encoding.UTF8.GetBytes(text));
}