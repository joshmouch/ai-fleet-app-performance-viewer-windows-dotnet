using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using WinRT.Interop;

namespace PerformanceViewer.Native;

internal static class ViewerWindowPlacement
{
    private const string Settings = @"Software\OpenAgency\AIFleetPerformanceViewer";
    private const uint ShowNormal = 1, ShowMaximized = 3, RestoreToMaximized = 2;
    private sealed record SavedPlacement(int Left, int Top, int Right, int Bottom, bool Maximized);

    public static void Attach(Microsoft.UI.Xaml.Window window, bool source)
    {
        var handle = WindowNative.GetWindowHandle(window);
        var keyName = source ? "SourceWindowPlacement" : "PackageWindowPlacement";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Settings);
            if (key?.GetValue(keyName) is string value &&
                JsonSerializer.Deserialize<SavedPlacement>(value) is { } saved &&
                saved.Right > saved.Left && saved.Bottom > saved.Top)
            {
                var placement = NewPlacement();
                placement.NormalPosition = new() { Left = saved.Left, Top = saved.Top, Right = saved.Right, Bottom = saved.Bottom };
                placement.Show = saved.Maximized ? ShowMaximized : ShowNormal;
                if (!SetWindowPlacement(handle, in placement)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or JsonException or Win32Exception)
        {
            ViewerStartupLog.Write(window.Title, "Could not restore window placement.", error);
        }

        window.AppWindow.Closing += (_, _) =>
        {
            try
            {
                var placement = NewPlacement();
                if (!GetWindowPlacement(handle, ref placement)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var rect = placement.NormalPosition;
                var maximized = placement.Show == ShowMaximized || (placement.Flags & RestoreToMaximized) != 0;
                using var key = Registry.CurrentUser.CreateSubKey(Settings);
                key.SetValue(keyName, JsonSerializer.Serialize(new SavedPlacement(rect.Left, rect.Top, rect.Right, rect.Bottom, maximized)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or Win32Exception)
            {
                ViewerStartupLog.Write(window.Title, "Could not save window placement.", error);
            }
        };
    }

    private static Placement NewPlacement() => new() { Length = (uint)Marshal.SizeOf<Placement>() };

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public uint Length, Flags, Show;
        public Point MinPosition, MaxPosition;
        public Rect NormalPosition;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement placement);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr hwnd, in Placement placement);
}
