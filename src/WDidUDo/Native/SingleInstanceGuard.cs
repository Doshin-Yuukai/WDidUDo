namespace WDidUDo.Native;

/// <summary>
/// Ensures only one WDidUDo process runs per Windows user session.
/// If launched again while minimized to system tray, signals the running instance to surface its ControlWindow.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\WDidUDo_SingleInstance_Mutex_v1";
    private const string EventName = @"Local\WDidUDo_RestoreControl_Event_v1";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly RegisteredWaitHandle? _waitRegistration;
    private readonly bool _ownsMutex;
    private bool _disposed;

    public bool IsPrimaryInstance => _ownsMutex;

    public event Action? SecondInstanceNotified;

    public SingleInstanceGuard()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                _ownsMutex = _mutex.WaitOne(0, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }
        }
        else
        {
            _ownsMutex = true;
        }

        _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, EventName);

        if (_ownsMutex)
        {
            _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                (_, timedOut) =>
                {
                    if (!timedOut && !_disposed)
                    {
                        SecondInstanceNotified?.Invoke();
                    }
                },
                state: null,
                millisecondsTimeOutInterval: -1,
                executeOnlyOnce: false);
        }
    }

    public void NotifyPrimaryInstance()
    {
        try
        {
            _activateEvent.Set();
        }
        catch
        {
            // Ignore IPC signal errors
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _waitRegistration?.Unregister(null); } catch { }
        if (_ownsMutex)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _activateEvent.Dispose();
        _mutex.Dispose();
    }
}
