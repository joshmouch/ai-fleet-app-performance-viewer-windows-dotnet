using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public sealed class WindowsProcessCpu : IDisposable
{
    private readonly Dictionary<(int Pid, long Started), SafeProcessHandle> handles = new();
    private sealed record ProcessTiming(CpuProcessIdentity Identity, long Ticks, int ParentPid)
    {
        public CpuProcessIdentity Parent { get; set; }
    }
    private Dictionary<(int Pid, long Started), ProcessTiming> previous;
    private IntPtr buffer = IntPtr.Zero;
    private int capacity;
    private DateTimeOffset previousEnd;
    private long previousTimestamp;

    public WindowsProcessCpu()
    {
        previous = Read();
        previousTimestamp = Stopwatch.GetTimestamp();
        previousEnd = DateTimeOffset.UtcNow;
    }

    public IReadOnlyList<WindowsProcesses.Entry> Snapshot => previous.Values
        .Select(process => new WindowsProcesses.Entry(process.Identity.Pid, process.ParentPid, process.Identity.Process)).ToArray();

    public async Task<CpuProcessSample> Sample(int logicalProcessors, TimeSpan interval, CancellationToken stop)
    {
        if (previous == null)
        {
            previousTimestamp = Stopwatch.GetTimestamp();
            previousEnd = DateTimeOffset.UtcNow;
            previous = Read();
        }
        long start = previousTimestamp;
        var totals = new Dictionary<(int Pid, long Started), (ProcessTiming Process, long Ticks)>();
        var known = new Dictionary<(int Pid, long Started), ProcessTiming>(previous);
        do
        {
            var remaining = interval - Stopwatch.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(150) ? remaining : TimeSpan.FromMilliseconds(150), stop)
                    .ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            var timestamp = Stopwatch.GetTimestamp();
            var end = DateTimeOffset.UtcNow;
            var current = Read();
            foreach (var (id, timing) in current) known[id] = timing;
            foreach (var (id, value) in current)
                Add(id, value, Delta(previous.TryGetValue(id, out var prior) ? prior.Ticks : null,
                    value.Ticks, id.Started, previousEnd.UtcTicks));
            foreach (var (id, value) in previous)
            {
                if (current.ContainsKey(id) || !handles.Remove(id, out var handle)) continue;
                using (handle)
                    if (TryReadTimes(handle, out var started, out var ticks) && started == id.Started)
                        Add(id, value, Delta(value.Ticks, ticks, id.Started, previousEnd.UtcTicks));
            }
            previous = current;
            previousEnd = end;
            previousTimestamp = timestamp;
        } while (Stopwatch.GetElapsedTime(start, previousTimestamp) < interval);

        double seconds = Stopwatch.GetElapsedTime(start, previousTimestamp).TotalSeconds;
        var rows = totals.Select(item => new CpuProcessRow(item.Key.Pid, item.Value.Process.Identity.Process,
            (double)item.Value.Ticks / TimeSpan.TicksPerSecond / seconds, Started: item.Key.Started)).ToArray();
        var parents = new Dictionary<(int Pid, long Started), CpuProcessParent>();
        foreach (var id in totals.Keys)
        {
            var child = id;
            while (known.TryGetValue(child, out var process) && process.Parent is { } parent &&
                parents.TryAdd(child, new(process.Identity, parent)))
                child = (parent.Pid, parent.Started);
        }
        return new(Math.Max(1, logicalProcessors), seconds, rows, ProcessCores: rows.Sum(row => row.Cores),
            End: previousEnd, ProcessParents: parents.Values.ToArray());

        void Add((int Pid, long Started) id, ProcessTiming process, long ticks)
        {
            if (ticks > 0) totals[id] = (process, totals.GetValueOrDefault(id).Ticks + ticks);
        }
    }

    internal static long Delta(long? previousTicks, long currentTicks, long started, long previousEnd) =>
        Math.Max(0, currentTicks - (previousTicks ?? (started >= previousEnd ? 0 : currentTicks)));

    private Dictionary<(int Pid, long Started), ProcessTiming> Read()
    {
        // SystemProcessInformation (class 5) returns one cumulative timing census for the host.
        const int LengthMismatch = unchecked((int)0xc0000004);
        int status;
        int required = 1024 * 1024;
        do
        {
            if (required > capacity)
            {
                int size = checked(required + 256 * 1024);
                buffer = Marshal.ReAllocHGlobal(buffer, (IntPtr)size);
                capacity = size;
            }
            status = NtQuerySystemInformation(5, buffer, capacity, out required);
            if (status == LengthMismatch && required <= capacity) required = checked(capacity * 2);
        } while (status == LengthMismatch);
        if (status < 0) throw new Win32Exception((int)RtlNtStatusToDosError(status));

        var result = new Dictionary<(int Pid, long Started), ProcessTiming>(previous?.Count ?? 0);
        var byPid = new Dictionary<int, CpuProcessIdentity>(previous?.Count ?? 0);
        for (int offset = 0;;)
        {
            var entry = Marshal.PtrToStructure<ProcessInformation>(IntPtr.Add(buffer, offset));
            int pid = entry.ProcessId.ToInt32();
            if (pid > 0)
            {
                long started = DateTime.FromFileTimeUtc(entry.CreateTime).Ticks;
                var id = (pid, started);
                var name = Marshal.PtrToStringUni(entry.Name.Buffer, entry.Name.Length / 2);
                if (string.IsNullOrEmpty(name)) name = pid == 4 ? "System" : $"PID {pid}";
                else name = CpuProcessRow.ExecutableName(name);
                var identity = new CpuProcessIdentity(pid, name, started);
                byPid.Add(pid, identity);
                result.Add(id, new(identity, entry.UserTime + entry.KernelTime, entry.ParentProcessId.ToInt32()));
                if (previous?.ContainsKey(id) != true)
                {
                    var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
                    if (!handle.IsInvalid && TryReadTimes(handle, out var opened, out _) && started == opened)
                        handles.Add(id, handle);
                    else handle.Dispose();
                }
            }
            if (entry.NextOffset == 0) break;
            offset += entry.NextOffset;
        }
        foreach (var (id, process) in result)
        {
            if (previous != null && previous.TryGetValue(id, out var prior) && prior.Parent != null)
                process.Parent = prior.Parent;
            else if (byPid.TryGetValue(process.ParentPid, out var parent) && parent.Pid != id.Pid && parent.Started <= id.Started)
                process.Parent = parent;
        }
        return result;
    }

    public void Dispose()
    {
        foreach (var handle in handles.Values) handle.Dispose();
        handles.Clear();
        Marshal.FreeHGlobal(buffer);
        buffer = IntPtr.Zero;
        capacity = 0;
    }

    private static bool TryReadTimes(SafeProcessHandle handle, out long started, out long ticks)
    {
        started = ticks = 0;
        if (!GetProcessTimes(handle, out long created, out _, out long kernel, out long user)) return false;
        started = DateTime.FromFileTimeUtc(created).Ticks;
        ticks = kernel + user;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public int NextOffset, ThreadCount;
        public long WorkingSetPrivateSize;
        public int HardFaultCount, ThreadHighWater;
        public ulong CycleTime;
        public long CreateTime, UserTime, KernelTime;
        public UnicodeString Name;
        public int Priority;
        public IntPtr ProcessId, ParentProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, IntPtr buffer, int length, out int required);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);
}
