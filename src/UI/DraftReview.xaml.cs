using System.Windows;
using WTG0.SelectionProbe.Core;

namespace WTG0.SelectionProbe.UI;

internal partial class DraftReview : Window
{
    private readonly LocalLibrary _library;
    private readonly bool _closing;
    private NoteDraft _shown;
    private string _saved = "";

    internal DraftReview(LocalLibrary library, NoteDraft item, bool closing = false, bool single = false)
    {
        _library = library;
        _shown = item;
        _closing = closing;
        InitializeComponent();
        Entries.ItemsSource = closing || single ? new[] { item } : library.Drafts.Items.OrderByDescending(d => d.Edited).ToArray();
        Entries.IsEnabled = !closing && !single;
        Keep.Visibility = closing ? Visibility.Visible : Visibility.Collapsed;
        Entries.SelectedItem = item;
        Topmost = library.PinWindow;
    }

    internal LibraryEntry? Restored { get; private set; }

    private void SelectDraft(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (Entries.SelectedItem is not NoteDraft d) return;
        _shown = d;
        _saved = _library.SavedNote(d.Entry.Original);
        var conflict = _library.Drafts.Conflict(d);
        Prompt.Text = conflict ? "正式眉批已变更，请核对两份内容。" :
            _closing ? "还有未保存的眉批，关闭前如何处理？" : "恢复到编辑框，手动保存后才会更新正式眉批。";
        Accept.Content = _closing ? "保存" : "恢复到编辑框";
        Accept.IsEnabled = !_closing || !conflict && !d.Pending;
        Saved.Text = _saved.Length == 0 ? "（暂无正式眉批）" : _saved;
        Preview.Text = d.Text;
        Stamp.Text = (d.Text.Trim().Length == 0 ? "草稿 · 清空眉批" : "草稿") +
            $" · {d.Edited.LocalDateTime:yyyy/MM/dd HH:mm}" + (d.Durable ? "" : " · 尚未写入磁盘");
        DiscardButton.Content = "放弃修改";
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        var book = _library.Drafts;
        if (_saved != _library.SavedNote(_shown.Entry.Original) ||
            !(_closing ? book.Save(_shown) : book.Restore(_shown, _saved)))
        {
            Prompt.Text = "未完成保存或内容已变化，请保留草稿后重新核对。";
            return;
        }
        if (!_closing) Restored = _shown.Entry;
        DialogResult = true;
    }

    private void Keep_Click(object sender, RoutedEventArgs e)
    {
        if (_library.Drafts.Keep(_shown)) DialogResult = true;
        else Prompt.Text = "暂存失败，请重试或取消关闭，内容仍在编辑器中。";
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (DiscardButton.Content as string != "确认放弃") { DiscardButton.Content = "确认放弃"; return; }
        if (_library.Drafts.Discard(_shown)) DialogResult = true;
        else Prompt.Text = "草稿未删除，请检查目录或重新打开核对。";
    }

    internal static bool CanClose(LocalLibrary library, Window? owner, params NoteDraft?[] drafts)
    {
        library.Drafts.Flush();
        foreach (var d in drafts.OfType<NoteDraft>().DistinctBy(x => x.Key))
        {
            if (!ReferenceEquals(d, library.Drafts.Find(d.Entry.Original)) || d.Kept && d.Durable && !d.WriteFailed) continue;
            var dialog = new DraftReview(library, d, closing: true);
            if (owner?.IsVisible == true) dialog.Owner = owner;
            else { dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen; dialog.Topmost = true; }
            if (dialog.ShowDialog() != true) return false;
        }
        return true;
    }
}
