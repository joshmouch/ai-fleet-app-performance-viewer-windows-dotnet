using PerformanceViewer.Validation;

namespace PerformanceViewer.Web;

internal sealed class ValidationProviders
{
    private readonly Dictionary<string, IMetricProvider> providers = new(StringComparer.Ordinal);
    private readonly WindowSources sources;
    private readonly Dictionary<string, ProviderRun> runs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim liveGate = new(1);
    private readonly WindowsDiskReference extendedDisk = new();
    private sealed class ProviderRun
    {
        public SemaphoreSlim Gate { get; } = new(1);
        public (MetricReport Report, DateTimeOffset At)? Result { get; set; }
    }

    private readonly ILogger<ValidationProviders> logger;

    public ValidationProviders(IConfiguration config, IHttpClientFactory clients, WindowSources sources,
        ILogger<ValidationProviders> logger)
    {
        this.sources = sources;
        this.logger = logger;
        Add(new WindowsProcessReference());
        Add(new WindowsDiskReference(interactive: true));
        var captureDirectory = config["Validation:CaptureDirectory"] ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIFleetPerformanceViewerShell", "Validation");
        AddDesktop("task-manager-processes", "Task Manager - Processes", "Grouped app CPU from Task Manager's Processes view.");
        AddDesktop("task-manager-details", "Task Manager - Details", "Individual PID CPU from Task Manager's Details view.");
        AddDesktop("resource-monitor-cpu", "Resource Monitor - CPU", "Current CPU from Resource Monitor's CPU Processes view.");
        AddDesktop("resource-monitor-average-cpu", "Resource Monitor - Average CPU", "Average CPU from Resource Monitor's CPU Processes view.");

        var configs = (config.GetSection("Validation:ClickStack").Get<ClickStackMetricReference.Source[]>() ?? [])
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        AddClickStack("clickstack-host", "ClickStack - Host CPU");
        AddClickStack("clickstack-processes", "ClickStack - Process CPU sum");
        foreach (var source in configs.Values)
            Add(new ClickStackMetricReference(new(source.Id, source.Name, DescriptionFor(source.Mode)), source, clients));

        void AddDesktop(string id, string name, string description) =>
            Add(new DesktopCpuReference(new(id, name, description, RefreshSeconds: 120), Path.Combine(captureDirectory, id + ".json"), sources.LocalCollector));

        void AddClickStack(string id, string name)
        {
            configs.Remove(id, out var source);
            Add(new ClickStackMetricReference(new(id, name, DescriptionFor(id == "clickstack-host" ? "host" : "processes")), source, clients));
        }
    }

    public MetricProviderInfo[] List() => providers.Values.Select(provider => provider.Info).ToArray();
    public bool Contains(string id) => providers.ContainsKey(id);

    public async Task<MetricReport> RunAsync(string id, CancellationToken stop, bool extended = false)
    {
        if (!providers.TryGetValue(id, out var provider)) throw new KeyNotFoundException("Unknown validation provider.");
        if (extended) provider = extendedDisk;
        var run = runs[id];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(provider.Info.DeadlineSeconds));
        await run.Gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            if (!extended && run.Result is { } cached &&
                DateTimeOffset.UtcNow - cached.At < TimeSpan.FromSeconds(provider.Info.RefreshSeconds))
                return cached.Report;
            MetricReport report;
            try { report = await Collect(provider, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Validation provider {Provider} did not complete", id);
                report = new(id, null, [], error is HttpRequestException { StatusCode: { } status }
                    ? $"The configured reference endpoint returned HTTP {(int)status}."
                    : error is HttpRequestException ? "The configured reference endpoint is unavailable."
                    : error is OperationCanceledException or TimeoutException ? "The reference collection deadline expired."
                    : error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or
                        System.ComponentModel.Win32Exception or PlatformNotSupportedException ? error.Message
                    : "The reference collection failed. See the viewer log.",
                    Issue: error switch
                    {
                        OperationCanceledException or TimeoutException => MetricIssue.TimedOut,
                        UnauthorizedAccessException or System.ComponentModel.Win32Exception { NativeErrorCode: 5 } =>
                            MetricIssue.PermissionRequired,
                        _ => MetricIssue.CollectionFailed
                    });
            }
            var completed = DateTimeOffset.UtcNow;
            report = report with { CheckedAt = completed };
            if (!extended && report.Verdict != MetricVerdict.Unavailable) run.Result = (report, completed);
            return report;
        }
        finally { run.Gate.Release(); }
    }

    private async Task<MetricReport> Collect(IMetricProvider provider, CancellationToken stop)
    {
        if (!provider.Info.LiveWindows || !OperatingSystem.IsWindows())
            return await provider.ReadAsync(Latest, stop).ConfigureAwait(false);
        await liveGate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; Latest() == null && attempt < 20; attempt++)
                await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
            return await provider.ReadAsync(Latest, stop).ConfigureAwait(false);
        }
        finally { liveGate.Release(); }
    }

    private PerformanceWindow? Latest() => sources.Read().Windows.FirstOrDefault(source =>
        !source.Replay && !source.Stale && source.Frame is { } sample &&
        sample.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))?.Frame;

    private void Add(IMetricProvider provider)
    {
        providers.Add(provider.Info.Id, provider);
        runs.Add(provider.Info.Id, new());
    }
    private static string DescriptionFor(string mode) => mode == "host"
        ? "OS CPU utilization from the configured host metrics stream."
        : "Sum of the configured host's reported process CPU series. Additional executable-specific configurations use the same provider.";
}
