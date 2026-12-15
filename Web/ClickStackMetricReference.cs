using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PerformanceViewer.Validation;

namespace PerformanceViewer.Web;

internal sealed class ClickStackMetricReference(
    MetricProviderInfo info, ClickStackMetricReference.Source? source, IHttpClientFactory clients) : IMetricProvider
{
    public sealed class Source
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Mode { get; set; } = "host";
        public string Environment { get; set; } = "";
        public string[] Executables { get; set; } = [];
        public int LookbackMinutes { get; set; } = 60;
        public Uri? Endpoint { get; set; }
        public string? User { get; set; }
        public string? PasswordEnvironment { get; set; }
    }

    public MetricProviderInfo Info => info;

    public async Task<MetricReport> ReadAsync(Func<PerformanceWindow?> latest, CancellationToken stop)
    {
        if (source?.Endpoint is not { IsAbsoluteUri: true } endpoint ||
            endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            source.Mode is not ("host" or "processes") || source.LookbackMinutes is < 1 or > 120 ||
            string.IsNullOrWhiteSpace(source.Environment))
            return new(Info.Id, null, [], "Set a ClickHouse read endpoint and exact environment in the viewer’s Validation/appsettings.json or launch configuration.",
                MetricIssue.NotConfigured);
        if (source.PasswordEnvironment != null && endpoint.Scheme != "https" && !endpoint.IsLoopback)
            throw new InvalidDataException("ClickStack credentials require HTTPS or a loopback endpoint.");

        var frame = latest();
        var to = frame?.Cpu.End ?? DateTimeOffset.UtcNow;
        var metric = source.Mode == "host" ? "system.cpu.utilization" : "process.cpu.utilization";
        static string Bound(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var url = new UriBuilder(endpoint)
        {
            Query = "readonly=2&max_execution_time=6&max_result_rows=10000&result_overflow_mode=throw&session_timezone=UTC" +
                $"&param_environment={Uri.EscapeDataString(source.Environment)}&param_metric={Uri.EscapeDataString(metric)}" +
                $"&param_from={Uri.EscapeDataString(Bound(to.AddMinutes(-source.LookbackMinutes)))}&param_to={Uri.EscapeDataString(Bound(to))}"
        };
        const string query = """
            WITH recent AS
            (
                SELECT TimeUnix, ResourceAttributes, Attributes, Value
                FROM otel.otel_metrics_gauge
                WHERE MetricName = {metric:String}
                  AND ResourceAttributes['ai_fleet.environment_id'] = {environment:String}
                  AND ResourceAttributes['service.name'] = 'ai-fleet-hostmetrics'
                  AND TimeUnix > {from:DateTime64(3)} AND TimeUnix <= {to:DateTime64(3)}
            ),
            captures AS (SELECT DISTINCT TimeUnix FROM recent ORDER BY TimeUnix DESC LIMIT 2)
            SELECT toUnixTimestamp64Milli(toDateTime64(TimeUnix, 3)) AS End,
                   ResourceAttributes['host.name'] AS Host,
                   ResourceAttributes['process.pid'] AS Pid,
                   ResourceAttributes['process.start_time'] AS Birth,
                   ResourceAttributes['process.executable.name'] AS Executable,
                   Attributes['state'] AS State,
                   any(Value) AS ReportedValue, uniqExact(Value) AS Variants
            FROM recent
            WHERE TimeUnix IN captures
            GROUP BY End, Host, Pid, Birth, Executable, State
            ORDER BY End DESC LIMIT 10000
            FORMAT JSONEachRow
            """;
        using var req = new HttpRequestMessage(HttpMethod.Post, url.Uri)
            { Content = new StringContent(query, Encoding.UTF8, "text/plain") };
        if (source.User is { Length: > 0 } user)
        {
            var password = source.PasswordEnvironment == null ? "" : System.Environment.GetEnvironmentVariable(source.PasswordEnvironment)
                ?? throw new InvalidDataException("ClickStack read credential is unavailable.");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
        }
        using var client = clients.CreateClient("validation");
        using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false));
        var points = new List<Point>();
        while (await reader.ReadLineAsync(stop).ConfigureAwait(false) is { Length: > 0 } line)
        {
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            static long Number(JsonElement value) => value.ValueKind == JsonValueKind.String
                ? long.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetInt64();
            var reading = row.GetProperty("ReportedValue");
            double value = reading.ValueKind == JsonValueKind.Number ? reading.GetDouble() : double.NaN;
            var valid = double.IsFinite(value) && value >= 0 && Number(row.GetProperty("Variants")) == 1;
            points.Add(new(Number(row.GetProperty("End")),
                row.GetProperty("Host").GetString()!, row.GetProperty("Executable").GetString()!,
                row.GetProperty("Pid").GetString()!, row.GetProperty("Birth").GetString()!,
                row.GetProperty("State").GetString()!, value, valid));
        }
        if (points.Count == 0) return new(Info.Id, null, [], "No readings were returned for this environment and time range.", MetricIssue.NoSamples);
        if (points.Count >= 10000) return new(Info.Id, null, [], "The ClickStack query reached its row bound. Narrow its scope.");
        var newest = points.Max(point => point.End);
        var series = points.Where(point => point.End == newest).ToArray();
        if (series.Select(p => p.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            throw new InvalidDataException("More than one host matched the configured environment.");
        if (source.Mode == "host") series = series.Where(point => point.State == "idle").ToArray();
        else series = series.Where(point => point.Pid.Length != 0 &&
            (source.Executables.Length == 0 || source.Executables.Contains(point.Executable, StringComparer.OrdinalIgnoreCase))).ToArray();
        if (series.Length == 0 || source.Mode == "host" && series.Length != 1)
            return new(Info.Id, null, [], "The configured population is missing or contains multiple host CPU series.");
        var rejected = series.Count(point => !point.Valid);
        series = series.Where(point => point.Valid).ToArray();
        if (series.Length == 0)
            return new(Info.Id, null, [], "The current ClickStack sample has no valid readings for this population.", MetricIssue.NoSamples);
        var end = DateTimeOffset.FromUnixTimeMilliseconds(newest);
        var preceding = points.Where(point => point.Valid && point.End < newest).ToArray();
        var priorSeries = preceding.Select(point => (point.Host, point.Pid, point.Birth, point.Executable, point.State)).ToHashSet();
        DateTimeOffset? start = rejected == 0 && preceding.Length > 0 && newest - preceding[0].End <= TimeSpan.FromSeconds(90).TotalMilliseconds &&
            series.All(point => priorSeries.Contains((point.Host, point.Pid, point.Birth, point.Executable, point.State)))
            ? DateTimeOffset.FromUnixTimeMilliseconds(preceding[0].End) : null;
        var host = series[0].Host;
        double reference = source.Mode == "host" ? 100 * (1 - series[0].Value) : 100 * series.Sum(point => point.Value);
        if (reference < 0) throw new InvalidDataException("The host idle fraction exceeded one.");
        var basis = source.Mode == "host" ? CpuReferenceBasis.HostBusyTime : CpuReferenceBasis.ProcessPopulationTime;
        var report = DesktopCpuReference.Compare(Info.Id,
            new(Info.Id, host, start, end, [new(source.Mode == "host" ? "Host CPU busy" : "Reported process and state sum",
                basis, reference, Executables: source.Executables)]), frame);
        var detail = source.Mode == "host" ? "OTel system.cpu.utilization for one host. 100% minus idle."
            : "OTel process.cpu.utilization summed across the configured process population. This coverage can differ from host CPU busy time.";
        var age = DateTimeOffset.UtcNow - end;
        if (age.TotalMinutes >= 2) detail += $" Latest reading is {age.TotalMinutes:0} minutes old.";
        if (rejected > 0)
        {
            var partial = $"Excluded {rejected:N0} invalid or conflicting CPU series. This is a lower bound for the configured population.";
            return report with { Detail = $"{detail} {partial}",
                Results = report.Results.Select(row => row with { ReferenceIsLowerBound = true }).ToArray() };
        }
        return report with { Detail = string.Join(" ", new[] { detail, report.Detail }.OfType<string>()) };
    }

    private sealed record Point(long End, string Host, string Executable, string Pid, string Birth, string State, double Value, bool Valid);
}
