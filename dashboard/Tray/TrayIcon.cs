using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;

namespace Phonemic.Tray;

/// <summary>
/// Notification-area icon built on Shell_NotifyIcon. Closing the window hides it here
/// so the phone stays connected instead of ending the app.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTray = WmUser + 1;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmRightButtonUp = 0x0205;
    private const int WmCommand = 0x0111;
    private const int WmDestroy = 0x0002;
    private const int NifMessage = 0x01;
    private const int NifIcon = 0x02;
    private const int NifTip = 0x04;
    private const int NifInfo = 0x10;
    private const int NiifWarning = 0x02;
    private const int NimAdd = 0x00;
    private const int NimModify = 0x01;
    private const int NimDelete = 0x02;
    private const int MfString = 0x00;
    private const int MfSeparator = 0x800;
    private const int TpmRightButton = 0x02;
    private const int TpmNonotify = 0x80;
    private const int IdShow = 1;
    private const int IdToggleServer = 2;
    private const int IdQuit = 3;

    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public uint InfoFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string? ClassName;
        /// <summary>hIconSm. Leaving this out makes the struct too small and RegisterClassEx fails.</summary>
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WindowClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, int count);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, IntPtr id, string text);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved,
        IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    private readonly WindowProc _proc;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreated;
    private bool _disposed;

    public TrayIcon(string tooltip)
    {
        _proc = WindowProcImpl;
        var instance = GetModuleHandleW(null);
        var windowClass = new WindowClassEx
        {
            Size = (uint)Marshal.SizeOf<WindowClassEx>(),
            WindowProc = Marshal.GetFunctionPointerForDelegate(_proc),
            Instance = instance,
            ClassName = "PhonemicTrayWindow",
        };
        if (RegisterClassExW(ref windowClass) == 0 && Marshal.GetLastWin32Error() != 1410)
            throw new InvalidOperationException(
                "RegisterClassEx failed: " + Marshal.GetLastWin32Error());

        // A message-only window (HWND_MESSAGE) is rejected by Shell_NotifyIcon, so this is a
        // plain top-level window that is never shown.
        _hwnd = CreateWindowExW(0, "PhonemicTrayWindow", "Phonemic", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException(
                "CreateWindowEx failed: " + Marshal.GetLastWin32Error());
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        if (!Add(tooltip))
            throw new InvalidOperationException(
                "Shell_NotifyIcon failed: " + Marshal.GetLastWin32Error());
    }

    private bool Add(string tooltip)
    {
        var data = NewData(tooltip);
        if (Shell_NotifyIconW(NimAdd, ref data))
            return true;

        // Explorer can still be starting up when the app launches with Windows.
        Thread.Sleep(500);
        data = NewData(tooltip);
        return Shell_NotifyIconW(NimAdd, ref data);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string message);

    public event Action? OpenRequested;
    public event Action? ToggleServerRequested;
    public event Action? QuitRequested;

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;
        var data = NewData(tooltip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>Notification-area balloon. Explorer decides whether it is a toast or a banner.</summary>
    public void Notify(string title, string text)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;
        var data = NewData("Phonemic");
        data.Flags = NifMessage | NifIcon | NifTip | NifInfo;
        data.InfoTitle = title.Length > 63 ? title[..63] : title;
        data.Info = text.Length > 255 ? text[..255] : text;
        data.InfoFlags = NiifWarning;
        Shell_NotifyIconW(NimModify, ref data);
    }

    private NotifyIconData NewData(string tooltip) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _hwnd,
        Id = 1,
        Flags = NifMessage | NifIcon | NifTip,
        CallbackMessage = WmTray,
        Icon = AppIcon(),
        Tip = tooltip.Length > 120 ? tooltip[..120] : tooltip,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    /// <summary>The executable's own icon; the system default only if that cannot be read.</summary>
    private static IntPtr AppIcon()
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable) &&
                ExtractIconEx(executable, 0, out var large, out _, 1) > 0 && large != IntPtr.Zero)
            {
                return large;
            }
        }
        catch
        {
            // Fall through to a system icon.
        }

        return LoadIconW(IntPtr.Zero, new IntPtr(32512));
    }

    private IntPtr WindowProcImpl(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmTray)
        {
            var notification = lParam.ToInt64() & 0xFFFF;
            if (notification == WmLeftButtonUp)
                Dispatcher.UIThread.Post(() => OpenRequested?.Invoke());
            else if (notification == WmRightButtonUp)
                ShowMenu();
            return IntPtr.Zero;
        }

        if (message == WmCommand)
        {
            var id = (int)(wParam.ToInt64() & 0xFFFF);
            if (id == IdShow)
                Dispatcher.UIThread.Post(() => OpenRequested?.Invoke());
            else if (id == IdToggleServer)
                Dispatcher.UIThread.Post(() => ToggleServerRequested?.Invoke());
            else if (id == IdQuit)
                Dispatcher.UIThread.Post(() => QuitRequested?.Invoke());
            return IntPtr.Zero;
        }

        if (message == WmDestroy)
            return IntPtr.Zero;

        if (message == _taskbarCreated)
        {
            var data = NewData("Phonemic");
            Shell_NotifyIconW(NimAdd, ref data);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenuW(menu, MfString, new IntPtr(IdShow), "Open Phonemic");
        AppendMenuW(menu, MfString, new IntPtr(IdToggleServer), "Start / stop server");
        AppendMenuW(menu, MfSeparator, IntPtr.Zero, string.Empty);
        AppendMenuW(menu, MfString, new IntPtr(IdQuit), "Quit");

        GetCursorPos(out var point);
        SetForegroundWindow(_hwnd);
        TrackPopupMenu(menu, TpmRightButton | TpmNonotify, point.X, point.Y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var data = NewData("Phonemic");
        Shell_NotifyIconW(NimDelete, ref data);
        if (_hwnd != IntPtr.Zero)
            DestroyWindow(_hwnd);
    }
}
