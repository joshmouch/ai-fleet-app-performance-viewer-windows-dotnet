using System;
using System.Collections.Generic;
using System.Linq;

public static class PerformanceWindowParts
{
    public static PerformanceWindow Join(PerformanceWindow[] parts)
    {
        var last = parts[^1];
        var paths = parts.Select(part => part.DiskPaths).ToArray();
        var disk = last.DiskPaths with
        {
            Seconds = paths.Sum(path => path.Seconds),
            CapturedBytes = paths.Sum(path => path.CapturedBytes),
            NamedBytes = paths.Sum(path => path.NamedBytes),
            KeylessBytes = paths.Sum(path => path.KeylessBytes),
            LateBytes = paths.Sum(path => path.LateBytes),
            Files = JoinFiles(paths.SelectMany(path => path.Files))
        };
        return last with
        {
            Cpu = JoinCpu(parts.Select(part => part.Cpu).ToArray()),
            DiskPaths = disk,
            Resources = JoinResources(parts),
            Guests = JoinGuests(parts),
            Parts = parts
        };
    }

    private static MeasuredFile[] JoinFiles(IEnumerable<MeasuredFile> files) => files.GroupBy(file => file.File)
        .Select(group => new MeasuredFile(group.Key, DiskIoMerge.Sum(group.Select(file => file.Totals)))).ToArray();

    private static CpuProcessSample JoinCpu(CpuProcessSample[] samples)
    {
        var seconds = samples.Sum(sample => sample.Seconds);
        if (seconds <= 0) return samples[^1];
        return samples[^1] with
        {
            Seconds = seconds,
            Rows = JoinRows(samples.SelectMany(sample => sample.Rows.Select(row => (Row: row, sample.Seconds))), seconds),
            TotalCores = Mean(samples.Select(sample => ((double?)sample.TotalCores, sample.Seconds))).GetValueOrDefault(),
            ProcessCores = Mean(samples.Select(sample => ((double?)sample.ProcessCores, sample.Seconds))).GetValueOrDefault(),
            ProcessParents = samples.Any(sample => sample.ProcessParents != null)
                ? samples.Reverse().SelectMany(sample => sample.ProcessParents ?? [])
                    .DistinctBy(link => (link.Child.Pid, link.Child.Started)).ToArray()
                : null
        };
    }

    private static CpuProcessRow[] JoinRows(IEnumerable<(CpuProcessRow Row, double Seconds)> rows, double windowSeconds) =>
        rows.GroupBy(item => (item.Row.Pid, item.Row.Started, item.Row.Process))
            .Select(group => group.Last().Row with
            {
                Cores = group.Sum(item => item.Row.Cores * item.Seconds) / windowSeconds,
                GuestCpuShare = Mean(group.Select(item => (item.Row.GuestCpuShare, item.Seconds)), windowSeconds),
                AttributedCores = Mean(group.Select(item => (item.Row.AttributedCores, item.Seconds)), windowSeconds)
            }).ToArray();

    private static ResourceMeasurements JoinResources(PerformanceWindow[] parts)
    {
        var included = parts.Where(part => part.Resources != null).ToArray();
        if (included.Length == 0) return null;
        var cpu = included.Where(part => part.Resources.Cpu != null)
            .Select(part => (part.Resources.Cpu, part.Cpu.Seconds)).ToArray();
        var mergedCpu = cpu.Length == 0 ? null : new CpuResourceMeasurements(
            Mean(cpu.Select(part => (part.Cpu.Busy, part.Seconds))),
            cpu.SelectMany(part => part.Cpu.Processors.Select(processor => (Processor: processor, part.Seconds)))
                .GroupBy(part => part.Processor.Id).Select(group => new ProcessorMeasurement(group.Key,
                    Mean(group.Select(part => ((double?)part.Processor.Busy, part.Seconds))).GetValueOrDefault())).ToArray(),
            Mean(cpu.Select(part => (part.Cpu.Windows, part.Seconds))),
            Mean(cpu.Select(part => (part.Cpu.Guests, part.Seconds))),
            Mean(cpu.Select(part => (part.Cpu.Hypervisor, part.Seconds))));
        var disks = included.SelectMany(part => part.Resources.Disks.Select(disk => (Disk: disk, part.Cpu.Seconds)))
            .GroupBy(part => part.Disk.Number).Select(group => group.Last().Disk with
            {
                ReadMiB = Mean(group.Select(part => (part.Disk.ReadMiB, part.Seconds))),
                WriteMiB = Mean(group.Select(part => (part.Disk.WriteMiB, part.Seconds))),
                Active = Mean(group.Select(part => (part.Disk.Active, part.Seconds)))
            }).ToArray();
        var files = included.SelectMany(part => part.Resources.Files).GroupBy(file => (file.Number, file.File))
            .Select(group => new DiskFileMeasurement(group.Key.Number, group.Key.File,
                DiskIoMerge.Sum(group.Select(file => file.Totals)))).ToArray();
        var backing = included.SelectMany(part => part.Resources.VirtualDisks).GroupBy(file => (file.Number, file.Path))
            .Select(group => group.Last()).ToArray();
        return new(mergedCpu, disks, files, backing);
    }

    private static GuestWindow JoinGuests(PerformanceWindow[] parts)
    {
        var windows = parts.Select(part => part.Guests).OfType<GuestWindow>().ToArray();
        if (windows.Length == 0) return null;
        var cpu = windows.Select(window => window.Cpu).OfType<GuestCpuWindow>().DistinctBy(window => window.End).ToArray();
        var disks = windows.SelectMany(window => window.Disks)
            .GroupBy(disk => (disk.Machine, disk.Target, disk.Device)).Select(group => group.Last() with
            {
                BackingPaths = group.SelectMany(disk => disk.BackingPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Seconds = group.Sum(disk => disk.Seconds),
                Files = JoinFiles(group.SelectMany(disk => disk.Files)),
                Limited = group.Any(disk => disk.Limited)
            }).ToArray();
        return windows[^1] with { Cpu = cpu.Length == 0 ? null : JoinGuestCpu(cpu), Disks = disks };
    }

    private static GuestCpuWindow JoinGuestCpu(GuestCpuWindow[] parts)
    {
        var host = JoinCpu(parts.Select(part => part.Sample.Host).ToArray());
        var guests = parts.SelectMany(part => part.Sample.Guests.Select(guest => (Guest: guest, part.Sample.Host.Seconds)))
            .GroupBy(part => (part.Guest.Name, part.Guest.Target)).Select(group => group.Last().Guest with
            {
                Rows = JoinRows(group.SelectMany(part => part.Guest.Rows.Select(row => (Row: row, part.Seconds))), host.Seconds)
            }).ToArray();
        var coverage = parts.SelectMany(part => part.Sample.Coverage.Select(guest => (Guest: guest, part.Sample.Host.Seconds)))
            .GroupBy(part => part.Guest.Machine).Select(group => group.Last().Guest with
            {
                HostCores = Mean(group.Select(part => (part.Guest.HostCores, part.Seconds)), host.Seconds),
                AttributedCores = group.Sum(part => part.Guest.AttributedCores * part.Seconds) / host.Seconds,
                SampleAvailable = group.Any(part => part.Guest.SampleAvailable),
                ReplacedRows = JoinRows(group.SelectMany(part => (part.Guest.ReplacedRows ?? [])
                    .Select(row => (Row: row, part.Seconds))), host.Seconds)
            }).ToArray();
        return parts[^1] with { Sample = new(host, guests, coverage) };
    }

    private static double? Mean(IEnumerable<(double? Value, double Seconds)> observations, double? window = null) =>
        SampleStatistics.Average(observations, window);
}
