using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WDidUDo.Native;

/// <summary>
/// Win32 extended window style & multi-monitor bounds helpers for the desktop floating overlay:
/// - WS_EX_NOACTIVATE: never steals keyboard focus from Guilty Gear -Strive-
/// - WS_EX_TOOLWINDOW: keeps overlay out of Alt+Tab clutter
/// - WS_EX_TRANSPARENT: toggles full mouse click-through lock during matches
/// </summary>
public static class WindowInterop
{
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TRANSPARENT = 0x00000020;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_NOACTIVATE = 0x08000000;

    public static void ApplyOverlayWindowStyles(Window window, bool clickThrough)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero) return;

        nint style = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        style |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

        if (clickThrough)
            style |= WS_EX_TRANSPARENT;
        else
            style &= ~WS_EX_TRANSPARENT;

        SetWindowLongPtr(hwnd, GWL_EXSTYLE, style);
    }

    /// <summary>
    /// Ensures saved floating window coordinates remain reachable inside the active virtual desktop
    /// (prevents losing the overlay off-screen after unplugging an external monitor).
    /// </summary>
    public static (double Left, double Top) ClampToVirtualScreen(double left, double top, double width, double height)
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vWidth = SystemParameters.VirtualScreenWidth;
        double vHeight = SystemParameters.VirtualScreenHeight;

        if (vWidth <= 0 || vHeight <= 0)
        {
            return (left, top);
        }

        const double minVisibleMargin = 48.0;
        double minX = vLeft - Math.Max(0, width - minVisibleMargin);
        double maxX = vLeft + vWidth - minVisibleMargin;
        double minY = vTop;
        double maxY = vTop + vHeight - minVisibleMargin;

        double clampedX = Math.Clamp(left, minX, Math.Max(minX, maxX));
        double clampedY = Math.Clamp(top, minY, Math.Max(minY, maxY));
        return (clampedX, clampedY);
    }

    private static nint GetWindowLongPtr(nint hwnd, int nIndex) =>
        nint.Size == 8 ? GetWindowLongPtr64(hwnd, nIndex) : new nint(GetWindowLong32(hwnd, nIndex));

    private static nint SetWindowLongPtr(nint hwnd, int nIndex, nint dwNewLong) =>
        nint.Size == 8 ? SetWindowLongPtr64(hwnd, nIndex, dwNewLong) : new nint(SetWindowLong32(hwnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);
}
