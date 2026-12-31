using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    private static async Task VerifyDemoSearchAsync(string directory)
    {
        var library = new LocalLibrary(Path.Combine(directory, "demo-search.json"));
        library.Load();
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var window = new ProbeWindow(new TranslationClient(http), library, "");
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            Control<ComboBox>("Direction").SelectedIndex = 2;
            Click("DemoSelectionCard");
            var timer = Stopwatch.StartNew();
            while (window.ActiveCanvasMode == WorkbenchCanvasMode.Home && timer.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(10);
            Require(window.ActiveCanvasMode == WorkbenchCanvasMode.Word &&
                window.SelectedDirection == TranslationDirection.ChineseToEnglish &&
                Control<TextBlock>("ResultTitle").Text == "示例" &&
                Control<TextBlock>("MainNoteContextText").Text.Contains("human scale") &&
                Control<ItemsControl>("MainSenses").Items.Count > 1,
                "Offline word preview shows dictionary senses and context without changing the selected direction");
            Click("BackToHomeButton");
            Require(Control<StackPanel>("HonestExamplesSection").Visibility == Visibility.Visible &&
                library.History.Count == 0 && library.Favorites.Count == 0,
                "Trying one example keeps both examples available and leaves the library empty");

            library.SetOnline(true);
            Control<TextBox>("SourceText").Text = "Pending lookup";
            var stale = new TaskCompletionSource<LookupResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool cancelled = false;
            var previous = window.ContinueLookupAsync(stale.Task, () => cancelled = true);
            Click("DemoSentenceCard");
            stale.SetResult(new(new TranslationResponse("过期结果", false), null));
            await previous.WaitAsync(TimeSpan.FromSeconds(3));
            Require(cancelled && window.ActiveCanvasMode == WorkbenchCanvasMode.Sentence &&
                Control<TextBlock>("SentenceTranslationText").Text.Contains("木质基座") &&
                Control<TextBlock>("MainNoteContextText").Text.Length == 0 &&
                Control<TextBox>("MainUserNoteBox").Text.Contains("人体尺度") &&
                handler.Requests.Count == 0 && library.History.Count == 0 && library.Favorites.Count == 0,
                "Sentence preview cancels a pending lookup and stays local even with online translation enabled");
            Click("FavoriteButton");
            var saved = library.Favorites.Single();
            Require(saved.Original.Contains("timber plinth") && library.History.Count == 0,
                "Explicitly saving the example still works");
            Console.WriteLine("PASS local word and sentence previews, stale result cancellation and explicit favorite");

            var word = new EnglishWord("modulus", null,
                [new WordSense("n.", "弹性系数") { Subject = "力学" }]) { PreferredGloss = "模数" };
            var entry = new LibraryEntry("modulus", word.Translation, DateTimeOffset.Now, word,
                Context: "Measure strain.", UserNote: "复习计划");
            library.AddFavorite(entry);
            library.AddHistory(saved);
            library.AddHistory(entry);
            window.RefreshLibrary();
            var query = Control<TextBox>("FavoriteSearch");
            var historyQuery = Control<TextBox>("HistorySearch");
            var favorites = Control<ListBox>("FavoritesList");
            var history = Control<ListBox>("HistoryList");
            foreach (string term in new[] { "MODULUS", "模数", "STRAIN", "复习", "力学", " 弹性系数 " })
            {
                query.Text = historyQuery.Text = term;
                Require(favorites.Items.Count == 1 && history.Items.Count == 1 &&
                    ((LibraryEntry)favorites.Items[0]).Original == entry.Original &&
                    ((LibraryEntry)history.Items[0]).Original == entry.Original,
                    $"Favorites and history match the same stored article for {term}");
            }
            Click("FilterSentenceBtn");
            Require(favorites.Items.Count == 0 && history.Items.Count == 1,
                "A dictionary match cannot bypass the favorites category filter");
            var source = Control<TextBox>("SourceText");
            source.Text = "unfinished passage";
            window.OpenCommandPalette("复习计划");
            var matches = window.ApplyPaletteFilter("复习计划");
            Require(matches.Single().Id == "notes.search" && !matches.Single().Title.Contains("复习计划") &&
                window.ExecuteSelectedPaletteCommand() && Control<TabItem>("FavoritesTab").IsSelected &&
                query.Text == "复习计划" && favorites.Items.Count == 1 && source.Text == "unfinished passage",
                "Palette opens a local search across categories without replacing workbench text");
            Click("ResetKbFiltersButton");
            historyQuery.Text = "";
            Require(favorites.Items.Count == 2 && history.Items.Count == 2 && handler.Requests.Count == 0,
                "Reset restores every item without fetching new definitions");
            Console.WriteLine("PASS full local sense and subject search in favorites and history, filters and reset");
        }
        finally { window.CloseForExit(); }
    }
}
