using System.Runtime.InteropServices;
using System.Windows;

namespace WTG0.SelectionProbe.Core;

/// <summary>
/// Legacy snapshot fixture. Restore accepts an injected sink only; never write the desktop clipboard.
/// </summary>
public sealed class ClipboardBackup
{
    private readonly Dictionary<string, object> _formats = new(StringComparer.Ordinal);
    private readonly bool _wasEmpty;

    private ClipboardBackup(Dictionary<string, object> formats, bool wasEmpty)
    {
        _formats = formats;
        _wasEmpty = wasEmpty;
    }

    public static ClipboardBackup Capture()
    {
        var snapshot = Capture(() => System.Windows.Clipboard.GetDataObject());
        if (snapshot._wasEmpty && CountClipboardFormats() != 0)
            throw new InvalidOperationException("无法完整读取剪贴板，操作已停止。");
        return snapshot;
    }

    internal static ClipboardBackup Capture(Func<System.Windows.IDataObject?> readDataObject)
    {
        var saved = new Dictionary<string, object>(StringComparer.Ordinal);
        try
        {
            var data = readDataObject();
            if (data is null) return new ClipboardBackup(saved, true);
            foreach (string fmt in data.GetFormats(autoConvert: false))
            {
                if (fmt is "EnhancedMetafile" or "MetaFilePict" or "Object Descriptor" or "Link Source Descriptor")
                    throw new InvalidOperationException("剪贴板含无法还原的格式，操作已停止。");
                var value = data.GetData(fmt, autoConvert: false)
                    ?? throw new InvalidOperationException("剪贴板格式不可读，操作已停止。");
                saved[fmt] = value;
            }
            return new ClipboardBackup(saved, saved.Count == 0);
        }
        catch (Exception ex) when (ex is ExternalException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("无法备份剪贴板，操作已停止。", ex);
        }
    }

    public static uint CurrentSequenceNumber() => GetClipboardSequenceNumber();

    public void Release() => _formats.Clear();

    internal bool RestoreIfUnchanged(
        uint expectedSequence,
        Func<uint> getSequence,
        Action<System.Windows.IDataObject?> writeDataObject)
    {
        try { return TryRestore(writeDataObject, () => getSequence() == expectedSequence); }
        finally { Release(); }
    }

    internal void Restore(Action<System.Windows.IDataObject?> writeDataObject) =>
        TryRestore(writeDataObject, () => true);

    private bool TryRestore(Action<System.Windows.IDataObject?> writeDataObject, Func<bool> unchanged)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!unchanged() || (!_wasEmpty && _formats.Count == 0)) return false;
                var restored = new System.Windows.DataObject();
                foreach (var (fmt, val) in _formats)
                    restored.SetData(fmt, val, autoConvert: false);
                if (!unchanged()) return false;
                writeDataObject(_wasEmpty ? null : restored);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(25);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern int CountClipboardFormats();
}
