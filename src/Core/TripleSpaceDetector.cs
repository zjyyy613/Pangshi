using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WTG0.SelectionProbe.Core;

/// <summary>
/// Optional triple-space detector. IME detection is best effort and depends on the target.
/// </summary>
public sealed class TripleSpaceDetector(Dispatcher dispatcher) : IDisposable
{
    private const int VkSpace = 0x20;
    private const long WindowMs = 650;

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);
    private LowLevelKeyboardProc? _callback;
    private IntPtr _hook;
    private bool _spaceHeld;
    private RewriteTarget _tapTarget;
    private int _spaceCount;
    private long _firstSpaceTick;

    public event Action? Triggered;

    public void SetEnabled(bool enabled)
    {
        if (enabled) Attach();
        else Dispose();
    }

    /// <summary>Pure state-machine entry point for deterministic unit tests.</summary>
    internal bool FeedKeyDown(int vkCode, long tickMs, bool imeComposing, bool hasModifiers = false)
    {
        if (hasModifiers || imeComposing || vkCode != VkSpace)
        {
            _spaceCount = 0;
            _firstSpaceTick = 0;
            return false;
        }
        if (_spaceCount == 0 || tickMs - _firstSpaceTick > WindowMs)
        {
            _spaceCount = 1;
            _firstSpaceTick = tickMs;
            return false;
        }
        _spaceCount++;
        if (_spaceCount >= 3)
        {
            _spaceCount = 0;
            _firstSpaceTick = 0;
            return true;
        }
        return false;
    }

    // Windows repeats key-down while a key is held. Count separate presses in one focused control.
    internal bool FeedKeyEvent(int vk, bool down, long tick, RewriteTarget target, bool composing, bool modifiers)
    {
        if (!down)
        {
            if (vk == VkSpace) _spaceHeld = false;
            return false;
        }
        bool repeat = vk == VkSpace && _spaceHeld;
        if (vk == VkSpace) _spaceHeld = true;
        if (target != _tapTarget)
        {
            _spaceCount = 0;
            _tapTarget = target;
        }
        return FeedKeyDown(vk, tick, composing, modifiers || repeat || target.Window == 0 || target.Focus == 0);
    }

    private void Attach()
    {
        if (_hook != IntPtr.Zero) return;
        _callback = (code, wParam, lParam) =>
        {
            if (code >= 0 && wParam.ToInt64() is 0x100 or 0x101 or 0x104 or 0x105)
            {
                int vk = Marshal.ReadInt32(lParam);
                bool down = wParam.ToInt64() is 0x100 or 0x104;
                bool spaceDown = down && vk == VkSpace;
                bool mods = spaceDown && (Pressed(0x11) || Pressed(0x12) || Pressed(0x10) || Pressed(0x5B) || Pressed(0x5C));
                var target = spaceDown ? RewriteTarget.Current() : default;
                bool composing = spaceDown && !mods && !_spaceHeld && IsImeComposing();
                if (FeedKeyEvent(vk, down, Environment.TickCount64, target, composing, mods))
                {
                    var owner = _hook;
                    _ = dispatcher.InvokeAsync(() =>
                    {
                        if (owner != IntPtr.Zero && _hook == owner && target == RewriteTarget.Current())
                            Triggered?.Invoke();
                    });
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        };
        _hook = SetWindowsHookEx(13, _callback, GetModuleHandle(null), 0);
    }

    public void Dispose()
    {
        _spaceHeld = false;
        _tapTarget = default;
        if (_hook != IntPtr.Zero && UnhookWindowsHookEx(_hook)) _hook = IntPtr.Zero;
        _spaceCount = 0;
        _firstSpaceTick = 0;
    }

    private static bool Pressed(int vk) => GetAsyncKeyState(vk) < 0;

    internal static bool IsImeComposing()
    {
        try
        {
            var info = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
            if (!GetGUIThreadInfo(0, ref info)) return false;
            IntPtr focus = info.hwndFocus != IntPtr.Zero ? info.hwndFocus : info.hwndActive;
            if (focus == IntPtr.Zero) return false;

            IntPtr himc = ImmGetContext(focus);
            if (himc != IntPtr.Zero)
            {
                try
                {
                    int compLen = ImmGetCompositionStringW(himc, 0x0008 /* GCS_COMPSTR */, IntPtr.Zero, 0);
                    if (compLen > 0) return true;
                    int readLen = ImmGetCompositionStringW(himc, 0x0001 /* GCS_COMPREADSTR */, IntPtr.Zero, 0);
                    if (readLen > 0) return true;
                }
                finally { ImmReleaseContext(focus, himc); }
            }
        }
        catch { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RectStruct rcCaret;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo lpgui);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hImc);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    private static extern int ImmGetCompositionStringW(IntPtr hImc, int dwIndex, IntPtr lpBuf, int dwBufLen);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int hook, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
