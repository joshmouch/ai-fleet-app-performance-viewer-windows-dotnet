using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal sealed class WindowsGuestSamples : IAsyncDisposable
{
    private readonly VolumePathIndex paths;
    private readonly CancellationTokenSource stop = new();
    private readonly GuestDiskWatches watches = new();
    private readonly CpuProcessSampler.GuestCpuCounters cpuCounters = new();
    private Task<(CpuExpansionTarget[] Targets, Dictionary<string, VmDiskOwners> Disks, string Status)> discovery;
    private CpuExpansionTarget[] targets = [];
    private HashSet<string> selectedGuests = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, VmDiskOwners> disks;
    private string inventoryStatus, cpuStatus;
    private long discovered;
    private Task<GuestCpuWindow> pendingCpu;
    private GuestCpuWindow lastCpu;

    internal VmDiskOwners FindOwner(string path) => disks?.GetValueOrDefault(VmDiskIo.Normalize(path));

    public WindowsGuestSamples(VolumePathIndex paths, IReadOnlyList<WindowsProcesses.Entry> snapshot)
    {
        this.paths = paths;
        RefreshInventory(snapshot);
    }

    private void RefreshInventory(IReadOnlyList<WindowsProcesses.Entry> snapshot)
    {
        var cancellation = stop.Token;
        discovered = Stopwatch.GetTimestamp();
        discovery = Task.Run(async () =>
        {
            CpuExpansionTarget[] found = [];
            try
            {
                found = CpuProcessSampler.ReadTargets(snapshot);
                return (found, await VmDiskIo.ReadInventory(cancellation, paths), (string)null);
            }
            catch (Exception e) when (!cancellation.IsCancellationRequested) { return (found, null, e.Message); }
        }, cancellation);
    }

    public async Task Begin(IReadOnlyList<WindowsProcesses.Entry> snapshot, Task<CpuProcessSample> host, TimeSpan interval)
    {
        if (discovery is { IsCompleted: true })
        {
            (targets, disks, inventoryStatus) = await discovery;
            discovery = null;
            selectedGuests = targets.Select(target => target.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            VmDiskIo.RetainCpuSessions(targets.Where(t => !t.IsWsl).Select(t => t.Name));
        }
        if (discovery == null && Stopwatch.GetElapsedTime(discovered) >= TimeSpan.FromMinutes(1))
            RefreshInventory(snapshot);
        await ConsumeCpu();
        if (pendingCpu == null && targets.Length > 0)
        {
            var selected = targets;
            var cancellation = stop.Token;
            pendingCpu = Task.Run(async () =>
            {
                var sample = await CpuProcessSampler.ReadCluster(selected, cancellation, snapshot, host, interval, cpuCounters);
                return new GuestCpuWindow(sample.Host.End.Value, sample);
            }, cancellation);
        }
    }

    private async Task ConsumeCpu()
    {
        if (pendingCpu is { IsCompleted: true })
        {
            try { lastCpu = await pendingCpu; cpuStatus = null; }
            catch (Exception e) when (!stop.IsCancellationRequested) { lastCpu = null; cpuStatus = e.Message; }
            finally { pendingCpu = null; }
        }
    }

    public async Task<GuestWindow> Read(VolumeFileIo.Snapshot snapshot, TimeSpan interval, bool part, DateTimeOffset hostEnd)
    {
        if (part && pendingCpu is { IsCompleted: false } pending)
            await Task.WhenAny(pending, Task.Delay(TimeSpan.FromMilliseconds(150), stop.Token));
        await ConsumeCpu();
        var groups = GuestDiskWatches.Candidates(snapshot.Entries, disks, selectedGuests);
        watches.Track(groups.Select(g => g.Key), selectedGuests);
        var end = snapshot.End;
        var start = end.AddSeconds(-snapshot.Seconds);
        var guests = groups.Select(group =>
        {
            var disk = group.Key;
            var sample = watches.Read(disk);
            if (sample == null) return null;
            var paths = part ? new Dictionary<FileIoKey, FileIoTotals>() : sample.Paths;
            var seconds = sample.Seconds;
            bool limited = sample.Limited;
            if (part)
            {
                seconds = 0;
                limited = false;
                foreach (var measured in sample.Samples)
                {
                    if (measured.End <= start || measured.End > end)
                        continue;
                    foreach (var row in measured.Value.Rows)
                        row.AddTo(paths);
                    seconds += measured.Value.Seconds;
                    limited |= measured.Value.Limited;
                }
            }
            var files = paths.Select(p => new MeasuredFile(p.Key, p.Value)).ToArray();
            return new GuestDiskWindow(disk.VMName, disk.ExpansionTarget, sample.Device,
                group.Select(p => p.Key.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                seconds, files, limited, sample.Error);
        }).OfType<GuestDiskWindow>().ToArray();
        var cpu = lastCpu != null && (part ? lastCpu.End == hostEnd :
            snapshot.End - lastCpu.End <= interval + TimeSpan.FromSeconds(10)) ? lastCpu : null;
        return new GuestWindow(cpu, guests, inventoryStatus, cpuStatus);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        watches.Dispose();
        try
        {
            await Task.WhenAll((Task)discovery ?? Task.CompletedTask, (Task)pendingCpu ?? Task.CompletedTask);
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        finally
        {
            cpuCounters.Dispose();
            VmDiskIo.RetainCpuSessions(Array.Empty<string>());
            stop.Dispose();
        }
    }
}
