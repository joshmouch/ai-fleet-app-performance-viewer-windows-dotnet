using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;

internal static class WindowsDesktopCpu
{
    internal static int Read(string provider)
    {
        bool grouped = provider == "task-manager-processes";
        bool details = provider == "task-manager-details";
        bool taskManager = grouped || details;
        var view = grouped ? "Task Manager Processes" : details ? "Task Manager Details" : "Resource Monitor CPU";
        var cpuHeader = provider == "resource-monitor-average-cpu" ? "Average CPU" : "CPU";
        int session = Process.GetCurrentProcess().SessionId;
        var all = (taskManager ? new[] { "Taskmgr" } : new[] { "resmon", "perfmon" })
            .SelectMany(Process.GetProcessesByName).ToArray();
        try
        {
            var roots = all.Where(p => p.SessionId == session && p.MainWindowHandle != IntPtr.Zero &&
                (taskManager || p.ProcessName.Equals("resmon", StringComparison.OrdinalIgnoreCase) ||
                    p.MainWindowTitle.Contains("Resource Monitor", StringComparison.OrdinalIgnoreCase))).ToArray();
            if (roots.Length == 0) return Fail(2, $"Open {view} in the viewer's Windows session.");
            foreach (var process in roots)
            {
                var root = AutomationElement.FromHandle(process.MainWindowHandle);
                foreach (AutomationElement table in CandidateTables(root))
                {
                    try
                    {
                        if (taskManager)
                        {
                            if (details != table.Current.Name.Contains("detail", StringComparison.OrdinalIgnoreCase) ||
                                grouped && table.Current.Name != "Processes") continue;
                            if (ReadTaskManager(provider, table, grouped)) return 0;
                        }
                        if (!table.TryGetCurrentPattern(GridPattern.Pattern, out var gridValue) ||
                            !table.TryGetCurrentPattern(TablePattern.Pattern, out var tableValue)) continue;
                        var grid = (GridPattern)gridValue;
                        var headers = ((TablePattern)tableValue).Current.GetColumnHeaders().Select(item => item.Current.Name.Trim()).ToArray();
                        var cpu = Array.FindIndex(headers, header =>
                            string.Equals(Regex.Replace(header, @"^\s*[\d.,]+\s*%\s*", ""), cpuHeader, StringComparison.OrdinalIgnoreCase));
                        var label = Array.FindIndex(headers, header => taskManager ? header is "Name" or "Image name" : header == "Image");
                        var pid = Array.FindIndex(headers, header => header == "PID");
                        if (cpu < 0 || label < 0 || (!grouped && pid < 0)) continue;

                        var rows = new List<object>();
                        var end = DateTimeOffset.UtcNow;
                        int count = Math.Min(40, grid.Current.RowCount);
                        for (int row = 0; row < count; row++)
                        {
                            try
                            {
                                string Cell(int column) => grid.GetItem(row, column).Current.Name.Trim();
                                if (!double.TryParse(Cell(cpu).TrimEnd('%').Trim(), NumberStyles.Float, CultureInfo.CurrentCulture,
                                        out double percent) || !double.IsFinite(percent) || percent < 0) continue;
                                string name = Cell(label);
                                if (name.Length == 0) continue;
                                int? processId = pid >= 0 && int.TryParse(Cell(pid), out int value) && value > 0 ? value : null;
                                if (!grouped && processId == null) continue;
                                rows.Add(new { label = name, cpuPercent = percent, basis = grouped ? "GroupedDisplay" : "Display", pid = processId });
                            }
                            catch (ElementNotAvailableException) { }
                            catch (ArgumentOutOfRangeException) { }
                        }

                        if (rows.Count == 0) continue;
                        WriteCapture(provider, end, rows);
                        return 0;
                    }
                    catch (ElementNotAvailableException) { }
                }
            }
            return Fail(3, $"Select {view}. Windows has not exposed a readable {cpuHeader} table on the current tab.");
        }
        catch (UnauthorizedAccessException) { return Fail(5, "Windows denied access to the desktop CPU table."); }
        catch (InvalidOperationException) { return Fail(3, $"The {view} table closed or changed during collection."); }
        finally { foreach (var process in all) process.Dispose(); }
    }

    private static bool ReadTaskManager(string provider, AutomationElement grid, bool grouped)
    {
        // The WinUI table uses a sibling header and accessible tree rows.
        var walker = TreeWalker.ControlViewWalker;
        var header = walker.GetPreviousSibling(grid);
        if (header == null || header.Current.ControlType != ControlType.Header) return false;
        var headings = Children(walker, header, 64).Where(item => item.Current.ControlType == ControlType.HeaderItem)
            .Select(item => (Id: item.Current.AutomationId, Name: item.Current.Name)).ToArray();
        int cpu = Array.FindIndex(headings, h => h.Id.StartsWith("TmColCPU", StringComparison.OrdinalIgnoreCase) ||
            h.Name.StartsWith("CPU ", StringComparison.OrdinalIgnoreCase) || h.Name == "CPU");
        int name = Array.FindIndex(headings, h => h.Id.Equals("TmColFriendlyName", StringComparison.OrdinalIgnoreCase) ||
            h.Name.StartsWith("Name", StringComparison.OrdinalIgnoreCase) || h.Name.StartsWith("Image name", StringComparison.OrdinalIgnoreCase));
        int pid = Array.FindIndex(headings, h => h.Id.Equals("TmColPID", StringComparison.OrdinalIgnoreCase) ||
            h.Name.StartsWith("PID", StringComparison.OrdinalIgnoreCase));
        if (cpu < 0 || name < 0 || !grouped && pid < 0) return false;

        bool IsRow(AutomationElement item) => item.Current.ControlType == ControlType.TreeItem ||
            item.Current.ControlType == ControlType.DataItem || item.Current.ControlType == ControlType.ListItem;
        var rows = new List<object>();
        var end = DateTimeOffset.UtcNow;
        foreach (var row in Children(walker, grid, 45).SelectMany(item => item.Current.ControlType == ControlType.Group
            ? Children(walker, item, 40) : new[] { item }).Where(IsRow).Take(40))
        {
            var cells = Children(walker, row, headings.Length).TakeWhile(cell => !IsRow(cell)).ToArray();
            if (cpu >= cells.Length || name >= cells.Length || pid >= cells.Length) continue;
            if (!double.TryParse(CellText(cells[cpu]).TrimEnd('%').Trim(), NumberStyles.Float, CultureInfo.CurrentCulture,
                    out double percent) || !double.IsFinite(percent) || percent < 0) continue;
            var label = CellText(cells[name]);
            int? processId = pid >= 0 && int.TryParse(CellText(cells[pid]), out int value) && value > 0 ? value : null;
            if (label.Length == 0 || !grouped && processId == null) continue;
            rows.Add(new { label, cpuPercent = percent, basis = grouped ? "GroupedDisplay" : "Display", pid = processId });
        }
        if (rows.Count == 0) return false;
        WriteCapture(provider, end, rows);
        return true;
    }

    private static string CellText(AutomationElement cell) => cell.TryGetCurrentPattern(ValuePattern.Pattern, out var value)
        ? ((ValuePattern)value).Current.Value.Trim() : cell.Current.Name.Trim();

    private static IEnumerable<AutomationElement> Children(TreeWalker walker, AutomationElement parent, int limit)
    {
        for (var child = walker.GetFirstChild(parent); child != null && limit-- > 0; child = walker.GetNextSibling(child))
            yield return child;
    }

    private static void WriteCapture(string provider, DateTimeOffset end, List<object> rows) =>
        Console.WriteLine(JsonSerializer.Serialize(new { provider, host = Environment.MachineName, end, rows }));

    private static IEnumerable<AutomationElement> CandidateTables(AutomationElement root)
    {
        var walker = TreeWalker.ControlViewWalker;
        var work = new Queue<AutomationElement>();
        work.Enqueue(root);
        int examined = 0;
        while (work.Count != 0 && examined < 160)
        {
            var parent = work.Dequeue();
            var parentType = parent.Current.ControlType;
            if (parentType == ControlType.DataGrid || parentType == ControlType.List || parentType == ControlType.Table)
            {
                yield return parent;
                continue;
            }
            try
            {
                var child = walker.GetFirstChild(parent);
                while (child != null && examined++ < 160)
                {
                    var type = child.Current.ControlType;
                    if (type == ControlType.DataGrid || type == ControlType.List || type == ControlType.Table)
                        work.Enqueue(child); // Inspect it without expanding all its rows.
                    else if (type == ControlType.Pane || type == ControlType.Group || type == ControlType.Tab ||
                        type == ControlType.TabItem || type == ControlType.Custom || type == ControlType.Window)
                        work.Enqueue(child);
                    child = walker.GetNextSibling(child);
                }
            }
            catch (ElementNotAvailableException) { }
        }
    }

    private static int Fail(int code, string detail)
    {
        Console.Error.WriteLine(detail);
        return code;
    }
}
