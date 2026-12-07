using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace LampaBox.App.Controls;

/// <summary>
/// Hosts a child Win32 HWND inside WPF so mpv.exe can render video directly inside MainWindow via --wid.
/// </summary>
internal sealed class EmbeddedMpvHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;

    private nint _hwndHost;

    public nint HostHandle => _hwndHost;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwndHost = CreateWindowEx(
            0,
            "Static",
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN,
            0, 0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            nint.Zero,
            nint.Zero,
            nint.Zero);

        return new HandleRef(this, _hwndHost);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != nint.Zero)
        {
            DestroyWindow(hwnd.Handle);
            _hwndHost = nint.Zero;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle,
        string lpszClassName,
        string lpszWindowName,
        int style,
        int x,
        int y,
        int width,
        int height,
        nint hwndParent,
        nint hMenu,
        nint hInst,
        nint pvParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);
}
