using System.Text.Json;
using System.Text.Json.Serialization;

namespace PerformanceViewer.Validation;

public enum CpuReferenceBasis { HostBusyTime, ProcessTime, GroupedDisplay, ProcessorUtility, Display, ProcessPopulationTime }

public sealed record DesktopCpuRow(string Label, CpuReferenceBasis Basis, double CpuPercent, int? Pid = null,
    string[]? Executables = null);
public sealed record DesktopCpuCapture(string Provider, string Host, DateTimeOffset? Start,
    DateTimeOffset End, DesktopCpuRow[] Rows);

public sealed class DesktopCpuReference(MetricProviderInfo info, string file, Func<string?>? collector = null) : IMetricProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public MetricProviderInfo Info => info;

    public async Task<MetricReport> ReadAsync(Func<PerformanceWindow?> latest, CancellationToken stop)
    {
        if (!File.Exists(file))
        {
            var desktop = await DesktopCpuProbe.ReadAsync(Info.Id, collector?.Invoke(), stop).ConfigureAwait(false);
            return desktop.Capture == null ? new(Info.Id, null, [], desktop.Detail, desktop.Issue)
                : Compare(Info.Id, desktop.Capture, latest());
        }
        await using var stream = File.OpenRead(file);
        if (stream.Length > 1_000_000) throw new InvalidDataException("Desktop capture exceeds 1 MB.");
        var capture = await JsonSerializer.DeserializeAsync<DesktopCpuCapture>(stream, Json, stop).ConfigureAwait(false)
            ?? throw new InvalidDataException("Desktop capture is missing.");
        return Compare(Info.Id, capture, latest());
    }

    internal static DesktopCpuCapture Decode(string json) => JsonSerializer.Deserialize<DesktopCpuCapture>(json, Json)
        ?? throw new InvalidDataException("Desktop capture is missing.");

    public static MetricReport Compare(string provider, DesktopCpuCapture capture, PerformanceWindow? frame)
    {
        if (capture.Provider != provider || string.IsNullOrWhiteSpace(capture.Host) || capture.End == default ||
            capture.Rows is not { Length: > 0 and <= 1000 } ||
            capture.Rows.Any(row => string.IsNullOrWhiteSpace(row.Label) || !Enum.IsDefined(row.Basis) ||
                !double.IsFinite(row.CpuPercent) || row.CpuPercent < 0))
            throw new InvalidDataException("Desktop evidence needs a provider, host, timestamp and measured CPU rows.");
        var match = frame != null && string.Equals(frame.Host, capture.Host, StringComparison.OrdinalIgnoreCase)
            ? (frame.Parts ?? []).Prepend(frame).FirstOrDefault(part => Matches(capture, part)) : null;
        var rows = capture.Rows.Select(row =>
        {
            if (match == null || row.Basis is CpuReferenceBasis.ProcessorUtility or CpuReferenceBasis.Display or CpuReferenceBasis.GroupedDisplay)
                return new MetricResult(row.Label, "% CPU", capture.Start, capture.End, row.CpuPercent, null, MetricVerdict.Unmatched);
            double? value = row.Basis switch
            {
                CpuReferenceBasis.HostBusyTime => match.Resources?.Cpu?.Busy,
                CpuReferenceBasis.ProcessTime when row.Pid is int pid =>
                    Percent(match.Cpu, match.Cpu.Rows.Where(process => process.Pid == pid)),
                CpuReferenceBasis.ProcessPopulationTime => 100 * match.Cpu.Rows.Where(process =>
                    row.Executables is not { Length: > 0 } || row.Executables.Any(executable =>
                        string.Equals(Path.GetFileNameWithoutExtension(executable), process.Process, StringComparison.OrdinalIgnoreCase)))
                    .Sum(process => process.Cores) / match.Cpu.LogicalProcessors,
                _ => null
            };
            return MetricComparison.Compare(row.Label, "% CPU", capture.Start!.Value, capture.End, row.CpuPercent, value,
                absoluteTolerance: .5);
        }).ToArray();
        var detail = capture.Start == null ? "Windows supplied display values without a measurement interval."
            : match == null ? "The viewer has no CPU sample for this host and measurement interval."
            : rows.Any(row => row.Verdict == MetricVerdict.Unmatched)
                ? "Some Windows display values use a different CPU basis or application grouping." : null;
        return new(provider, capture.Host, rows, detail);
    }

    private static double? Percent(CpuProcessSample sample, IEnumerable<CpuProcessRow> rows) =>
        rows.Select(row => row.Cores).DefaultIfEmpty(double.NaN).Sum() is double cores && double.IsFinite(cores)
            ? 100 * cores / sample.LogicalProcessors : null;

    private static bool Matches(DesktopCpuCapture capture, PerformanceWindow frame)
    {
        var end = frame.Cpu.End ?? frame.CpuEnd;
        return capture.Start is { } start && capture.End > start && frame.Cpu.LogicalProcessors > 0 &&
            Math.Abs((end - capture.End).TotalMilliseconds) <= 50 &&
            Math.Abs((end.AddSeconds(-frame.Cpu.Seconds) - start).TotalMilliseconds) <= 50;
    }
}
