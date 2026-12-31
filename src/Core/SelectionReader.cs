using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows;

namespace WTG0.SelectionProbe.Core;

public sealed record SelectionResult(string Code, string Status, string Text, long ElapsedMilliseconds,
    Rect? Bounds = null, string? Context = null);

/// <summary>
/// Read the active UIA selection only. Never inject input or touch the clipboard.
/// Execute UIA reads on a non-UI thread because some UI Automation providers may block.
/// </summary>
public static class SelectionReader
{
    private const int MaxChars = 5000;
    private const int MaxDepth = 5;

    // Debug info is displayed only in the local probe UI; no file or network logging.
    // Never include control Name, text or window title in diagnostic metadata.
    private static string DescribeSource(AutomationElement.AutomationElementInformation current)
    {
        int processId = current.ProcessId;
        string process = $"PID {processId}";
        try
        {
            using var source = Process.GetProcessById(processId);
            process = source.ProcessName;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        return $"{process} / {current.ControlType?.ProgrammaticName ?? "未知控件"}";
    }

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    public static SelectionResult Read(IntPtr foreground)
    {
        var watch = Stopwatch.StartNew();
        string focus = "焦点来源未知";
        AutomationElement? initialFocus = null;
        SelectionResult Finish(string code, string status, string text = "", Rect? bounds = null, string? context = null)
        {
            if (foreground != GetForegroundWindow())
                return new("FOCUS_CHANGED", "读取期间前台窗口发生变化，请重新选取。", "", watch.ElapsedMilliseconds);
            if (code == "OK" && (initialFocus is null || AutomationElement.FocusedElement is not { } latest ||
                !Automation.Compare(initialFocus, latest)))
                return new("FOCUS_CHANGED", "焦点已变化，请重新选取。", "", watch.ElapsedMilliseconds);
            return new(code, $"{focus}；{status}", text, watch.ElapsedMilliseconds, bounds, context);
        }

        try
        {
            if (foreground == IntPtr.Zero)
                return Finish("NO_FOCUS", "没有前台窗口");
            if (foreground != GetForegroundWindow())
                return Finish("FOCUS_CHANGED", "读取前前台窗口已变化，请重新选取。");

            if (IsTargetWindowElevatedBlocked(foreground))
                return Finish("ELEVATED", "无法跨权限取词");
            var element = initialFocus = AutomationElement.FocusedElement;
            if (element is null) return Finish("NO_FOCUS", "没有检测到当前焦点控件");

            // Do not accept a provider belonging to another window, even in the same process.
            var root = AutomationElement.FromHandle(foreground);
            var ancestor = element;
            for (int i = 0; i < 64 && ancestor != null && !Automation.Compare(ancestor, root); i++)
                ancestor = TreeWalker.RawViewWalker.GetParent(ancestor);
            if (ancestor == null || !Automation.Compare(ancestor, root))
                return Finish("FOCUS_CHANGED", "无法确认选区所属窗口");

            bool anyTextPattern = false;
            var walker = TreeWalker.ControlViewWalker;
            for (int depth = 0; depth <= MaxDepth && element is not null; depth++)
            {
                var current = element.Current;
                if (depth == 0) focus = $"焦点 {DescribeSource(current)}";
                if (current.IsPassword)
                    return Finish("PROTECTED", $"检测到受保护字段（深度 {depth}）");
                if (current.ProcessId == Environment.ProcessId)
                    return Finish("SELF", "焦点位于探针，请回到来源应用后重试。");

                if (element.TryGetCurrentPattern(TextPattern.Pattern, out var value) && value is TextPattern pattern)
                {
                    anyTextPattern = true;
                    var ranges = pattern.GetSelection();
                    if (ranges is { Length: > 0 })
                    {
                        var combined = CombineSelection(ranges.Select(r => r.GetText(MaxChars + 1)));
                        if (combined is null)
                            return Finish("TOO_LONG", $"选区超过 {MaxChars} 个字符，请缩小范围。");
                        if (combined.Length > 0)
                        {
                            string source = depth == 0 ? "焦点控件" : DescribeSource(current);
                            Rect? bounds = null;
                            try
                            {
                                foreach (var range in ranges)
                                foreach (var rect in range.GetBoundingRectangles())
                                {
                                    if (rect.Width <= 0 || rect.Height <= 0 || rect.IsEmpty ||
                                        !double.IsFinite(rect.Right) || !double.IsFinite(rect.Bottom)) continue;
                                    bounds = bounds is Rect currentBounds ? Rect.Union(currentBounds, rect) : rect;
                                }
                            }
                            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
                            string? context = ranges.Length == 1 && EnglishLexicon.GetHeadword(combined) is not null
                                ? ReadContext(ranges[0], combined) : null;
                            return Finish("OK", $"TextPattern 来源 {source}，深度 {depth}，范围 {ranges.Length}，字符 {combined.Length}", combined, bounds, context);
                        }
                    }
                }
                if (anyTextPattern || Automation.Compare(element, root)) break;
                if (depth < MaxDepth) element = walker.GetParent(element);
            }
            return anyTextPattern
                ? Finish("EMPTY_SELECTION", "TextPattern 未返回非空选区")
                : Finish("NO_TEXT_PATTERN", "焦点及所检查的父控件均未提供 TextPattern");
        }
        catch (ElementNotAvailableException)
        {
            return Finish("ELEMENT_GONE", "焦点控件已失效，请重新选取。");
        }
        catch (Exception ex)
        {
            // Deliberately do not persist source text, focus metadata or exception stack traces.
            return Finish("ERROR", $"读取失败：{ex.GetType().Name} (0x{ex.HResult:X8})");
        }
    }

    // A MaxChars + 1 prefix signals possible truncation, even when Trim would hide it.
    internal static string? CombineSelection(IEnumerable<string> segments)
    {
        var text = new System.Text.StringBuilder();
        foreach (var segment in segments)
        {
            if (segment.Length > MaxChars) return null;
            if (string.IsNullOrWhiteSpace(segment)) continue;
            if (text.Length > 0) text.Append('\n');
            if (segment.Length > MaxChars - text.Length) return null;
            text.Append(segment);
        }
        return text.ToString().Trim();
    }

    private static string? ReadContext(TextPatternRange selection, string word)
    {
        try
        {
            var paragraph = selection.Clone();
            paragraph.ExpandToEnclosingUnit(TextUnit.Paragraph);
            var before = paragraph.Clone();
            before.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.Start);
            int offset = before.GetText(481).Length;
            var text = paragraph.GetText(481);
            return offset + word.Length <= text.Length &&
                text.AsSpan(offset, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase)
                ? TextCleanup.SentenceAt(text, offset, word.Length) : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or NotSupportedException)
        {
            return null;
        }
    }


    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12; // Alt
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInfoClass = 20;

    // Callback-only replay of the former protocol for RQ-01 and Smoke fixtures.
    // No desktop input implementation is supplied or registered by the app.
    internal static async Task<SelectionResult?> TryReadViaClipboardCoreAsync(
        IntPtr foreground,
        Func<IntPtr, bool> isElevatedBlocked,
        Func<IntPtr> getForeground,
        Func<Task> waitModifiersRelease,
        Func<Func<object?>, object?> runOnSta,
        Func<uint> getClipboardSeq,
        Func<ClipboardBackup> captureBackup,
        Action sendCtrlC,
        Func<string> readClipboardText,
        Action<ClipboardBackup>? restoreBackup = null,
        int pollIntervalMs = 15,
        int maxWaitMs = 220, Func<bool>? ownsCopy = null)
    {
        if (foreground == IntPtr.Zero) return null;
        var watch = Stopwatch.StartNew();

        if (isElevatedBlocked(foreground))
            return new SelectionResult("ELEVATED", "目标应用以管理员权限运行，系统安全机制阻断了跨权限取词。", "", watch.ElapsedMilliseconds);

        if (getForeground() != foreground)
            return new SelectionResult("FOCUS_CHANGED", "读取期间前台窗口发生变化，请重新选取。", "", watch.ElapsedMilliseconds);

        await waitModifiersRelease().ConfigureAwait(false);

        if (getForeground() != foreground)
            return new SelectionResult("FOCUS_CHANGED", "读取期间前台窗口发生变化，请重新选取。", "", watch.ElapsedMilliseconds);

        uint seqBefore = getClipboardSeq();
        if (seqBefore == 0) return null;
        var backup = (ClipboardBackup)runOnSta(() => captureBackup())!;
        uint expectedSeq = 0;
        try
        {
            if (getClipboardSeq() != seqBefore || getForeground() != foreground) return null;
            sendCtrlC();

            int waited = 0;
            bool changed = false;
            while (waited < maxWaitMs)
            {
                await Task.Delay(pollIntervalMs).ConfigureAwait(false);
                waited += pollIntervalMs;
                uint seqNow = getClipboardSeq();
                if (seqNow == 0) return null;
                if (seqNow != seqBefore)
                {
                    // A jump is ambiguous even in the deterministic single-write fixture.
                    // A single increment cannot certify provenance on Windows either.
                    if (seqNow != unchecked(seqBefore + 1)) return null;
                    if (ownsCopy is not null && !ownsCopy()) return null;
                    changed = true;
                    expectedSeq = seqNow;
                    break;
                }
            }

            if (!changed || getForeground() != foreground || getClipboardSeq() != expectedSeq) return null;

            string text = ((string?)runOnSta(() => readClipboardText()) ?? "").Trim();
            if (getClipboardSeq() != expectedSeq || getForeground() != foreground) return null;
            if (text.Length == 0) return null;
            if (text.Length > MaxChars)
                return new SelectionResult("TOO_LONG", $"选区超过限制（{MaxChars} 字符），请缩小范围", "", watch.ElapsedMilliseconds);

            return new SelectionResult("OK", $"测试复制样本，字符 {text.Length}", text, watch.ElapsedMilliseconds);
        }
        finally
        {
            runOnSta(() =>
            {
                if (expectedSeq == 0) backup.Release();
                else if (restoreBackup is not null)
                {
                    if (getClipboardSeq() == expectedSeq) restoreBackup(backup);
                    else backup.Release();
                }
                else
                {
                    backup.Release();
                }
                return null;
            });
        }
    }

    internal static async Task WaitModifiersReleaseAsync()
    {
        int waited = 0;
        while (waited < 220 && AnyHotkeyModifierDown())
        {
            await Task.Delay(15).ConfigureAwait(false);
            waited += 15;
        }
        if (AnyHotkeyModifierDown()) throw new InvalidOperationException("请松开快捷键后重试。");
    }

    private static bool AnyHotkeyModifierDown() =>
        (GetAsyncKeyState(VkControl) & 0x8000) != 0 ||
        (GetAsyncKeyState(VkMenu) & 0x8000) != 0 ||
        (GetAsyncKeyState(VkShift) & 0x8000) != 0 ||
        (GetAsyncKeyState(VkLWin) & 0x8000) != 0 ||
        (GetAsyncKeyState(VkRWin) & 0x8000) != 0;

    internal static bool IsTargetWindowElevatedBlocked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (IsCurrentProcessElevated()) return false;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == IntPtr.Zero)
            return Marshal.GetLastWin32Error() == 5; // ERROR_ACCESS_DENIED (likely elevated / protected)

        try
        {
            if (!OpenProcessToken(hProc, TokenQuery, out IntPtr hToken))
                return Marshal.GetLastWin32Error() == 5;
            try
            {
                return IsTokenElevated(hToken);
            }
            finally { CloseHandle(hToken); }
        }
        finally { CloseHandle(hProc); }
    }

    private static bool IsCurrentProcessElevated()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out IntPtr hToken)) return false;
        try { return IsTokenElevated(hToken); }
        finally { CloseHandle(hToken); }
    }

    private static bool IsTokenElevated(IntPtr hToken)
    {
        int size = Marshal.SizeOf<int>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(hToken, TokenElevationInfoClass, buffer, size, out _))
                return false;
            return Marshal.ReadInt32(buffer) != 0;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInfoClass, IntPtr tokenInfo, int length, out int returnLength);
}
