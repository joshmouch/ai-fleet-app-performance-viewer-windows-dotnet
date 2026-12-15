using System.ComponentModel;
using System.Diagnostics;

namespace PerformanceViewer.Validation;

public sealed class WindowsProcessReference : IMetricProvider
{
    private const double MaterialPercent = .25;
    private sealed record ProcessTime(string Name, long Ticks);
    private sealed record Snapshot(DateTimeOffset Start, DateTimeOffset End, Dictionary<(int Pid, long Started), ProcessTime> Times);
    private sealed record Slice(DateTimeOffset Start, DateTimeOffset PreviousEnd, DateTimeOffset End,
        Dictionary<(int Pid, long Started), ProcessTime> Cpu);

    public MetricProviderInfo Info { get; } = new("windows-process-timing", "Windows process timing",
        "Checks individual PIDs and executable totals with independent Windows process timing.",
        DeadlineSeconds: 65, RefreshSeconds: 300, LiveWindows: true);

    public async Task<MetricReport> ReadAsync(Func<PerformanceWindow?> latest, CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows process timing requires a local Windows viewer.");
        var initial = latest();
        if (initial == null)
            return new(Info.Id, null, [], "Waiting for a live CPU sample from this Windows host.", MetricIssue.NoSamples);
        var before = Read();
        var first = before.End;
        var slices = new List<Slice>();
        var results = new List<MetricResult>();
        long lastSequence = initial.Sequence;
        var checks = 0;
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(45) && checks < 4;)
        {
            await Task.Delay(550, stop).ConfigureAwait(false);
            var current = Read();
            var deltas = new Dictionary<(int, long), ProcessTime>();
            foreach (var (id, value) in current.Times)
            {
                long ticks = before.Times.TryGetValue(id, out var prior) ? value.Ticks - prior.Ticks
                    : id.Started >= before.End.UtcTicks ? value.Ticks : 0;
                if (ticks > 0) deltas[id] = value with { Ticks = ticks };
            }
            slices.Add(new(before.Start, before.End, current.End, deltas));
            before = current;
            var frame = latest();
            if (frame is null || frame.Capture != initial.Capture || frame.Sequence <= lastSequence) continue;
            // Every PID in the last census must have been read after the viewer window ended.
            if ((frame.Cpu.End ?? frame.CpuEnd) > current.Start) continue;
            lastSequence = frame.Sequence;
            foreach (var observation in frame.Parts ?? [frame])
            {
                var sample = observation.Cpu;
                var end = sample.End ?? observation.CpuEnd;
                var start = end.AddSeconds(-sample.Seconds);
                if (start < first || end > current.Start || sample.LogicalProcessors < 1 || sample.Seconds <= 0) continue;
                var rows = Compare(sample, start, end, slices, current.Times);
                if (rows.Count == 0) continue;
                results.AddRange(rows);
                checks++;
            }
        }
        return new(Info.Id, initial.Host, results.ToArray(), checks == 0
            ? "No matched Windows sampling window was available."
            : "Reference values are lower bounds for the same interval. Continuing PIDs also have an upper bound. Executable totals test for undercount because the reference can miss short-lived workers.",
            Issue: checks == 0 ? MetricIssue.NoSamples : null);
    }

    private static List<MetricResult> Compare(CpuProcessSample sample, DateTimeOffset start, DateTimeOffset end, List<Slice> slices,
        Dictionary<(int Pid, long Started), ProcessTime> latest)
    {
        var inside = slices.Where(bin => bin.Start >= start && bin.End <= end).ToArray();
        if (inside.Length == 0 || (inside[^1].End - inside[0].PreviousEnd).TotalSeconds < sample.Seconds * .6)
            return [];
        var edge = slices.Where(bin => bin.Start < end && bin.End > start).ToArray();
        double Percent(long ticks) => 100 * (double)ticks / TimeSpan.TicksPerSecond / sample.Seconds / sample.LogicalProcessors;
        var lower = inside.SelectMany(bin => bin.Cpu).GroupBy(item => item.Key)
            .Select(group => (Id: group.Key, Name: group.First().Value.Name, Lower: Percent(group.Sum(item => item.Value.Ticks))))
            .ToArray();
        var upper = edge.SelectMany(bin => bin.Cpu).GroupBy(item => item.Key)
            .ToDictionary(group => group.Key, group => Percent(group.Sum(item => item.Value.Ticks)));
        var measured = sample.Rows.ToDictionary(row => (row.Pid, row.Started), row => 100 * row.Cores / sample.LogicalProcessors);
        var results = new List<MetricResult>();
        foreach (var item in lower.Where(item => item.Lower >= MaterialPercent).OrderByDescending(item => item.Lower))
            results.Add(Bounded($"{item.Name} (PID {item.Id.Pid})", item.Lower,
                latest.ContainsKey(item.Id) ? upper[item.Id] : null,
                measured.TryGetValue(item.Id, out var value) ? value : null, start, end));
        foreach (var group in lower.GroupBy(item => CpuProcessRow.ExecutableName(item.Name), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Sum(item => item.Lower)).Take(20))
        {
            var value = group.Sum(item => item.Lower);
            if (value < MaterialPercent) continue;
            var reported = sample.Rows.Where(row => string.Equals(CpuProcessRow.ExecutableName(row.Process), group.Key,
                StringComparison.OrdinalIgnoreCase)).ToArray();
            results.Add(Bounded($"{group.Key} (all PIDs)", value, null,
                reported.Length == 0 ? null : reported.Sum(row => 100 * row.Cores / sample.LogicalProcessors), start, end));
        }
        return results;
    }

    private static MetricResult Bounded(string label, double lower, double? upper, double? viewer,
        DateTimeOffset start, DateTimeOffset end)
    {
        var verdict = viewer is null ? MetricVerdict.Missing
            : viewer < lower - Math.Max(.1, lower * .05) || (upper is { } maximum && viewer > maximum + Math.Max(.1, maximum * .05))
                ? MetricVerdict.Mismatch : MetricVerdict.Pass;
        return new(label, "% of host CPU", start, end, lower, viewer, verdict, ReferenceIsLowerBound: true, ReferenceUpper: upper);
    }

    private static Snapshot Read()
    {
        var start = DateTimeOffset.UtcNow;
        var readings = new Dictionary<(int, long), ProcessTime>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == 0) continue;
                try
                {
                    var id = (process.Id, process.StartTime.ToUniversalTime().Ticks);
                    readings[id] = new(process.ProcessName, process.TotalProcessorTime.Ticks);
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
        return new(start, DateTimeOffset.UtcNow, readings);
    }
}
