using System.Runtime.InteropServices;

namespace LampaBox.App.Native;

/// <summary>
/// Prevents Windows from turning off the display or entering sleep mode while video is playing.
/// </summary>
internal static class PowerManager
{
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;

    public static void SetKeepAwake(bool keepAwake)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var flags = keepAwake
            ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED
            : ES_CONTINUOUS;

        SetThreadExecutionState(flags);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
