using System.Text.Json;

namespace PerformanceViewer.Components;

public enum SampleValueMode { Average, Peak, Both }

public sealed class ViewerPreferences
{
    public bool ShowCpu { get; set; } = true;
    public bool ShowDisk { get; set; }
    public bool ShowValidation { get; set; }
    public bool ShowLogicalProcessors { get; set; }
    public DiskCardLayout DiskLayout { get; set; } = new();
    public string Host { get; set; } = "";
    public bool Guests { get; set; } = true;
    public HashSet<Guest> HiddenGuests { get; set; } = [];
    public bool AllDisks { get; set; }
    public bool AttributeKernelDiskIo { get; set; } = true;
    public double MinCpuActivity { get; set; }
    public double MinDiskActivity { get; set; } = DiskActivity.DefaultActiveCutoff;
    public double MinRate { get; set; } = DiskActivity.DefaultTransferCutoff;
    public double MinFolderPercent { get; set; } = DiskActivity.DefaultFolderCutoff;
    public ResourceCardOrder CardOrder { get; set; } = ResourceCardOrder.Activity;
    public ResourceCardMetric CpuCardMetric { get; set; } = ResourceCardMetric.HostCpu;
    public ResourceCardMetric DiskCardMetric { get; set; } = ResourceCardMetric.HostIoShare;
    public int MaxCards { get; set; } = 12;
    public int MaxRows { get; set; } = 20;
    public int? Band { get; set; } = 10;
    public SampleValueMode SampleValues { get; set; } = SampleValueMode.Both;
    public string CpuSort { get; set; } = "impact";
    public string DiskSort { get; set; } = "impact";

    public sealed record Guest(string Host, string Target);

    public bool IncludesGuest(string host, string target) => Guests && !HiddenGuests.Contains(new(host, target));

    public static ViewerPreferences? Load(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var saved = root.Deserialize<ViewerPreferences>();
        if (saved is not { Host: not null, HiddenGuests: not null, DiskLayout: not null } ||
            !Enum.IsDefined(saved.DiskLayout.Hierarchy))
            return null;

        if (!Enum.IsDefined(saved.SampleValues)) saved.SampleValues = SampleValueMode.Both;

        if (!root.TryGetProperty(nameof(DiskLayout), out _) &&
            root.TryGetProperty("Grouping", out var previous) && previous.ValueKind == JsonValueKind.Number &&
            previous.TryGetInt32(out var grouping))
        {
            // The old dropdown stored the enum value as a number.
            saved.DiskLayout = grouping switch
            {
                1 => new(Hierarchy: DiskHierarchy.Environments),
                2 => new(VirtualDisksOnly: true),
                _ => new()
            };
        }
        return saved;
    }
}
