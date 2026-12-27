using System.Runtime.InteropServices;

namespace ModularAudioRouter.Core.Plugins;

/// <summary>
/// Minimal Win32 top-level container window (HWND) for hosting embedded <c>clap.gui</c> ("win32") plugin editors
/// safely on Windows without requiring WinForms or WPF dependencies.
/// </summary>
internal sealed class Win32ClapWindow : IDisposable
{
    private const string WindowClassName = "GeminiMAR_ClapPluginHostWindow";
    private const uint WsOverlapped = 0x00000000;
    private const uint WsCaption = 0x00C00000;
    private const uint WsSysMenu = 0x00080000;
    private const uint WsMinimizeBox = 0x00020000;
    private const uint WsThickFrame = 0x00040000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WmClose = 0x0010;
    private const uint WmSize = 0x0005;
    private const int SwShow = 5;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint PmRemove = 0x0001;

    private static readonly object s_classLock = new();
    private static bool s_classRegistered;
    private static WndProcDelegate? s_wndProcPinned;
    private static readonly Dictionary<nint, Win32ClapWindow> s_windows = [];

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    public nint Hwnd { get; private set; }
    public bool CloseRequested { get; private set; }
    public Action<uint, uint>? OnResized { get; set; }

    public bool Create(string title, uint clientWidth, uint clientHeight, bool resizable)
    {
        if (!OperatingSystem.IsWindows()) return false;
        EnsureClassRegistered();

        uint style = WsOverlapped | WsCaption | WsSysMenu | WsMinimizeBox | WsClipChildren;
        if (resizable) style |= WsThickFrame;

        var rect = new Rect { Left = 0, Top = 0, Right = (int)Math.Clamp(clientWidth, 160u, 3840u), Bottom = (int)Math.Clamp(clientHeight, 120u, 2160u) };
        AdjustWindowRectEx(ref rect, style, false, 0);

        int winW = rect.Right - rect.Left;
        int winH = rect.Bottom - rect.Top;

        nint hwnd = CreateWindowExW(
            0,
            WindowClassName,
            title,
            style,
            unchecked((int)0x80000000), // CW_USEDEFAULT
            unchecked((int)0x80000000),
            winW,
            winH,
            0,
            0,
            GetModuleHandleW(null),
            0);

        if (hwnd == 0) return false;

        Hwnd = hwnd;
        CloseRequested = false;
        lock (s_classLock)
        {
            s_windows[hwnd] = this;
        }
        return true;
    }

    public void Show()
    {
        if (OperatingSystem.IsWindows() && Hwnd != 0)
        {
            ShowWindow(Hwnd, SwShow);
        }
    }

    public void SetClientSize(uint width, uint height)
    {
        if (!OperatingSystem.IsWindows() || Hwnd == 0) return;
        uint style = (uint)GetWindowLongPtrW(Hwnd, -16); // GWL_STYLE
        var rect = new Rect { Left = 0, Top = 0, Right = (int)Math.Clamp(width, 160u, 3840u), Bottom = (int)Math.Clamp(height, 120u, 2160u) };
        AdjustWindowRectEx(ref rect, style, false, 0);
        SetWindowPos(Hwnd, 0, 0, 0, rect.Right - rect.Left, rect.Bottom - rect.Top, SwpNoMove | SwpNoZOrder | SwpNoActivate);
    }

    public void PumpMessages()
    {
        if (!OperatingSystem.IsWindows() || Hwnd == 0) return;
        int guard = 0;
        while (guard++ < 32 && PeekMessageW(out Msg msg, Hwnd, 0, 0, PmRemove))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows() || Hwnd == 0) return;
        nint h = Hwnd;
        Hwnd = 0;
        lock (s_classLock)
        {
            s_windows.Remove(h);
        }
        try { DestroyWindow(h); } catch { }
    }

    private static void EnsureClassRegistered()
    {
        lock (s_classLock)
        {
            if (s_classRegistered) return;
            s_wndProcPinned = WndProc;
            var wc = new WndClassExW
            {
                CbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProcPinned),
                HInstance = GetModuleHandleW(null),
                LpszClassName = WindowClassName,
            };
            RegisterClassExW(ref wc);
            s_classRegistered = true;
        }
    }

    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        Win32ClapWindow? target;
        lock (s_classLock)
        {
            s_windows.TryGetValue(hwnd, out target);
        }

        if (target is not null)
        {
            if (msg == WmClose)
            {
                target.CloseRequested = true;
                return 0;
            }
            if (msg == WmSize)
            {
                uint w = (uint)((long)lParam & 0xFFFF);
                uint h = (uint)(((long)lParam >> 16) & 0xFFFF);
                if (w > 0 && h > 0) target.OnResized?.Invoke(w, h);
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
        public uint LPrivate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint CbSize;
        public uint Style;
        public nint LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public nint HInstance;
        public nint HIcon;
        public nint HCursor;
        public nint HbrBackground;
        public string? LpszMenuName;
        public string LpszClassName;
        public nint HIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectEx(ref Rect lpRect, uint dwStyle, bool bMenu, uint dwExStyle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);
}
