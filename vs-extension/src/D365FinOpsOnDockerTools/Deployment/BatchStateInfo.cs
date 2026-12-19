using System;
using System.Linq;

namespace D365FinOpsOnDockerTools.Deployment;

/// <summary>The Batch service of an instance: startup type (Disabled means turned off) and status.</summary>
internal sealed class BatchStateInfo
{
    private BatchStateInfo(string startType, string status)
    {
        StartType = startType;
        Status = status;
    }

    public string StartType { get; }
    public string Status { get; }
    public bool Enabled => !string.Equals(StartType, "Disabled", StringComparison.OrdinalIgnoreCase);
    public bool Running => string.Equals(Status, "Running", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the last "StartType|Status" line a container script printed.</summary>
    public static BatchStateInfo? Parse(string output)
    {
        var line = (output ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .LastOrDefault(l => l.IndexOf('|') >= 0);
        if (line == null) return null;
        var parts = line.Split('|');
        return parts.Length == 2 ? new BatchStateInfo(parts[0], parts[1]) : null;
    }
}
