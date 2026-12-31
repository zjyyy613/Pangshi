using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;
internal static partial class Program
{
    private static async Task ReviewAsync(string directory, string dir)
    {
        if (Directory.Exists(dir)) throw new IOException("Use a new screenshot directory.");
        Directory.CreateDirectory(dir);
        var lib = new LocalLibrary(Path.Combine(directory, "review.json"));
        lib.Load();
        lib.SetOnline(false);
        lib.SetRecordHistory(false);
        var handler = new TestHandler();
        using var http = new System.Net.Http.HttpClient(handler);
        var tr = new TranslationClient(http);
        var w = new ProbeWindow(tr, lib, "")
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -3200,
            Top = 50,
            ShowActivated = false
        };
        w.SetActiveHotkeys("Alt+Q", "Alt+Shift+S");
        w.Show();
        Check(w.ShowInTaskbar && w.Icon is BitmapFrame frameIcon &&
            frameIcon.Decoder?.Frames.Select(f => f.PixelWidth).Order().SequenceEqual(
                new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 }) == true &&
            w.WorkspaceBrand.Source is BitmapImage { PixelWidth: 178, PixelHeight: 185 },
            "Window uses the nine-size icon and original double-page artwork");
        using (var trayIcon = WTG0.SelectionProbe.App.CreateTrayIcon())
            Check(trayIcon.Handle != IntPtr.Zero && trayIcon.Width >= 16 &&
                WTG0.SelectionProbe.App.WindowIcon.Decoder?.Frames.Count == 9,
                "Tray and secondary dialogs load packaged Pangshi icons");
        var root = (Border)w.FindName("Surface");
        var tabs = (TabControl)w.FindName("Tabs");
        var list = (ListBox)w.FindName("FavoritesList");
        void Check(bool ok, string name)
        {
            Require(ok, name);
            Console.WriteLine("PASS " + name);
        }
        async Task Shot(string id)
        {
            await Task.Delay(130);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            root.UpdateLayout();
            double gap = root.ActualHeight - tabs.TranslatePoint(new Point(0, tabs.ActualHeight), root).Y;
            if (tabs.SelectedIndex == 1) Check(Math.Abs(gap) < 1, id + " bottom gap " + gap);
            var b = new RenderTargetBitmap((int)Math.Round(root.ActualWidth * 1.25), (int)Math.Round(root.ActualHeight * 1.25), 120, 120, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen()) dc.DrawRectangle(Brushes.AliceBlue, null, new Rect(root.RenderSize));
            b.Render(bg);
            b.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(b));
            using var file = File.Create(dir + "/" + id + ".png");
            enc.Save(file);
        }
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Senses(string prefix, int total)
        {
            var items = (ItemsControl)w.FindName(prefix + "Senses");
            Check(items.Items.Count == total, prefix + " default " + total);
            if (w.FindName(prefix + "MoreSenses") is Button btn)
            {
                Click(btn);
                Check(items.Items.Count < total && btn.Content.ToString()!.Contains($"展开全部 {total} 项释义"), prefix + " collapse");
                Click(btn);
                Check(items.Items.Count == total, prefix + " expand");
            }
        }
        await Shot("home");
        {
            var keys = (ContentControl)w.FindName("SelectionHintKeys");
            Check(keys.IsVisible && ((string[])keys.Tag).SequenceEqual(new[] { "Alt", "+", "Q" }), "Alt+Q keycaps");
            w.SetActiveHotkeys("未注册", "未注册");
            bool editing = false;
            w.EditSelectionHotkeyRequested += () => editing = true;
            var repair = (Button)w.FindName("ChangeSelectionHotkeyButton");
            await Shot("hotkey-help");
            Click(repair);
            Check(editing && repair.IsVisible, "home opens shortcut repair directly");
            Check(((TextBlock)w.FindName("SelectionHintText")).Text.Contains("更换快捷键") &&
                (string)((Button)w.FindName("HomeCaptureButton")).Content == "截图识字", "unregistered shortcut guidance");
            w.SetActiveHotkeys("Ctrl+Shift+Q", "Ctrl+Shift+S");
            Check(!repair.IsVisible, "shortcut repair disappears after registration");
            Check(((string)((Button)w.FindName("HomeCaptureButton")).Content).Contains("Ctrl+Shift+S"), "custom OCR shortcut");
            Check(string.Concat((string[])keys.Tag) == "Ctrl+Shift+Q", "custom hotkey");
            w.SetActiveHotkeys("Alt+Q", "Alt+Shift+S");
        }
        var source = (TextBox)w.FindName("SourceText");
        var run = (Button)w.FindName("TranslateButton");
        source.Text = "The pavilion brings the square down to a human scale.";
        source.Select(source.Text.IndexOf("human scale", StringComparison.Ordinal), "human scale".Length);
        source.Focus();
        await Shot("selection");
        bool scoped = run.Content.ToString() == "翻译选区";
        source.Clear();
        Check(scoped && run.Content.ToString() == "翻译", "translation action reflects selection scope");
        tabs.SelectedIndex = 3;
        await Shot("settings");
        tabs.SelectedIndex = 0;
        var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.FromHours(8));
        var scale = EnglishLexicon.FindSync("scale")!;
        var nuance = EnglishLexicon.FindSync("nuance")!;
        var a = new LibraryEntry("scale", scale.Translation, now, scale, LookupCount: 3, UserNote: "建筑语境中常译为「尺度」。");
        var b = new LibraryEntry("nuance", nuance.Translation, now.AddMinutes(-1), nuance, LookupCount: 1, UserNote: "细微的差别。");
        var c = new LibraryEntry("The timber facade brings the pavilion down to a human scale and frames a view of the courtyard.", "沿街的木质立面让建筑回到适合行人的尺度，也让人透过廊下的开口，看见庭院里随风摇动的树影。", now.AddMinutes(-2));
        lib.AddFavorite(c);
        lib.AddFavorite(b);
        lib.AddFavorite(a);
        w.RefreshLibrary();
        tabs.SelectedIndex = 1;
        w.SetFavoritesViewMode(true);
        list.SelectedIndex = 0;
        await Shot("cards");
        w.SetFavoritesViewMode(false);
        list.SelectedIndex = 0;
        await Shot("list");
        w.OpenCommandPalette("建筑语境");
        await Shot("search");
        w.CloseCommandPalette();
        Senses("Inspector", scale.Senses.Count);
        var query = (TextBox)w.FindName("FavoriteSearch");
        query.Text = "no-such-result";
        await Shot("empty");
        Click((Button)w.FindName("ResetKbFiltersButton"));
        Check(query.Text == "" && list.Items.Count == 3, "reset");
        w.Width = 690;
        w.Height = 460;
        list.SelectedIndex = 2;
        await Shot("narrow");
        {
            var group = (StackPanel)w.FindName("InspectorActions");
            var head = (TextBlock)w.FindName("InspectorHeadword");
            var gp = group.TranslatePoint(new Point(0, group.ActualHeight), root);
            var hp = head.TranslatePoint(new Point(), root);
            Check(gp.Y <= hp.Y && gp.X + group.ActualWidth <= root.ActualWidth && head.ActualWidth > 220 && head.Text == c.Translation, "narrow actions and full title");
        }
        query.Text = "timber";
        await Shot("narrow-search");
        var clear = (Button)w.FindName("FavoriteSearchClearBtn");
        var views = (Button)w.FindName("ViewListBtn");
        Check(clear.IsVisible && clear.TranslatePoint(new Point(clear.ActualWidth, 0), root).X <
            views.TranslatePoint(new Point(), root).X, "narrow search clear stays inside field");
        Click(clear);
        Require(query.Text.Length == 0 && list.Items.Count == 3, "Clear search");
        var column = (StackPanel)w.FindName("SingleColumnContainer");
        var viewport = (ScrollViewer)w.FindName("SingleColumnResultScroll");
        foreach (var item in new[] { c, a })
        {
            typeof(ProbeWindow).GetMethod("OpenEntry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, [item]);
            await Shot(item == a ? "word-compact" : "sentence-compact");
            Check(column.IsVisible && column.ActualWidth > 0 && column.ActualWidth <= viewport.ViewportWidth + 1,
                $"compact {w.ActiveCanvasMode} column {column.ActualWidth:0.#} within viewport {viewport.ViewportWidth:0.#}");
        }
        w.Width = 870;
        w.Height = 590;
        list.SelectedItem = a;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        typeof(ProbeWindow).GetMethod("OpenEntry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, [a]);
        await Shot("article");
        Senses("Main", scale.Senses.Count);
        var p = new QuickTranslationPopup(tr, lib, (_, _) => { }, () => { });
        ((FrameworkElement)p.FindName("QuickSurface")).Opacity = 0;
        foreach (var item in new[] { b, a })
        {
            await p.PresentAsync(new("OK", "TextPattern", item.Original, 4), TranslationDirection.Auto);
            var badge = (Border)p.FindName("FamiliarBar");
            var label = (TextBlock)p.FindName("FamiliarSummaryText");
            Check(item == b ? badge.Visibility == Visibility.Collapsed : badge.Visibility == Visibility.Visible && label.Text == "3×", "popup " + item.Original + " " + badge.Visibility + label.Text);
            if (item == a)
            {
                var more = (Button)p.FindName("MoreSenses");
                var rows = (ItemsControl)p.FindName("QuickSenses");
                int n = rows.Items.Count;
                Click(more);
                Check(rows.Items.Count == scale.Senses.Count, "popup full");
                Click(more);
                Check(rows.Items.Count == n, "popup collapse");
            }
        }
        {
            Check(((TextBlock)w.FindName("MainFamiliarText")).Text == "3×", "main saved count");
            lib.AddHistory(b);
            lib.AddHistory(b);
            w.RefreshLibrary();
            tabs.SelectedIndex = 1;
            foreach (bool cards in new[] { false, true })
            {
                w.SetFavoritesViewMode(cards);
                list.SelectedIndex = 1;
                await Task.Delay(100);
                list.UpdateLayout();
                var box = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1);
                ContentPresenter? Find(DependencyObject parent)
                {
                    if (parent is ContentPresenter cp) return cp;
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) if (Find(VisualTreeHelper.GetChild(parent, i)) is { } v) return v;
                    return null;
                }
                var label = (TextBlock)list.ItemTemplate.FindName(cards ? "CardLookupCount" : "ListLookupCount", Find(box)!);
                Check(label.IsVisible && label.Text == "2×", (cards ? "cards" : "list") + " 2× from history");
                if (!cards) Check(((TextBlock)w.FindName("InspectorCount")).Text == "2×", "detail 2×");
            }
            await p.PresentAsync(new("OK", "TextPattern", b.Original, 4), TranslationDirection.Auto);
            Check(((TextBlock)p.FindName("FamiliarSummaryText")).Text == "2×", "popup 2×");
            typeof(ProbeWindow).GetMethod("OpenEntry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, [b]);
            Check(((TextBlock)w.FindName("MainFamiliarText")).Text == "2×", "main 2×");
        }
        await p.PresentAsync(new("OK", "TextPattern", a.Original, 4), TranslationDirection.Auto);
        p.SetPreviewStateForCapture(showUserNote: true);
        await Task.Delay(220);
        var surface = (FrameworkElement)p.FindName("QuickSurface");
        p.IsOpen = false;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        surface.Opacity = 1;
        surface.Measure(new Size(500, 580));
        surface.Arrange(new Rect(surface.DesiredSize));
        surface.UpdateLayout();
        var img = new RenderTargetBitmap((int)Math.Ceiling(surface.DesiredSize.Width * 1.25), (int)Math.Ceiling(surface.DesiredSize.Height * 1.25), 120, 120, PixelFormats.Pbgra32);
        img.Render(surface);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(img));
        using (var file = File.Create(dir + "/popup.png")) png.Save(file);
        p.Release();
        var inflected = EnglishLexicon.FindSync("went")!;
        var remembered = new LibraryEntry("went", inflected.Translation, now, inflected,
            Context: "We went to the library before lunch.", UserNote: "午饭前去了图书馆。");
        lib.AddFavorite(remembered);
        w.RefreshLibrary();
        tabs.SelectedIndex = 1;
        w.SetFavoritesViewMode(false);
        query.Text = "go";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        list.SelectedIndex = 0;
        await Shot("lemma-search");
        Check(list.Items.Count == 1 && ((TextBlock)w.FindName("InspectorIpa")).Text.Contains("go 的过去式"),
            "lemma search finds the stored spelling and explains the match");
        typeof(ProbeWindow).GetMethod("OpenEntry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, [remembered]);
        await Shot("form");
        Check(((TextBlock)w.FindName("MainHeadword")).Text == "went" &&
            ((TextBlock)w.FindName("PhoneticText")).Text == inflected.ReadingLine, "workbench surface IPA and lemma");
        var quick = new QuickTranslationPopup(tr, lib, (_, _) => { }, () => { });
        var view = (FrameworkElement)quick.FindName("QuickSurface");
        view.Opacity = 0;
        await quick.PresentAsync(new("OK", "TextPattern", "went", 4), TranslationDirection.Auto);
        await Task.Delay(200);
        Check(((TextBlock)quick.FindName("WordIpa")).Text == inflected.ReadingLine,
            "popup and workbench explain the same inflection");
        quick.IsOpen = false;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        view.Opacity = 1;
        view.Measure(new Size(500,580));
        view.Arrange(new Rect(view.DesiredSize));
        view.UpdateLayout();
        var preview = new RenderTargetBitmap((int)Math.Ceiling(view.DesiredSize.Width * 1.25),
            (int)Math.Ceiling(view.DesiredSize.Height * 1.25),120,120,PixelFormats.Pbgra32);
        preview.Render(view);
        var frame = new PngBitmapEncoder();
        frame.Frames.Add(BitmapFrame.Create(preview));
        using (var output = File.Create(dir + "/form-popup.png")) frame.Save(output);
        quick.Release();
        w.CloseForExit();
        Check(handler.Requests.Count == 0, "No requests in offline WPF review");
    }
}
