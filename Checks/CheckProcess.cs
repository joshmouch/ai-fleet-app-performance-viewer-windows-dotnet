#nullable enable
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

/// <summary>The process helpers the live checks share.</summary>
internal static class CheckProcess
{
    /// <summary>This Checks program with <paramref name="arguments"/>, whether it runs from its apphost or as `dotnet &lt;dll&gt;`.</summary>
    public static string[] Self(params string[] arguments)
    {
        string host = Environment.ProcessPath!;
        return Path.GetFileNameWithoutExtension(host) == "dotnet"
            ? [host, typeof(CheckProcess).Assembly.Location, .. arguments]
            : [host, .. arguments];
    }

    /// <summary>A start for <paramref name="command"/> (program then arguments) with its standard streams redirected.</summary>
    public static ProcessStartInfo Start(IEnumerable<string> command, bool input = false)
    {
        var all = command.ToArray();
        var start = new ProcessStartInfo(all[0])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input, UseShellExecute = false,
        };
        foreach (string argument in all[1..]) start.ArgumentList.Add(argument);
        return start;
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static void Stop(Process process)
    {
        if (!process.HasExited) process.Kill();
        process.WaitForExit(5000);
    }

    /// <summary>The executable named <paramref name="name"/> on PATH.</summary>
    public static string Which(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists)
        ?? throw new FileNotFoundException(name + " is not on PATH.");

    public static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Failed " + message);
    }
}
