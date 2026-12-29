using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WDidUDo.Core;
using WinForms = System.Windows.Forms;

namespace WDidUDo.Native;

/// <summary>
/// Manages the Windows system tray icon (NotifyIcon) and window icon using the embedded
/// multi-resolution WDidUDo application icon (Assets/app.ico -> wwwroot/favicon.ico).
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private const string EmbeddedIconResource = "wwwroot/favicon.ico";

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _miShowOverlay;
    private readonly WinForms.ToolStripMenuItem _miClickThrough;
    private readonly Icon _trayIcon;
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
        (_trayIcon, WindowIconSource) = LoadEmbeddedIcons();

        _menu = new WinForms.ContextMenuStrip();

        var miOpen = new WinForms.ToolStripMenuItem("打开控制台");
        miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
        miOpen.Click += (_, _) => RestoreRequested?.Invoke();

        _miShowOverlay = new WinForms.ToolStripMenuItem("显示桌面透明置顶浮窗")
        {
            CheckOnClick = true,
            Checked = initialConfig.Appearance.ShowDesktopOverlay
        };
        _miShowOverlay.Click += (_, _) => ToggleOverlayRequested?.Invoke(_miShowOverlay.Checked);

        _miClickThrough = new WinForms.ToolStripMenuItem("锁定鼠标穿透（防误触）")
        {
            CheckOnClick = true,
            Checked = initialConfig.Appearance.ClickThrough
        };
        _miClickThrough.Click += (_, _) => ToggleClickThroughRequested?.Invoke(_miClickThrough.Checked);

        var miStudio = new WinForms.ToolStripMenuItem("打开网页改键与详细配置");
        miStudio.Click += (_, _) => OpenStudioRequested?.Invoke();

        var miExit = new WinForms.ToolStripMenuItem("退出 WDidUDo");
        miExit.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(miOpen);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_miShowOverlay);
        _menu.Items.Add(_miClickThrough);
        _menu.Items.Add(miStudio);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(miExit);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "WDidUDo — 格斗按键监测（点击恢复控制台）",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                RestoreRequested?.Invoke();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => RestoreRequested?.Invoke();
    }

    public void SyncConfig(AppConfig cfg)
    {
        if (_disposed) return;
        _miShowOverlay.Checked = cfg.Appearance.ShowDesktopOverlay;
        _miClickThrough.Checked = cfg.Appearance.ClickThrough;
    }

    public void NotifyMinimizedToTray()
    {
        if (_disposed || _balloonShownOnce) return;
        _balloonShownOnce = true;
        _notifyIcon.ShowBalloonTip(
            2200,
            "WDidUDo 已最小化到托盘",
            "全局按键监测与浮窗继续在后台运行，点击托盘摇杆图标可随时恢复控制台。",
            WinForms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _trayIcon.Dispose();
    }

    private static (Icon TrayIcon, ImageSource WindowIcon) LoadEmbeddedIcons()
    {
        Assembly asm = typeof(TrayIconManager).Assembly;
        using Stream? rawStream = asm.GetManifestResourceStream(EmbeddedIconResource);
        if (rawStream is not null)
        {
            using var ms = new MemoryStream();
            rawStream.CopyTo(ms);
            byte[] icoBytes = ms.ToArray();

            int smallSize = WinForms.SystemInformation.SmallIconSize.Width > 0
                ? WinForms.SystemInformation.SmallIconSize.Width
                : 16;

            using var iconStream = new MemoryStream(icoBytes);
            var trayIcon = new Icon(iconStream, new Size(smallSize, smallSize));

            using var wpfStream = new MemoryStream(icoBytes);
            var decoder = BitmapDecoder.Create(wpfStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame bestFrame = decoder.Frames
                .OrderByDescending(f => f.PixelWidth <= 64 ? f.PixelWidth : 0)
                .First();
            bestFrame.Freeze();

            return (trayIcon, bestFrame);
        }

        // Fallback if resource is ever absent
        Icon fallback = (Icon)SystemIcons.Application.Clone();
        var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        empty.Freeze();
        return (fallback, empty);
    }
}
