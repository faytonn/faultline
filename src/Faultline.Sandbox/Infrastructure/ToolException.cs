namespace Faultline.Sandbox.Infrastructure;

/// <summary>
/// An error the agent should see. <see cref="Retryable"/> says whether retrying the same call can succeed;
/// it says nothing about whether an earlier attempt took effect (see the agent contract).
/// </summary>
public sealed class ToolException(string code, string message, bool retryable = false, object? details = null) : Exception(message)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;

    public object? Details { get; } = details;

    public static ToolException Validation(string message, object? details = null) => new("validation_failed", message, false, details);

    public static ToolException NotFound(string message) => new("not_found", message);
}
