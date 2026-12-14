namespace KeepInMD.Domain;

/// <summary>
/// Error codes shared by CLI and MCP surfaces. The integer value IS the
/// process exit code (contracts doc §1.3): 1 internal, 2 not_found,
/// 3 conflict, 4 validation, 5 store_not_initialized.
/// </summary>
public enum ErrorCode
{
    Internal = 1,
    NotFound = 2,
    Conflict = 3,
    Validation = 4,
    StoreNotInitialized = 5,
}

/// <summary>
/// Domain-level failure carrying an <see cref="ErrorCode"/> and an operation
/// id. The op id (8 hex chars) appears in CLI/MCP error payloads and in log
/// lines so a single failure can be correlated across surfaces. Not sealed:
/// surfaces may derive typed subclasses carrying structured payloads
/// (e.g. the existing-note metadata of a create conflict).
/// </summary>
public class KeepInMdException : Exception
{
    public ErrorCode Code { get; }

    /// <summary>Process exit code for CLI surfaces (== (int)Code).</summary>
    public int ExitCode => (int)Code;

    /// <summary>8-hex operation id; generated when not supplied.</summary>
    public string OpId { get; }

    public KeepInMdException(ErrorCode code, string message, string? opId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        OpId = string.IsNullOrWhiteSpace(opId) ? NewOpId() : opId;
    }

    public static string NewOpId() => Guid.NewGuid().ToString("N")[..8];
}