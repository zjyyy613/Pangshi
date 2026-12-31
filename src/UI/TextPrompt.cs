using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace WTG0.SelectionProbe.UI;

internal static class TextPrompt
{
    public static string? Show(Window? owner, string title, string hint, string initial, Func<string, string?> validate)
    {
        var label = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap };
        var input = new TextBox { Text = initial, AcceptsReturn = false, FontSize = 15, Padding = new Thickness(1, 3, 1, 2) };
        AutomationProperties.SetName(input, title);
        var inputFrame = new Border
        {
            Child = input, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 10, 0, 10), Padding = new Thickness(8, 4, 8, 4)
        };
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var accept = new Button { Content = "确定", IsDefault = true, MinWidth = 60, Margin = new Thickness(0, 0, 8, 0) };
        buttons.Children.Add(accept);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 60 });
        var layout = new StackPanel { Margin = new Thickness(14) };
        layout.Children.Add(label);
        layout.Children.Add(inputFrame);
        layout.Children.Add(buttons);
        var window = new Window
        {
            Icon = App.WindowIcon,
            Title = title, Content = layout, Width = 335, SizeToContent = SizeToContent.Height,
            FontSize = 13,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/WTG0.SelectionProbe;component/UI/TranslatorTheme.xaml")
        });
        window.SetResourceReference(Window.BackgroundProperty, "Shell");
        window.SetResourceReference(Window.FontFamilyProperty, "InterfaceFont");
        window.SetResourceReference(Window.ForegroundProperty, "Ink");
        inputFrame.SetResourceReference(Border.BackgroundProperty, "Paper");
        inputFrame.SetResourceReference(Border.BorderBrushProperty, "Focus");
        input.Style = (Style)window.FindResource("Editor");
        accept.Style = (Style)window.FindResource("PrimaryButton");
        if (owner is not null)
        {
            window.Owner = owner;
            window.ShowInTaskbar = false;
        }
        accept.Click += (_, _) =>
        {
            if (validate(input.Text) is { } error) label.Text = error;
            else window.DialogResult = true;
        };
        window.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return window.ShowDialog() == true ? input.Text : null;
    }
}
