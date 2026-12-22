using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace RtxIptvPlayer.Mpv;

/// <summary>
/// Hosts a real native Win32 child HWND so libmpv can attach its own D3D11 swapchain directly,
/// enabling zero-copy d3d11va + d3d11vpp (NVIDIA RTX Video Super Resolution & RTX HDR).
/// </summary>
public sealed class MpvHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_ERASEBKGND = 0x0014;
    private const uint CS_DBLCLKS = 0x0008;

    private static readonly string WindowClassName = "RtxIptvPlayerMpvHostClass";
    private static bool _classRegistered;
    private static WndProcDelegate? _staticWndProc;

    private IntPtr _hwnd;

    public IntPtr VideoHwnd => _hwnd;

    public event Action? VideoDoubleClicked;
    public event Action? VideoClicked;
    public event Action? VideoMouseMoved;
    public event Action<IntPtr>? HandleReady;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static void EnsureClassRegistered()
    {
        if (_classRegistered) return;

        _staticWndProc = DefWindowProc;
        var hInstance = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = CS_DBLCLKS,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_staticWndProc),
            hInstance = hInstance,
            hCursor = LoadCursor(IntPtr.Zero, 32512), // IDC_ARROW
            hbrBackground = CreateSolidBrush(0x0014100E), // #0E1014 (BGR)
            lpszClassName = WindowClassName
        };

        RegisterClassEx(ref wc);
        _classRegistered = true;
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClassRegistered();

        var hInstance = GetModuleHandle(null);
        _hwnd = CreateWindowEx(
            0,
            WindowClassName,
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        HandleReady?.Invoke(_hwnd);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
            _hwnd = IntPtr.Zero;
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_LBUTTONDBLCLK:
                VideoDoubleClicked?.Invoke();
                handled = true;
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                VideoClicked?.Invoke();
                break;

            case WM_MOUSEMOVE:
                VideoMouseMoved?.Invoke();
                break;

            case WM_ERASEBKGND:
                // Prevent Win32 background erase flicker over the D3D11 swapchain during resizes/fullscreen
                handled = true;
                return new IntPtr(1);

            case WM_RBUTTONUP:
                break;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }
}
