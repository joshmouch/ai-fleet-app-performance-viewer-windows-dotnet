using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

internal sealed record CpuExpansionTarget(string Name, bool IsWsl = false, string CounterName = null)
{
    public string CounterInstance => IsWsl ? CounterName : Name;
    public string CounterPrefix => CounterInstance == null ? null : CounterInstance + ":hv vp ";
    public override string ToString() => Name;
}

internal static class CpuProcessSampler
{
    private sealed record Guest(string Name, int WorkerPid);
    private sealed record GuestOwner(string Name, HashSet<int> AccountingPids);
    internal static readonly string Wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    private static readonly Lazy<int> LogicalProcessors = new(() => (int)GetActiveProcessorCount(ushort.MaxValue));
    private static readonly object GuestDiscovery = new();
    private static long nextGuestRead;
    private static Guest[] guests = [];

    public static CpuExpansionTarget[] ReadTargets() => ReadTargets(WindowsProcesses.Capture());

    public static CpuExpansionTarget[] ReadTargets(IReadOnlyList<WindowsProcesses.Entry> snapshot)
    {
        var targets = new List<CpuExpansionTarget>();
        targets.AddRange(ReadGuests().Select(guest => new CpuExpansionTarget(guest.Name)));
        if (FindWslProcess(snapshot) is { } wsl)
        {
            var worker = snapshot.FirstOrDefault(entry => entry.Pid == wsl.ParentPid);
            string counter = worker.Pid > 0 ? ReadWslCounterName(worker) : null;
            targets.Add(new CpuExpansionTarget("WSL", IsWsl: true, CounterName: counter));
        }
        return targets.ToArray();
    }

    private static string ReadWslCounterName(WindowsProcesses.Entry worker)
    {
        if (WindowsProcesses.ReadCommandLine(worker.Pid, worker.Name) is string command)
            foreach (string argument in command.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (Guid.TryParse(argument.Trim('"'), out Guid vm))
                    return vm.ToString();
        return null;
    }

    private static Guest[] ReadGuests()
    {
        lock (GuestDiscovery)
        {
            if (Stopwatch.GetTimestamp() < nextGuestRead)
                return guests;
            try { Volatile.Write(ref guests, QueryGuests()); }
            catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or COMException)
            {
                Volatile.Write(ref guests, []);
            }
            finally { nextGuestRead = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency; }
            return guests;
        }
    }

    private static Guest[] QueryGuests()
    {
        using var query = new ManagementObjectSearcher(@"root\virtualization\v2",
            "SELECT ElementName, ProcessID FROM Msvm_ComputerSystem WHERE EnabledState = 2");
        query.Options.Timeout = TimeSpan.FromSeconds(5);
        using var rows = query.Get();
        var guests = new List<Guest>();
        foreach (ManagementObject row in rows)
            using (row)
            {
                int pid = Convert.ToInt32(row["ProcessID"]);
                string name = (string)row["ElementName"];
                if (pid > 0 && VmDiskIo.IsGuestAddress(name))
                    guests.Add(new Guest(name, pid));
            }
        return guests.OrderBy(guest => guest.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static GuestOwner[] ReadGuestOwners(HashSet<string> selected,
        IReadOnlyList<WindowsProcesses.Entry> snapshot)
    {
        var owners = Volatile.Read(ref guests).Where(guest => selected.Contains(guest.Name)).ToArray();
        if (owners.Length == 0)
            return Array.Empty<GuestOwner>();

        var processesByWorker = owners.Select(guest => guest.WorkerPid).Distinct().ToDictionary(pid => pid, _ => new HashSet<int>());
        foreach (var entry in snapshot)
            if (entry.Name.Equals("vmmem", StringComparison.OrdinalIgnoreCase) &&
                processesByWorker.TryGetValue(entry.ParentPid, out var processes))
                processes.Add(entry.Pid);
        return owners.Select(guest => new GuestOwner(guest.Name, processesByWorker[guest.WorkerPid])).ToArray();
    }

    /// <summary>One cluster CPU sample, using the process and guest inventory already available to the caller.</summary>
    public static async Task<ClusterCpuSample> ReadCluster(CpuExpansionTarget[] targets, CancellationToken cancellation,
        IReadOnlyList<WindowsProcesses.Entry> snapshot = null, Task<CpuProcessSample> hostSample = null,
        TimeSpan? interval = null, GuestCpuCounters counters = null)
    {
        using var ownedHost = hostSample == null ? new WindowsProcessCpu() : null;
        using var transientCounters = counters == null ? new GuestCpuCounters() : null;
        counters ??= transientCounters;
        if (hostSample == null)
        {
            snapshot = ownedHost.Snapshot;
            hostSample = ReadHost(cancellation, interval, ownedHost);
        }
        var hostTask = hostSample;
        var hypervisorTask = Task.Run(() => counters.Read(targets, interval ?? TimeSpan.FromSeconds(1), cancellation), cancellation);
        var selected = targets.Where(target => !target.IsWsl).Select(target => target.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wsl = targets.FirstOrDefault(target => target.IsWsl);
        int? wslPid = wsl == null ? null : FindWslProcess(snapshot)?.Pid;
        var wslTask = ReadRunningWsl(wslPid, cancellation);
        var owners = selected.Count == 0 ? Array.Empty<GuestOwner>() : ReadGuestOwners(selected, snapshot);
        var guestTasks = targets.Where(target => !target.IsWsl)
            .Select(async target => (Target: target, Read: await ReadGuest(target.Name, cancellation).ConfigureAwait(false)))
            .ToArray();
        await Task.WhenAll(guestTasks.Cast<Task>().Append(hostTask).Append(wslTask).Append(hypervisorTask)).ConfigureAwait(false);

        var host = await hostTask.ConfigureAwait(false);
        var budgets = await hypervisorTask.ConfigureAwait(false);
        var expanded = new List<CpuMachineProcesses>();
        var coverage = new List<GuestCpuCoverage>();
        var replacedPids = new HashSet<int>();
        foreach (var task in guestTasks)
        {
            var (target, (sample, failure)) = await task.ConfigureAwait(false);
            var owner = owners.FirstOrDefault(owner => owner.Name == target.Name);
            var wrappers = host.Rows.Where(row => owner?.AccountingPids.Contains(row.Pid) == true).ToArray();
            double? budget = budgets.TryGetValue(target, out double measured) ? measured : wrappers.Length > 0 ? wrappers.Sum(row => row.Cores) : null;
            var rows = sample == null ? Array.Empty<CpuProcessRow>() : Scale(sample, sample.TotalCores, budget);
            coverage.Add(new GuestCpuCoverage(target.Name, budget, AssignedCores(rows), sample != null, failure, budget.HasValue ? wrappers : []));
            if (rows.Length > 0)
                expanded.Add(new CpuMachineProcesses(target.Name, rows));
            if (budget.HasValue)
                replacedPids.UnionWith(wrappers.Select(row => row.Pid));
        }
        if (wsl != null)
        {
            var (reads, listFailure) = await wslTask.ConfigureAwait(false);
            var distros = reads.Where(read => read.Sample != null).ToArray();
            string distroFailures = string.Join("; ", reads.Where(read => read.Failure != null)
                .Select(read => $"{read.Name}: {read.Failure}"));
            var wrapper = host.Rows.FirstOrDefault(row => row.Pid == wslPid);
            double? budget = budgets.TryGetValue(wsl, out double measured) ? measured : wrapper?.Cores;
            var distroRows = Array.Empty<CpuMachineProcesses>();
            if (distros.Length > 0)
            {
                double busy = Math.Max(distros.Max(distro => distro.Sample.TotalCores),
                    distros.Sum(distro => distro.Sample.ProcessCores));
                distroRows = distros.Select(distro => new CpuMachineProcesses(
                    "WSL / " + distro.Name, Scale(distro.Sample, busy, budget), wsl.Name)).ToArray();
                expanded.AddRange(distroRows);
            }
            coverage.Add(new GuestCpuCoverage(wsl.Name, budget,
                AssignedCores(distroRows.SelectMany(distro => distro.Rows)), distros.Length > 0,
                listFailure ?? (distroFailures.Length > 0 ? distroFailures : null), budget.HasValue && wrapper != null ? [wrapper] : []));
            if (budget.HasValue && wrapper != null)
                replacedPids.Add(wrapper.Pid);
        }
        return new ClusterCpuSample(host with { Rows = host.Rows.Where(row => !replacedPids.Contains(row.Pid)).ToArray() },
            expanded.ToArray(), coverage.ToArray());
    }

    // A collector runs one guest CPU sample at a time. Reuse the query across its consecutive windows.
    internal sealed class GuestCpuCounters : IDisposable
    {
        private PdhQuery query;

        internal async Task<Dictionary<CpuExpansionTarget, double>> Read(
            CpuExpansionTarget[] targets, TimeSpan interval, CancellationToken cancellation)
        {
            var result = new Dictionary<CpuExpansionTarget, double>();
            if (!targets.Any(target => target.CounterInstance != null))
                return result;
            try
            {
                if (query == null)
                    query = new PdhQuery(@"\Hyper-V Hypervisor Virtual Processor(*)\% Guest Run Time");
                else
                    query.Collect();
                await Task.Delay(interval, cancellation).ConfigureAwait(false);
                query.Collect();
                var values = query.Read(0);
                foreach (var target in targets)
                {
                    string prefix = target.CounterPrefix;
                    if (prefix == null)
                        continue;
                    double? sum = null;
                    foreach (var (name, value) in values)
                        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(name.AsSpan(prefix.Length), out _))
                            sum = (sum ?? 0) + Math.Clamp(value, 0, 100);
                    if (sum.HasValue)
                        result.Add(target, sum.Value / 100);
                }
            }
            catch (InvalidOperationException)
            {
                Dispose();
            }
            return result;
        }

        public void Dispose()
        {
            query?.Dispose();
            query = null;
        }
    }

    private static CpuProcessRow[] Scale(CpuProcessSample sample, double busy, double? budget) =>
        sample.Rows.Select(row => row with
        {
            GuestCpuShare = sample.TotalCores > 0 ? row.Cores / sample.TotalCores : null,
            AttributedCores = busy > 0 ? budget * (row.Cores / busy) : null
        }).ToArray();

    private static double AssignedCores(IEnumerable<CpuProcessRow> rows) =>
        rows.Sum(row => row.AttributedCores ?? 0);

    private static WindowsProcesses.Entry? FindWslProcess(IReadOnlyList<WindowsProcesses.Entry> snapshot)
    {
        WindowsProcesses.Entry? match = null;
        foreach (var entry in snapshot)
        {
            if (!entry.Name.Equals("vmmemWSL", StringComparison.OrdinalIgnoreCase))
                continue;
            if (match.HasValue)
                return null;
            match = entry;
        }
        return match;
    }

    private static async Task<((string Name, CpuProcessSample Sample, string Failure)[] Reads, string ListFailure)>
        ReadRunningWsl(int? pid, CancellationToken cancellation)
    {
        if (!pid.HasValue)
            return ([], null);

        var (distros, failure) = await ReadRunningWslDistros(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (distros.Length == 0)
            return ([], failure);

        string code = VmDiskIo.ReadScript("GuestCpu.sh");
        var reads = await Task.WhenAll(distros.Select(distro => ReadWslDistro(distro.Name, code, cancellation)))
            .ConfigureAwait(false);
        return (reads, failure);
    }

    internal sealed record WslDistro(string Name, string Vhdx);

    internal static WslDistro[] ReadWslDistros()
    {
        try
        {
            using var registry = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            var distros = new List<WslDistro>();
            foreach (string key in registry?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var distro = registry.OpenSubKey(key);
                if (distro?.GetValue("Version") is 2 && distro.GetValue("DistributionName") is string name)
                {
                    string basePath = distro.GetValue("BasePath") as string;
                    string file = distro.GetValue("VhdFileName") as string ?? "ext4.vhdx";
                    distros.Add(new WslDistro(name, string.IsNullOrWhiteSpace(basePath) ? null : Path.Combine(basePath, file)));
                }
            }
            return distros.OrderBy(distro => distro.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return Array.Empty<WslDistro>();
        }
    }

    internal static async Task<HashSet<string>> ReadRunningWslNames(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var list = await VmDiskIo.Run(Wsl, new[] { "--list", "--running", "--quiet" }, null, deadline.Token,
            Encoding.Unicode).ConfigureAwait(false);
        if (list.ExitCode != 0)
        {
            const string disabled = "ERROR_SERVICE_DISABLED";
            if (list.Output.Contains(disabled, StringComparison.Ordinal) ||
                list.Error.Replace("\0", "").Contains(disabled, StringComparison.Ordinal))
                throw new InvalidOperationException("The Windows WSL service is disabled.");
            throw new InvalidOperationException("Windows could not list the running WSL distributions.");
        }
        return list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim('\r', '\uFEFF')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<(WslDistro[] Distros, string Failure)> ReadRunningWslDistros(CancellationToken cancellation)
    {
        try
        {
            var running = await ReadRunningWslNames(cancellation).ConfigureAwait(false);
            return (ReadWslDistros().Where(distro => running.Contains(distro.Name)).ToArray(), null);
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            return (Array.Empty<WslDistro>(), e.Message);
        }
    }

    private static async Task<(string Name, CpuProcessSample Sample, string Failure)> ReadWslDistro(
        string name, string code, CancellationToken cancellation)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var result = await VmDiskIo.Run(Wsl, new[] { "--distribution", name, "--exec", "/bin/sh", "-s" }, code,
                deadline.Token).ConfigureAwait(false);
            if (result.ExitCode == 0)
                return (name, ParseGuest(result.Output), null);
            // wsl.exe writes its own errors as UTF-16, so the NULs are dropped before the first line is read.
            string line = result.Error.Replace("\0", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            return (name, null, $"exit code {result.ExitCode}" + (line == null ? "" : ": " + line));
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested) { return (name, null, e.Message); }
    }

    internal static CpuProcessSample ParseGuest(string output)
    {
        var ticksByProcess = new List<CpuProcessRow>();
        double seconds = 0, ticksPerSecond = 0, busy = 0, processTicks = 0;
        int logicalProcessors = 0;
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length == 6 && fields[0] == "sample")
            {
                seconds = double.Parse(fields[1], CultureInfo.InvariantCulture);
                ticksPerSecond = double.Parse(fields[2], CultureInfo.InvariantCulture);
                busy = double.Parse(fields[3], CultureInfo.InvariantCulture);
                processTicks = double.Parse(fields[4], CultureInfo.InvariantCulture);
                logicalProcessors = int.Parse(fields[5], CultureInfo.InvariantCulture);
            }
            else if (fields.Length == 4 && int.TryParse(fields[0], out int pid) &&
                long.TryParse(fields[1], out long ticks) && ticks > 0 && long.TryParse(fields[2], out long started))
                ticksByProcess.Add(new CpuProcessRow(pid, fields[3], ticks, Started: started));
        }
        if (!(seconds > 0 && ticksPerSecond > 0 && logicalProcessors > 0))
            throw new InvalidOperationException("Linux CPU sample was incomplete.");
        double divisor = seconds * ticksPerSecond;
        return new CpuProcessSample(logicalProcessors, seconds,
            ticksByProcess.OrderByDescending(row => row.Cores).ThenBy(row => row.Pid)
                .Select(row => row with { Cores = row.Cores / divisor }).ToArray(),
            Math.Max(busy, processTicks) / divisor, processTicks / divisor);
    }

    /// <summary>The guest's sample, or null with the reason the session gave (shown beside the guest's coverage).</summary>
    private static async Task<(CpuProcessSample Sample, string Failure)> ReadGuest(string name, CancellationToken cancellation)
    {
        try { return (await VmDiskIo.SampleCpu(name, cancellation).ConfigureAwait(false), null); }
        catch (Exception e) when (!cancellation.IsCancellationRequested) { return (null, e.Message); }
    }

    public static async Task<CpuProcessSample> ReadHost(CancellationToken cancellation, TimeSpan? interval = null,
        WindowsProcessCpu host = null)
    {
        using var local = host == null ? new WindowsProcessCpu() : null;
        return await (host ?? local).Sample(LogicalProcessors.Value,
            interval ?? TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);
    }
}
