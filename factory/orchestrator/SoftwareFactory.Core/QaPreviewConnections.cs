using System.Globalization;

namespace SoftwareFactory.Core;

/// <summary>Point-in-time ownership checks for the supervised Linux QA services.</summary>
internal static class QaPreviewConnections
{
    internal static bool BoundToLease(int backendPid, int backendPort, int databasePort) =>
        databasePort is > 0 and <= 65535 && databasePort != backendPort && Check(backendPid, backendPort, databasePort);

    internal static bool Listens(int servicePid, int port) => Check(servicePid, port, null);

    private static bool Check(int pid, int port, int? databasePort)
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian || pid <= 0 || port is <= 0 or > 65535)
            return false;
        try
        {
            // The forwarded port must refer to the host's loopback interface.
            if (new FileInfo("/proc/self/ns/net").LinkTarget is not { } hostNetwork ||
                new FileInfo($"/proc/{pid}/ns/net").LinkTarget != hostNetwork) return false;

            var net = $"/proc/{pid}/net";
            var rows = File.ReadLines($"{net}/tcp");
            if (File.Exists($"{net}/tcp6")) rows = rows.Concat(File.ReadLines($"{net}/tcp6"));
            return Matches(rows, ProcessDescriptors(pid), port, databasePort);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool Matches(IEnumerable<string> rows, IEnumerable<IEnumerable<string?>> processes,
        int port, int? databasePort)
    {
        // /proc/<pid>/net is namespace-wide. Only count inodes held by one and the same process.
        var listeners = new HashSet<string>();
        var clients = new HashSet<string>();
        foreach (var row in rows)
        {
            var fields = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 10 || !ulong.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out var inode)
                || inode == 0) continue;
            if (fields[3] == "0A" && Loopback(fields[1], port)) listeners.Add($"socket:[{inode}]");
            if (databasePort is int db && fields[3] == "01" && Loopback(fields[2], db)) clients.Add($"socket:[{inode}]");
        }

        if (listeners.Count == 0 || (databasePort.HasValue && clients.Count == 0)) return false;
        foreach (var descriptors in processes)
        {
            var listening = false;
            var connected = !databasePort.HasValue;
            foreach (var target in descriptors)
            {
                if (target is null) continue;
                listening |= listeners.Contains(target);
                connected |= clients.Contains(target);
                if (listening && connected) return true;
            }
        }
        return false;
    }

    // tcp6 represents IPv4 connections on dual-mode sockets as ::ffff:127.0.0.1.
    private static bool Loopback(string address, int port) =>
        address == $"0100007F:{port:X4}" || address == $"0000000000000000FFFF00000100007F:{port:X4}";

    private static IEnumerable<IEnumerable<string?>> ProcessDescriptors(int root)
    {
        var pending = new Queue<int>();
        var visited = new HashSet<int>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var pid))
        {
            if (!visited.Add(pid)) continue;
            yield return DescriptorTargets(pid);
            // dotnet run can launch the API from any of its threads.
            foreach (var thread in Directory.EnumerateDirectories($"/proc/{pid}/task"))
            {
                string children;
                try { children = File.ReadAllText($"{thread}/children"); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                foreach (var child in children.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(child, out var id) && id > 0) pending.Enqueue(id);
            }
        }
    }

    private static IEnumerable<string?> DescriptorTargets(int pid)
    {
        foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
        {
            string? target;
            try { target = new FileInfo(fd).LinkTarget; }
            catch (FileNotFoundException) { continue; } // A transient descriptor was closed during enumeration.
            yield return target;
        }
    }
}
