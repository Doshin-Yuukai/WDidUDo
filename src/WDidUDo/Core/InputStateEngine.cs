using System.Diagnostics;

namespace WDidUDo.Core;

/// <summary>
/// Thread-safe core input state machine mapping raw physical VK key presses/releases
/// into fighting-game 1..9 SOCD directions and 9 GGST buttons, plus interactive rebinding.
/// </summary>
public sealed class InputStateEngine : IDisposable
{
    private const int DefaultRebindTimeoutMs = 10_000;

    private readonly object _gate = new();
    private readonly object _dispatchGate = new();
    private readonly HashSet<int> _pressedVks = [];
    private readonly Dictionary<int, long> _pressOrder = [];
    private readonly Timer _rebindTimeoutTimer;

    private long _orderCounter;
    private long _sequence;
    private long _lastDispatchedSequence = -1;
    private long _configVersion;
    private long _lastDispatchedConfigVersion = -1;
    private bool _disposed;

    private AppConfig _config;
    private InputSnapshot _current;
    private int _currentDirMask;
    private int _currentButtonMask;
    private string? _capturingActionId;

    public event Action<InputSnapshot>? StateChanged;
    public event Action<AppConfig>? ConfigChanged;
    public event Action<BindingCaptureEvent>? BindingCaptured;

    public InputStateEngine(AppConfig initialConfig)
    {
        _config = initialConfig.Clone();
        _config.EnsureDefaults();
        _current = new InputSnapshot(5, [], [], NowMs(), 0);
        _rebindTimeoutTimer = new Timer(OnRebindTimeoutTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public InputSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return _current;
        }
    }

    public AppConfig GetConfig()
    {
        lock (_gate)
        {
            return _config.Clone();
        }
    }

    public string? GetCapturingAction()
    {
        lock (_gate)
        {
            return _capturingActionId;
        }
    }

    public void BeginRebindCapture(string? actionId, int timeoutMs = DefaultRebindTimeoutMs)
    {
        string? canonical = ActionIds.TryGetCanonical(actionId);
        AppConfig? configCopy = null;
        long cfgVer = 0;

        lock (_gate)
        {
            if (string.Equals(_capturingActionId, canonical, StringComparison.OrdinalIgnoreCase))
            {
                if (canonical is not null && !_disposed)
                {
                    _rebindTimeoutTimer.Change(Math.Max(500, timeoutMs), Timeout.Infinite);
                }
                return;
            }

            _capturingActionId = canonical;
            if (!_disposed)
            {
                _rebindTimeoutTimer.Change(
                    canonical is not null ? Math.Max(500, timeoutMs) : Timeout.Infinite,
                    Timeout.Infinite);
            }

            configCopy = _config.Clone();
            cfgVer = ++_configVersion;
        }

        DispatchConfig(configCopy, cfgVer);
    }

    private void OnRebindTimeoutTick(object? state)
    {
        AppConfig? configCopy = null;
        long cfgVer = 0;

        lock (_gate)
        {
            if (_capturingActionId is null) return;
            _capturingActionId = null;
            configCopy = _config.Clone();
            cfgVer = ++_configVersion;
        }

        DispatchConfig(configCopy, cfgVer);
    }

    /// <summary>
    /// Atomically mutates the active configuration under lock so concurrent UI / overlay drag
    /// updates never clobber unrelated properties (e.g. WindowLeft/WindowTop).
    /// </summary>
    public AppConfig MutateConfig(Action<AppConfig> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        AppConfig configCopy;
        long cfgVer;
        InputSnapshot? changedSnapshot;

        lock (_gate)
        {
            var draft = _config.Clone();
            mutator(draft);
            draft.EnsureDefaults();
            _config = draft;
            configCopy = _config.Clone();
            cfgVer = ++_configVersion;
            changedSnapshot = RecomputeLocked(forceEmit: false);
        }

        DispatchConfig(configCopy, cfgVer);
        DispatchState(changedSnapshot);
        return configCopy;
    }

    public void UpdateConfig(AppConfig updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        AppConfig configCopy;
        long cfgVer;
        InputSnapshot? changedSnapshot;

        lock (_gate)
        {
            _config = updated.Clone();
            _config.EnsureDefaults();
            configCopy = _config.Clone();
            cfgVer = ++_configVersion;
            changedSnapshot = RecomputeLocked(forceEmit: false);
        }

        DispatchConfig(configCopy, cfgVer);
        DispatchState(changedSnapshot);
    }

    public void ResetPressedKeys()
    {
        InputSnapshot? changedSnapshot;
        lock (_gate)
        {
            _pressedVks.Clear();
            _pressOrder.Clear();
            changedSnapshot = RecomputeLocked(forceEmit: true);
        }

        DispatchState(changedSnapshot);
    }

    /// <summary>
    /// Self-heals stuck keys whose physical key-up event was swallowed by Windows Secure Desktop
    /// (UAC elevation prompt, Win+L lock screen, or sleep/resume).
    /// </summary>
    public int PruneReleasedKeys(Func<int, bool> isPhysicallyDown)
    {
        ArgumentNullException.ThrowIfNull(isPhysicallyDown);

        Span<int> stackHeld = stackalloc int[32];
        int[]? heapHeld = null;
        int heldCount;

        lock (_gate)
        {
            heldCount = _pressedVks.Count;
            if (heldCount == 0) return 0;

            Span<int> dest = heldCount <= stackHeld.Length
                ? stackHeld[..heldCount]
                : (heapHeld = new int[heldCount]);

            int idx = 0;
            foreach (int vk in _pressedVks)
            {
                dest[idx++] = vk;
            }
        }

        ReadOnlySpan<int> heldSpan = heapHeld is not null ? heapHeld : stackHeld[..heldCount];
        Span<int> stackReleased = stackalloc int[32];
        List<int>? heapReleased = null;
        int releasedCount = 0;

        foreach (int vk in heldSpan)
        {
            if (!isPhysicallyDown(vk))
            {
                if (releasedCount < stackReleased.Length)
                {
                    stackReleased[releasedCount++] = vk;
                }
                else
                {
                    heapReleased ??= [];
                    heapReleased.Add(vk);
                }
            }
        }

        if (releasedCount == 0) return 0;

        InputSnapshot? changedSnapshot = null;
        int removedCount = 0;
        lock (_gate)
        {
            for (int i = 0; i < releasedCount; i++)
            {
                int vk = stackReleased[i];
                if (_pressedVks.Remove(vk))
                {
                    _pressOrder.Remove(vk);
                    removedCount++;
                }
            }

            if (heapReleased is not null)
            {
                foreach (int vk in heapReleased)
                {
                    if (_pressedVks.Remove(vk))
                    {
                        _pressOrder.Remove(vk);
                        removedCount++;
                    }
                }
            }

            if (removedCount > 0)
            {
                changedSnapshot = RecomputeLocked(forceEmit: false);
            }
        }

        DispatchState(changedSnapshot);
        return removedCount;
    }

    public void HandleRawKey(int vk, bool isDown)
    {
        if (vk <= 0 || vk >= 0xFF) return;

        BindingCaptureEvent? captureEvent = null;
        AppConfig? updatedConfig = null;
        long cfgVer = 0;
        InputSnapshot? changedSnapshot = null;

        lock (_gate)
        {
            // Interactive click-to-rebind mode: capture next physical key-down
            if (_capturingActionId is not null)
            {
                if (isDown)
                {
                    string actionId = _capturingActionId;
                    _capturingActionId = null;
                    if (!_disposed)
                    {
                        _rebindTimeoutTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    }

                    // Esc cancels rebind capture cleanly without overwriting binding,
                    // while still broadcasting updated capturingAction=null to Web Studio.
                    if (vk == 0x1B)
                    {
                        updatedConfig = _config.Clone();
                        cfgVer = ++_configVersion;
                    }
                    else
                    {
                        _config.Bindings[actionId] = vk;
                        updatedConfig = _config.Clone();
                        cfgVer = ++_configVersion;
                        captureEvent = new BindingCaptureEvent(actionId, vk, KeyNameMap.GetDisplayName(vk));
                        changedSnapshot = RecomputeLocked(forceEmit: false);
                    }
                }
                else
                {
                    if (_pressedVks.Remove(vk))
                    {
                        _pressOrder.Remove(vk);
                        changedSnapshot = RecomputeLocked(forceEmit: false);
                    }
                }
            }
            else
            {
                if (isDown)
                {
                    // Ignore OS auto-repeat events for already-held physical keys
                    if (!_pressedVks.Add(vk)) return;
                    _pressOrder[vk] = ++_orderCounter;
                }
                else
                {
                    if (!_pressedVks.Remove(vk)) return;
                    _pressOrder.Remove(vk);
                }

                changedSnapshot = RecomputeLocked(forceEmit: false);
            }
        }

        DispatchConfig(updatedConfig, cfgVer);
        if (captureEvent is not null)
        {
            lock (_dispatchGate)
            {
                BindingCaptured?.Invoke(captureEvent);
            }
        }
        DispatchState(changedSnapshot);
    }

    private void DispatchConfig(AppConfig? configCopy, long version)
    {
        if (configCopy is null) return;
        lock (_dispatchGate)
        {
            if (version <= _lastDispatchedConfigVersion) return;
            _lastDispatchedConfigVersion = version;
            ConfigChanged?.Invoke(configCopy);
        }
    }

    private void DispatchState(InputSnapshot? snapshot)
    {
        if (snapshot is null) return;
        lock (_dispatchGate)
        {
            if (snapshot.Sequence <= _lastDispatchedSequence) return;
            _lastDispatchedSequence = snapshot.Sequence;
            StateChanged?.Invoke(snapshot);
        }
    }

    private InputSnapshot? RecomputeLocked(bool forceEmit)
    {
        int leftVk = GetVkLocked(ActionIds.Left);
        int downVk = GetVkLocked(ActionIds.Down);
        int rightVk = GetVkLocked(ActionIds.Right);
        int upVk = GetVkLocked(ActionIds.Up);

        bool left = leftVk > 0 && _pressedVks.Contains(leftVk);
        bool down = downVk > 0 && _pressedVks.Contains(downVk);
        bool right = rightVk > 0 && _pressedVks.Contains(rightVk);
        bool up = upVk > 0 && _pressedVks.Contains(upVk);

        int dir = SocdResolver.Resolve(
            left, right, down, up,
            GetOrderLocked(leftVk),
            GetOrderLocked(rightVk),
            GetOrderLocked(downVk),
            GetOrderLocked(upVk),
            _config.SocdMode);

        int dirMask = (left ? 1 : 0) | (down ? 2 : 0) | (right ? 4 : 0) | (up ? 8 : 0);
        int dirCount = (left ? 1 : 0) + (down ? 1 : 0) + (right ? 1 : 0) + (up ? 1 : 0);

        int btnMask = 0;
        int btnCount = 0;
        string[] buttonActions = ActionIds.ButtonActions;
        for (int i = 0; i < buttonActions.Length; i++)
        {
            int vk = GetVkLocked(buttonActions[i]);
            if (vk > 0 && _pressedVks.Contains(vk))
            {
                btnMask |= 1 << i;
                btnCount++;
            }
        }

        // Zero-allocation fast path when unbound keys are typed or state is unchanged
        if (!forceEmit &&
            dir == _current.Direction &&
            btnMask == _currentButtonMask &&
            dirMask == _currentDirMask)
        {
            return null;
        }

        string[] activeDirs;
        if (dirCount == 0)
        {
            activeDirs = [];
        }
        else
        {
            activeDirs = new string[dirCount];
            int dIdx = 0;
            if (left) activeDirs[dIdx++] = ActionIds.Left;
            if (down) activeDirs[dIdx++] = ActionIds.Down;
            if (right) activeDirs[dIdx++] = ActionIds.Right;
            if (up) activeDirs[dIdx] = ActionIds.Up;
        }

        string[] activeButtons;
        if (btnCount == 0)
        {
            activeButtons = [];
        }
        else
        {
            activeButtons = new string[btnCount];
            int bIdx = 0;
            for (int i = 0; i < buttonActions.Length; i++)
            {
                if ((btnMask & (1 << i)) != 0)
                {
                    activeButtons[bIdx++] = buttonActions[i];
                }
            }
        }

        _currentDirMask = dirMask;
        _currentButtonMask = btnMask;
        _current = new InputSnapshot(dir, activeButtons, activeDirs, NowMs(), ++_sequence);
        return _current;
    }

    private int GetVkLocked(string actionId) =>
        _config.Bindings.TryGetValue(actionId, out int vk) ? vk : 0;

    private long GetOrderLocked(int vk) =>
        _pressOrder.TryGetValue(vk, out long order) ? order : 0;

    private static long NowMs() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _rebindTimeoutTimer.Dispose();
    }
}
