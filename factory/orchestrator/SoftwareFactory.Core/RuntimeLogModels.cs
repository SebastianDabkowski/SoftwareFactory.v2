namespace SoftwareFactory.Core;

public sealed record RuntimeLogLine(string Id, DateTimeOffset At, string Service, string Stream, string Text, bool Suspicious);
public sealed class RuntimeLogReview
{
    public string Analysis { get; set; } = "";
    public List<RuntimeLogFinding> Findings { get; set; } = [];
}
public sealed class RuntimeLogFinding
{
    public string? TaskId { get; set; }
    public string Description { get; set; } = "";
    public List<string> EvidenceIds { get; set; } = [];
}
public sealed class RuntimeLogMonitorState
{
    public bool Enabled { get; set; }
    public int Calls { get; set; }
    public int Limit { get; set; }
    public string? Error { get; set; }
    public List<string> ReviewedIds { get; set; } = [];
}
public sealed record RuntimeAcknowledgement(string SessionId, int ProcessId, string Status, string? Error = null);
