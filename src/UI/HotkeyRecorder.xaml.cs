using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WTG0.SelectionProbe.Core;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

namespace WTG0.SelectionProbe.UI;

public partial class HotkeyRecorder : Window
{
    private readonly HotkeyGesture _other;
    private readonly Func<HotkeyGesture, string?> _commit;
    private HotkeyGesture? _candidate;

    public HotkeyRecorder(Window? owner, string title, HotkeyGesture? current, HotkeyGesture other, Func<HotkeyGesture, string?> commit)
    {
        _other = other;
        _commit = commit;
        InitializeComponent();
        Title = title;
        if (owner is not null) { Owner = owner; ShowInTaskbar = false; }
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowCandidate(current, current is null ? "等待按键" : "当前设置。请按下新组合。", canCommit: false);
        Loaded += (_, _) => CaptureTarget.Focus();
    }

    internal static string[] Keycaps(string gesture) => gesture.Split('+', StringSplitOptions.TrimEntries)
        .SelectMany((key, index) => index == 0 ? new[] { key } : new[] { "+", key }).ToArray();

    internal static string? ValidateKey(Key key, ModifierKeys modifiers, out HotkeyGesture gesture)
    {
        gesture = new(modifiers, key);
        if (key == Key.F12) return "F12 由系统保留，请选择其他快捷键。";
        if (key is Key.Escape or Key.Enter or Key.Space or Key.Back)
            return $"{key} 用于常规操作，请使用字母、数字或功能键。";
        if ((modifiers & ModifierKeys.Windows) != 0) return "请使用 Ctrl、Alt 或 Shift 修饰键。";
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) return "最多同时使用两个修饰键。";
        if (modifiers == ModifierKeys.None && key is not (>= Key.F1 and <= Key.F11))
            return "请先按住 Ctrl、Alt 或 Shift，再按字母、数字或功能键。";
        return gesture.IsValid ? null : "这组按键不能用作快捷键。";
    }

    private void RecordKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab || Keyboard.FocusedElement is ButtonBase && key is Key.Enter or Key.Space) return;
        e.Handled = true;
        if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            DialogResult = false;
            return;
        }
        var error = ValidateKey(key, modifiers, out var gesture);
        if (error is not null) { ShowCandidate(null, error, false); return; }
        bool conflict = gesture == _other;
        ShowCandidate(gesture, conflict ? "已分配给阅读工作台的另一项操作，请换一组。" : "可以点击「确定」验证并保存。", !conflict);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast) return;
        var window = new WindowInteropHelper(this).Handle;
        const int cornerPreference = 33, borderColor = 34, captionColor = 35;
        const int roundSmall = 3;
        DwmSetWindowAttribute(window, cornerPreference, roundSmall, sizeof(int));
        SetFrameColor(borderColor, "Line");
        SetFrameColor(captionColor, "Shell");

        void SetFrameColor(int attribute, string resource)
        {
            var color = ((SolidColorBrush)FindResource(resource)).Color;
            int colorRef = color.R | color.G << 8 | color.B << 16;
            DwmSetWindowAttribute(window, attribute, in colorRef, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    private void ShowCandidate(HotkeyGesture? gesture, string feedback, bool canCommit)
    {
        _candidate = gesture;
        string caption = gesture?.ToString() ?? "等待按键";
        Preview.Tag = Keycaps(caption);
        AutomationProperties.SetName(Preview, caption);
        Feedback.Text = feedback;
        ConfirmButton.IsEnabled = canCommit;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ShowCandidate(null, "请按下新的快捷键。", false);
        CaptureTarget.Focus();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_candidate is not { } chosen || !ConfirmButton.IsEnabled) return;
        if (_commit(chosen) is { } error)
        {
            ShowCandidate(chosen, error, false);
            CaptureTarget.Focus();
        }
        else DialogResult = true;
    }
}
