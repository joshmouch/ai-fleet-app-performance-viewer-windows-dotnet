#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using static CheckProcess;

/// <summary>
/// Two viewer collectors on a Windows machine using manifest disk fallback: `--preopen &lt;stable collector&gt; &lt;candidate collector&gt;`
/// (the installed 1.0.14 collector and the candidate executable). The check holds both files open, unbuffered and written through,
/// until both collectors have finished; the workload never opens an alias. The stable collector attributes the transfers to no
/// path, and the candidate names both files with the exact bytes.
/// </summary>
internal static class WindowsPreopenCheck
{
    private const int Block = 65536;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private static readonly string[] Counters = ["readBytes", "writeBytes", "reads", "writes"];
    private static readonly int[] Counts = [24, 12];

    private sealed record Frame(long[] Unknown, long[] Target, long[] Control, Dictionary<string, long> Captured, double Seconds)
    {
        public long[] this[string key] => key switch { "unknown" => Unknown, "target" => Target, _ => Control };
    }

    private sealed record End;

    public static unsafe void Run(string stable, string candidate)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The pre-open check needs Windows.");
        string folder = Directory.CreateTempSubdirectory().FullName;
        var handles = new List<SafeFileHandle>();
        var streams = new List<(string Label, Process Process, BlockingCollection<object> Queue)>();
        // An unbuffered transfer needs a sector-aligned buffer.
        nint buffer = (nint)NativeMemory.AlignedAlloc(Block, 4096);
        try
        {
            new Span<byte>((void*)buffer, Block).Clear();
            string[] paths = new[] { "first", "second" }.Select(name => Path.Combine(Directory.CreateDirectory(Path.Combine(folder, name)).FullName,
                "viewer-held.dat")).ToArray();
            foreach (string path in paths)
                handles.Add(File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.WriteThrough | NoBuffering));
            void Io(SafeFileHandle handle, bool write, int blocks)
            {
                var data = new Span<byte>((void*)buffer, Block);
                for (int index = 0; index < blocks; index++)
                {
                    long offset = (long)index * Block;
                    if (write) RandomAccess.Write(handle, data, offset);
                    else Assert(RandomAccess.Read(handle, data, offset) == Block, "a whole block was read");
                }
            }
            for (int index = 0; index < handles.Count; index++) Io(handles[index], true, Counts[index]);
            string[] relative = paths.Select(path => Path.GetRelativePath(folder, path)).ToArray();

            foreach (var (label, executable) in new[] { ("baseline", stable), ("candidate", candidate) })
            {
                var process = Process.Start(CheckProcess.Start([executable, "--collect", "--interval", "2", "--count", "8"]))!;
                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();
                var queue = new BlockingCollection<object>();
                new Thread(() => ReadLines(process, queue, relative)) { IsBackground = true }.Start();
                streams.Add((label, process, queue));
            }
            foreach (var (label, _, queue) in streams)
            {
                NextFrame(label, queue);
                Console.Error.WriteLine($"{label}: disk capture ready");
            }
            for (int index = 0; index < handles.Count; index++)
            {
                Io(handles[index], false, Counts[index]);
                Io(handles[index], true, Counts[index]);
            }
            Console.Error.WriteLine("controlled transfers complete");
            var before = new List<Frame>();
            long controlled = Counts.Sum() * (long)Block;
            foreach (var (label, _, queue) in streams)
            {
                var frame = NextFrame(label, queue);
                while (new[] { 0, 1 }.Any(i => frame.Target[i] + frame.Control[i] + frame.Unknown[i] < controlled))
                    frame = NextFrame(label, queue);
                Console.Error.WriteLine($"{label}: captured controlled totals at {frame.Seconds:F1}s");
                before.Add(frame);
            }
            var after = new List<Frame>();
            foreach (var (label, process, queue) in streams)
            {
                var last = NextFrame(label, queue);
                while (true)
                {
                    if (!queue.TryTake(out var item, 12_000)) throw new TimeoutException($"{label} produced no line within 12 seconds");
                    if (item is End) break;
                    if (item is Exception error) throw error;
                    last = (Frame)item;
                }
                Assert(process.WaitForExit(5000) && process.ExitCode == 0, $"{label} collector exits cleanly");
                after.Add(last);
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                host = Environment.GetEnvironmentVariable("COMPUTERNAME"), before, after,
                bytesPerDirection = Counts.Select(count => count * Block),
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert(after[0].Target.All(value => value == 0) && after[0].Control.All(value => value == 0),
                "the stable collector names neither pre-opened file");
            foreach (var (key, count) in new[] { ("target", Counts[0]), ("control", Counts[1]) })
            {
                Assert(after[1][key][0] == count * Block && after[1][key][1] == count * Block, $"the candidate names {key}'s exact bytes");
                Assert(after[1][key][2] > 0 && after[1][key][3] > 0, $"the candidate counts {key}'s operations");
            }
            Assert(Enumerable.Range(0, 4).Select(i => after[1].Unknown[i] + after[1].Target[i] + after[1].Control[i])
                .SequenceEqual(after[0].Unknown), "the candidate's named and unknown totals equal the stable collector's unknown totals");
        }
        finally
        {
            foreach (var (_, process, _) in streams) Stop(process);
            foreach (var handle in handles) handle.Dispose();
            NativeMemory.AlignedFree((void*)buffer);
            Directory.Delete(folder, true);
        }
    }

    private static Frame NextFrame(string label, BlockingCollection<object> queue)
    {
        if (!queue.TryTake(out var item, 12_000)) throw new TimeoutException($"{label} produced no disk frame within 12 seconds");
        if (item is Exception error) throw error;
        return item as Frame ?? throw new Exception($"{label} ended");
    }

    private static void ReadLines(Process process, BlockingCollection<object> queue, string[] relative)
    {
        try
        {
            while (process.StandardOutput.ReadLine() is string line)
            {
                using var document = JsonDocument.Parse(line);
                var disk = document.RootElement.GetProperty("diskPaths");
                double seconds = disk.GetProperty("seconds").GetDouble();
                if (disk.GetProperty("status").GetString() is { Length: > 0 } && seconds == 0) continue;
                var rows = disk.GetProperty("files").EnumerateArray().ToArray();
                var sums = Counters.ToDictionary(key => key, key => rows.Sum(row => row.GetProperty("totals").GetProperty(key).GetInt64()));
                Assert(sums["readBytes"] + sums["writeBytes"] == disk.GetProperty("capturedBytes").GetInt64(), "rows reconcile to captured bytes");
                var lost = disk.GetProperty("eventsLost");
                Assert(lost.ValueKind is JsonValueKind.False or JsonValueKind.Null || lost.ValueKind == JsonValueKind.Number && lost.GetDouble() == 0,
                    "no events lost: " + lost);
                var own = rows.Where(row => row.GetProperty("file").GetProperty("pid").GetInt32() == Environment.ProcessId).ToArray();
                string PathOf(JsonElement row) => row.GetProperty("file").GetProperty("path").GetString() ?? "";
                long[] Collect(IEnumerable<JsonElement> subset) =>
                    Counters.Select(key => subset.Sum(row => row.GetProperty("totals").GetProperty(key).GetInt64())).ToArray();
                queue.Add(new Frame(Collect(own.Where(row => PathOf(row) == "")),
                    Collect(own.Where(row => PathOf(row).EndsWith(relative[0], StringComparison.Ordinal))),
                    Collect(own.Where(row => PathOf(row).EndsWith(relative[1], StringComparison.Ordinal))), sums, seconds));
            }
        }
        catch (Exception error) { queue.Add(error); }
        finally { queue.Add(new End()); }
    }
}
