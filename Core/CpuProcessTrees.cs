#nullable enable

public static class CpuProcessTrees
{
    public static ResourceNode? Build(PerformanceWindow frame, Func<string, string, bool> includesGuest)
    {
        if (frame.Cpu.ProcessParents == null || frame.Cpu.LogicalProcessors <= 0) return null;
        var rows = GuestProjection.CpuRows(frame, target => includesGuest(frame.Host, target))
            .Where(row => row.Target == null && row.Row.Pid > 0).ToDictionary(row => (row.Row.Pid, row.Row.Started));
        var links = frame.Cpu.ProcessParents.ToDictionary(link => (link.Child.Pid, link.Child.Started));
        var identities = new Dictionary<(int Pid, long Started), CpuProcessIdentity>();
        var children = new Dictionary<(int Pid, long Started), List<(int Pid, long Started)>>();
        var attached = new HashSet<(int Pid, long Started)>();
        foreach (var (id, row) in rows)
        {
            identities.TryAdd(id, new(id.Pid, row.Row.Process, id.Started));
            var child = id;
            var seen = new HashSet<(int Pid, long Started)> { child };
            while (links.TryGetValue(child, out var link))
            {
                var parent = (link.Parent.Pid, link.Parent.Started);
                if (parent.Item2 > child.Started || !seen.Add(parent) || !attached.Add(child)) break;
                identities.TryAdd(parent, link.Parent);
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(child);
                child = parent;
            }
        }
        var rootId = "cpu/" + frame.Host + "/process";
        var roots = Sort(identities.Keys.Where(id => !attached.Contains(id)).Select(Node));
        if (roots.Length == 0) return null;
        var total = roots.Sum(root => root.Reading.Active.GetValueOrDefault());
        return new(rootId, "Process trees", null, ResourceKind.ProcessTrees, new(total), roots,
            Host: frame.Host, HostShare: total / 100);

        ResourceNode Node((int Pid, long Started) id)
        {
            var process = identities[id];
            var nested = children.TryGetValue(id, out var list) ? Sort(list.Select(Node)) : [];
            var cpu = rows.GetValueOrDefault(id)?.HostPercent ?? 0;
            cpu += nested.Sum(child => child.Reading.Active.GetValueOrDefault());
            return new(rootId + "/" + id.Pid + "/" + id.Started, process.Process, $"PID {id.Pid}",
                ResourceKind.ProcessTree, new(cpu), nested, Host: frame.Host, HostShare: cpu / 100, Process: process);
        }
    }

    private static ResourceNode[] Sort(IEnumerable<ResourceNode> nodes) => nodes
        .OrderByDescending(node => node.Reading.Active).ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase).ToArray();
}
