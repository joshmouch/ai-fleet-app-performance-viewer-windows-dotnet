#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using static CheckProcess;
using static Microsoft.Playwright.Assertions;

/// <summary>
/// On an OrbStack Mac: a published web host against a MacCollector build and a live guest,
/// `--orbstack-viewer &lt;published Web folder&gt; &lt;MacCollector.dll&gt; &lt;OrbStack machine&gt;`. The browser is Playwright's Chromium, or
/// the channel VIEWER_TEST_BROWSER_CHANNEL names.
/// </summary>
internal static class OrbStackViewerCheck
{
    // The guest workload: one process reading and writing two same-named files in distinct folders until stdin has a line.
    private const string GuestWorkload = """
        import json, os, select, sys, tempfile
        from pathlib import Path
        from contextlib import ExitStack
        with tempfile.TemporaryDirectory(dir='/var/tmp') as d, ExitStack() as stack:
            paths = [Path(d)/name/'viewer-group-check.dat' for name in ('first','second')]
            for p in paths: p.parent.mkdir()
            files = [stack.enter_context(p.open('w+b', buffering=0)) for p in paths]
            print(json.dumps([os.getpid(), [str(p) for p in paths]]), flush=True)
            while not select.select([sys.stdin], [], [], 0.04)[0]:
                for f in files:
                    os.pwrite(f.fileno(), bytes(4096), 0)
                    os.pread(f.fileno(), 4096, 0)
        """;

    public static async Task RunAsync(string published, string collector, string guest)
    {
        string tmp = Directory.CreateTempSubdirectory().FullName;
        using var trace = Process.Start(CheckProcess.Start(["dotnet", collector, "--host", "--interval", "2", "--duration", "5"]))!;
        var traceErrors = trace.StandardError.ReadToEndAsync();
        string traced = await trace.StandardOutput.ReadToEndAsync();
        await trace.WaitForExitAsync();
        Assert(trace.ExitCode == 0, "the host collector trace: " + await traceErrors);
        var host = traced.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!)
            .MaxBy(frame => (long)frame["diskPaths"]!["capturedBytes"]!)!;
        var sample = host["diskPaths"]!;
        long captured = (long)sample["capturedBytes"]!;
        var directional = new[] { "readBytes", "writeBytes" }.ToDictionary(key => key,
            key => sample["files"]!.AsArray().Sum(row => (long)row!["totals"]![key]!));
        Assert(directional.Values.Sum() == captured && captured > 0, "the host sample reconciles");
        string expected = "Host " + (captured / (double)sample["seconds"]! / 1048576).ToString("N2", CultureInfo.InvariantCulture) + " MiB/s";
        string replay = Path.Combine(tmp, "host.ndjson");
        await File.WriteAllTextAsync(replay, host.ToJsonString() + "\n");
        string[] orb = [Which("orb"), "-m", guest, "-u", "root", "python3"];
        using var worker = Process.Start(CheckProcess.Start([.. orb, "-u", "-c", GuestWorkload], input: true))!;
        Process? server = null;
        try
        {
            var identity = JsonNode.Parse((await worker.StandardOutput.ReadLineAsync())!)!.AsArray();
            int pid = (int)identity[0]!;
            string[] paths = identity[1]!.AsArray().Select(path => (string)path!).ToArray();
            int port = FreePort();
            var start = CheckProcess.Start(["dotnet", "PerformanceViewer.Web.dll"]);
            start.WorkingDirectory = published;
            start.RedirectStandardError = false;
            start.Environment["ViewerPort"] = port.ToString();
            start.Environment["Sources__0__Name"] = "Mac capture";
            start.Environment["Sources__0__ReplayFile"] = replay;
            start.Environment["Sources__1__Name"] = guest;
            start.Environment["Sources__1__GuestOf"] = (string)host["host"]!;
            start.Environment["Sources__1__Command"] = orb[0];
            string[] arguments = [.. orb[1..], "-", "loop", "root"];
            for (int index = 0; index < arguments.Length; index++) start.Environment[$"Sources__1__Arguments__{index}"] = arguments[index];
            server = Process.Start(start)!;
            server.OutputDataReceived += (_, _) => { };
            server.BeginOutputReadLine();
            string url = $"http://127.0.0.1:{port}";
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

            async Task<(string End, JsonNode[] Rows)> Window(string? previous = null)
            {
                var elapsed = Stopwatch.StartNew();
                JsonNode? state = null;
                while (elapsed.Elapsed < TimeSpan.FromSeconds(45))
                {
                    JsonArray answer;
                    try { answer = JsonNode.Parse(await http.GetStringAsync(url + "/api/windows"))!.AsArray(); }
                    catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
                    {
                        await Task.Delay(250);
                        continue;
                    }
                    var physical = answer[0]!;
                    state = answer[1]!;
                    Assert((long)physical["frame"]!["diskPaths"]!["capturedBytes"]! == captured, "the replayed host sample is served");
                    string end = state["guestEnd"]?.ToJsonString() ?? "null";
                    if ((bool)state["selected"]! && end != previous)
                    {
                        var rows = state["guestDisk"]!["files"]!.AsArray()
                            .Where(row => (int)row!["file"]!["pid"]! == pid && paths.Contains((string)row!["file"]!["path"]!))
                            .ToDictionary(row => (string)row!["file"]!["path"]!, row => row!["totals"]!);
                        if (rows.Count == 2)
                        {
                            foreach (var totals in rows.Values)
                            {
                                long reads = (long)totals["reads"]!, writes = (long)totals["writes"]!;
                                Assert(reads > 0 && writes > 0 && (long)totals["readBytes"]! == 4096 * reads &&
                                    (long)totals["writeBytes"]! == 4096 * writes, "the guest rows carry the workload's exact transfers");
                            }
                            return (end, rows.Values.ToArray());
                        }
                    }
                    await Task.Delay(250);
                }
                throw new Exception(state?["status"]?.ToJsonString() ?? "the viewer answered no state");
            }

            var (first, initial) = await Window();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new()
                { Channel = Environment.GetEnvironmentVariable("VIEWER_TEST_BROWSER_CHANNEL"), Headless = true });
            var page = await browser.NewPageAsync();
            await page.GotoAsync(url);
            await page.GetByRole(AriaRole.Button, new() { Name = "Disk", Exact = true }).ClickAsync();
            await page.GetByLabel("Group by").SelectOptionAsync("File");
            await page.GetByLabel("Sort by").SelectOptionAsync("Guest total");
            var choice = page.GetByRole(AriaRole.Checkbox, new() { Name = $"{host["host"]} / {guest}" });
            await Expect(choice).ToBeCheckedAsync();
            var summary = page.Locator(".summary");
            await Expect(summary).ToContainTextAsync(expected);
            await page.GetByLabel("Filter").FillAsync(Path.GetFileName(paths[0]));
            var data = page.Locator("tbody tr");
            await Expect(data).ToHaveCountAsync(2);
            foreach (string path in paths)
            {
                var row = data.Filter(new() { HasText = Path.GetDirectoryName(path) + "/" });
                await Expect(row.Locator("td").Nth(1)).ToHaveTextAsync(pid.ToString());
                await Expect(row.Locator("td").Nth(8)).ToHaveTextAsync("—");
                Assert(double.Parse(await row.Locator("td").Nth(13).InnerTextAsync(), CultureInfo.InvariantCulture) > 0,
                    "the guest file has a measured rate");
            }
            await page.GetByLabel("Filter").FillAsync("");
            await choice.UncheckAsync();
            await Expect(summary).ToContainTextAsync(expected);
            await Expect(summary).Not.ToContainTextAsync("Guest files");
            await choice.CheckAsync();
            await Expect(summary).ToContainTextAsync(expected);
            await page.GetByLabel("Group by").SelectOptionAsync("Process");
            await page.GetByLabel("Show").SelectOptionAsync("100");
            await page.GetByLabel("Filter").FillAsync("python");
            await Expect(data.Filter(new() { Has = page.GetByText(pid.ToString(), new() { Exact = true }) })).ToHaveCountAsync(1);
            var (second, updated) = await Window(first);
            await page.GetByRole(AriaRole.Button, new() { Name = "CPU", Exact = true }).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "CPU processes" })).ToBeVisibleAsync();
            Console.WriteLine(new JsonObject
            {
                ["guest"] = guest, ["host"] = host["host"]!.DeepClone(),
                ["physical"] = new JsonObject(directional.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
                ["guestEnds"] = new JsonArray(JsonNode.Parse(first), JsonNode.Parse(second)),
                ["first"] = new JsonArray(initial.Select(node => node.DeepClone()).ToArray()),
                ["second"] = new JsonArray(updated.Select(node => node.DeepClone()).ToArray()),
                ["distinctFolders"] = 2, ["processRanking"] = true, ["physicalSummaryUnchanged"] = true,
            }.ToJsonString());
        }
        finally
        {
            await worker.StandardInput.WriteLineAsync();
            worker.StandardInput.Close();
            if (server != null)
            {
                Stop(server);
                server.WaitForExit(15_000);
            }
            worker.WaitForExit(10_000);
            Directory.Delete(tmp, true);
        }
    }
}
