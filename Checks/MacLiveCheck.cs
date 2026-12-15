#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using static CheckProcess;

/// <summary>
/// The Mac collector's focused acceptance, `--mac-live &lt;viewer checkout&gt;` on macOS after `dotnet build MacCollector` and
/// `dotnet publish Web -c Release`: the shared Web viewer with one host collector, two known simultaneous file workers and an
/// independent background worker (`--mac-io-worker`), and a CPU worker (`--mac-cpu-worker`) whose own CPU time the browser ranking
/// must match. It prints aggregates only and keeps real filenames in memory.
/// </summary>
internal static class MacLiveCheck
{
    private const int FNoCache = 48;
    private const int SigTerm = 15;
    private static readonly string[] Counters = ["readBytes", "writeBytes", "reads", "writes"];

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int descriptor, int command, int argument);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    public static void CpuWorker()
    {
        Console.WriteLine("ready");
        Console.ReadLine();
        var process = Process.GetCurrentProcess();
        var start = process.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        long sum = 0;
        while (elapsed.Elapsed < TimeSpan.FromSeconds(6))
            for (int value = 0; value < 10000; value++) sum += value;
        process.Refresh();
        Console.WriteLine((process.TotalProcessorTime - start).TotalSeconds.ToString(CultureInfo.InvariantCulture));
        Console.ReadLine(); // Keep the identity observable through the final interval.
        GC.KeepAlive(sum);
    }

    public static void IoWorker()
    {
        string path = Path.Combine(Path.GetTempPath(), "viewer-io-" + Guid.NewGuid().ToString("N") + ".bin");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.DeleteOnClose);
        Assert(fcntl((int)stream.SafeFileHandle.DangerousGetHandle(), FNoCache, 1) == 0, "F_NOCACHE on the worker file");
        byte[] payload = RandomNumberGenerator.GetBytes(4 * 1024 * 1024), back = new byte[payload.Length];
        stream.Write(payload);
        stream.Flush(true);
        Console.WriteLine("ready");
        Console.ReadLine();
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(7))
        {
            stream.Position = 0;
            stream.Write(payload);
            stream.Flush(true);
            stream.Position = 0;
            stream.ReadExactly(back);
            Assert(back.AsSpan().SequenceEqual(payload), "the worker reads back what it wrote");
            Thread.Sleep(150);
        }
    }

    private static Process Worker(string mode)
    {
        var worker = Process.Start(CheckProcess.Start(Self(mode), input: true))!;
        worker.ErrorDataReceived += (_, _) => { };
        worker.BeginErrorReadLine();
        Assert(worker.StandardOutput.ReadLine()?.Trim() == "ready", mode + " is ready");
        return worker;
    }

    public static async Task RunAsync(string checkout)
    {
        string root = Path.GetFullPath(checkout), collectorDll = Path.Combine(root, "MacCollector/bin/Debug/net10.0/MacCollector.dll");
        var workers = new List<Process>();
        Process? cpuWorker = null, viewer = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new()
                { Headless = true, Channel = Environment.GetEnvironmentVariable("VIEWER_TEST_BROWSER_CHANNEL") });
            var page = await browser.NewPageAsync();
            // Two known workers plus an independent background worker, all started before the census.
            cpuWorker = Worker("--mac-cpu-worker");
            for (int index = 0; index < 3; index++) workers.Add(Worker("--mac-io-worker"));
            int port = FreePort();
            var start = CheckProcess.Start(["dotnet", "PerformanceViewer.Web.dll"]);
            start.WorkingDirectory = Path.Combine(root, "Web/bin/Release/net10.0/publish");
            string[] source = ["dotnet", collectorDll, "--host", "--interval", "2", "--duration", "14"];
            start.Environment["ViewerPort"] = port.ToString();
            start.Environment["Sources__0__Name"] = "Mac physical host";
            start.Environment["Sources__0__Command"] = source[0];
            for (int index = 1; index < source.Length; index++) start.Environment[$"Sources__0__Arguments__{index - 1}"] = source[index];
            viewer = Process.Start(start)!;
            viewer.OutputDataReceived += (_, _) => { };
            viewer.ErrorDataReceived += (_, _) => { };
            viewer.BeginOutputReadLine();
            viewer.BeginErrorReadLine();
            string url = "http://127.0.0.1:" + port;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var frames = new SortedDictionary<long, JsonNode>();
            bool started = false, rendered = false, pageLoaded = false, fileRanking = false, processRanking = false;
            JsonArray? sources = null;
            JsonNode? frame = null;
            ILocator RowsOf(int pid) => page.Locator("tbody tr").Filter(new() { Has = page.GetByText(pid.ToString(), new() { Exact = true }) });
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(23))
            {
                try
                {
                    sources = JsonNode.Parse(await http.GetStringAsync(url + "/api/windows"))!.AsArray();
                    if (!pageLoaded)
                    {
                        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 5000 });
                        await page.GetByRole(AriaRole.Button, new() { Name = "CPU", Exact = true }).WaitForAsync(new() { Timeout = 10000 });
                        pageLoaded = true;
                    }
                    if (sources.Count > 0 && sources[0]!["frame"] is JsonNode current)
                    {
                        var first = sources[0]!;
                        frame = current;
                        frames[(long)frame["sequence"]!] = frame;
                        if (!started)
                        {
                            foreach (var worker in workers.Prepend(cpuWorker)) await worker.StandardInput.WriteLineAsync("go");
                            started = true;
                        }
                        if ((bool)first["selected"]! && !rendered)
                        {
                            var cpuRow = RowsOf(cpuWorker.Id);
                            if (await cpuRow.CountAsync() > 0)
                            {
                                var cells = await cpuRow.Locator("td").AllTextContentsAsync();
                                double cores = double.Parse(cells[4], CultureInfo.InvariantCulture);
                                double percent = double.Parse(cells[5].TrimEnd('%'), CultureInfo.InvariantCulture);
                                rendered = cores > 0 && Math.Abs(percent - 100 * cores / (double)frame["cpu"]!["logicalProcessors"]!) < 0.1;
                            }
                            if (rendered) await page.GetByRole(AriaRole.Button, new() { Name = "Disk", Exact = true }).ClickAsync();
                        }
                        if (rendered && (bool)first["selected"]! && !(fileRanking && processRanking))
                        {
                            await page.GetByLabel("Group by", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = "Process" });
                            processRanking |= await RankedAsync(workers.Take(2));
                            await page.GetByLabel("Group by", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = "File" });
                            await page.GetByLabel("Filter", new() { Exact = true }).FillAsync("viewer-io-");
                            fileRanking |= await RankedAsync(workers.Take(2));
                            await page.GetByLabel("Filter", new() { Exact = true }).FillAsync("");
                        }
                        if (((string)frame["diskPaths"]!["status"]!).Contains("final=True")) break;
                    }
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { }
                await Task.Delay(150);
            }
            foreach (var worker in workers) Assert(worker.WaitForExit(3000) && worker.ExitCode == 0, "a file worker exits cleanly");
            Assert(started && rendered && fileRanking && processRanking && frames.Count >= 4, new JsonObject
            {
                ["started"] = started, ["cpuCapability"] = rendered, ["fileRanking"] = fileRanking, ["processRanking"] = processRanking,
                ["windows"] = frames.Count, ["lastStatus"] = sources?.FirstOrDefault()?["status"]?.DeepClone(),
                ["lastDiskStatus"] = frame?["diskPaths"]?["status"]?.DeepClone(),
            }.ToJsonString());

            var ordered = frames.Values.ToArray();
            Assert(ordered.Select(f => f["capture"]!.ToJsonString()).Distinct().Count() == 1, "capture restarted between windows");
            Assert(ordered.Select(f => (long)f["sequence"]!).SequenceEqual(Enumerable.Range(1, ordered.Length).Select(n => (long)n)), "sequence gap");
            var totals = workers.ToDictionary(worker => worker.Id, _ => Counters.ToDictionary(key => key, _ => 0L));
            var unknown = Counters.ToDictionary(key => key, _ => 0L);
            long background = 0;
            double workerCpuSeconds = 0;
            var namedWorkers = new HashSet<int>();
            foreach (var f in ordered)
            {
                var disk = f["diskPaths"]!;
                Assert((string)disk["scope"]! == "host", "host-scoped windows");
                var cpu = f["cpu"]!;
                foreach (var row in cpu["rows"]!.AsArray())
                    if ((int)row!["pid"]! == cpuWorker.Id)
                    {
                        Assert((long)row["started"]! > 0, "the CPU worker's start identity");
                        workerCpuSeconds += (double)row["cores"]! * (double)cpu["seconds"]!;
                    }
                string status = (string)disk["status"]!;
                Assert(status.Contains("error=False") && status.Contains("malformed=0"), status);
                var files = disk["files"]!.AsArray();
                Assert(files.Sum(r => (long)r!["totals"]!["readBytes"]! + (long)r!["totals"]!["writeBytes"]!) == (long)disk["capturedBytes"]!,
                    "file rows reconcile to captured bytes");
                Assert((long)disk["capturedBytes"]! == (long)disk["namedBytes"]! + (long)disk["keylessBytes"]!, "captured bytes are named or keyless");
                foreach (var row in files)
                {
                    int rowPid = (int)row!["file"]!["pid"]!;
                    var t = row["totals"]!;
                    if (totals.TryGetValue(rowPid, out var own))
                    {
                        if (!string.IsNullOrEmpty((string?)row["file"]!["path"])) namedWorkers.Add(rowPid);
                        foreach (string key in Counters) own[key] += (long)t[key]!;
                    }
                    else if (rowPid != 0) background += (long)t["readBytes"]! + (long)t["writeBytes"]!;
                    if (rowPid == 0) foreach (string key in Counters) unknown[key] += (long)t[key]!;
                }
            }
            Assert(totals.Values.All(t => t.Values.All(value => value > 0)), "missing worker directional counters");
            Assert(namedWorkers.SetEquals(totals.Keys), "controlled file rankings missing");
            Assert(background > 0 || unknown["readBytes"] + unknown["writeBytes"] > 0, "no background/unknown coverage");
            Assert(((string)ordered[^1]["diskPaths"]!["status"]!).Contains("final=True"), "stream did not close cleanly");
            double ownCpuSeconds = double.Parse(cpuWorker.StandardOutput.ReadLine()!, CultureInfo.InvariantCulture);
            Assert(ownCpuSeconds > 0 && Math.Abs(workerCpuSeconds - ownCpuSeconds) < 0.03 * ownCpuSeconds + 0.03,
                $"collector CPU seconds {workerCpuSeconds} match the worker's own {ownCpuSeconds}");
            Stop(viewer);

            var legacy = Process.Start(CheckProcess.Start(["dotnet", collectorDll, Environment.ProcessId.ToString(), "2"]))!;
            var legacyErrors = legacy.StandardError.ReadToEndAsync();
            string[] legacyLines = (await legacy.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            await legacy.WaitForExitAsync();
            Assert(legacy.ExitCode == 0 && legacyLines.Length == 1, "the positional PID probe: " + await legacyErrors);
            Assert((string)JsonNode.Parse(legacyLines[0])!["diskPaths"]!["scope"]! == "process:" + Environment.ProcessId, "the probe is process-scoped");

            using var trace = Process.Start(CheckProcess.Start(["dotnet", collectorDll, "--pid", Environment.ProcessId.ToString(), "--interval", "1",
                "--duration", "15"]))!;
            var traceErrors = trace.StandardError.ReadToEndAsync();
            var firstWindow = JsonNode.Parse((await trace.StandardOutput.ReadLineAsync())!)!;
            var beforeStop = Stopwatch.StartNew();
            Assert(kill(trace.Id, SigTerm) == 0, "the trace accepts a termination request");
            string remaining = await trace.StandardOutput.ReadToEndAsync();
            await trace.WaitForExitAsync();
            await traceErrors;
            double stopSeconds = beforeStop.Elapsed.TotalSeconds;
            var last = JsonNode.Parse(remaining.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1])!;
            Assert(trace.ExitCode == 0 && last["capture"]!.ToJsonString() == firstWindow["capture"]!.ToJsonString() &&
                ((string)last["diskPaths"]!["status"]!).Contains("final=True"), "the terminated trace delivers its final window");
            Assert(stopSeconds < 8, $"Trace took {stopSeconds:F1}s to stop");
            JsonNode Counts(Dictionary<string, long> counters) =>
                new JsonObject(counters.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
            var known = totals.Values.ToArray();
            Console.WriteLine(new JsonObject
            {
                ["host"] = "josh-mac", ["result"] = "PASS", ["captureCount"] = 1, ["consecutiveWindows"] = ordered.Length,
                ["knownWorkers"] = new JsonArray(Counts(known[0]), Counts(known[1])), ["backgroundWorker"] = Counts(known[2]),
                ["otherBackgroundBytes"] = background, ["unknown"] = Counts(unknown), ["viewerApi"] = true, ["viewerCpuRanking"] = rendered,
                ["workerCpuSeconds"] = ownCpuSeconds, ["collectorCpuSeconds"] = workerCpuSeconds, ["viewerFileRanking"] = fileRanking,
                ["viewerProcessRanking"] = processRanking, ["processExitPreserved"] = true, ["legacyWindows"] = 1,
                ["terminationSeconds"] = Math.Round(stopSeconds, 3),
            }.ToJsonString());

            async Task<bool> RankedAsync(IEnumerable<Process> ranked)
            {
                foreach (var worker in ranked) if (await RowsOf(worker.Id).CountAsync() == 0) return false;
                return true;
            }
        }
        finally
        {
            if (browser != null) await browser.CloseAsync();
            playwright?.Dispose();
            foreach (var worker in cpuWorker == null ? workers : [.. workers, cpuWorker]) Stop(worker);
            if (viewer != null) Stop(viewer);
        }
    }
}
