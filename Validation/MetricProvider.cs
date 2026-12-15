namespace PerformanceViewer.Validation;

public interface IMetricProvider
{
    MetricProviderInfo Info { get; }
    Task<MetricReport> ReadAsync(Func<PerformanceWindow?> latest, CancellationToken stop);
}

public sealed record MetricProviderInfo(string Id, string Name, string Description,
    int DeadlineSeconds = 12, int RefreshSeconds = 60, bool LiveWindows = false);
public enum MetricVerdict { Unavailable, Unmatched, Missing, Mismatch, Pass }
public enum MetricIssue { OpenDesktopView, DesktopTableUnavailable, NotConfigured, TimedOut, NoSamples, CollectionFailed, PermissionRequired, TraceLost }

public sealed record MetricResult(string Subject, string Unit, DateTimeOffset? Start, DateTimeOffset End,
    double Reference, double? Viewer, MetricVerdict Verdict, bool ReferenceIsLowerBound = false, double? ReferenceUpper = null);

public sealed record MetricReport(string Provider, string? Host, MetricResult[] Results, string? Detail = null,
    MetricIssue? Issue = null, DateTimeOffset? CheckedAt = null)
{
    public MetricVerdict Verdict => Results.Length == 0 ? MetricVerdict.Unavailable
        : Results.Any(row => row.Verdict == MetricVerdict.Mismatch) ? MetricVerdict.Mismatch
        : Results.Any(row => row.Verdict == MetricVerdict.Missing) ? MetricVerdict.Missing
        : Results.Min(row => row.Verdict);
}

public static class MetricComparison
{
    public static MetricResult Compare(string subject, string unit, DateTimeOffset start, DateTimeOffset end,
        double reference, double? measured, double relativeTolerance = .05, double absoluteTolerance = 0)
    {
        if (end <= start || !double.IsFinite(reference) || reference < 0 ||
            measured is double value && (!double.IsFinite(value) || value < 0))
            throw new InvalidDataException("A comparison requires a positive interval and finite, nonnegative readings.");
        var verdict = measured is null ? MetricVerdict.Missing
            : Math.Abs(measured.Value - reference) <= Math.Max(relativeTolerance * reference, absoluteTolerance)
                ? MetricVerdict.Pass : MetricVerdict.Mismatch;
        return new(subject, unit, start, end, reference, measured, verdict);
    }
}
