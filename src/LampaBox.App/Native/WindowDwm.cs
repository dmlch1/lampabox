using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LampaBox.App.Native;

/// <summary>
/// Applies native Windows 10/11 dark title bar, caption color, and border styling via DWM.
/// </summary>
internal static class WindowDwm
{
    private const int DWMWA_USE_IMMUTABLE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMUTABLE_DARK_MODE = 20;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    public static void ApplyDarkTitleBar(Window window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        void Apply()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == nint.Zero)
            {
                return;
            }

            var dark = 1;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMUTABLE_DARK_MODE, ref dark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMUTABLE_DARK_MODE_BEFORE_20H1, ref dark, sizeof(int));
            }

            // COLORREF is 0x00BBGGRR: #0D1119 -> 0x0019110D
            var captionColor = 0x0019110D;
            var textColor = 0x00F9F5F3;
            var borderColor = 0x0038271F;
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }

        if (new WindowInteropHelper(window).Handle != nint.Zero)
        {
            Apply();
        }
        else
        {
            window.SourceInitialized += (_, _) => Apply();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
