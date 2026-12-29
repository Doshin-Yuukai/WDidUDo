using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WDidUDo.Native;

/// <summary>
/// Zero-lag passive Windows Raw Input global keyboard listener (RIDEV_INPUTSINK).
/// Observes all physical keyboard make/break events even when fighting games run in fullscreen,
/// without hooking or delaying the game's own input pipeline.
/// </summary>
public sealed class RawInputListener : IDisposable
{
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_QUIT = 0x0012;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEKEYBOARD = 1;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const ushort RI_KEY_BREAK = 0x0001;
    private const ushort RI_KEY_E0 = 0x0002;
    private const ushort RI_KEY_E1 = 0x0004;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const uint MAPVK_VSC_TO_VK_EX = 3;

    private static readonly nint HWND_MESSAGE = new(-3);

    private readonly Action<int, bool> _onKey;
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private nint _hwnd;
    private uint _threadId;
    private volatile bool _disposed;
    private Exception? _startupError;
    private WndProcDelegate? _wndProcDelegate;

    public RawInputListener(Action<int, bool> onKey)
    {
        _onKey = onKey ?? throw new ArgumentNullException(nameof(onKey));
    }

    public void Start()
    {
        if (_thread is not null) return;

        _thread = new Thread(MessageLoop)
        {
            Name = "WDidUDo.RawInput",
            IsBackground = true
        };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));

        if (_startupError is not null)
        {
            throw new InvalidOperationException("Failed to start Windows Raw Input listener.", _startupError);
        }
    }

    private void MessageLoop()
    {
        string className = $"WDidUDoRawInput_{Guid.NewGuid():N}";
        nint hInstance = GetModuleHandleW(null);
        _wndProcDelegate = WndProc;

        try
        {
            _threadId = GetCurrentThreadId();

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = hInstance,
                lpszClassName = className
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _hwnd = CreateWindowExW(
                0,
                className,
                "WDidUDoRawInputSink",
                0,
                0, 0, 0, 0,
                HWND_MESSAGE,
                nint.Zero,
                hInstance,
                nint.Zero);

            if (_hwnd == nint.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var rid = new RAWINPUTDEVICE[]
            {
                new()
                {
                    usUsagePage = 0x01, // Generic Desktop Controls
                    usUsage = 0x06,     // Keyboard
                    dwFlags = RIDEV_INPUTSINK,
                    hwndTarget = _hwnd
                }
            };

            if (!RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _ready.Set();

            while (GetMessageW(out MSG msg, nint.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _ready.Set();
        }
        finally
        {
            if (_hwnd != nint.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = nint.Zero;
            }
            UnregisterClassW(className, hInstance);
        }
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_INPUT)
        {
            ProcessRawInput(lParam);
            return nint.Zero;
        }

        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return nint.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private unsafe void ProcessRawInput(nint hRawInput)
    {
        uint size = 0;
        uint headerSize = (uint)sizeof(RAWINPUTHEADER);
        if (GetRawInputData(hRawInput, RID_INPUT, nint.Zero, ref size, headerSize) != 0 || size == 0 || size > 4096)
        {
            return;
        }

        byte* buffer = stackalloc byte[(int)size];
        if (GetRawInputData(hRawInput, RID_INPUT, (nint)buffer, ref size, headerSize) != size)
        {
            return;
        }

        RAWINPUT* raw = (RAWINPUT*)buffer;
        if (raw->header.dwType != RIM_TYPEKEYBOARD) return;

        RAWKEYBOARD kb = raw->keyboard;
        int vk = NormalizeVirtualKey(kb.VKey, kb.MakeCode, kb.Flags);
        if (vk <= 0 || vk >= 0xFF) return;

        bool isDown = (kb.Flags & RI_KEY_BREAK) == 0;
        _onKey(vk, isDown);
    }

    /// <summary>
    /// Normalizes Raw Input keyboard scan/VK fields so left/right modifiers, extended keys,
    /// and physical Numpad keys (even across Shift/NumLock state changes) resolve deterministically.
    /// </summary>
    public static int NormalizeVirtualKey(ushort vKey, ushort makeCode, ushort flags)
    {
        if (vKey is 0 or >= 0xFF) return 0; // Discard fake overrun/prefix events

        bool isE0 = (flags & RI_KEY_E0) != 0;
        bool isE1 = (flags & RI_KEY_E1) != 0;
        if (isE1) return vKey;

        // Physical Numpad keys lack the E0 prefix (unlike dedicated Arrow/Home/End/Ins/Del keys).
        // Pinning them by Set-1 scan code prevents stuck keys when Shift or NumLock toggles mid-press.
        if (!isE0)
        {
            int numpadVk = makeCode switch
            {
                0x52 => 0x60, // Num 0
                0x4F => 0x61, // Num 1
                0x50 => 0x62, // Num 2
                0x51 => 0x63, // Num 3
                0x4B => 0x64, // Num 4
                0x4C => 0x65, // Num 5
                0x4D => 0x66, // Num 6
                0x47 => 0x67, // Num 7
                0x48 => 0x68, // Num 8
                0x49 => 0x69, // Num 9
                0x53 => 0x6E, // Num .
                _ => 0
            };
            if (numpadVk != 0) return numpadVk;
        }

        return vKey switch
        {
            VK_SHIFT => (int)MapVirtualKeyW(makeCode, MAPVK_VSC_TO_VK_EX) is int mapped and (VK_LSHIFT or VK_RSHIFT)
                ? mapped
                : (makeCode == 0x36 ? VK_RSHIFT : VK_LSHIFT),
            VK_CONTROL => isE0 ? VK_RCONTROL : VK_LCONTROL,
            VK_MENU => isE0 ? VK_RMENU : VK_LMENU,
            _ => vKey
        };
    }

    /// <summary>
    /// Queries OS physical async key state for stuck-key self-healing (accounting for NumLock-off Numpad aliases).
    /// </summary>
    public static bool IsPhysicalKeyDown(int vk)
    {
        if (vk is <= 0 or >= 0xFF) return false;
        if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;

        int altVk = vk switch
        {
            0x60 => 0x2D, // Num 0 <-> Insert
            0x61 => 0x23, // Num 1 <-> End
            0x62 => 0x28, // Num 2 <-> Down
            0x63 => 0x22, // Num 3 <-> PageDown
            0x64 => 0x25, // Num 4 <-> Left
            0x65 => 0x0C, // Num 5 <-> Clear
            0x66 => 0x27, // Num 6 <-> Right
            0x67 => 0x24, // Num 7 <-> Home
            0x68 => 0x26, // Num 8 <-> Up
            0x69 => 0x21, // Num 9 <-> PageUp
            0x6E => 0x2E, // Num . <-> Delete
            _ => 0
        };

        return altVk != 0 && (GetAsyncKeyState(altVk) & 0x8000) != 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_threadId != 0)
        {
            PostThreadMessageW(_threadId, WM_QUIT, nint.Zero, nint.Zero);
        }

        _thread?.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public nint hDevice;
        public nint wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUT
    {
        public RAWINPUTHEADER header;
        public RAWKEYBOARD keyboard;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint hRawInput, uint uiCommand, nint pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
