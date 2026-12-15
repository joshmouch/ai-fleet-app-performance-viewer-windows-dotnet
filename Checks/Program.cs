using PerformanceViewer.Validation;

// The live checks, each against a real host; with no arguments the program runs the offline checks below.
switch (args)
{
    case ["--disk-conformance", var viewer]: await MetricAcceptance.RunAsync(new Uri(viewer), ["resource-monitor-disk"]); return;
    case ["--validate", var metricsViewer, .. var providers]: await MetricAcceptance.RunAsync(new Uri(metricsViewer), providers); return;
    case ["--web-controls", var browserViewer, var output]: await ViewerControlsCheck.RunAsync(new Uri(browserViewer), output); return;
    case ["--shared-collector", var web]: SharedCollectorCheck.Run(web); return;
    case ["--probe-collector", var observerPort, var stop]: SharedCollectorCheck.Probe(int.Parse(observerPort), stop); return;
    case ["--preopen", var stable, var candidate]: WindowsPreopenCheck.Run(stable, candidate); return;
    case ["--orbstack-viewer", var published, var collector, var guest]: await OrbStackViewerCheck.RunAsync(published, collector, guest); return;
    case ["--mac-live", var checkout]: await MacLiveCheck.RunAsync(checkout); return;
    case ["--mac-cpu-worker"]: MacLiveCheck.CpuWorker(); return;
    case ["--mac-io-worker"]: MacLiveCheck.IoWorker(); return;
}

// Prevent a WMI process query from re-entering a collector refresh, regardless of
// whether it is reached through CPU, disk attribution, or command-line display.
var checks = typeof(MetricAcceptance).Assembly;
var collectorSources = checks.GetManifestResourceNames()
    .Where(name => name.StartsWith("CollectorSource/", StringComparison.Ordinal)).ToArray();
Check(collectorSources.Contains("CollectorSource/CpuProcessSampler.cs"), "collector sources are present");
foreach (string source in collectorSources)
{
    using var reader = new StreamReader(checks.GetManifestResourceStream(source)!);
    Check(!reader.ReadToEnd().Contains("Win32_Process", StringComparison.OrdinalIgnoreCase),
        "no WMI process query in " + source);
}
if (OperatingSystem.IsWindows())
{
    using var hostCpu = new WindowsProcessCpu();
    var self = hostCpu.Snapshot.Single(entry => entry.Pid == Environment.ProcessId);
    Check(self.ParentPid > 0 && WindowsProcesses.TryReadCpu(self.Pid, out _, out _),
        "the CPU baseline includes native process and parent identities");
    using var current = System.Diagnostics.Process.GetCurrentProcess();
    long started = current.StartTime.ToUniversalTime().Ticks;
    Check(!string.IsNullOrWhiteSpace(WindowsProcesses.ReadCommandLine(self.Pid, self.Name, started)) &&
          WindowsProcesses.ReadCommandLine(self.Pid, self.Name, started - TimeSpan.TicksPerSecond) == null,
        "native command lines preserve PID creation-time identity");
    await hostCpu.Sample(Environment.ProcessorCount, TimeSpan.FromMilliseconds(1), CancellationToken.None);
    Check(hostCpu.Snapshot.Any(entry => entry == self), "the next CPU refresh also uses a native process snapshot");
}

// Exercise the same public contract and reconciliation the clients consume.
var unknown = new FileIoKey(4, "System", "");
var backing = new FileIoKey(4, "System", @"D:\vm\disk.vhdx");
var raw = new Dictionary<FileIoKey, FileIoTotals>
{
    [unknown] = new() { ReadBytes = 53, WriteBytes = 25, Reads = 2, Writes = 3 },
    [backing] = new() { ReadBytes = 1001, WriteBytes = 2003, Reads = 7, Writes = 19 }
};
var time = DateTimeOffset.UtcNow;
var cpuWindow = new PerformanceWindow(PerformanceWindow.CurrentSchema, "PC-LEGION", null, Guid.NewGuid(),
    1, time, new CpuProcessSample(32, 5, [new(42, "conflux", 3.2)], End: time),
    new DiskPathWindow(time, 5, -1, null, 0, 0, 0, 0, []), null);
var lostBaseline = cpuWindow with { Sequence = 10, DiskPaths = cpuWindow.DiskPaths with { EventsLost = 400_000_000 } };
var sameLoss = lostBaseline with { Sequence = 11 };
var newLoss = sameLoss with { Sequence = 12, DiskPaths = sameLoss.DiskPaths with { EventsLost = 400_000_007 } };
Check(WindowsDiskReference.NewTraceLoss(lostBaseline, sameLoss) == 0 &&
    WindowsDiskReference.NewTraceLoss(sameLoss, newLoss) == 7 &&
    WindowsDiskReference.NewTraceLoss(newLoss, newLoss with { Capture = Guid.NewGuid() }) == null &&
    WindowsDiskReference.NewTraceLoss(newLoss, sameLoss) == null,
    "live disk conformance uses loss inside its window and resets at capture boundaries");
MetricVerdict Desktop(CpuReferenceBasis basis, double percent, int? pid, DateTimeOffset? start, string host = "PC-LEGION") =>
    DesktopCpuReference.Compare("desktop-test", new("desktop-test", host, start, time,
        [new("Reference CPU", basis, percent, pid)]), cpuWindow).Verdict;
Check(Desktop(CpuReferenceBasis.ProcessTime, 10, 42, time.AddSeconds(-5)) == MetricVerdict.Pass &&
    Desktop(CpuReferenceBasis.ProcessTime, 14, 42, time.AddSeconds(-5)) == MetricVerdict.Mismatch &&
    Desktop(CpuReferenceBasis.ProcessTime, 33, 789, time.AddSeconds(-5)) == MetricVerdict.Missing &&
    Desktop(CpuReferenceBasis.GroupedDisplay, 14, null, time.AddSeconds(-5)) == MetricVerdict.Unmatched,
    "CPU acceptance detects a shifted value or omitted transient PID and distinguishes an app group");
Check(Desktop(CpuReferenceBasis.ProcessorUtility, 10, 42, time.AddSeconds(-5)) == MetricVerdict.Unmatched &&
    Desktop(CpuReferenceBasis.ProcessTime, 10, 42, null) == MetricVerdict.Unmatched &&
    Desktop(CpuReferenceBasis.ProcessTime, 10, 42, time.AddSeconds(-4)) == MetricVerdict.Unmatched &&
    Desktop(CpuReferenceBasis.ProcessTime, 10, 42, time.AddSeconds(-5), "WIN-CLUSTER-1") == MetricVerdict.Unmatched &&
    new MetricReport("desktop-test", null, []).Verdict == MetricVerdict.Unavailable,
    "a missing source, wrong host, unknown interval and different measure cannot pass");
var launcher = new CpuProcessIdentity(42, "launcher", 100);
var idleChild = new CpuProcessIdentity(43, "bridge", 200);
var worker = new CpuProcessIdentity(44, "worker", 300);
var reused = new CpuProcessIdentity(42, "unrelated", 400);
var treeFrame = cpuWindow with { Cpu = cpuWindow.Cpu with
{
    Rows = [new(worker.Pid, worker.Process, 3.2, Started: worker.Started), new(reused.Pid, reused.Process, .32, Started: reused.Started)],
    ProcessParents = [new(worker, idleChild), new(idleChild, launcher)]
} };
var processTrees = CpuProcessTrees.Build(treeFrame, (_, _) => false)!;
var launcherCard = processTrees.Children.Single(card => card.Process == launcher);
Check(processTrees.Children.Length == 2 && processTrees.Reading.Active == 11 &&
    launcherCard.Reading.Active == 10 && launcherCard.Children.Single().Process == idleChild &&
    launcherCard.Children.Single().Children.Single().Process == worker &&
    processTrees.Children.Single(card => card.Process == reused).Reading.Active == 1,
    "process scopes roll up a busy descendant through a quiet parent and distinguish reused PIDs");
var wholeSecond = new DateTimeOffset(time.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
Check(SampleStatistics.Peak([null, double.NaN, 0]) == 0 && SampleStatistics.Peak([null, double.NaN]) == null,
    "zero is a measured peak and missing data has no peak");
var attributedRate = DiskPathMeasurement.Average([(new DiskGuestRate(10, 0, 2), 5)], 10);
Check(attributedRate is { Read: 5, Write: 0, Reads: 2 } &&
    SampleStatistics.Average([(10, 5)], 10) == 5,
    "a row present in only one observation contributes over its measured duration and keeps exact operations");
var fileSeconds = new WindowsDiskActivitySamples();
fileSeconds.Record(wholeSecond.AddMilliseconds(212), 1, new() { ReadBytes = 78_302_208, Reads = 17 });
fileSeconds.Advance(wholeSecond.AddSeconds(1));
Check(fileSeconds.Read(wholeSecond.AddSeconds(3))?.Start < wholeSecond,
    "the wall clock cannot publish a busy second while trace delivery is still behind");
fileSeconds.Record(wholeSecond.AddMilliseconds(731), 1, new() { WriteBytes = 222_184_448, Writes = 113 });
fileSeconds.Record(wholeSecond.AddMilliseconds(800), 0, new() { WriteBytes = 300_000_000, Writes = 24 });
fileSeconds.Record(wholeSecond.AddSeconds(1), 2, new() { WriteBytes = 83, Writes = 1 });
fileSeconds.Advance(wholeSecond.AddMilliseconds(2050));
var activity = fileSeconds.Read(wholeSecond.AddMilliseconds(2411));
Check(activity != null && activity.Start == wholeSecond && activity.End == wholeSecond.AddSeconds(1) &&
    activity.BytesPerSecond == 300_486_656 && activity.MegabytesPerSecond == 300.486656 &&
    activity.Totals.Reads == 17 && activity.Totals.Writes == 113,
    "Resource Monitor's 300,486,656 B/s example uses one completed second of file-backed transfers and decimal MB/s");
fileSeconds.Record(wholeSecond.AddSeconds(8), 1, new() { ReadBytes = 12, Reads = 1 });
fileSeconds.Record(wholeSecond.AddMilliseconds(999), 1, new() { ReadBytes = 34, Reads = 1 });
fileSeconds.Advance(wholeSecond.AddSeconds(10));
Check(fileSeconds.Read(wholeSecond.AddSeconds(10))?.BytesPerSecond == 12 &&
    fileSeconds.Read(wholeSecond.AddSeconds(9))?.BytesPerSecond == 0 &&
    fileSeconds.Read(wholeSecond.AddSeconds(20)) == null,
    "an expired or late completion cannot overwrite a newer second, and an idle second has zero bytes");
var host = "fixture-windows";
var window = new PerformanceWindow(PerformanceWindow.CurrentSchema, host, time.AddDays(-1), Guid.NewGuid(),
    1, time, new CpuProcessSample(8, 10, [new(12, "old", .1, Started: 4), new(12, "new", .3, Started: 99)]),
    new DiskPathWindow(time, 58.5, 2, null, 0, 3082, 3004, 78,
        raw.Select(pair => new MeasuredFile(pair.Key, pair.Value)).ToArray()));
var encoded = window.Encode();
PerformanceWindow Part(double seconds, double read, double write, long bytes) => window with
{
    Cpu = window.Cpu with { Seconds = seconds },
    DiskPaths = window.DiskPaths with { Seconds = seconds, CapturedBytes = bytes, NamedBytes = 0, KeylessBytes = bytes,
        Files = [new(unknown, new() { ReadBytes = bytes, Reads = 1 })] },
    Resources = new(null, [new(2, "disk", "volume", ["C:"], false, read, write, 10)],
        [new(2, unknown, new() { ReadBytes = bytes, Reads = 1 })], [])
};
var joined = PerformanceWindow.Decode(PerformanceWindowParts.Join([Part(2, 90, 10, 32), Part(6, 12, 38, 96)]).Encode());
var joinedRates = joined.Resources.Disks.Single();
Check(joinedRates.ReadMiB == 31.5 && joinedRates.WriteMiB == 31 &&
    joined.DiskPaths.Totals().Equals(new FileIoTotals { ReadBytes = 128, Reads = 2 }) &&
    joined.Resources.Files.Single().Totals.Equals(joined.DiskPaths.Totals()),
    "the refresh average weights the observations and preserves exact bytes and operations");
double? PeakTransfer(PerformanceWindow frame) =>
    SampleStatistics.Peak(frame.Parts.Select(part => part.Resources.Disks.Single().ReadMiB + part.Resources.Disks.Single().WriteMiB));
Check(PeakTransfer(joined) == 100 && PeakTransfer(PerformanceWindowParts.Join([Part(3, 11, 15, 128), Part(5, 9, 7, 70)])) == 26,
    "the total peak uses the same observation and can fall when the next refresh replaces the window");
var decoded = PerformanceWindow.Decode(encoded);
Check(decoded.Resources == null, "older sample windows may omit resource measurements");
Check(decoded.DiskPaths.FileActivity == null &&
    PerformanceWindow.Decode((window with { DiskPaths = window.DiskPaths with { FileActivity = activity } }).Encode()).DiskPaths.FileActivity == activity,
    "the optional header metric round-trips the timestamp and directional counts without breaking older frames");
var measuredWindow = window with
{
    Resources = new(
        new CpuResourceMeasurements(31, [new("0,0", 42)], 20, 9, 2),
        [
            new(2, "Pool volume", "Storage Spaces volume", [@"D:\"], true, 8, 12, 46),
            new(71, "Backing drive", "Physical disk", [], false, 16, 24, 65)
        ],
        raw.Select(pair => new DiskFileMeasurement(2, pair.Key, pair.Value)).ToArray(),
        [new(2, backing.Path, "guest-one", "guest-one")])
};
var measured = PerformanceWindow.Decode(measuredWindow.Encode());
var diskTree = ResourceTree.Build(true, [measured], (_, _) => true, false);
var measuredDisk = diskTree.Children.Single();
var owner = measuredDisk.Children.Single(node => node.Kind == ResourceKind.VirtualMachine);
var vhdx = owner.Children.Single();
Check(ResourceCardActivity.Value(measuredDisk, ResourceCardMetric.ReadIo) == (1001 + 53) / (1048576 * 58.5) &&
    ResourceCardActivity.Value(vhdx, ResourceCardMetric.WriteIo) == 2003 / (1048576 * 58.5) &&
    ResourceCardActivity.Share(vhdx, diskTree, ResourceCardMetric.ReadIo) is double share &&
    Math.Abs(share - 1001d / 1054) < 1e-12 &&
    ResourceCardActivity.Value(vhdx, ResourceCardMetric.ActiveTime) == null,
    "card ordering uses captured directional bytes, host normalization and unavailable active time");
var inner = vhdx with { HostTransfer = new(Read: 90, Write: 0) };
var intermediate = owner with { HostTransfer = new(Read: 30, Write: 0), Children = [inner] };
var outer = measuredDisk with { HostTransfer = new(Read: 100, Write: 0), Children = [intermediate] };
Check(ResourceCardActivity.Busiest(outer, ResourceCardMetric.ReadIo, node => node.Children) == 90 &&
    ResourceCardActivity.Busiest(inner, ResourceCardMetric.ReadIo, node => node.Children) == 90,
    "busiest descendant recurses through nested cards and uses a leaf’s own reading");
Check(measuredDisk.Disk == 2 && owner.Kind == ResourceKind.VirtualMachine && owner.Name == "guest-one" &&
    vhdx.BackingPath == backing.Path && vhdx.Type == null, "storage volume contains the owning VM and its VHDX");
Check(diskTree.Reading is { Active: 46, Read: 8, Write: 12 } && vhdx.Reading.Active == null,
    "device counters exclude backing layers and VHDX active time stays unavailable");
Check(ResourceDiskScope.DeviceCoverage([measured], false) == (1, 2, 40d) &&
    ResourceDiskScope.DeviceCoverage([measured], true) == (2, 2, 0d),
    "disk overview reports the same disk population as its counters, with the excluded rates separately");
DiskFileMeasurement[] directoryFixture =
[
    new(2, new(4, "System", @"D:\Source\one"), new() { WriteBytes = 25, Writes = 2 }),
    new(2, new(8, "node", @"d:\source\installed\one"), new() { ReadBytes = 5, WriteBytes = 20, Reads = 2, Writes = 3 }),
    new(2, new(4, "System", @"D:\Source-backup\one"), new() { WriteBytes = 5, Writes = 1 }),
    new(2, new(4, "System", ""), new() { WriteBytes = 10, Writes = 1 }),
    new(11, new(4, "System", @"C:\mnt\ai-fleet\home\services\one"), new() { WriteBytes = 35, Writes = 2 }),
    new(71, new(4, "System", @"D:\Source\one"), new() { WriteBytes = 500, Writes = 2 })
];
var directoryFrame = measured with { Resources = measured.Resources with { Files = directoryFixture,
    Disks = [.. measured.Resources.Disks, new(11, "Home", "Storage Spaces volume",
        [@"C:\mnt\ai-fleet\home\", @"C:\Users\administrator\.ai-fleet\"], true, 0, 1, 28)],
    VirtualDisks = [new(2, @"D:\Source\installed\test.vhdx", "guest-one", "guest-one")] } };
ResourceNode FolderTree(double cutoff, string search = "", (string Host, int Disk, string Path)? open = null) =>
    ResourceTree.Build(true, [directoryFrame], (_, _) => true, false,
        folderView: new(cutoff, search, open));
var folderTree = FolderTree(10);
var sourceVolume = folderTree.Children.Single(node => node.Disk == 2);
var sourceFolder = sourceVolume.Children.Single(node => node.Kind == ResourceKind.Folder);
Check(sourceFolder.Kind == ResourceKind.Folder && sourceFolder.FolderPath == @"D:\Source\" &&
    sourceFolder.HostShare == .5 && sourceFolder.Children.Length == 0 &&
    folderTree.Children.Single(node => node.Disk == 11).Children.Single().Name == "services",
    "folder cards hang from their own volume and use captured host share excluding backing drives");
var scopedTotals = DiskIoMerge.Sum(ResourceDiskScope.Rows(directoryFrame, sourceFolder, _ => true, false).Select(row => row.Totals));
Check(scopedTotals is { ReadBytes: 5, WriteBytes: 45, Reads: 2, Writes: 5 },
    "folder details preserve totals for descendants and omit similar sibling paths");
ResourceNode OpenSource(double cutoff) => FolderTree(cutoff, open: (host, 2, sourceFolder.FolderPath))
    .Children.Single(node => node.Disk == 2).Children.Single(node => node.Kind == ResourceKind.Folder);
var expandedSource = OpenSource(10);
Check(expandedSource.Children.Single() is { Name: "installed", HostShare: .25 } &&
    OpenSource(30).Children.Length == 0 &&
    FolderTree(10, search: "installed").Children.Single(node => node.Disk == 2).Children.Single(node => node.Kind == ResourceKind.Folder).HostShare == .5,
    "drilling down keeps folders on the host denominator and search keeps ancestor totals");
Check(ResourceTree.DiskChildren(sourceVolume, folderTree, new()).Select(node => node.Kind)
        .ToHashSet().SetEquals([ResourceKind.VirtualMachine, ResourceKind.Folder]) &&
    ResourceTree.DiskChildren(sourceVolume, folderTree, new(GuestDisks: false)).Single().Id == sourceFolder.Id &&
    ResourceTree.DiskChildren(sourceFolder, folderTree, new(VirtualDisksOnly: true)).Single().Name == "test.vhdx",
    "volume branches can coexist, hiding guest cards keeps folder cards, and virtual disk focus follows folder scope");
Check(!DiskActivity.MeetsCutoffs(new(0, 0, 0), 0, 0) &&
    !DiskActivity.MeetsCutoffs(new(24, 8, 1), 25, 1) &&
    !DiskActivity.MeetsCutoffs(new(40, 0, .5), 25, 1) &&
    DiskActivity.MeetsCutoffs(new(null, 0, 2), 25, 1),
    "disk cutoffs omit idle disks, require both measured thresholds, and admit rate-only children");
Check(ResourceTree.Build(true, [measured], (_, _) => true, true).Reading.Write == 36, "explicit all-disks scope");
var processor = ResourceTree.Build(false, [measured], (_, _) => true, false).Children.Single().Children.Single();
Check(processor.Reading.Active == 42 && processor.HostShare == 42.0 / (100 * measured.Cpu.LogicalProcessors),
    "a logical processor shows its own busy percentage and colors by its contribution to host capacity");
var cpuWithoutProcessors = ResourceTree.Build(false, [measured], (_, _) => true, false, showLogicalProcessors: false);
Check(cpuWithoutProcessors.Reading.Active == 31 && !ResourceTree.Walk(cpuWithoutProcessors).Any(node => node.Kind == ResourceKind.Processor),
    "hiding logical processors keeps the host summary and omits processor cards");
var smallerHost = measured with { Host = "fixture-small", Cpu = measured.Cpu with { LogicalProcessors = 2 },
    Resources = measured.Resources with { Cpu = measured.Resources.Cpu with { Busy = 81 } } };
Check(ResourceTree.Build(false, [measured, smallerHost], (_, _) => true, false).Reading.Active == 41,
    "multi-host CPU is weighted by logical processor capacity");
Check(DiskIoMerge.Sum(measured.Resources.Files.Select(row => row.Totals)).Equals(decoded.DiskPaths.Totals()),
    "resource file measurement conserves read, write and operation counts");
var payload = FileWindowExport.Encode(decoded);
Check(payload.SequenceEqual(FileWindowExport.Encode(decoded)), "a retried window keeps the same OTLP bytes");
using var envelope = System.Text.Json.JsonDocument.Parse(payload);
var record = envelope.RootElement.GetProperty("resourceLogs")[0].GetProperty("scopeLogs")[0].GetProperty("logRecords")[0];
using var exported = System.Text.Json.JsonDocument.Parse(record.GetProperty("body").GetProperty("stringValue").GetString());
var stored = exported.RootElement;
var files = stored.GetProperty("rows").EnumerateArray().ToArray();
Check(stored.GetProperty("scope").GetString() == "disk:2" && stored.GetProperty("capture").GetGuid() == window.Capture, "stored disk identity");
Check(files.Sum(r => r.GetProperty("readBytes").GetInt64()) == 1054 && files.Sum(r => r.GetProperty("writeBytes").GetInt64()) == 2028 &&
    files.Sum(r => r.GetProperty("readOps").GetInt64()) == 9 && files.Sum(r => r.GetProperty("writeOps").GetInt64()) == 22,
    "stored counters preserve the unresolved row");
try
{
    FileWindowExport.Encode(window with { DiskPaths = window.DiskPaths with { CapturedBytes = 3083 } });
    throw new Exception("Inconsistent coverage was exported.");
}
catch (InvalidDataException) { }
Check(decoded.Encode() == encoded && decoded.DiskPaths.Files.Length == 2, "wire round-trip");
Check(decoded.Cpu.Rows[0].Started != decoded.Cpu.Rows[1].Started, "process incarnation");
Check(decoded.DiskPaths.Totals().TotalBytes == decoded.DiskPaths.CapturedBytes, "physical bytes");
var guests = new Dictionary<FileIoKey, FileIoTotals>
{
    [new(32, "git", "/repo/a")] = new() { WriteBytes = 7, Writes = 2 },
    [new(32, "git", "/repo/b")] = new() { WriteBytes = 8, Writes = 2 }
};
var expansion = new DiskIoExpansion("linux", [new(backing, raw[backing])], guests, 4);
var expanded = DiskIoMerge.Expand(host, raw, [expansion], true);
Check(DiskIoMerge.Sum(expanded.Select(row => row.Totals)).Equals(decoded.DiskPaths.Totals()), "all four budgets");
Check(expanded.Single(row => row.Key == backing).Totals.ReadBytes == 1001, "uncovered direction");
Check(expanded.Single(row => row.Key == unknown).Machine == host, "source machine on replay");
Check(expanded.Where(row => row.Guest != null).Sum(row => row.Totals.WriteBytes) == 2003, "one backing budget");
var wrapper = new CpuProcessRow(222, "vmmem", .8);
var guestCpu = new ClusterCpuSample(window.Cpu,
    [new("WSL / distro", [new(3, "git", 1, .10, .08)], "WSL")],
    [new("WSL", .8, .08, true, ReplacedRows: [wrapper])]);
var layered = window with {
    Cpu = window.Cpu with { Rows = [..window.Cpu.Rows, wrapper] },
    Guests = new(new(time, guestCpu), [new("WSL / distro", "WSL", "/dev/sda", [backing.Path], 4,
        guests.Select(p => new MeasuredFile(p.Key, p.Value)).ToArray(), false, null)], null)
};
layered = PerformanceWindow.Decode(layered.Encode());
var projected = GuestProjection.CpuRows(layered, _ => true).ToArray();
Check(projected.All(r => r.Row.Pid != 222) && projected.Single(r => r.Machine == "WSL / distro").HostPercent == 1, "10% of 10% host CPU");
Check(GuestProjection.CpuRows(layered, _ => false).Any(r => r.Row.Pid == 222), "toggle restores wrapper");
var wslCpu = ResourceTree.Walk(ResourceTree.Build(false, [layered], (_, _) => true, false)).ToArray();
var wslVm = wslCpu.Single(node => node.Kind == ResourceKind.VirtualMachine);
Check(wslVm.Reading is { Active: 10, Vmmem: 10 } &&
    wslVm.Children.Single() is { Kind: ResourceKind.GuestCpuDistribution, Reading.Active: 1 },
    "the WSL card shows its one measured VM budget and each distro only claims attributable process CPU");
var vmWrapper = new CpuProcessRow(223, "vmmem", 1.8);
var partialGuest = new CpuMachineProcesses("vm-one", [new(17, "worker", .4, .25, .4)]);
var partialCoverage = new GuestCpuCoverage("vm-one", 1.6, .4, true, ReplacedRows: [vmWrapper]);
var guestWindow = layered with
{
    Cpu = window.Cpu with { Rows = [..window.Cpu.Rows, vmWrapper] },
    Guests = layered.Guests with { Cpu = new(time, new(window.Cpu, [partialGuest], [partialCoverage])) }
};
var vmCard = ResourceTree.Walk(ResourceTree.Build(false, [guestWindow], (_, _) => true, false))
    .Single(node => node.Kind == ResourceKind.VirtualMachine);
var rankedVm = GuestProjection.CpuRows(guestWindow, _ => true).Single(row => row.Target == "vm-one");
Check(vmCard.Reading is { Active: 20, Vmmem: 22.5 } && vmCard.HostShare == .20 &&
    rankedVm is { HostPercent: 5, Row.Process: "worker" },
    "VM card shows the measured host budget even when only a quarter is attributed to a named process");
var mixedGuestWindow = measured with { Guests = new(new(time.AddSeconds(-12),
    new(window.Cpu, [partialGuest], [partialCoverage, new("vm-two", .8, 0, false)])), [], null) };
var scopedGuests = ResourceTree.Build(false, [mixedGuestWindow], (_, guest) => guest == "vm-one", false,
    showLogicalProcessors: false);
Check(scopedGuests.Reading.Guests == 9 && scopedGuests.Children.Single() is { Reading.Active: 20 } selectedGuests &&
    selectedGuests.MeasuredAt == time.AddSeconds(-12) && selectedGuests.Children.Single().MeasuredAt == selectedGuests.MeasuredAt,
    "selected VM card totals reconcile to their own sample instead of the current all-guest host counter");
var awaitingGuest = guestWindow with { Guests = guestWindow.Guests with
    { Cpu = new(time, new(window.Cpu, [], [partialCoverage with { AttributedCores = 0, SampleAvailable = false }])) } };
var awaitingCard = ResourceTree.Walk(ResourceTree.Build(false, [awaitingGuest], (_, _) => true, false))
    .Single(node => node.Kind == ResourceKind.VirtualMachine);
Check(awaitingCard.Reading.Active == 20 &&
    GuestProjection.CpuRows(awaitingGuest, _ => true).Single(row => row.Target == "vm-one").Row.Pid == vmWrapper.Pid,
    "a measured VM remains available without a guest process sample and retains its Windows wrapper");
var layeredDisk = GuestProjection.DiskRows(layered, _ => true);
Check(layeredDisk.Any(r => r.Key.Path == "/repo/a") && DiskIoMerge.Sum(layeredDisk.Select(r => r.Totals)).Equals(window.DiskPaths.Totals()), "guest path replay conserves four totals");
Check(GuestProjection.DiskRows(layered, _ => false).Single(r => r.Key == backing).Totals.Equals(raw[backing]), "toggle restores backing file");
var sharedGuestWindow = layered with { Guests = layered.Guests with
{
    Disks = [.. layered.Guests.Disks, layered.Guests.Disks[0] with { Device = "/dev/sdb", Machine = "other", Target = "other" }]
} };
foreach (Func<string, bool> visibleGuest in new Func<string, bool>[] { _ => true, target => target != "other" })
{
    var sharedRows = GuestProjection.DiskRows(sharedGuestWindow, visibleGuest);
    Check(sharedRows.Single(row => row.Key == backing).Totals.Equals(raw[backing]) &&
        sharedRows.Where(row => row.Guest.HasValue).All(row => row.Totals.Equals(default(FileIoTotals))) &&
        DiskIoMerge.Sum(sharedRows.Select(row => row.Totals)).Equals(window.DiskPaths.Totals()),
        "a shared backing budget stays on the disk and cannot be assigned twice or claimed by the only visible device");
}
var metadata = new FileIoKey(4, "System", @"D:\$Mft");
var fileActivity = new FileIoKey(4, "System", @"D:\cache\state.db");
var paging = new FileIoKey(4, "System", @"D:\pagefile.sys");
var kernelTrace = new[] { backing, unknown, metadata, fileActivity, paging }
    .Select(key => new DiskIoRow(key, host, raw[backing])).Append(new(new(19, "worker", fileActivity.Path), host, raw[unknown]))
    .ToArray();
var kernelRows = ResourceDiskScope.AttributeKernelIo(kernelTrace, [new(2, backing.Path, "guest-one", "guest-one")]);
Check(kernelRows[0] is { Machine: "guest-one", Key.Process: "Virtual disk · disk.vhdx" } &&
    kernelRows[1].Key.Process == "Unattributed Windows disk I/O" &&
    kernelRows[2].Key.Process == "Filesystem metadata · $Mft" &&
    kernelRows[3].Key.Process == "Windows file · state.db" &&
    kernelRows[4].Key.Process == "Windows paging" &&
    kernelRows[5] == kernelTrace[5] && kernelRows.Take(5).All(row => row.Key.Pid < 0) &&
    kernelRows.Select(row => row.Key.Path).SequenceEqual(kernelTrace.Select(row => row.Key.Path)) &&
    DiskIoMerge.Sum(kernelRows.Select(row => row.Totals)).Equals(DiskIoMerge.Sum(kernelTrace.Select(row => row.Totals))),
    "kernel attribution exposes workload and path without inventing an owning process or changing any I/O totals");
Check(ResourceDiskScope.AttributeKernelIo(kernelTrace, attributeKernel: false).SequenceEqual(kernelTrace),
    "turning off Windows System attribution retains the original process IDs, paths and totals");
var otherSystem = new DiskIoRow(new(4, "other-process", "/var/db/state"), "another-host", raw[unknown]);
Check(ResourceDiskScope.AttributeKernelIo([otherSystem]).Single() == otherSystem,
    "Windows attribution preserves another operating system's process with PID 4");
var kernelScope = ResourceTree.Build(true, [layered], (_, _) => true, includeAllDisks: true);
var unmountedIo = measuredWindow with
{
    DiskPaths = measuredWindow.DiskPaths with
    {
        Files = [new(unknown, DiskIoMerge.Sum([raw[unknown], raw[unknown]])), new(backing, raw[backing])]
    },
    Resources = measuredWindow.Resources with { Files = [.. measuredWindow.Resources.Files, new(71, unknown, raw[unknown])] }
};
var unmountedScope = ResourceTree.Build(true, [unmountedIo], (_, _) => true, includeAllDisks: true);
var withDevices = ResourceDiskScope.Rows(unmountedIo, unmountedScope, _ => true, includeAll: true);
Check(withDevices.Single(row => row.Key.Process == "Disk 71 · device I/O").Totals.Equals(raw[unknown]) &&
    withDevices.Single(row => row.Key.Process == "Unattributed Windows disk I/O").Totals.Equals(raw[unknown]) &&
    DiskIoMerge.Sum(withDevices.Select(row => row.Totals)).Equals(unmountedIo.DiskPaths.Totals()) &&
    ResourceDiskScope.Rows(unmountedIo, unmountedScope, _ => false, includeAll: true, attributeKernel: false)
        .Single(row => row.Key == unknown).Totals.Equals(unmountedIo.DiskPaths.Files[0].Totals),
    "all-disk details retain the device number of pathless requests on an unmounted device without inventing a file path");
var guestsWithRawKernel = ResourceDiskScope.Rows(layered, kernelScope, _ => true, includeAll: true, attributeKernel: false);
var filesWithGuestsOff = ResourceDiskScope.Rows(layered, kernelScope, _ => false, includeAll: true);
Check(guestsWithRawKernel.Any(row => row.Key.Path == "/repo/a" && row.Guest.HasValue) &&
    filesWithGuestsOff.Any(row => row.Key.Path == backing.Path && row.Key.Process == "Virtual disk · disk.vhdx") &&
    DiskIoMerge.Sum(guestsWithRawKernel.Select(row => row.Totals)).Equals(window.DiskPaths.Totals()) &&
    DiskIoMerge.Sum(filesWithGuestsOff.Select(row => row.Totals)).Equals(window.DiskPaths.Totals()),
    "Windows System attribution and guest expansion are independent, and both preserve host byte and operation totals");

var otherBacking = new FileIoKey(4, "System", @"E:\vm\buildkit.AVHDX");
var otherHost = new FileIoTotals { ReadBytes = 661, WriteBytes = 997, Reads = 2, Writes = 11 };
var nativePath = new FileIoKey(9, "host-process", @"E:\cache\state");
var nativeHost = new FileIoTotals { ReadBytes = 201, WriteBytes = 511, Reads = 6, Writes = 8 };
var twoDisks = layered with
{
    DiskPaths = layered.DiskPaths with
    {
        Disk = null,
        Files = [..layered.DiskPaths.Files, new(otherBacking, otherHost), new(nativePath, nativeHost)],
        CapturedBytes = layered.DiskPaths.CapturedBytes + otherHost.TotalBytes + nativeHost.TotalBytes,
        NamedBytes = layered.DiskPaths.NamedBytes + otherHost.TotalBytes + nativeHost.TotalBytes
    },
    Guests = layered.Guests with
    {
        Disks =
        [
            ..layered.Guests.Disks,
            new("WSL / distro", "WSL", "/dev/sdb", [otherBacking.Path], 4,
                [new(new(35, "buildkitd", "/cache/layers"), new() { ReadBytes = 200, WriteBytes = 900, Reads = 2, Writes = 5 })],
                false, null)
        ]
    },
    Resources = measured.Resources with
    {
        Disks = [..measured.Resources.Disks, new(3, "Second volume", "Volume", [@"E:\"], false, 5, 11, 55)],
        Files = [..measured.Resources.Files, new(3, otherBacking, otherHost), new(3, nativePath, nativeHost)],
        VirtualDisks = [ new(2, backing.Path, "WSL / distro", "WSL"), new(3, otherBacking.Path, "WSL / distro", "WSL") ]
    }
};
var storageLayout = ResourceTree.Build(true, [twoDisks], (_, _) => true, false);
var workloadLayout = ResourceTree.Build(true, [twoDisks], (_, _) => true, false, new(Hierarchy: DiskHierarchy.Environments));
var virtualFilter = new DiskCardLayout(VirtualDisksOnly: true);
var flatVhdxCards = ResourceTree.DiskChildren(storageLayout, storageLayout, virtualFilter).ToArray();
Check(storageLayout.Reading == workloadLayout.Reading &&
    storageLayout.Children.All(disk => disk.Kind == ResourceKind.Disk) &&
    flatVhdxCards.All(disk => disk.Kind == ResourceKind.VirtualDisk) && flatVhdxCards.Length == 2 &&
    ResourceTree.DiskChildren(storageLayout.Children.Single(disk => disk.Disk == 2), storageLayout, virtualFilter)
        .Single().BackingPath == backing.Path,
    "disk layout changes tree shape without changing the system measurements");
var workload = workloadLayout.Children.Single(node => node.Kind == ResourceKind.VirtualMachine);
var windowsWorkload = workloadLayout.Children.Single(node => node.Kind == ResourceKind.WindowsIo);
var unattributedWorkload = workloadLayout.Children.Single(node => node.Kind == ResourceKind.UnattributedIo);
Check(workload.Children.Length == 2 && workload.Type == "WSL distribution" &&
    workload.Children.Select(node => node.Id).ToHashSet().SetEquals(flatVhdxCards.Select(node => node.Id)),
    "two volumes backing one workload share one parent while keeping their VHDX identities");
var wslScope = ResourceTree.SharedScope(wslVm)!;
var distroScope = ResourceTree.SharedScope(workload)!;
Check(wslScope.Target == "WSL" && wslScope.Machine == null && distroScope == ResourceTree.SharedScope(wslVm.Children.Single()),
    "CPU and Disk identify the same WSL distribution and distinguish it from the shared WSL VM");
foreach (var layout in new[] { storageLayout, workloadLayout })
{
    foreach (var shared in new[] { wslScope, distroScope })
    {
        var guestDisk = ResourceTree.ResolveScope(layout, shared, disk: true);
        var rows = ResourceDiskScope.Rows(twoDisks, guestDisk, _ => true, false);
        Check(guestDisk.Children.Length == 2 && guestDisk.Disk == null &&
            DiskIoMerge.Sum(rows.Select(row => row.Totals)).Equals(DiskIoMerge.Sum([raw[backing], otherHost])),
            "shared guest scope includes all backing files across volumes and preserves the captured budget in every layout");
    }
}
var hypervDisk = twoDisks with { Resources = twoDisks.Resources with
    { VirtualDisks = twoDisks.Resources.VirtualDisks.Select(file => file with { Machine = vmCard.Name, Target = vmCard.Target }).ToArray() } };
var cpuScope = ResourceTree.SharedScope(vmCard)!;
var hypervStorage = ResourceTree.Build(true, [hypervDisk], (_, _) => true, false);
var diskVmCard = hypervStorage.Children.First(node => node.Disk == 2).Children.Single(node => node.Kind == ResourceKind.VirtualMachine);
var scopedCpuVm = ResourceTree.ResolveScope(ResourceTree.Build(false, [guestWindow], (_, _) => true, false), cpuScope, disk: false);
Check(ResourceTree.SharedScope(diskVmCard) == cpuScope &&
    ResourceTree.ResolveScope(hypervStorage, cpuScope, disk: true).Children.Length == 2 &&
    scopedCpuVm.Id == vmCard.Id && scopedCpuVm.Reading == vmCard.Reading,
    "a VM card on either pane selects the same complete VM across disk volumes");
var otherHostScope = ResourceTree.ResolveScope(storageLayout, new ResourceScope("not in the sample"), disk: true);
Check(otherHostScope.Reading == default && otherHostScope.Children.Length == 0,
    "a temporarily unavailable host does not display another host's data");
var narrowed = workload.Children.Single(node => node.BackingPath == backing.Path);
var captureBytes = twoDisks.DiskPaths.Totals().TotalBytes;
var vhdxShare = (double)raw[backing].TotalBytes / captureBytes;
var storedVhdx = ResourceTree.Walk(storageLayout).Single(node => node.Id == narrowed.Id);
var flatVhdx = flatVhdxCards.Single(node => node.Id == narrowed.Id);
Check(narrowed.HostShare == vhdxShare && storedVhdx.HostShare == vhdxShare && flatVhdx.HostShare == vhdxShare &&
    narrowed.Children.Single().HostShare == vhdxShare &&
    Math.Abs(windowsWorkload.HostShare.GetValueOrDefault() - (double)nativeHost.TotalBytes / captureBytes) < 1e-12,
    "card heat uses one host byte denominator across all groupings and uses backing I/O for guest devices");
Check(Math.Abs(workload.HostShare.GetValueOrDefault() + windowsWorkload.HostShare.GetValueOrDefault() +
    unattributedWorkload.HostShare.GetValueOrDefault() - 1) < 1e-12,
    "workload heat includes the whole host budget, including unresolved Windows traffic");
var sharedBacking = twoDisks with { Guests = twoDisks.Guests with
    { Disks = [..twoDisks.Guests.Disks, new("guest-two", "guest-two", "/dev/sdc", [backing.Path], 4, [], false, null)] } };
var sharedBackingTree = ResourceTree.Build(true, [sharedBacking], (_, target) => target != "guest-two", false);
var visibleDevice = ResourceTree.DiskChildren(sharedBackingTree, sharedBackingTree, virtualFilter)
    .Single(node => node.Id == narrowed.Id).Children.Single();
Check(visibleDevice.HostShare == null,
    "hiding a guest device with a shared backing does not turn the other device into the owner of the full host budget");
foreach (var node in new[] { narrowed, storageLayout.Children.Single(node => node.Disk == 2) })
{
    var rows = ResourceDiskScope.Rows(twoDisks, node, _ => true, false);
    var expected = node.Kind == ResourceKind.VirtualDisk ? raw[backing] : window.DiskPaths.Totals();
    Check(rows.Any(row => row.Key.Path == "/repo/a") && rows.All(row => row.Key.Path != "/cache/layers") &&
        rows.All(row => row.Key.Process != "System") &&
        DiskIoMerge.Sum(rows.Select(row => row.Totals)).Equals(expected),
        "volume and VHDX exclude sibling guest disk paths and preserve each directional total");
}
var workloadRows = ResourceDiskScope.Rows(twoDisks, workload, _ => true, false);
Check(workloadRows.Any(row => row.Key.Path == "/cache/layers") &&
    DiskIoMerge.Sum(workloadRows.Select(row => row.Totals)).Equals(DiskIoMerge.Sum([raw[backing], otherHost])),
    "workload includes both backing volumes but excludes native Windows activity");
Check(ResourceDiskScope.Rows(twoDisks, windowsWorkload, _ => true, false).Single().Totals.Equals(nativeHost) &&
    ResourceDiskScope.Rows(twoDisks, unattributedWorkload, _ => true, false).Single().Totals.Equals(raw[unknown]) &&
    ResourceDiskScope.Rows(twoDisks, narrowed, _ => false, false).Single().Totals.Equals(raw[backing]),
    "native and unattributed workloads are separate and disabling expansion restores the full backing file budget");
Check(ResourceDiskScope.DeviceWindows(twoDisks, narrowed.Children.Single()).Single().Device == "/dev/sda",
    "guest device details match the selected device and backing path");
var captured = ResourceDiskScope.Breakdown(twoDisks, null, false)!.Value;
var captureRate = DiskGuestRate.From(twoDisks.DiskPaths.Totals(), twoDisks.DiskPaths.Seconds);
Check(captured.WindowsFiles == DiskGuestRate.From(nativeHost, twoDisks.DiskPaths.Seconds) &&
    captured.BackingFiles == DiskGuestRate.From(DiskIoMerge.Sum([raw[backing], otherHost]), twoDisks.DiskPaths.Seconds) &&
    captured.Unattributed == DiskGuestRate.From(raw[unknown], twoDisks.DiskPaths.Seconds) &&
    Math.Abs(captured.Total.Read - captureRate.Read) < 1e-12 && Math.Abs(captured.Total.Write - captureRate.Write) < 1e-12 &&
    captured.Total.Reads == captureRate.Reads && captured.Total.Writes == captureRate.Writes,
    "workload breakdown reconciles all four host trace totals without counting guest samples");
var volumeCapture = ResourceDiskScope.Breakdown(twoDisks, 2, false)!.Value;
Check(volumeCapture.WindowsFiles == default && volumeCapture.BackingFiles == DiskGuestRate.From(raw[backing], twoDisks.DiskPaths.Seconds),
    "scoping the breakdown to a volume excludes I/O from the other volume");
Check(ResourceDiskScope.Breakdown(twoDisks with { DiskPaths = twoDisks.DiskPaths with { Seconds = 0 } }, null, false) == null,
    "an unmeasured trace window has no breakdown");

try
{
    PerformanceWindow.Decode(encoded.Replace(PerformanceWindow.CurrentSchema, "incompatible"));
    throw new Exception("Unsupported window accepted.");
}
catch (InvalidDataException) { }

var historical = StoredFileWindow.Decode(stored.GetRawText());
Check(historical.Encode() == stored.GetRawText(), "file history keeps the original OTLP body on replay");
Check(historical.DurationSeconds() == 58.5 && historical.Host == host && historical.NamedBytes == 3004 &&
    DiskIoMerge.Sum(historical.Rows.Select(r => r.ToDiskRow(host).Totals)).Equals(window.DiskPaths.Totals()),
    "history preserves the measured interval, coverage and four directional counters");

var starting = new DiskPathWindow(time, 0, 2, "Starting Windows file I/O trace...", 0, 0, 0, 0, []);
Check(FileWindowExport.IsCollectionStatus(starting), "a startup status has no measured disk interval");
Check(!FileWindowExport.IsCollectionStatus(starting with { Seconds = 5 }), "a measured idle window is exportable");
Check(!FileWindowExport.IsCollectionStatus(starting with { EventsLost = 1 }), "event losses cannot be skipped as startup");
Check(!FileWindowExport.IsCollectionStatus(starting with { Files = window.DiskPaths.Files }), "rows cannot be skipped as startup");
Console.WriteLine("Passed sample replay, process identities, scope and directional guest accounting.");

// A Disk history window from AI Fleet's execution tree: one row per process, every byte captured and none named (G2.15).
var minuteStart = new DateTimeOffset(2026, 11, 29, 15, 31, 0, TimeSpan.Zero);
var tree = ExecutionProcessWindow.From("win-cluster-1/windows", minuteStart, minuteStart.AddMinutes(1),
    [new(4242, "git.exe", 100, 4096), new(4242, "git.exe", 0, 1), new(77, "node.exe", 9, 0), new(5, "idle.exe", 0, 0)]);
Check(tree.Rows.Length == 2 && tree.Rows[0].Pid == 4242 && tree.Rows[0].WriteBytes == 4097 && tree.Rows[0].Path == "",
    "process rows merge by process and an idle process is left out");
Check(tree.CapturedBytes == 4206 && tree.NamedBytes == 0 && tree.KeylessBytes == 0, "every tree byte is captured and none named");
Check(tree.Capture == ExecutionProcessWindow.From("win-cluster-1/windows", minuteStart, minuteStart.AddMinutes(1), []).Capture,
    "one window identity per host and minute");
Check(StoredFileWindow.Decode(tree.Encode()).Encode() == tree.Encode() && tree.DurationSeconds() == 60, "the tree window round-trips");

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("Failed " + name);
}
