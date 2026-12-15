using System.Net.Http.Json;
using System.Text.Json;
using PerformanceViewer.Validation;

internal static class MetricAcceptance
{
    public static async Task RunAsync(Uri url, string[] ids)
    {
        if (!url.IsLoopback) throw new ArgumentException("Use the local viewer's loopback address.");
        using var client = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromMinutes(5) };
        var available = await client.GetFromJsonAsync<MetricProviderInfo[]>("/api/validation") ?? [];
        if (ids.Length == 0 || ids.Any(id => !available.Any(provider => provider.Id == id)))
            throw new ArgumentException("Choose one or more provider IDs: " + string.Join(", ", available.Select(item => item.Id)));
        var failed = false;
        foreach (var id in ids.Distinct())
        {
            using var response = await client.PostAsync("/api/validation/" + Uri.EscapeDataString(id) +
                (id == "resource-monitor-disk" ? "?extended=true" : ""), null);
            response.EnsureSuccessStatusCode();
            var report = await response.Content.ReadFromJsonAsync<MetricReport>()
                ?? throw new InvalidDataException("Provider returned no metrics report.");
            Console.WriteLine(JsonSerializer.Serialize(report));
            failed |= report.Verdict != MetricVerdict.Pass;
        }
        if (failed) Environment.ExitCode = 1;
    }
}
