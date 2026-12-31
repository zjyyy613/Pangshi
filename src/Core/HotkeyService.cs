using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace WTG0.SelectionProbe.Core;

public readonly record struct HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    public static readonly HotkeyGesture AltQ = new(ModifierKeys.Alt, Key.Q);
    public static readonly HotkeyGesture F8 = new(ModifierKeys.None, Key.F8);
    public static readonly HotkeyGesture CtrlAltT = new(ModifierKeys.Control | ModifierKeys.Alt, Key.T);
    public static IReadOnlyList<HotkeyGesture> Presets { get; } = [AltQ, F8, CtrlAltT];

    public override string ToString() =>
        (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
        (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
        (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
        (Key is >= Key.D0 and <= Key.D9 ? ((int)Key - (int)Key.D0).ToString() : Key.ToString());

    public static bool TryParse(string text, out HotkeyGesture gesture)
    {
        gesture = default;
        string[] parts = text.Trim().ToUpperInvariant().Replace("ALTQ", "ALT+Q")
            .Replace("CTRLALTT", "CTRL+ALT+T").Split('+', StringSplitOptions.TrimEntries);
        ModifierKeys modifiers = ModifierKeys.None;
        foreach (string part in parts[..^1])
        {
            var modifier = part switch
            {
                "ALT" => ModifierKeys.Alt,
                "CTRL" or "CONTROL" => ModifierKeys.Control,
                "SHIFT" => ModifierKeys.Shift,
                _ => ModifierKeys.None
            };
            if (modifier == ModifierKeys.None || modifiers.HasFlag(modifier)) return false;
            modifiers |= modifier;
        }
        string keyText = parts[^1];
        if (keyText is [>= '0' and <= '9']) keyText = "D" + keyText;
        if (!Enum.TryParse(keyText, true, out Key key)) return false;
        var parsed = new HotkeyGesture(modifiers, key);
        if (!parsed.IsValid || !string.Equals(keyText, key.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
        gesture = parsed;
        return true;
    }

    internal bool IsValid =>
        (Modifiers & ~(ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Shift)) == 0 &&
        (Key is >= Key.F1 and <= Key.F11 or >= Key.F13 and <= Key.F24 ||
         Modifiers != ModifierKeys.None && Key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9);
}

/// <summary>Owns the process-wide, message-only Win32 hotkey window.</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const int AlreadyRegistered = 1409;
    private const int NotRegistered = 1419;
    private const int SelectionId = 0xB11;
    private const int CaptureId = 0xB12;
    private const int RewriteId = 0xB13;
    private const string WindowName = "ReadingLab-HotkeySink";
    private static readonly IntPtr MessageOnlyParent = new(-3); // HWND_MESSAGE
    private static readonly int ActivateMessage = RegisterWindowMessage("ReadingLab.ReadingLabProfile.Activate");

    private HwndSource? _messageWindow;
    public Registration Selection { get; }
    public Registration Capture { get; }
    public Registration Rewrite { get; }
    public bool DispatchSuspended { get; set; }
    public event Action? ActivationRequested;

    public HotkeyService()
    {
        Selection = new(this, SelectionId);
        Capture = new(this, CaptureId);
        Rewrite = new(this, RewriteId);
    }

    public void Start()
    {
        if (_messageWindow is not null) throw new InvalidOperationException("Hotkey window already exists.");
        _messageWindow = new HwndSource(new HwndSourceParameters(WindowName)
        {
            ParentWindow = MessageOnlyParent,
            WindowStyle = 0,
            Width = 0,
            Height = 0
        });
        _messageWindow.AddHook(WindowProc);
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr id, IntPtr flags, ref bool handled)
    {
        if (ActivateMessage != 0 && message == ActivateMessage)
        {
            handled = true;
            ActivationRequested?.Invoke();
            return new IntPtr(1);
        }
        if (message != WmHotkey) return IntPtr.Zero;
        var registration = id.ToInt32() switch
        {
            SelectionId => Selection,
            CaptureId => Capture,
            RewriteId => Rewrite,
            _ => null
        };
        if (registration is null) return IntPtr.Zero;
        handled = true;
        if (!DispatchSuspended) registration.Dispatch(unchecked((uint)flags.ToInt64()));
        return IntPtr.Zero;
    }

    internal static bool NotifyExistingInstance()
    {
        if (ActivateMessage == 0) return false;
        var wait = Stopwatch.StartNew();
        do
        {
            IntPtr window = FindWindowEx(MessageOnlyParent, IntPtr.Zero, null, WindowName);
            if (window != IntPtr.Zero)
            {
                // Pass the launcher's foreground right on when Windows grants it.
                GetWindowThreadProcessId(window, out uint process);
                if (process != 0) AllowSetForegroundWindow(process);
                const uint abortIfHung = 2;
                return SendMessageTimeout(window, ActivateMessage, IntPtr.Zero, IntPtr.Zero, abortIfHung, 500,
                    out var result) != IntPtr.Zero && result == new IntPtr(1);
            }
            Thread.Sleep(25);
        } while (wait.ElapsedMilliseconds < 1200);
        return false;
    }

    public void Dispose()
    {
        if (_messageWindow is null) return;
        DispatchSuspended = true;
        Selection.TryDeactivate(out _);
        Capture.TryDeactivate(out _);
        Rewrite.TryDeactivate(out _);
        _messageWindow.Dispose();
        _messageWindow = null;
    }

    public sealed class Registration
    {
        private readonly HotkeyService _owner;
        private readonly int _id;
        public HotkeyGesture? ActiveGesture { get; private set; }
        public event Action? Triggered;

        internal Registration(HotkeyService owner, int id)
        {
            _owner = owner;
            _id = id;
        }

        private IntPtr Handle => _owner._messageWindow?.Handle ?? throw new InvalidOperationException("Start the hotkey window first.");

        public bool TryDeactivate(out string error)
        {
            error = "";
            if (ActiveGesture is null) return true;
            if (!UnregisterHotKey(Handle, _id) && Marshal.GetLastWin32Error() != NotRegistered)
            {
                error = "暂时无法释放当前快捷键，请重试。";
                return false;
            }
            ActiveGesture = null;
            return true;
        }

        public bool TrySet(HotkeyGesture gesture, out string error)
        {
            if (!gesture.IsValid) { error = "这组按键不能用作快捷键。"; return false; }
            var previous = ActiveGesture;
            if (!TryDeactivate(out error)) return false;
            if (TryRegister(gesture, out error)) return true;
            if (previous is { } old && !TryRegister(old, out _))
                error += "原快捷键也未能恢复，请重新设置。";
            return false;
        }

        private bool TryRegister(HotkeyGesture gesture, out string error)
        {
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(gesture.Key);
            if (RegisterHotKey(Handle, _id, (uint)gesture.Modifiers | ModNoRepeat, vk))
            {
                ActiveGesture = gesture;
                error = "";
                return true;
            }
            error = Marshal.GetLastWin32Error() == AlreadyRegistered
                ? "该快捷键已被其他程序占用，请换一组组合键。"
                : "暂时无法注册该快捷键，请换一组组合键。";
            return false;
        }

        internal void Dispatch(uint combination)
        {
            if (ActiveGesture is { } gesture &&
                (combination & 0xffff & ~ModNoRepeat) == (uint)gesture.Modifiers &&
                (combination >> 16) == (uint)KeyInterop.VirtualKeyFromKey(gesture.Key))
                Triggered?.Invoke();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string windowName);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr messageResult);
}
