using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FSRestore.Services;

/// <summary>
/// Tray icon via Shell_NotifyIcon + two hidden windows:
///  - a message-only window that receives tray click callbacks;
///  - an invisible top-level window that receives broadcast system messages
///    (message-only windows do NOT get broadcasts), in particular
///    TaskbarCreated, which Explorer sends when the tray is rebuilt after a
///    restart — at that point every tray icon is gone and each app must
///    re-register its own.
/// Replaces WinForms NotifyIcon so the app doesn't drag the whole
/// System.Windows.Forms assembly into memory.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifShowTip = 0x00000080;
    private const uint WmUser = 0x0400;
    private const uint WmTrayIcon = WmUser + 1;
    private const uint WmShowMe = 0x0402; // WM_USER + 2, matches App.xaml.cs
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmCommand = 0x0111;
    private const uint WmDestroy = 0x0002;
    private const int MenuOpen = 1;
    private const int MenuClose = 2;

    // WS_POPUP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, no WS_VISIBLE:
    // invisible, absent from Alt+Tab and from the taskbar, but still a
    // top-level window — so it receives Explorer's broadcast messages.
    private const long WsPopup = 0x80000000;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;

    private HwndSource? _msgWindow;   // message-only sink for tray callbacks
    private HwndSource? _broadcastWindow; // invisible top-level sink for broadcasts
    private IntPtr _hwnd;
    private IntPtr _broadcastHwnd;
    private bool _added;
    private readonly Action _onOpen;
    private readonly Action _onExit;
    private IntPtr _icon;
    private string _tooltip = string.Empty;
    private uint _taskbarCreatedMsg;

    public TrayIconService(string tooltip, Action onOpen, Action onExit)
    {
        _onOpen = onOpen;
        _onExit = onExit;
        CreateWindows(tooltip);
    }

    private void CreateWindows(string tooltip)
    {
        _tooltip = tooltip;

        // Message-only window: invisible sink for tray icon callbacks.
        var msgParams = new HwndSourceParameters("FSRestore_TrayWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)WsPopup),
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
        };
        _msgWindow = new HwndSource(msgParams);
        _msgWindow.AddHook(TrayWndProc);
        _hwnd = _msgWindow.Handle;

        // Invisible top-level window. Message-only windows don't receive
        // broadcasts, so TaskbarCreated must be collected here.
        var broadcastParams = new HwndSourceParameters("FSRestore_BroadcastWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)WsPopup),
            ExtendedWindowStyle = (int)(WsExToolWindow | WsExNoActivate),
        };
        _broadcastWindow = new HwndSource(broadcastParams);
        _broadcastWindow.AddHook(BroadcastWndProc);
        _broadcastHwnd = _broadcastWindow.Handle;
        // HwndSource shows the window by default; make sure it stays hidden.
        ShowWindow(_broadcastHwnd, ShowWindowHide);

        // Registered by Explorer and broadcast to all top-level windows when
        // the taskbar (and with it every tray icon) is recreated.
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

        AddIcon();
    }

    private void AddIcon()
    {
        if (_icon == IntPtr.Zero)
        {
            var ico = LoadIcon();
            if (ico != IntPtr.Zero)
            {
                _icon = ico;
            }
        }

        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip | NifShowTip,
            uCallbackMessage = WmTrayIcon,
            hIcon = _icon != IntPtr.Zero ? _icon : LoadSystemIcon(),
            szTip = _tooltip.Length > 127 ? _tooltip[..127] : _tooltip,
            uVersion = 4,
        };

        _added = Shell_NotifyIcon(NimAdd, ref data);
    }

    private IntPtr LoadIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is not null)
            {
                var h = ExtractIcon(IntPtr.Zero, exe, 0);
                return h;
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    private static IntPtr LoadSystemIcon()
    {
        // IDI_APPLICATION
        return LoadIcon(IntPtr.Zero, new IntPtr(32512));
    }

    // Tray callbacks and menu commands arrive at the message-only window.
    private IntPtr TrayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayIcon)
        {
            var mouse = (uint)lParam.ToInt64() & 0xFFFF;
            if (mouse == WmLButtonUp)
            {
                _onOpen();
                handled = true;
            }
            else if (mouse == WmRButtonUp)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        else if (msg == WmCommand)
        {
            var id = wParam.ToInt32() & 0xFFFF;
            if (id == MenuOpen)
            {
                _onOpen();
                handled = true;
            }
            else if (id == MenuClose)
            {
                _onExit();
                handled = true;
            }
        }
        else if (msg == WmShowMe)
        {
            // Another instance launched and wants this one to come forward.
            _onOpen();
            handled = true;
        }
        else if (msg == WmDestroy)
        {
            RemoveIcon();
            handled = true;
        }

        return IntPtr.Zero;
    }

    // Broadcasts arrive at the invisible top-level window.
    private IntPtr BroadcastWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
        {
            // Explorer restarted: the tray was rebuilt and our icon is gone.
            // Re-register once with the full current data — no retries.
            _added = false;
            AddIcon();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        AppendMenu(menu, 0, MenuOpen, "Open App");
        AppendMenu(menu, 0, MenuClose, "Close");

        // Required: set our window foreground so the menu dismisses on click-away.
        SetForegroundWindow(_hwnd);
        GetCursorPos(out var pt);
        TrackPopupMenu(menu, 0x0002, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
    }

    public void ShowBalloon(string title, string text)
    {
        if (!_added)
        {
            return;
        }

        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifShowTip | 0x00000010, // NIF_INFO
            szInfoTitle = title,
            szInfo = text,
            dwInfoFlags = 1, // NIIF_INFO
        };
        Shell_NotifyIcon(NimModify, ref data);
    }

    private void RemoveIcon()
    {
        if (!_added)
        {
            return;
        }

        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
        };
        Shell_NotifyIcon(NimDelete, ref data);
        _added = false;
    }

    public void Dispose()
    {
        RemoveIcon();
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
        }
        _broadcastWindow?.Dispose();
        _msgWindow?.Dispose();
    }

    // ---------- interop ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, uint nIconIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int ShowWindowHide = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
}
