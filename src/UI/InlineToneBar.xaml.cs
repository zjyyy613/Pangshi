using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WTG0.SelectionProbe.Core;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace WTG0.SelectionProbe.UI;

public partial class InlineToneBar : Popup
{
    private readonly PopupKeyboard _keyboard;
    private readonly System.Windows.Threading.DispatcherTimer _focusWatch = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private InlineRewriteSession? _session;
    private CancellationTokenSource? _pending;
    private IntPtr _targetForeground;
    private RewriteTarget _target;
    internal Action<string> CopyResult { get; set; } = System.Windows.Clipboard.SetText;

    public InlineToneBar()
    {
        _keyboard = new PopupKeyboard(Dispatcher);
        InitializeComponent();
        _focusWatch.Tick += (_, _) => CheckTargetForeground();
        Opened += (_, _) =>
        {
            if (ToneSurface.Opacity > 0)
            {
                _keyboard.Attach(ResolveShortcut);
                if (_targetForeground != IntPtr.Zero) _focusWatch.Start();
            }
        };
        Closed += (_, _) =>
        {
            _focusWatch.Stop();
            if (!IsOpen) _keyboard.Dispose();
        };
    }

    private void CheckTargetForeground()
    {
        if (!IsOpen || _targetForeground == IntPtr.Zero) { _focusWatch.Stop(); return; }
        var current = SelectionReader.GetForegroundWindow();
        if (current != _targetForeground || _target != RewriteTarget.Current())
        {
            // Target window lost focus / user switched apps: safely end session without mutating the new window.
            Confirm();
        }
    }

    public InlineRewriteSession? ActiveSession => _session;

    public async Task StartAsync(InlineRewriteSession session, System.Drawing.Point anchorScreenPx, bool watchTarget = true)
    {
        Dismiss();
        _session = session;
        _target = watchTarget ? RewriteTarget.Current() : default;
        _targetForeground = _target.Window;
        UpdateToneVisuals(session.CurrentTone, usedAi: true, loading: true);
        PositionNearPoint(anchorScreenPx);
        IsOpen = true;
        await ApplyToneAsync(session.CurrentTone);
    }

    public async Task ApplyToneAsync(RewriteTone tone)
    {
        if (_session is null) return;
        if (_targetForeground != IntPtr.Zero && _target != RewriteTarget.Current()) { Dismiss(); return; }
        PreviewText.Text = "";
        CopyPreview.IsEnabled = false;
        _pending?.Cancel();
        using var cts = new CancellationTokenSource();
        _pending = cts;
        UpdateToneVisuals(tone, usedAi: _session.CurrentOutput?.UsedAi ?? true, loading: true);
        try
        {
            var output = await _session.RewriteAsync(tone, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_pending, cts)) return;
            UpdateToneVisuals(output.Tone, output.UsedAi, loading: false);
            if (_targetForeground != IntPtr.Zero && _target != RewriteTarget.Current()) { Dismiss(); return; }
            PreviewText.Text = output.Text;
            CopyPreview.IsEnabled = output.Text.Length > 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException)
        {
            if (!cts.IsCancellationRequested)
            {
                PreviewText.Text = ex is InvalidOperationException ? ex.Message : "无法生成预览，请重试。";
                ToneStatusText.Text = "Esc 关闭";
            }
        }
        finally
        {
            if (ReferenceEquals(_pending, cts)) _pending = null;
        }
    }

    public void Confirm()
    {
        _session?.Confirm();
        Dismiss();
    }

    public Task UndoAsync()
    {
        _session?.Undo();
        Dismiss();
        return Task.CompletedTask;
    }

    private void CopyPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || !CopyPreview.IsEnabled || PreviewText.Text.Length == 0) return;
        try
        {
            CopyResult(PreviewText.Text);
            ToneStatusText.Text = "已复制";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException or InvalidOperationException)
        {
            ToneStatusText.Text = "复制失败";
        }
    }

    public void Dismiss()
    {
        _focusWatch.Stop();
        _targetForeground = IntPtr.Zero;
        _pending?.Cancel();
        _pending = null;
        _session = null;
        PreviewText.Text = "";
        CopyPreview.IsEnabled = false;
        IsOpen = false;
        _keyboard.Dispose();
    }

    internal void SetPreviewState(RewriteTone tone, bool usedAi)
    {
        UpdateToneVisuals(tone, usedAi, loading: false);
    }

    private void PositionNearPoint(System.Drawing.Point pt)
    {
        var work = System.Windows.Forms.Screen.FromPoint(pt).WorkingArea;
        double dpi = VisualTreeHelper.GetDpi(ToneSurface).DpiScaleX;
        if (dpi <= 0) dpi = 1.0;
        double x = Math.Clamp((pt.X - 60) / dpi, work.Left / dpi + 8, Math.Max(work.Left / dpi + 8, work.Right / dpi - 480));
        double y = Math.Clamp((pt.Y + 18) / dpi, work.Top / dpi + 8, Math.Max(work.Top / dpi + 8, work.Bottom / dpi - 254));
        HorizontalOffset = x;
        VerticalOffset = y;
    }

    private void UpdateToneVisuals(RewriteTone active, bool usedAi, bool loading)
    {
        StylePill(ToneNaturalBtn, active == RewriteTone.Natural);
        StylePill(ToneAcademicBtn, active == RewriteTone.Academic);
        StylePill(ToneConciseBtn, active == RewriteTone.Concise);
        FallbackBadge.Visibility = !loading && !usedAi ? Visibility.Visible : Visibility.Collapsed;
        ToneStatusText.Text = loading
            ? $"生成中…"
            : usedAi ? "Tab 切换 · Esc 关闭" : "不区分语气 · Esc 关闭";
    }

    private void StylePill(System.Windows.Controls.Button btn, bool active)
    {
        if (active)
        {
            btn.Background = (Brush)FindResource("HeadingInk");
            btn.BorderBrush = Brushes.Transparent;
            btn.Foreground = Brushes.White;
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.BorderBrush = Brushes.Transparent;
            btn.Foreground = (Brush)FindResource("MutedInk");
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private Action? ResolveShortcut(int vk, bool control)
    {
        if (!IsOpen || control || (_targetForeground != IntPtr.Zero && _target != RewriteTarget.Current())) return null;
        return vk switch
        {
            0x09 => () => { if (_session is not null) _ = ApplyToneAsync(InlineRewriteSession.NextTone(_session.CurrentTone)); }, // Tab
            0x0D => Confirm, // Enter
            0x1B => () => _ = UndoAsync(), // Esc
            _ => null
        };
    }

    private void ToneNatural_Click(object sender, RoutedEventArgs e) => _ = ApplyToneAsync(RewriteTone.Natural);
    private void ToneAcademic_Click(object sender, RoutedEventArgs e) => _ = ApplyToneAsync(RewriteTone.Academic);
    private void ToneConcise_Click(object sender, RoutedEventArgs e) => _ = ApplyToneAsync(RewriteTone.Concise);
}
