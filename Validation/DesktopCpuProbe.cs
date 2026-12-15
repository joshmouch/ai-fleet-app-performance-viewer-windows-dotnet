using System.Diagnostics;
using System.Text.Json;

namespace PerformanceViewer.Validation;

public static class DesktopCpuProbe
{
    internal static async Task<(DesktopCpuCapture? Capture, MetricIssue? Issue, string? Detail)> ReadAsync(string provider, string? executable, CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return (null, MetricIssue.DesktopTableUnavailable, "Live desktop CPU requires the viewer in a Windows desktop session.");
        if (executable == null || !File.Exists(executable))
            return (null, MetricIssue.NoSamples, "Waiting for the local Windows collector. Open the desktop viewer to read this reference.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var item in new[] { "--read-desktop-cpu", provider })
            info.ArgumentList.Add(item);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows desktop probe could not start.");
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stop);
        bound.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(bound.Token);
            var error = process.StandardError.ReadToEndAsync(bound.Token);
            await process.WaitForExitAsync(bound.Token).ConfigureAwait(false);
            var json = await output.ConfigureAwait(false);
            var reason = await error.ConfigureAwait(false);
            var detail = reason.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (process.ExitCode is 2 or 3 or 4)
                return (null, process.ExitCode == 2 ? MetricIssue.OpenDesktopView : MetricIssue.DesktopTableUnavailable,
                    detail ?? "The native view returned no readable CPU rows.");
            if (process.ExitCode == 5)
                return (null, MetricIssue.PermissionRequired, detail);
            if (process.ExitCode != 0)
                throw new InvalidDataException(detail ?? "The native CPU table is unavailable.");
            return (DesktopCpuReference.Decode(json), null, null);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
