using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;

namespace WTG0.SelectionProbe.Core;

internal static class DistributionTerms
{
    private static readonly System.Reflection.Assembly Assembly = typeof(DistributionTerms).Assembly;
    internal static bool IsPackaged => Assembly.GetManifestResourceInfo("License.Runtime") is not null;
    internal static string Text { get; } = LoadText();

    private static string LoadText()
    {
        using var source = Assembly.GetManifestResourceStream("Pangshi.Terms") ?? throw new InvalidDataException();
        using var reader = new StreamReader(source);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }

    internal static bool Accept(string directory, Func<bool> prompt)
    {
        string file = Path.Combine(directory, "terms.sha256");
        string version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));
        try
        {
            if (File.Exists(file) && File.ReadAllText(file) == version) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!prompt()) return false;
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(file, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Consent is valid for this session. Ask again next time if it could not be recorded.
        }
        return true;
    }

    internal static bool Prompt()
    {
        var panel = new DockPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Icon = App.WindowIcon,
            Title = "旁释 · 首次使用", Width = Math.Min(572, SystemParameters.WorkArea.Width),
            Height = Math.Min(500, SystemParameters.WorkArea.Height),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = panel
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var terms = new Button { Content = "查看微软条款", Padding = new Thickness(10, 6, 10, 6) };
        var cancel = new Button { Content = "退出", IsCancel = true, Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(10, 0, 10, 0) };
        var accept = new Button { Content = "同意并使用", Padding = new Thickness(16, 6, 16, 6) };
        terms.Click += (_, _) =>
        {
            try { using var browser = Process.Start(new ProcessStartInfo("https://aka.ms/WinSDKLicenseURL") { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                System.Windows.MessageBox.Show(dialog, "请在浏览器中打开 https://aka.ms/WinSDKLicenseURL");
            }
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(terms);
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        panel.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = Text, FontSize = 14, LineHeight = 23, TextWrapping = TextWrapping.Wrap }
        });
        return dialog.ShowDialog() == true;
    }
}
