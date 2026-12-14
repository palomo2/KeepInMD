using System.Text.Json;
using System.Text.Json.Serialization;
using KeepInMD.Domain;

namespace KeepInMD.Application;

/// <summary>
/// The single serialization path for wire payloads (contracts §4): the CLI
/// <c>--json</c> output and the MCP tool results serialize the SAME DTO
/// types with these options — camelCase (Web defaults), enums as lowercase
/// strings (the wire vocabulary matches the enum member names:
/// "architecture", "superseded", "project", ...), null properties omitted.
/// </summary>
public static class WireJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    public static string Serialize<TValue>(TValue value) => JsonSerializer.Serialize(value, Options);

    /// <summary>
    /// Snake-case wire code of an <see cref="ErrorCode"/> (contracts §1.3):
    /// the <c>code</c> field of CLI <c>--json</c> errors and MCP error
    /// payloads.
    /// </summary>
    public static string ToWireCode(this ErrorCode code) => code switch
    {
        ErrorCode.Internal => "internal",
        ErrorCode.NotFound => "not_found",
        ErrorCode.Conflict => "conflict",
        ErrorCode.Validation => "validation",
        ErrorCode.StoreNotInitialized => "store_not_initialized",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown error code."),
    };

    /// <summary>
    /// Serializes the shared error payload <c>{ code, message, opId }</c>
    /// (contracts §1.4), plus the existing-note metadata carried by create
    /// conflicts (contracts §3.2).
    /// </summary>
    public static string SerializeError(ErrorCode code, string message, string opId, ExistingNoteInfo? existing = null) =>
        Serialize(new WireError
        {
            Code = code.ToWireCode(),
            Message = message,
            OpId = opId,
            Existing = existing,
        });
}

/// <summary>Error payload shared by CLI <c>--json</c> errors and MCP <c>isError</c> results (contracts §1.4).</summary>
public sealed record WireError
{
    public required string Code { get; init; }

    public required string Message { get; init; }

    /// <summary>8-hex operation id, also present in the stderr log lines.</summary>
    public required string OpId { get; init; }

    /// <summary>Existing-note metadata; only set on create conflicts (contracts §3.2).</summary>
    public ExistingNoteInfo? Existing { get; init; }
}
