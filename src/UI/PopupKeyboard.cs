using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WTG0.SelectionProbe.UI;

internal sealed class PopupKeyboard(Dispatcher dispatcher) : IDisposable
{
    private delegate IntPtr KeyboardHook(int code, IntPtr message, IntPtr data);
    private KeyboardHook? _callback;
    private IntPtr _hook;
    private int _handledKey;
    private Action? _escapeOnRelease;

    public void Attach(Func<int, bool, Action?> resolve)
    {
        if (_hook != IntPtr.Zero) return;
        _callback = (code, message, data) =>
        {
            if (code >= 0)
            {
                int key = Marshal.ReadInt32(data);
                long kind = message.ToInt64();
                if (kind is 0x101 or 0x105 && _handledKey == key)
                {
                    _handledKey = 0;
                    if (key == 0x1B && _escapeOnRelease is { } close)
                    {
                        _escapeOnRelease = null;
                        Dispatch(close);
                    }
                    return new IntPtr(1);
                }
                if (kind == 0x100 && !Pressed(0x12) && !Pressed(0x10) && !Pressed(0x5B) && !Pressed(0x5C))
                {
                    if (_handledKey == key) return new IntPtr(1);
                    if (resolve(key, Pressed(0x11)) is { } action)
                    {
                        _handledKey = key;
                        if (key == 0x1B) _escapeOnRelease = action;
                        else Dispatch(action);
                        return new IntPtr(1);
                    }
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        };
        _hook = SetWindowsHookEx(13, _callback, GetModuleHandle(null), 0);
    }

    private void Dispatch(Action action)
    {
        var owner = _hook;
        _ = dispatcher.InvokeAsync(() => { if (_hook == owner && owner != IntPtr.Zero) action(); });
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        if (UnhookWindowsHookEx(_hook)) _hook = IntPtr.Zero;
        _handledKey = 0;
        _escapeOnRelease = null;
    }

    private static bool Pressed(int virtualKey) => GetAsyncKeyState(virtualKey) < 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int hook, KeyboardHook callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
