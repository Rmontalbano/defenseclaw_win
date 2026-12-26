using System.Drawing;
using System.Runtime.InteropServices;

namespace System.Windows.Forms;

/// <summary>The two <c>Cursor</c> members AvalonEdit calls. Same Win32 call as the real one.</summary>
public sealed class Cursor
{
    private Cursor()
    {
    }

    public static void Hide() => _ = ShowCursor(false);

    public static void Show() => _ = ShowCursor(true);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ShowCursor([MarshalAs(UnmanagedType.Bool)] bool show);
}

/// <summary>The <c>Screen</c> members AvalonEdit's completion and insight windows call: the work area of the monitor nearest a point.</summary>
public sealed class Screen
{
    private const uint MonitorDefaultToNearest = 2;

    private Screen(Rectangle workingArea) => WorkingArea = workingArea;

    public Rectangle WorkingArea { get; }

    public static Screen FromPoint(Point point) => new(GetWorkingArea(point));

    public static Rectangle GetWorkingArea(Point pt)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfoW(MonitorFromPoint(pt, MonitorDefaultToNearest), ref info)
            ? Rectangle.FromLTRB(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom)
            : Rectangle.Empty;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }
}
