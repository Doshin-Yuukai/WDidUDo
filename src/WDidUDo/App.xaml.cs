using System.Runtime;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WDidUDo.Core;
using WDidUDo.Native;
using WDidUDo.Server;
using WDidUDo.UI;

namespace WDidUDo;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstance;
    private ConfigStore? _configStore;
    private InputStateEngine? _engine;
    private RawInputListener? _rawInput;
    private Timer? _stuckKeyWatchdog;
    private LocalOverlayServer? _server;
    private TrayIconManager? _tray;
    private OverlayWindow? _overlayWindow;
    private ControlWindow? _controlWindow;
    private bool _shuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.IsPrimaryInstance)
        {
            _singleInstance.NotifyPrimaryInstance();
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        // Use WPF's native SIMD software rasterizer for this tiny 448x204 2D vector overlay:
        // 1. Eliminates ~130 MB of GPU Direct3D9 / shader-compiler DLLs (igc64, dxva, d3dcompiler)
        // 2. Prevents third-party gaming D3D hooks (Discord / RTSS / Steam / ShadowPlay) from injecting
        // 3. Renders directly into the WS_EX_LAYERED UpdateLayeredWindow surface with zero GPU readback stall
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        try
        {
            _configStore = new ConfigStore();
            AppConfig config = _configStore.Load();

            _engine = new InputStateEngine(config);
            // Single centralized, debounced persistence subscriber (off RawInput & UI threads)
            _engine.ConfigChanged += cfg => _configStore?.ScheduleSave(cfg);

            _rawInput = new RawInputListener(_engine.HandleRawKey);
            _rawInput.Start();

            // Lightweight self-healing watchdog for keys whose break event was eaten by UAC / Win+L
            _stuckKeyWatchdog = new Timer(
                _ => _engine?.PruneReleasedKeys(RawInputListener.IsPhysicalKeyDown),
                state: null,
                dueTime: 500,
                period: 500);

            _server = new LocalOverlayServer(_engine, _configStore, config.Port);
            await _server.StartAsync();

            _tray = new TrayIconManager(config);
            _overlayWindow = new OverlayWindow(_engine, _configStore);
            _controlWindow = new ControlWindow(_engine, _configStore, _server, _overlayWindow, _tray);

            _singleInstance.SecondInstanceNotified += () =>
                Dispatcher.BeginInvoke(() => _controlWindow?.RestoreFromTray());

            _tray.RestoreRequested += () => Dispatcher.BeginInvoke(() => _controlWindow.RestoreFromTray());
            _tray.OpenStudioRequested += () => Dispatcher.BeginInvoke(() => _controlWindow.OpenWebStudio());
            _tray.ToggleOverlayRequested += visible => Dispatcher.BeginInvoke(() =>
                _engine.MutateConfig(cfg => cfg.Appearance.ShowDesktopOverlay = visible));
            _tray.ToggleClickThroughRequested += locked => Dispatcher.BeginInvoke(() =>
                _engine.MutateConfig(cfg => cfg.Appearance.ClickThrough = locked));
            _tray.ExitRequested += () => Dispatcher.BeginInvoke(async () => await ShutdownCleanlyAsync());

            _controlWindow.Closed += async (_, _) =>
            {
                await ShutdownCleanlyAsync();
            };

            if (config.Appearance.ShowDesktopOverlay)
            {
                _overlayWindow.Show();
            }

            _controlWindow.Show();
            _controlWindow.Activate();

            // Reclaim one-time XAML parser & startup bootstrap garbage once the UI reaches idle
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"WDidUDo 启动失败：{ex.Message}",
                "WDidUDo 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            await ShutdownCleanlyAsync();
        }
    }

    private async Task ShutdownCleanlyAsync()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;

        try { _stuckKeyWatchdog?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _overlayWindow?.Close(); } catch { }
        try { _controlWindow?.Close(); } catch { }
        try { _rawInput?.Dispose(); } catch { }
        if (_server is not null)
        {
            try { await _server.DisposeAsync(); } catch { }
        }
        try { _engine?.Dispose(); } catch { }
        try { _configStore?.Dispose(); } catch { }
        try { _singleInstance?.Dispose(); } catch { }

        Shutdown();
    }
}
