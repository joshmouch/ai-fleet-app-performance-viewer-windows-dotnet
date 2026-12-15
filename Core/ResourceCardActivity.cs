#nullable enable

public enum ResourceCardOrder { Name, Activity, BusiestDescendant }
public enum ResourceCardMetric { HostCpu, WindowsCpu, GuestCpu, HypervisorCpu, TotalIo, ReadIo, WriteIo, ActiveTime, HostIoShare }

public static class ResourceCardActivity
{
    public static ResourceCardMetric[] Metrics(bool disk) => disk
        ? [ResourceCardMetric.TotalIo, ResourceCardMetric.ReadIo, ResourceCardMetric.WriteIo, ResourceCardMetric.ActiveTime, ResourceCardMetric.HostIoShare]
        : [ResourceCardMetric.HostCpu, ResourceCardMetric.WindowsCpu, ResourceCardMetric.GuestCpu, ResourceCardMetric.HypervisorCpu];

    public static string Label(ResourceCardMetric metric) => metric switch
    {
        ResourceCardMetric.HostCpu => "Host CPU",
        ResourceCardMetric.WindowsCpu => "Windows CPU",
        ResourceCardMetric.GuestCpu => "Guest CPU",
        ResourceCardMetric.HypervisorCpu => "Hypervisor overhead",
        ResourceCardMetric.TotalIo => "Total I/O",
        ResourceCardMetric.ReadIo => "Read I/O",
        ResourceCardMetric.WriteIo => "Write I/O",
        ResourceCardMetric.ActiveTime => "Active time",
        ResourceCardMetric.HostIoShare => "Host I/O share",
        _ => throw new ArgumentOutOfRangeException(nameof(metric))
    };

    public static double? Value(ResourceNode node, ResourceCardMetric metric) => metric switch
    {
        ResourceCardMetric.HostCpu => node.HostShare * 100 ?? node.Reading.Active,
        ResourceCardMetric.WindowsCpu => node.Reading.Windows,
        ResourceCardMetric.GuestCpu => node.Reading.Guests,
        ResourceCardMetric.HypervisorCpu => node.Reading.Hypervisor,
        ResourceCardMetric.TotalIo => node.HostTransfer.Read + node.HostTransfer.Write,
        ResourceCardMetric.ReadIo => node.HostTransfer.Read,
        ResourceCardMetric.WriteIo => node.HostTransfer.Write,
        ResourceCardMetric.ActiveTime => node.Reading.Active,
        ResourceCardMetric.HostIoShare => node.HostShare,
        _ => null
    };

    public static double? Busiest(ResourceNode node, ResourceCardMetric metric, Func<ResourceNode, IEnumerable<ResourceNode>> children)
    {
        var descendants = children(node).Select(child => BranchMax(child)).Max();
        return descendants ?? Value(node, metric);

        double? BranchMax(ResourceNode child)
        {
            var own = Value(child, metric);
            var nested = children(child).Select(BranchMax).Max();
            return own == null ? nested : nested == null ? own : Math.Max(own.Value, nested.Value);
        }
    }

    public static double? Share(ResourceNode node, ResourceNode host, ResourceCardMetric metric)
    {
        var value = Value(node, metric);
        if (metric == ResourceCardMetric.HostIoShare) return value;
        if (metric is ResourceCardMetric.TotalIo or ResourceCardMetric.ReadIo or ResourceCardMetric.WriteIo)
            return Value(host, metric) is double total && total > 0 ? value / total : null;
        return value / 100;
    }
}
