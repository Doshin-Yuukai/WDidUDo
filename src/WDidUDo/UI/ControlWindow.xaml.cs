using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using WDidUDo.Core;
using WDidUDo.Native;
using WDidUDo.Server;

namespace WDidUDo.UI;

public partial class ControlWindow : Window
{
    private readonly InputStateEngine _engine;
    private readonly LocalOverlayServer _server;
    private readonly TrayIconManager _tray;
    private readonly Action _refreshStatusAction;
    private int _statusRefreshPending;
    private bool _suppressUiEvents;

    public ControlWindow(
        InputStateEngine engine,
        ConfigStore configStore,
        LocalOverlayServer server,
        OverlayWindow overlayWindow,
        TrayIconManager tray)
    {
        _ = configStore;
        _ = overlayWindow;

        InitializeComponent();

        _engine = engine;
        _server = server;
        _tray = tray;
        _refreshStatusAction = RefreshLiveStatusOnUi;
        Icon = _tray.WindowIconSource;

        TxtObsUrl.Text = _server.OverlayUrl;
        SyncFromConfig(_engine.GetConfig());
        UpdateStatus(_engine.GetSnapshot());

        StateChanged += OnWindowStateChanged;
        _engine.StateChanged += OnStateChanged;
        _engine.ConfigChanged += OnConfigChanged;
        _server.ClientsChanged += OnClientsChanged;
        Closed += (_, _) =>
        {
            StateChanged -= OnWindowStateChanged;
            _engine.StateChanged -= OnStateChanged;
            _engine.ConfigChanged -= OnConfigChanged;
            _server.ClientsChanged -= OnClientsChanged;
        };
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            ShowInTaskbar = false;
            _tray.NotifyMinimizedToTray();
        }
    }

    public void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }
        WindowState = WindowState.Normal;
        Activate();
        UpdateStatus(_engine.GetSnapshot());
    }

    public void OpenWebStudio()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_server.BaseUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnStateChanged(InputSnapshot snapshot)
    {
        _ = snapshot;
        // Skip UI text redraws while minimized to tray to keep background footprint minimal
        if (!IsVisible) return;
        if (Interlocked.Exchange(ref _statusRefreshPending, 1) == 0)
        {
            Dispatcher.BeginInvoke(_refreshStatusAction);
        }
    }

    private void OnClientsChanged()
    {
        if (!IsVisible) return;
        if (Interlocked.Exchange(ref _statusRefreshPending, 1) == 0)
        {
            Dispatcher.BeginInvoke(_refreshStatusAction);
        }
    }

    private void RefreshLiveStatusOnUi()
    {
        Interlocked.Exchange(ref _statusRefreshPending, 0);
        if (IsVisible)
        {
            UpdateStatus(_engine.GetSnapshot());
        }
    }

    private void OnConfigChanged(AppConfig config)
    {
        Dispatcher.BeginInvoke(() =>
        {
            SyncFromConfig(config);
            _tray.SyncConfig(config);
        });
    }

    private void UpdateStatus(InputSnapshot snap)
    {
        string btns = snap.ActiveButtons.Count == 0 ? "-" : string.Join("+", snap.ActiveButtons);
        int obsCount = _server.ConnectedOverlayCount;
        TxtLiveStatus.Text = $"方向: {snap.Direction} | 按键: {btns} | OBS: {obsCount}";
    }

    private void SyncFromConfig(AppConfig cfg)
    {
        _suppressUiEvents = true;
        try
        {
            ChkShowOverlay.IsChecked = cfg.Appearance.ShowDesktopOverlay;
            ChkClickThrough.IsChecked = cfg.Appearance.ClickThrough;

            string modeStr = cfg.SocdMode.ToString();
            foreach (ComboBoxItem item in CmbSocd.Items)
            {
                if (string.Equals(item.Tag as string, modeStr, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSocd.SelectedItem = item;
                    break;
                }
            }

            var labels = KeyNameMap.BuildLabelMap(cfg.Bindings);
            var conflicts = AppConfig.FindConflictingActions(cfg.Bindings);
            string L(string id) => labels.TryGetValue(id, out string? v) ? v : "?";

            string summary =
                $"方向: 左={L(ActionIds.Left)}  下={L(ActionIds.Down)}  右={L(ActionIds.Right)}  上={L(ActionIds.Up)}\n" +
                $"上排: P={L(ActionIds.P)}  K={L(ActionIds.K)}  S={L(ActionIds.S)}  HS={L(ActionIds.HS)}\n" +
                $"下排: D={L(ActionIds.D)}  Dash={L(ActionIds.Dash)}  RC={L(ActionIds.RC)}  挑衅={L(ActionIds.Taunt)}  FD={L(ActionIds.FD)}";

            if (conflicts.Count > 0)
            {
                summary += $"\n⚠ 重复绑键提醒: {string.Join(", ", conflicts)} 共用了相同按键";
            }

            TxtBindingSummary.Text = summary;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void QuickOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool showOverlay = ChkShowOverlay.IsChecked == true;
        bool clickThrough = ChkClickThrough.IsChecked == true;
        _engine.MutateConfig(cfg =>
        {
            cfg.Appearance.ShowDesktopOverlay = showOverlay;
            cfg.Appearance.ClickThrough = clickThrough;
        });
    }

    private void CmbSocd_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (CmbSocd.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<SocdMode>(item.Tag as string, out var mode))
        {
            _engine.MutateConfig(cfg => cfg.SocdMode = mode);
        }
    }

    private void BtnCopyObs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_server.OverlayUrl);
            BtnCopyObs.Content = "已复制 OBS 链接！";
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1.4)
            };
            timer.Tick += (_, _) =>
            {
                BtnCopyObs.Content = "复制 OBS 链接";
                timer.Stop();
            };
            timer.Start();
        }
        catch { }
    }

    private void BtnOpenStudio_Click(object sender, RoutedEventArgs e)
    {
        OpenWebStudio();
    }

    private void BtnResetOverlayPos_Click(object sender, RoutedEventArgs e)
    {
        _engine.MutateConfig(cfg =>
        {
            cfg.Appearance.WindowLeft = 40;
            cfg.Appearance.WindowTop = 40;
            cfg.Appearance.ShowDesktopOverlay = true;
        });
    }

    private void BtnResetKeys_Click(object sender, RoutedEventArgs e)
    {
        _engine.ResetPressedKeys();
    }
}
