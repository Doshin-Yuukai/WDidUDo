using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WDidUDo.Core;
using WinForms = System.Windows.Forms;

namespace WDidUDo.Native;

/// <summary>
/// Manages the Windows system tray icon (NotifyIcon) and generates a crisp glossy-red
/// GGST arcade ball-top icon for both the system tray and WPF window titlebar.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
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
        using Bitmap bmp = CreateArcadeBallBitmap(64);
        _trayIcon = CreateIconFromBitmap(bmp);
        WindowIconSource = CreateImageSourceFromBitmap(bmp);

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
            "全局按键监测与浮窗继续在后台运行，点击托盘红球图标可随时恢复控制台。",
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

    private static Bitmap CreateArcadeBallBitmap(int size)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        // Dark rounded square backing
        using (var bgPath = CreateRoundedRect(new RectangleF(2, 2, size - 4, size - 4), size * 0.24f))
        using (var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(245, 28, 34, 48)))
        using (var borderPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(210, 180, 186, 198), size * 0.045f))
        {
            g.FillPath(bgBrush, bgPath);
            g.DrawPath(borderPen, bgPath);
        }

        // Glossy 3D orange-red arcade ball-top
        float margin = size * 0.17f;
        var ballRect = new RectangleF(margin, margin, size - margin * 2, size - margin * 2);
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(ballRect);
            using var pgb = new PathGradientBrush(path)
            {
                CenterPoint = new PointF(ballRect.X + ballRect.Width * 0.34f, ballRect.Y + ballRect.Height * 0.30f),
                CenterColor = System.Drawing.Color.FromArgb(255, 255, 245, 235),
                SurroundColors = [System.Drawing.Color.FromArgb(255, 160, 20, 0)]
            };
            pgb.InterpolationColors = new ColorBlend
            {
                Positions = [0f, 0.35f, 0.72f, 1f],
                Colors =
                [
                    System.Drawing.Color.FromArgb(255, 120, 12, 0),
                    System.Drawing.Color.FromArgb(255, 226, 48, 12),
                    System.Drawing.Color.FromArgb(255, 255, 145, 92),
                    System.Drawing.Color.FromArgb(255, 255, 255, 255)
                ]
            };
            g.FillEllipse(pgb, ballRect);
        }

        using (var rimPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(220, 72, 10, 0), size * 0.03f))
        {
            g.DrawEllipse(rimPen, ballRect);
        }

        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Icon CreateIconFromBitmap(Bitmap bmp)
    {
        nint hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static ImageSource CreateImageSourceFromBitmap(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;

        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);
}
