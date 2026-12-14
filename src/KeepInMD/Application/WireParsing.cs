using KeepInMD.Domain;

namespace KeepInMD.Application;

/// <summary>
/// Wire-value parsing shared by both surfaces: case-insensitive enum parsing
/// with the stable validation message (contracts §1.3/§3). The parameter
/// name in the message is surface-specific ("--kind" for the CLI, "kind"
/// for MCP) — callers pass it through.
/// </summary>
public static class WireParsing
{
    /// <summary>
    /// Case-insensitive parse of an enum wire value; null/whitespace stays
    /// null ("not specified"), unknown values throw a validation error
    /// listing the accepted values.
    /// </summary>
    public static TEnum? ParseEnumValue<TEnum>(string? value, string paramName)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
            {
                return Enum.Parse<TEnum>(name);
            }
        }

        throw new KeepInMdException(
            ErrorCode.Validation,
            $"'{paramName}' must be one of: {string.Join(" | ", Enum.GetNames<TEnum>().Select(n => n.ToLowerInvariant()))} (got '{value}').");
    }
}