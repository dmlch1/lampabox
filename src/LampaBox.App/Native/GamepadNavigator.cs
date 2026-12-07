using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace LampaBox.App.Native;

/// <summary>
/// Polls XInput controllers when LampaBox is active and translates buttons/sticks into keyboard navigation.
/// </summary>
internal sealed class GamepadNavigator : IDisposable
{
    private static readonly TimeSpan ActivePollInterval = TimeSpan.FromMilliseconds(55);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(1500);

    private readonly Window _owner;
    private readonly DispatcherTimer _timer;
    private ushort _previousButtons;
    private DateTime _nextStickRepeatUtc = DateTime.MinValue;
    private bool _xinputUnavailable;

    public GamepadNavigator(Window owner)
    {
        _owner = owner;
        _timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = IdlePollInterval
        };
        _timer.Tick += Timer_Tick;
    }

    public bool IsEnabled { get; set; }

    public void Start()
    {
        if (OperatingSystem.IsWindows())
        {
            _timer.Start();
        }
    }

    public void Stop()
    {
        _timer.Stop();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (!IsEnabled ||
            _xinputUnavailable ||
            !_owner.IsVisible ||
            _owner.WindowState == WindowState.Minimized ||
            !_owner.IsActive)
        {
            _previousButtons = 0;
            SetPollInterval(IdlePollInterval);
            return;
        }

        try
        {
            if (XInputGetState(0, out var state) != 0)
            {
                _previousButtons = 0;
                SetPollInterval(IdlePollInterval);
                return;
            }

            SetPollInterval(ActivePollInterval);

            var buttons = state.Gamepad.wButtons;
            var pressed = (ushort)(buttons & ~_previousButtons);
            _previousButtons = buttons;

            if ((pressed & XINPUT_GAMEPAD_DPAD_UP) != 0) SendKey(VK_UP);
            if ((pressed & XINPUT_GAMEPAD_DPAD_DOWN) != 0) SendKey(VK_DOWN);
            if ((pressed & XINPUT_GAMEPAD_DPAD_LEFT) != 0) SendKey(VK_LEFT);
            if ((pressed & XINPUT_GAMEPAD_DPAD_RIGHT) != 0) SendKey(VK_RIGHT);
            if ((pressed & XINPUT_GAMEPAD_A) != 0) SendKey(VK_RETURN);
            if ((pressed & XINPUT_GAMEPAD_B) != 0) SendKey(VK_ESCAPE);
            if ((pressed & XINPUT_GAMEPAD_X) != 0) SendKey(VK_SPACE);
            if ((pressed & XINPUT_GAMEPAD_Y) != 0) SendKey(VK_F11);
            if ((pressed & XINPUT_GAMEPAD_LEFT_SHOULDER) != 0) SendKey(VK_PRIOR);
            if ((pressed & XINPUT_GAMEPAD_RIGHT_SHOULDER) != 0) SendKey(VK_NEXT);

            var now = DateTime.UtcNow;
            if (now >= _nextStickRepeatUtc)
            {
                const short deadzone = 16000;
                var moved = false;
                if (state.Gamepad.sThumbLX < -deadzone) { SendKey(VK_LEFT); moved = true; }
                else if (state.Gamepad.sThumbLX > deadzone) { SendKey(VK_RIGHT); moved = true; }

                if (state.Gamepad.sThumbLY > deadzone) { SendKey(VK_UP); moved = true; }
                else if (state.Gamepad.sThumbLY < -deadzone) { SendKey(VK_DOWN); moved = true; }

                if (moved)
                {
                    _nextStickRepeatUtc = now.AddMilliseconds(180);
                }
            }
        }
        catch (DllNotFoundException)
        {
            _xinputUnavailable = true;
            _timer.Stop();
        }
        catch
        {
            // Ignore transient controller read errors
        }
    }

    private void SetPollInterval(TimeSpan interval)
    {
        if (_timer.Interval != interval)
        {
            _timer.Interval = interval;
        }
    }

    private static void SendKey(ushort vk)
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk } }
        };
        inputs[1] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP } }
        };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        _timer.Stop();
    }

    private const ushort XINPUT_GAMEPAD_DPAD_UP = 0x0001;
    private const ushort XINPUT_GAMEPAD_DPAD_DOWN = 0x0002;
    private const ushort XINPUT_GAMEPAD_DPAD_LEFT = 0x0004;
    private const ushort XINPUT_GAMEPAD_DPAD_RIGHT = 0x0008;
    private const ushort XINPUT_GAMEPAD_LEFT_SHOULDER = 0x0100;
    private const ushort XINPUT_GAMEPAD_RIGHT_SHOULDER = 0x0200;
    private const ushort XINPUT_GAMEPAD_A = 0x1000;
    private const ushort XINPUT_GAMEPAD_B = 0x2000;
    private const ushort XINPUT_GAMEPAD_X = 0x4000;
    private const ushort XINPUT_GAMEPAD_Y = 0x8000;

    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_SPACE = 0x20;
    private const ushort VK_PRIOR = 0x21;
    private const ushort VK_NEXT = 0x22;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_UP = 0x26;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_DOWN = 0x28;
    private const ushort VK_F11 = 0x7A;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("xinput1_4.dll")]
    private static extern int XInputGetState(int dwUserIndex, out XINPUT_STATE pState);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamR;
    }
}
