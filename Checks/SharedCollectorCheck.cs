#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using static CheckProcess;

/// <summary>
/// One loopback viewer port admits only one collector: `--shared-collector &lt;PerformanceViewer.Web executable&gt;`. The viewer's one
/// source is this program's `--probe-collector &lt;observer port&gt; &lt;stop file&gt;`, which reports its PID to the observer and runs until
/// the stop file exists.
/// </summary>
internal static class SharedCollectorCheck
{
    public static void Probe(int observerPort, string stop)
    {
        using (var observer = new UdpClient())
            observer.Send(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString()), new IPEndPoint(IPAddress.Loopback, observerPort));
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(35) && !File.Exists(stop)) Thread.Sleep(50);
    }

    public static void Run(string viewer)
    {
        string executable = Path.GetFullPath(viewer);
        string root = Directory.CreateTempSubdirectory().FullName;
        var started = new List<(Process Process, string Stop)>();
        using var telemetry = new ValidationApiCheck.ClickStackFixture();
        using var observer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int observerPort = ((IPEndPoint)observer.Client.LocalEndPoint!).Port, port = FreePort();
        try
        {
            var (first, firstLog, firstStop) = Start("owner");
            WaitForViewer(port, first, firstLog);
            ValidationApiCheck.Run(port);
            int firstCollector = Receive(observer, 3000) ?? throw new Exception("The owner started no collector.");
            var (second, secondLog, _) = Start("contender");
            if (!second.WaitForExit(12_000)) throw new TimeoutException("The contender kept running beside the owner.");
            Assert(second.ExitCode != 0, string.Concat(secondLog));
            if (Receive(observer, 200) is int contender)
                throw new Exception($"The contender started collector {contender} while {firstCollector} was running.");
            File.WriteAllText(firstStop, "");
            Stop(first);
            var (third, thirdLog, _) = Start("successor");
            WaitForViewer(port, third, thirdLog);
            Assert(Receive(observer, 3000) is int successor && successor != firstCollector, "the successor resumed collection");
        }
        finally
        {
            foreach (var (process, stop) in started)
            {
                File.WriteAllText(stop, "");
                Stop(process);
            }
            Directory.Delete(root, true);
        }
        Console.WriteLine("One collector owned the running port, the contender started none, and the successor resumed collection.");

        (Process, ConcurrentQueue<string>, string) Start(string name)
        {
            string stop = Path.Combine(root, name + ".stop");
            var start = CheckProcess.Start([executable]);
            start.WorkingDirectory = Path.GetDirectoryName(executable)!;
            start.Environment["ViewerPort"] = port.ToString();
            start.Environment["Logging__EventLog__LogLevel__Default"] = "None";
            start.Environment["Validation__SettingsFile"] = Path.Combine(root, "appsettings.json");
            start.Environment["Validation__ClickStack__0__Id"] = "clickstack-fixture";
            start.Environment["Validation__ClickStack__0__Mode"] = "processes";
            start.Environment["Validation__ClickStack__0__Name"] = "ClickStack fixture";
            start.Environment["Validation__ClickStack__0__Environment"] = "fixture/windows";
            start.Environment["Validation__ClickStack__0__Endpoint"] = telemetry.Endpoint;
            start.Environment["Sources__0__Name"] = "Probe";
            var probe = Self("--probe-collector", observerPort.ToString(), stop);
            start.Environment["Sources__0__Command"] = probe[0];
            for (int index = 1; index < probe.Length; index++) start.Environment[$"Sources__0__Arguments__{index - 1}"] = probe[index];
            var log = new ConcurrentQueue<string>();
            var process = new Process { StartInfo = start };
            DataReceivedEventHandler keep = (sender, line) =>
            {
                if (line.Data == null) return;
                log.Enqueue(line.Data + "\n");
                while (log.Count > 64) log.TryDequeue(out _);
            };
            process.OutputDataReceived += keep;
            process.ErrorDataReceived += keep;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            started.Add((process, stop));
            return (process, log, stop);
        }
    }

    private static void WaitForViewer(int port, Process process, ConcurrentQueue<string> log)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12) && !process.HasExited)
        {
            try
            {
                using var response = http.GetAsync($"http://127.0.0.1:{port}/api/windows").GetAwaiter().GetResult();
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException) { }
            Thread.Sleep(100);
        }
        throw new Exception(string.Concat(log));
    }

    /// <summary>The next collector PID the observer receives within <paramref name="milliseconds"/>, or null.</summary>
    private static int? Receive(UdpClient observer, int milliseconds)
    {
        observer.Client.ReceiveTimeout = milliseconds;
        var from = new IPEndPoint(IPAddress.Any, 0);
        try { return int.Parse(Encoding.ASCII.GetString(observer.Receive(ref from))); }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.TimedOut) { return null; }
    }
}
