using System.Windows;
using System.Windows.Documents;
using RichTextBox = System.Windows.Controls.RichTextBox;

namespace WTG0.SelectionProbe.UI;

public sealed class TranslationTextView : RichTextBox
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text),
        typeof(string), typeof(TranslationTextView), new PropertyMetadata("", UpdateDocument));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public TranslationTextView()
    {
        IsReadOnly = true;
        IsUndoEnabled = false;
        Document.PagePadding = new Thickness(0);
    }

    private static void UpdateDocument(DependencyObject target, DependencyPropertyChangedEventArgs change)
    {
        var view = (TranslationTextView)target;
        view.Document.Blocks.Clear();
        var paragraph = new Paragraph(new Run((string)change.NewValue))
        {
            Margin = new Thickness(0),
            LineHeight = view.FontSize * 1.6,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };
        view.Document.Blocks.Add(paragraph);
        view.ScrollToHome();
    }
}
