using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using static CheckProcess;

internal static class ValidationApiCheck
{
    public static void Run(int port)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
        using var available = JsonDocument.Parse(client.GetStringAsync("/api/validation").GetAwaiter().GetResult());
        var ids = available.RootElement.EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToHashSet();
        Assert(new[] { "resource-monitor-disk", "resource-monitor-cpu", "resource-monitor-average-cpu",
            "task-manager-processes", "task-manager-details", "windows-process-timing", "clickstack-host", "clickstack-processes" }
            .All(ids.Contains), "the validation catalog exposes every native and telemetry provider");
        foreach (string id in new[] { "clickstack-host", "clickstack-processes" })
        {
            using var report = Post(id);
            var row = report.RootElement;
            Assert(row.GetProperty("provider").GetString() == id && row.GetProperty("results").GetArrayLength() == 0 &&
                row.GetProperty("verdict").GetInt32() == 0 && row.GetProperty("issue").GetInt32() == 2 &&
                row.GetProperty("checkedAt").GetString() is { Length: > 0 }, "unconfigured telemetry remains explicitly unavailable");
        }
        using (var report = Post("clickstack-fixture"))
        {
            var row = report.RootElement;
            Assert(row.GetProperty("issue").ValueKind == JsonValueKind.Null && row.GetProperty("verdict").GetInt32() == 1,
                "a partial telemetry series remains unmatched");
            var result = row.GetProperty("results").EnumerateArray().Single();
            Assert(result.GetProperty("reference").GetDouble() == 12.5 && result.GetProperty("referenceIsLowerBound").GetBoolean() &&
                result.GetProperty("viewer").ValueKind == JsonValueKind.Null &&
                row.GetProperty("detail").GetString()!.Contains("Excluded 1 invalid or conflicting CPU series"),
                "invalid telemetry is excluded without hiding the measured lower bound");
        }
        using var unknown = client.PostAsync("/api/validation/unknown", new StringContent("")).GetAwaiter().GetResult();
        Assert(unknown.StatusCode == HttpStatusCode.NotFound, "unknown validation providers are refused");

        JsonDocument Post(string id)
        {
            using var response = client.PostAsync("/api/validation/" + id, new StringContent("")).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }
    }

    internal sealed class ClickStackFixture : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task worker;
        public string Endpoint { get; }

        public ClickStackFixture()
        {
            listener.Start();
            Endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            worker = Serve();
        }

        private async Task Serve()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                    string request = await reader.ReadLineAsync(stop.Token) ?? "";
                    Assert(request.Contains("param_environment=fixture%2Fwindows") && request.Contains("param_metric=process.cpu.utilization"),
                        "the telemetry query retains exact environment and metric scope");
                    int length = 0;
                    while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } header)
                        if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[15..]);
                    var body = new char[length];
                    int read = 0;
                    while (read < length)
                    {
                        int count = await reader.ReadAsync(body.AsMemory(read), stop.Token);
                        if (count == 0) throw new EndOfStreamException();
                        read += count;
                    }
                    Assert(new string(body).Contains("ai_fleet.environment_id"), "the query applies canonical environment identity");
                    var records = new[] { (Pid: "1", Value: .125), (Pid: "2", Value: -.003) }.Select(row =>
                        JsonSerializer.Serialize(new { End = 1760000000000L, Host = "fixture", Executable = "fixture",
                            Birth = "1", State = "user", Variants = 1, row.Pid, ReportedValue = row.Value }));
                    byte[] payload = Encoding.UTF8.GetBytes(string.Join("\n", records) + "\n");
                    byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, stop.Token);
                    await stream.WriteAsync(payload, stop.Token);
                }
            }
            catch (Exception error) when (stop.IsCancellationRequested &&
                error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            try { worker.GetAwaiter().GetResult(); }
            finally { stop.Dispose(); }
        }
    }
}
