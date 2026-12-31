namespace WTG0.SelectionProbe.Core;

/// <summary>
/// Isolates synchronous UIA reads per foreground window handle so an unresponsive window
/// cannot exhaust global concurrency slots and lock out healthy windows.
/// </summary>
public sealed class SelectionReadCoordinator
{
    private readonly Func<IntPtr, SelectionResult> _reader;
    private readonly Func<IntPtr, Task<SelectionResult?>>? _clipboardFallback;
    private readonly TimeSpan _timeout;
    private readonly int _maxGlobalPending;
    private readonly object _gate = new();
    private readonly Dictionary<IntPtr, Task<SelectionResult>> _pendingByWindow = new();
    private readonly List<Task<SelectionResult>> _allPending = [];

    internal SelectionReadCoordinator(
        Func<IntPtr, SelectionResult> reader,
        TimeSpan? timeout = null,
        int maxGlobalPending = 8,
        Func<IntPtr, Task<SelectionResult?>>? clipboardFallback = null)
    {
        _reader = reader;
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
        _maxGlobalPending = Math.Max(2, maxGlobalPending);
        _clipboardFallback = clipboardFallback;
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                PruneLocked();
                return _allPending.Count;
            }
        }
    }

    public async Task<SelectionResult> ReadAsync(IntPtr foreground)
    {
        Task<SelectionResult> readTask;
        lock (_gate)
        {
            PruneLocked();

            if (_pendingByWindow.TryGetValue(foreground, out var existing) && !existing.IsCompleted)
            {
                return new("TIMEOUT", "该窗口仍在等待 UI Automation 响应，可使用复制翻译。", "", 0);
            }

            if (_allPending.Count >= _maxGlobalPending)
            {
                return new("TIMEOUT", "多个窗口未响应 UI Automation，请稍候或使用复制翻译。", "", 0);
            }

            readTask = Task.Run(() => _reader(foreground));
            _pendingByWindow[foreground] = readTask;
            _allPending.Add(readTask);
        }

        using var cts = new CancellationTokenSource();
        var finished = await Task.WhenAny(readTask, Task.Delay(_timeout, cts.Token)).ConfigureAwait(false);
        SelectionResult primary;
        if (finished != readTask)
        {
            // Observe late faults so timed-out synchronous UIA threads never trigger UnobservedTaskException.
            _ = readTask.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            primary = new("TIMEOUT", $"等待 UI Automation 超过 {(int)_timeout.TotalSeconds} 秒", "", (long)_timeout.TotalMilliseconds);
        }
        else
        {
            cts.Cancel();
            lock (_gate) { PruneLocked(); }
            primary = await readTask.ConfigureAwait(false);
        }

        // Optional injected provider for compatibility tests. Desktop queries use UIA only.
        if (_clipboardFallback is not null &&
            primary.Code is "EMPTY_SELECTION" or "NO_TEXT_PATTERN" or "NO_FOCUS" or "TIMEOUT")
        {
            try
            {
                var fallback = await _clipboardFallback(foreground).ConfigureAwait(false);
                if (fallback is not null) return fallback;
            }
            catch
            {
                // Fall back to primary Tier-1 diagnostic result if clipboard fallback throws unexpectedly.
            }
        }

        return primary;
    }

    private void PruneLocked()
    {
        _allPending.RemoveAll(static task => task.IsCompleted);
        List<IntPtr>? completed = null;
        foreach (var pair in _pendingByWindow)
        {
            if (!pair.Value.IsCompleted) continue;
            completed ??= [];
            completed.Add(pair.Key);
        }
        if (completed is null) return;
        foreach (var key in completed) _pendingByWindow.Remove(key);
    }
}
