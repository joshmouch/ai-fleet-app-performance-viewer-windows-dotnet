using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using PerformanceViewer.Native;

/// <summary>
/// `PerformanceViewer.Launcher install --mode Package|Source|Both --package &lt;viewer ZIP&gt; [--source-checkout &lt;checkout&gt;]`: installs
/// or updates the viewer modes from a ZIP that `dotnet msbuild Native/Launcher -t:ViewerPackage` built, on the signed-in Windows
/// desktop. Each ZIP is one release folder named by its SHA-256, its shell goes to a slot named by its version and content, the
/// launcher is copied beside the releases, and each mode gets an installation record (the launcher's LaunchSettings) and a Start
/// menu shortcut. Both modes together are also pinned to the taskbar; an existing pin keeps its position and is re-pointed.
/// Source mode defaults to the checkout in the current directory.
/// </summary>
internal static class ViewerInstall
{
    private const string LauncherName = "PerformanceViewer.Launcher.exe";

    /// <summary>Runs <paramref name="action"/> on a single-threaded apartment, as the shell's COM and UI Automation expect.</summary>
    public static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    public static void Run(string[] options)
    {
        AttachConsole(-1);
        string? mode = null, package = null, sourceCheckout = null;
        for (int index = 0; index + 1 < options.Length; index += 2)
        {
            switch (options[index])
            {
                case "--mode": mode = options[index + 1]; break;
                case "--package": package = options[index + 1]; break;
                case "--source-checkout": sourceCheckout = options[index + 1]; break;
                default: throw new ArgumentException("Unknown install option " + options[index]);
            }
        }
        if (options.Length % 2 != 0 || mode is not ("Package" or "Source" or "Both") || package == null)
            throw new ArgumentException("Usage: install --mode Package|Source|Both --package <viewer ZIP> [--source-checkout <checkout>]");
        string packageFile = Path.GetFullPath(package);
        if (!File.Exists(packageFile)) throw new FileNotFoundException("The viewer package was not found.", packageFile);
        if (mode == "Both" && sourceCheckout == null) sourceCheckout = Directory.GetCurrentDirectory();
        if (mode != "Package")
        {
            if (sourceCheckout == null) throw new ArgumentException("Source mode needs the viewer checkout.");
            sourceCheckout = Path.GetFullPath(sourceCheckout);
            if (!File.Exists(Path.Combine(sourceCheckout, "Web/PerformanceViewer.Web.csproj")))
                throw new FileNotFoundException($"The web project was not found in {sourceCheckout}.");
        }
        string[] modes = mode == "Both" ? ["Package", "Source"] : [mode];

        string identity;
        using (var file = File.OpenRead(packageFile)) identity = Convert.ToHexStringLower(SHA256.HashData(file));
        string installRoot = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs/AIFleetPerformanceViewerShell")).FullName;
        string packages = Directory.CreateDirectory(Path.Combine(installRoot, "Releases")).FullName;
        string shells = Directory.CreateDirectory(Path.Combine(installRoot, "Shells")).FullName;
        string release = Path.Combine(packages, identity), launcher = Path.Combine(installRoot, LauncherName);
        using var installationLock = File.Open(Path.Combine(installRoot, "installation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        if (!Directory.Exists(release))
        {
            string stage = Path.Combine(installRoot, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            ZipFile.ExtractToDirectory(packageFile, stage);
            foreach (string item in new[] { "Shell/PerformanceViewer.Native.exe", "Collector/AI Fleet Cluster Performance Viewer.exe",
                         "Server/PerformanceViewer.Web.dll", "Launcher/" + LauncherName })
                if (!File.Exists(Path.Combine(stage, item)))
                    throw new FileNotFoundException($"The viewer package lacks {item}. Unpublished extraction remains at {stage}.");
            string shellFolder = Path.Combine(stage, "Shell");
            string shellVersion = FileVersionInfo.GetVersionInfo(Path.Combine(shellFolder, "PerformanceViewer.Native.exe")).ProductVersion ?? "";
            if (!Regex.IsMatch(shellVersion, @"^\d+\.\d+\.\d+([.-][0-9A-Za-z.-]+)?$"))
                throw new InvalidDataException($"Invalid native shell version in {packageFile}.");
            var shellFiles = Directory.GetFiles(shellFolder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase)
                .Select(path => Path.GetRelativePath(shellFolder, path) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            string shellHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", shellFiles))));
            string shellSlot = Path.Combine(shells, shellVersion + "-" + shellHash[..16]);
            if (!Directory.Exists(shellSlot)) Directory.Move(shellFolder, shellSlot);
            else
            {
                if (new DirectoryInfo(shellFolder).LinkTarget != null || !shellFolder.StartsWith(installRoot + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The extracted shell directory is outside the installation.");
                Directory.Delete(shellFolder, true);
            }
            File.WriteAllText(Path.Combine(stage, "ShellPath.txt"), Path.Combine(shellSlot, "PerformanceViewer.Native.exe"));
            Directory.Move(stage, release);
        }

        string releaseLauncher = Path.Combine(release, "Launcher", LauncherName);
        if (!File.Exists(launcher) || !SHA256.HashData(File.ReadAllBytes(launcher)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(releaseLauncher))))
        {
            string pending = Path.Combine(installRoot, ".launcher-" + Guid.NewGuid().ToString("N"));
            File.Copy(releaseLauncher, pending);
            File.Move(pending, launcher, true);
        }

        string shellPath = File.ReadAllText(Path.Combine(release, "ShellPath.txt"));
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        string taskbar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft/Internet Explorer/Quick Launch/User Pinned/TaskBar");
        dynamic desktop = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("The Windows Script Host shell is unavailable."))!;

        void SetViewerShortcut(string path, string installMode, bool verifyOwner = false)
        {
            dynamic shortcut = desktop.CreateShortcut(path);
            string target = shortcut.TargetPath, oldModeRoot = Path.Combine(installRoot, installMode);
            if (verifyOwner && !target.Equals(launcher, StringComparison.OrdinalIgnoreCase) &&
                !target.StartsWith(oldModeRoot + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The existing pin {path} belongs to another installation.");
            if (target.Equals(launcher, StringComparison.OrdinalIgnoreCase) &&
                ((string)shortcut.Arguments).Equals(installMode, StringComparison.OrdinalIgnoreCase) &&
                ((string)shortcut.WorkingDirectory).Equals(installRoot, StringComparison.OrdinalIgnoreCase)) return;
            shortcut.TargetPath = launcher;
            shortcut.WorkingDirectory = installRoot;
            shortcut.Arguments = installMode;
            shortcut.IconLocation = launcher + ",0";
            shortcut.Description = $"AI Fleet Cluster Performance Viewer ({installMode})";
            shortcut.Save();
            ViewerWindowsIdentity.IdentifyShortcut(path, installMode == "Source");
        }

        var shortcuts = new List<(string Mode, string StartMenu, string Taskbar)>();
        foreach (string installMode in modes)
        {
            string content = installMode == "Source" ? sourceCheckout! : release;
            string pendingSettings = Path.Combine(installRoot, ".settings-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(pendingSettings, JsonSerializer.Serialize(new LaunchSettings(shellPath, content)));
            File.Move(pendingSettings, Path.Combine(installRoot, installMode + ".json"), true);
            string linkName = $"Performance Viewer ({installMode}).lnk", link = Path.Combine(programs, linkName);
            SetViewerShortcut(link, installMode);
            shortcuts.Add((installMode, link, Path.Combine(taskbar, linkName)));
        }
        foreach (var shortcut in shortcuts)
        {
            if (mode == "Both" && !File.Exists(shortcut.Taskbar))
            {
                Pin(shortcut.StartMenu, shortcut.Taskbar);
                if (!File.Exists(shortcut.Taskbar))
                    throw new InvalidOperationException($"Both modes are installed. Windows could not pin {shortcut.Mode} to the taskbar.");
            }
            if (File.Exists(shortcut.Taskbar)) SetViewerShortcut(shortcut.Taskbar, shortcut.Mode, true);
            Console.WriteLine(shortcut.StartMenu);
        }
    }

    /// <summary>
    /// Pins <paramref name="shortcut"/> to the Windows 11 taskbar as <paramref name="pin"/> through Explorer's own taskbar menu: the
    /// viewer is opened in pin preview, its taskbar button brought forward (Win+T), right-clicked, and Pin to taskbar chosen.
    /// </summary>
    private static void Pin(string shortcut, string pin)
    {
        if (File.Exists(pin)) return;
        if (!Environment.UserInteractive) throw new InvalidOperationException("Run the installer on the signed-in Windows desktop to create missing taskbar pins.");
        var tray = AutomationElement.RootElement.FindFirst(TreeScope.Children,
            new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"))
            ?? throw new InvalidOperationException("The Windows Explorer taskbar is unavailable.");
        var buttonClass = new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer");
        string title = Path.GetFileNameWithoutExtension(shortcut);
        int session = Process.GetCurrentProcess().SessionId;
        Process[] Viewers() => Process.GetProcessesByName("PerformanceViewer.Native").Where(process => process.SessionId == session).ToArray();
        var existing = Viewers().Select(process => process.Id).ToHashSet();
        var viewer = Viewers().FirstOrDefault(process => process.MainWindowTitle == title);
        bool launched = viewer == null;
        try
        {
            if (launched)
            {
                dynamic link = ((dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!).CreateShortcut(shortcut);
                string target = link.TargetPath, arguments = link.Arguments;
                var info = FileVersionInfo.GetVersionInfo(target);
                if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) >= new Version(1, 0, 1))
                    Process.Start(new ProcessStartInfo(target) { ArgumentList = { arguments, "--pin-preview" } });
                else Process.Start(new ProcessStartInfo(shortcut) { UseShellExecute = true });
            }
            AutomationElement? button = null;
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(20))
            {
                viewer ??= Viewers().FirstOrDefault(process => process.MainWindowTitle == title);
                button = tray.FindAll(TreeScope.Descendants, buttonClass).Cast<AutomationElement>()
                    .FirstOrDefault(element => element.Current.Name.StartsWith(title + " - ", StringComparison.Ordinal));
                if (viewer != null && button != null) break;
                Thread.Sleep(250);
            }
            if (viewer == null || button == null) throw new InvalidOperationException($"The Windows taskbar did not show {title}.");

            // Win+T brings Explorer's taskbar in front of windows covering it.
            keybd_event(0x5B, 0, 0, 0);
            try { SendKey(0x54); }
            finally { keybd_event(0x5B, 0, 2, 0); }

            AutomationElement? hit = null;
            var point = new System.Windows.Point();
            elapsed.Restart();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(4))
            {
                var rect = button.Current.BoundingRectangle;
                if (!rect.IsEmpty)
                {
                    point = new System.Windows.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                    hit = AutomationElement.FromPoint(point);
                    while (hit != null && hit.Current.ClassName != "Shell_TrayWnd") hit = TreeWalker.RawViewWalker.GetParent(hit);
                }
                if (hit != null) break;
                Thread.Sleep(150);
            }
            if (hit == null || !SetPhysicalCursorPos((int)point.X, (int)point.Y))
                throw new InvalidOperationException($"The taskbar button for {title} is covered or outside the interactive desktop.");
            mouse_event(8, 0, 0, 0, 0); // Right button down, then up: Explorer's taskbar menu.
            mouse_event(16, 0, 0, 0, 0);
            if (!WaitForFocus(element => element.Name == title && element.AutomationId == "Open", 4))
                throw new InvalidOperationException($"Explorer did not open the taskbar menu for {title}.");
            SendKey(0x28); // Down from the app name to the pin action.
            if (!WaitForFocus(element => element.AutomationId == "TaskbarPin", 3))
                throw new InvalidOperationException($"Explorer did not offer Pin to taskbar for {title}.");
            SendKey(0x0D);
            elapsed.Restart();
            while (!File.Exists(pin) && elapsed.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(150);
            if (!File.Exists(pin)) throw new InvalidOperationException($"Explorer did not create the taskbar pin for {title}.");
        }
        finally
        {
            if (launched && viewer != null && !existing.Contains(viewer.Id) && !viewer.HasExited)
            {
                viewer.CloseMainWindow();
                viewer.WaitForExit(10_000);
            }
        }
    }

    private static bool WaitForFocus(Func<AutomationElement.AutomationElementInformation, bool> focused, int seconds)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (AutomationElement.FocusedElement is { } element && focused(element.Current)) return true;
            Thread.Sleep(150);
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(seconds));
        return false;
    }

    private static void SendKey(byte key)
    {
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
    [DllImport("user32.dll")] private static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
}
