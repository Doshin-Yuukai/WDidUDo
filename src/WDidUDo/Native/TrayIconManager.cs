using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WDidUDo.Core;

namespace WDidUDo.Native;

/// <summary>
/// Pure Win32 Shell_NotifyIconW + native PopupMenu tray manager (zero System.Windows.Forms / GDI+ overhead).
/// Automatically restores the tray icon across Windows Explorer (TaskbarCreated) restarts.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private const string EmbeddedIconResource = "wwwroot/favicon.ico";
    private const string TooltipText = "WDidUDo — 格斗按键监测（点击恢复控制台）";

    private const uint TrayIconId = 1;
    private const uint WM_TRAYICON = 0x8000 + 0x44; // WM_APP + 0x44
    private const uint WM_NULL = 0x0000;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_SEPARATOR = 0x00000800;

    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    private const int SM_CXSMICON = 49;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private const uint CmdRestore = 1001;
    private const uint CmdToggleOverlay = 1002;
    private const uint CmdToggleClickThrough = 1003;
    private const uint CmdOpenStudio = 1004;
    private const uint CmdExit = 1005;

    private readonly HwndSource _hwndSource;
    private readonly nint _hIcon;
    private readonly bool _ownsIcon;
    private readonly uint _taskbarCreatedMsg;

    private bool _showOverlay;
    private bool _clickThrough;
    private bool _balloonShownOnce;
    private bool _disposed;

    public ImageSource WindowIconSource { get; }

    public event Action? RestoreRequested;
    public event Action? OpenStudioRequested;
    public event Action<bool>? ToggleOverlayRequested;
    public event Action<bool>? ToggleClickThroughRequested;
    public event Action? ExitRequested;

    public TrayIconManager(AppConfig initialConfig)
    {
        _showOverlay = initialConfig.Appearance.ShowDesktopOverlay;
        _clickThrough = initialConfig.Appearance.ClickThrough;

        (_hIcon, _ownsIcon, WindowIconSource) = LoadEmbeddedIcons();
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("WDidUDo_TrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        AddOrUpdateTrayIcon(NIM_ADD);
    }

    public void SyncConfig(AppConfig cfg)
    {
        if (_disposed) return;
        _showOverlay = cfg.Appearance.ShowDesktopOverlay;
        _clickThrough = cfg.Appearance.ClickThrough;
    }

    public void NotifyMinimizedToTray()
    {
        if (_disposed || _balloonShownOnce) return;
        _balloonShownOnce = true;

        var nid = CreateBaseNotifyData();
        nid.uFlags |= NIF_INFO;
        nid.szInfoTitle = "WDidUDo 已最小化到托盘";
        nid.szInfo = "全局按键监测与浮窗继续在后台运行，点击托盘摇杆图标可随时恢复控制台。";
        nid.uTimeoutOrVersion = 2200;
        nid.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private NOTIFYICONDATAW CreateBaseNotifyData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwndSource.Handle,
        uID = TrayIconId,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = TooltipText,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void AddOrUpdateTrayIcon(uint action)
    {
        if (_disposed || _hwndSource.Handle == nint.Zero) return;
        var nid = CreateBaseNotifyData();
        Shell_NotifyIconW(action, ref nid);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        uint uMsg = (uint)msg;
        if (uMsg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                handled = true;
                RestoreRequested?.Invoke();
            }
            else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                ShowContextMenu(hwnd);
            }
            return nint.Zero;
        }

        if (_taskbarCreatedMsg != 0 && uMsg == _taskbarCreatedMsg)
        {
            // Explorer restarted: re-register tray icon automatically
            AddOrUpdateTrayIcon(NIM_ADD);
        }

        return nint.Zero;
    }

    private void ShowContextMenu(nint hwnd)
    {
        if (_disposed) return;

        nint hMenu = CreatePopupMenu();
        if (hMenu == nint.Zero) return;

        try
        {
            AppendMenuW(hMenu, MF_STRING, CmdRestore, "打开控制台");
            SetMenuDefaultItem(hMenu, CmdRestore, 0);
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING | (_showOverlay ? MF_CHECKED : 0), CmdToggleOverlay, "显示桌面透明置顶浮窗");
            AppendMenuW(hMenu, MF_STRING | (_clickThrough ? MF_CHECKED : 0), CmdToggleClickThrough, "锁定鼠标穿透（防误触）");
            AppendMenuW(hMenu, MF_STRING, CmdOpenStudio, "打开网页改键与详细配置");
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CmdExit, "退出 WDidUDo");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(
                hMenu,
                TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD,
                pt.X,
                pt.Y,
                hwnd,
                nint.Zero);
            PostMessageW(hwnd, WM_NULL, nint.Zero, nint.Zero);

            switch (cmd)
            {
                case CmdRestore:
                    RestoreRequested?.Invoke();
                    break;
                case CmdToggleOverlay:
                    _showOverlay = !_showOverlay;
                    ToggleOverlayRequested?.Invoke(_showOverlay);
                    break;
                case CmdToggleClickThrough:
                    _clickThrough = !_clickThrough;
                    ToggleClickThroughRequested?.Invoke(_clickThrough);
                    break;
                case CmdOpenStudio:
                    OpenStudioRequested?.Invoke();
                    break;
                case CmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_hwndSource.Handle != nint.Zero)
            {
                var nid = CreateBaseNotifyData();
                Shell_NotifyIconW(NIM_DELETE, ref nid);
            }
        }
        catch { }

        try
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
        }
        catch { }

        if (_ownsIcon && _hIcon != nint.Zero)
        {
            DestroyIcon(_hIcon);
        }
    }

    private static unsafe (nint HIcon, bool OwnsIcon, ImageSource WindowIcon) LoadEmbeddedIcons()
    {
        Assembly asm = typeof(TrayIconManager).Assembly;
        using Stream? rawStream = asm.GetManifestResourceStream(EmbeddedIconResource);
        if (rawStream is not null)
        {
            using var ms = new MemoryStream();
            rawStream.CopyTo(ms);
            byte[] icoBytes = ms.ToArray();

            int desiredPx = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
            nint hIcon = CreateHIconFromIcoBytes(icoBytes, desiredPx);
            bool owns = hIcon != nint.Zero;
            if (!owns)
            {
                hIcon = LoadIconW(nint.Zero, new nint(32512)); // IDI_APPLICATION
            }

            using var wpfStream = new MemoryStream(icoBytes);
            var decoder = BitmapDecoder.Create(wpfStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame bestFrame = decoder.Frames
                .OrderByDescending(f => f.PixelWidth <= 64 ? f.PixelWidth : 0)
                .First();
            bestFrame.Freeze();

            return (hIcon, owns, bestFrame);
        }

        nint fallback = LoadIconW(nint.Zero, new nint(32512));
        var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        empty.Freeze();
        return (fallback, false, empty);
    }

    private static unsafe nint CreateHIconFromIcoBytes(byte[] icoBytes, int desiredPx)
    {
        // Standard ICO header: [0..1]=0, [2..3]=1 (ICON), [4..5]=entryCount, followed by 16-byte ICONDIRENTRY records
        if (icoBytes.Length < 22) return nint.Zero;
        ushort reserved = BitConverter.ToUInt16(icoBytes, 0);
        ushort type = BitConverter.ToUInt16(icoBytes, 2);
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        if (reserved != 0 || type != 1 || count == 0 || icoBytes.Length < 6 + count * 16)
        {
            return nint.Zero;
        }

        int bestOffset = -1;
        int bestSize = 0;
        int bestScore = int.MaxValue;

        for (int i = 0; i < count; i++)
        {
            int entryPos = 6 + i * 16;
            int w = icoBytes[entryPos] == 0 ? 256 : icoBytes[entryPos];
            int bytesInRes = BitConverter.ToInt32(icoBytes, entryPos + 8);
            int imgOffset = BitConverter.ToInt32(icoBytes, entryPos + 12);

            if (bytesInRes <= 0 || imgOffset < 0 || (long)imgOffset + bytesInRes > icoBytes.Length)
            {
                continue;
            }

            // Prefer smallest frame >= desiredPx; otherwise closest smaller frame
            int score = w >= desiredPx ? (w - desiredPx) : (1000 + (desiredPx - w));
            if (score < bestScore)
            {
                bestScore = score;
                bestOffset = imgOffset;
                bestSize = bytesInRes;
            }
        }

        if (bestOffset < 0) return nint.Zero;

        fixed (byte* pBase = icoBytes)
        {
            return CreateIconFromResourceEx(
                pBase + bestOffset,
                (uint)bestSize,
                fIcon: true,
                dwVer: 0x00030000,
                cxDesired: desiredPx,
                cyDesired: desiredPx,
                Flags: 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(nint hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern unsafe nint CreateIconFromResourceEx(
        byte* presbits,
        uint dwResSize,
        bool fIcon,
        uint dwVer,
        int cxDesired,
        int cyDesired,
        uint Flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);
}
