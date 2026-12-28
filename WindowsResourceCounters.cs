using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

internal sealed class WindowsResourceCounters : IDisposable
{
    private readonly Dictionary<int, DiskIdentity> inventory;
    private readonly CpuCounters cpu = TryOpen(() => new CpuCounters());
    private readonly DiskCounters disks = TryOpen(() => new DiskCounters());
    private readonly HyperVHostCounters hypervisor = TryOpen(() => new HyperVHostCounters());
    private readonly Dictionary<(int Number, string Path), long> virtualDisks = new();

    public WindowsResourceCounters(Dictionary<int, DiskIdentity> inventory) => this.inventory = inventory;

    public ResourceMeasurements Read(DiskFileMeasurement[] files, WindowsGuestSamples guests)
    {
        double? busy = null;
        ProcessorMeasurement[] processors = [];
        try
        {
            if (cpu != null)
                processors = cpu.Read(out busy).Select(row => new ProcessorMeasurement(row.Key, row.Value)).ToArray();
        }
        catch (InvalidOperationException) { }
        HyperVHostSample split = null;
        try { split = hypervisor?.Read(); }
        catch (InvalidOperationException) { }
        var cpuSample = new CpuResourceMeasurements(split?.Overall.Total ?? busy, processors,
            split?.Overall.Windows, split?.Overall.VirtualMachines, split?.Overall.Hypervisor);

        var byNumber = new Dictionary<int, DiskReading?>();
        try
        {
            if (disks != null)
                foreach (var rate in disks.Read().Values)
                    byNumber.TryAdd(rate.Number, rate);
        }
        catch (InvalidOperationException) { }
        var now = Stopwatch.GetTimestamp();
        foreach (var row in files)
        {
            byNumber.TryAdd(row.Number, null);
            if (FileIoKey.IsVirtualDisk(row.File.Path))
                virtualDisks[(row.Number, VmDiskIo.Normalize(row.File.Path))] = now;
        }
        var measured = byNumber.Select(row =>
        {
            var (number, rate) = row;
            var identity = inventory.GetValueOrDefault(number);
            return new DiskResourceMeasurement(number, identity?.Name ?? $"Disk {number}", identity?.Kind,
                identity?.AccessPaths ?? [], identity?.IsStorageSpaces ?? false, rate?.ReadMiB, rate?.WriteMiB, rate?.Active);
        }).ToArray();
        foreach (var old in virtualDisks.Where(x => Stopwatch.GetElapsedTime(x.Value, now).TotalSeconds >= VolumeFileIo.WindowSeconds).ToArray())
            virtualDisks.Remove(old.Key);
        var backing = virtualDisks.Keys
            .Select(row =>
            {
                var owner = guests?.FindOwner(row.Path);
                return new VirtualDiskMeasurement(row.Number, row.Path, owner?.Label, owner?.Attachment?.ExpansionTarget);
            }).ToArray();
        return new ResourceMeasurements(cpuSample, measured, files, backing);
    }

    private static T TryOpen<T>(Func<T> open) where T : class
    {
        try { return open(); }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        { return null; }
    }

    public void Dispose()
    {
        cpu?.Dispose();
        disks?.Dispose();
        hypervisor?.Dispose();
    }
}
