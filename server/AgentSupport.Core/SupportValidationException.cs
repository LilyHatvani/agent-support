namespace AgentSupport.Core;

/// <summary>Input the caller sent that no rule accepts: the host answers 422 with <see cref="Code"/> (the support schema's functions answer validation the same way).</summary>
public sealed class SupportValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
