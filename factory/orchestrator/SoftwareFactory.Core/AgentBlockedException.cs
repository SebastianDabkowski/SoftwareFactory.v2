namespace SoftwareFactory.Core;

/// <summary>A genuine blocker, not an approval or an implicit request to execute a candidate.</summary>
public sealed class AgentBlockedException(AgentRole role, AgentResult result)
    : InvalidOperationException($"{role} blocked: {result.Summary}")
{
    public AgentRole Role { get; } = role;
    public AgentResult Result { get; } = result;
}
