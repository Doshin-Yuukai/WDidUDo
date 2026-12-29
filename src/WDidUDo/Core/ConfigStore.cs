using System.IO;
using System.Text.Json;

namespace WDidUDo.Core;

public sealed class ConfigStore : IDisposable
{
    private readonly object _ioLock = new();
    private readonly object _scheduleLock = new();
    private readonly Timer _debounceTimer;
    private AppConfig? _pendingConfig;
    private bool _disposed;

    public string FilePath { get; }

    public ConfigStore(string? customPath = null)
    {
        FilePath = !string.IsNullOrWhiteSpace(customPath)
            ? customPath
            : ResolveDefaultPath();

        _debounceTimer = new Timer(OnDebounceTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    private static string ResolveDefaultPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string portableFlag = Path.Combine(baseDir, "portable.mode");
        string portableConfig = Path.Combine(baseDir, "config.json");

        // Support explicit portable mode next to packaged .exe (ignoring dev bin\ folders unless portable.mode exists)
        bool isBuildBinDir = baseDir.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        if (File.Exists(portableFlag) || (!isBuildBinDir && File.Exists(portableConfig)))
        {
            return portableConfig;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            return Path.Combine(appData, "WDidUDo", "config.json");
        }

        return portableConfig;
    }

    public AppConfig Load()
    {
        lock (_ioLock)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    var loaded = JsonSerializer.Deserialize(json, ConfigJsonContext.Default.AppConfig);
                    if (loaded is not null)
                    {
                        loaded.EnsureDefaults();
                        return loaded;
                    }
                }
            }
            catch
            {
                // Fall back to clean defaults if config.json is corrupted
            }

            var defaults = new AppConfig();
            defaults.EnsureDefaults();
            Save(defaults);
            return defaults;
        }
    }

    /// <summary>
    /// Coalesces rapid UI slider / rebind config updates off the RawInput & UI threads.
    /// </summary>
    public void ScheduleSave(AppConfig config, int debounceMs = 180)
    {
        AppConfig copy = config.Clone();
        lock (_scheduleLock)
        {
            if (_disposed) return;
            _pendingConfig = copy;
            _debounceTimer.Change(Math.Max(20, debounceMs), Timeout.Infinite);
        }
    }

    public void Flush()
    {
        AppConfig? pending;
        lock (_scheduleLock)
        {
            pending = _pendingConfig;
            _pendingConfig = null;
            if (!_disposed)
            {
                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        if (pending is not null)
        {
            Save(pending);
        }
    }

    private void OnDebounceTick(object? state) => Flush();

    public void Save(AppConfig config)
    {
        lock (_ioLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tmp = $"{FilePath}.{Environment.ProcessId}.tmp";
                string json = JsonSerializer.Serialize(config, ConfigJsonContext.Default.AppConfig);
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch
            {
                // Non-fatal if directory is read-only
            }
        }
    }

    public void Dispose()
    {
        lock (_scheduleLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _debounceTimer.Dispose();
        Flush();
    }
}
