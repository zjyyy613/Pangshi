using System.Windows.Controls;
using WTG0.SelectionProbe.Core;
using TextBox = System.Windows.Controls.TextBox;

namespace WTG0.SelectionProbe.UI;

// A view of the shared buffer, never a second copy to be committed later.
internal sealed class NoteEditor : IDisposable
{
    private readonly LocalLibrary _library;
    private readonly TextBox _box;
    private readonly TextBlock _status;
    private readonly string _hint;
    private LibraryEntry? _entry;
    private string _baseline = "";
    private bool _updating;
    private string? _initialNote;

    internal NoteDraft? Shown { get; private set; }
    internal event Action<NoteDraft?>? Edited;

    internal NoteEditor(LocalLibrary library, TextBox box, TextBlock status)
    {
        _library = library;
        _box = box;
        _status = status;
        _hint = status.Text;
        _library.Drafts.Changed += Refresh;
        _library.FavoritesChanged += Refresh;
        box.TextChanged += OnInput;
    }

    internal void Bind(LibraryEntry? entry)
    {
        if (_entry != entry) _library.Drafts.Flush();
        _entry = entry;
        // An incoming article can have an attached note without a library record. Once a record
        // exists, even an intentionally cleared note takes precedence over that detached snapshot.
        _initialNote = entry?.UserNote is { Length: > 0 } note && !_library.HasRecord(entry.Original) ? note : null;
        Shown = null;
        Refresh();
    }

    private void Refresh()
    {
        var book = _library.Drafts;
        var previous = Shown;
        Shown = _entry is null ? null : book.Find(_entry.Original);
        _baseline = _entry is null ? "" : _library.SavedNote(_entry.Original);
        if (previous is not null || _initialNote is not null && _entry is not null && _library.HasRecord(_entry.Original))
            _initialNote = null;
        var d = Shown;
        bool blocked = d is not null && (d.Pending || book.Conflict(d));
        string text = d is { Pending: false } ? d.Text : _baseline.Length > 0 ? _baseline : _initialNote ?? "";
        _updating = true;
        try
        {
            _box.IsReadOnly = blocked;
            if (!string.Equals(_box.Text, text, StringComparison.Ordinal))
            {
                _box.Text = text;
            }
            _status.Text = d switch
            {
                null => previous is not null && previous.Text.Trim() == _baseline ? "已保存" : _hint,
                _ when book.Saving => "正在保存…",
                _ when blocked => book.Conflict(d) ? "正式眉批已变更 · 请核对草稿" : "有待恢复草稿",
                { WriteFailed: true } => "未保存 · 暂存失败",
                { SaveFailed: true } => "未保存 · 草稿已暂存",
                { Durable: false } => "正在暂存…",
                { ManualOnly: true, Kept: false } => "已恢复 · 请手动保存",
                _ => "草稿已暂存"
            };
        }
        finally { _updating = false; }
    }

    private void OnInput(object sender, TextChangedEventArgs e)
    {
        if (_updating || _entry is null) return;
        if (_box.IsReadOnly) { Refresh(); return; }
        _initialNote = null;
        var next = _library.Drafts.Edit(_entry, _box.Text, Shown, _baseline);
        if (!ReferenceEquals(next, Shown)) Refresh();
        Edited?.Invoke(Shown);
    }

    internal bool Save(bool saveIfMissing = true)
    {
        if (_entry is null) return false;
        var book = _library.Drafts;
        if (Shown is null && _initialNote is not null) book.Edit(_entry, _box.Text, null, _baseline);
        if (Shown is not { } current) return true;
        if (_box.IsReadOnly || !ReferenceEquals(book.Find(_entry.Original), current)) return false;
        return book.Save(current, saveIfMissing);
    }

    public void Dispose()
    {
        _box.TextChanged -= OnInput;
        _library.FavoritesChanged -= Refresh;
        _library.Drafts.Changed -= Refresh;
    }
}
