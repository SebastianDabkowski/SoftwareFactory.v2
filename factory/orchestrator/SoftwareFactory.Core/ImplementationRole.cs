namespace SoftwareFactory.Core;

internal static class ImplementationRole
{
    // Only source ownership decides. Test/doc paths and exact files granted during repair do
    // not turn a frontend assignment into backend work on the next attempt.
    public static AgentRole For(WorkItem task)
    {
        var sources = task.OwnedPaths.Except(task.AutoGrantedPaths, StringComparer.OrdinalIgnoreCase)
            .Where(path => path.Equals("src", StringComparison.OrdinalIgnoreCase) || path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)).ToArray();
        return sources.Length > 0 && sources.All(path => path.Equals("src/frontend", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("src/frontend/", StringComparison.OrdinalIgnoreCase))
            ? AgentRole.FrontendDeveloper : AgentRole.Developer;
    }
}
