using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    private static async Task VerifyReadingSafetyAsync(string directory)
    {
        string path = Path.Combine(directory, "reading.json");
        var library = new LocalLibrary(path);
        library.Load();
        library.SetRecordHistory(false);
        library.AddFavorite(Sample with { UserNote = BaselineNote });
        var before = File.ReadAllBytes(path);
        Require(!library.RemoveFavorite(Sample) && !library.RemoveFavorite(Sample, inHistory => inHistory) &&
            File.ReadAllBytes(path).SequenceEqual(before), "Unconfirmed last-note removal leaves disk untouched");
        Require(!library.RemoveFavorite(Sample, _ =>
        {
            library.UpdateFavoriteNote(Sample, "Newer");
            return true;
        }), "An intervening edit invalidates removal approval");
        var reopened = new LocalLibrary(path);
        reopened.Load();
        Require(reopened.SavedNote("scale") == "Newer" && reopened.RemoveFavorite(Sample, inHistory => !inHistory),
            "The latest note survives reopening and only explicit consent removes it");
        reopened.SetRecordHistory(true);
        reopened.AddHistory(Sample with { UserNote = BaselineNote });
        reopened.AddFavorite(Sample);
        Require(!reopened.HistoryHasUncollectedNotes() && reopened.RemoveFavorite(Sample, inHistory => inHistory) &&
            reopened.HistoryHasUncollectedNotes() && reopened.SavedNote("scale") == BaselineNote,
            "Rolling history is identified as the last remaining copy");
        reopened.ClearHistory();
        reopened.AddFavorite(Sample);
        Require(reopened.RemoveFavorite(Sample, _ => throw new Exception("Unnecessary prompt")),
            "Unannotated favorites keep one-click removal");
        Console.WriteLine("PASS last-note deletion guard, reentrant edits, explicit consent and history-only warning");

        reopened.SetOnline(true);
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var window = new ProbeWindow(new TranslationClient(http), reopened, "");
        var input = (TextBox)window.FindName("SourceText");
        var translate = (Button)window.FindName("TranslateButton");
        void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Query()
        {
            Click("TranslateButton");
            for (int i = 0; i < 200 && !translate.IsEnabled; i++) await Task.Delay(15);
            Require(translate.IsEnabled, "Workbench query completed");
        }
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo Field(string name) => typeof(ProbeWindow).GetField(name, flags)!;
        try
        {
            foreach (string selected in new[] { "human scale", "混合 123，测量？" })
            {
                const string prefix = "PRIVATE_BEFORE\r\n";
                input.Text = prefix + selected + " PRIVATE_AFTER";
                var original = input.Text;
                input.Select(prefix.Length, selected.Length);
                handler.Requests.Clear();
                await Query();
                Require(handler.Requests.Count == 1 && handler.Requests[0].Text == selected &&
                    reopened.History[0].Original == selected && reopened.History[0].Context == null &&
                    !((string)Field("_english").GetValue(window)!).Contains("PRIVATE"),
                    "Only selected text may reach translation, history or speech");
                Click("BackToHomeButton");
                Require(input.Text == original && input.SelectedText == selected && input.SelectionStart == prefix.Length,
                    "Back restores original passage and selection");
            }
            input.Text = "private   text";
            input.Select(7, 3);
            handler.Requests.Clear();
            await Query();
            Require(handler.Requests.Count == 0 && reopened.History.Count == 2, "Whitespace never falls back to the document");
            reopened.SetRecordHistory(false);
            input.Text = "A new scale for this model.";
            input.Select(6, 5);
            await Query();
            Click("BackToHomeButton");
            Require(input.SelectedText == "scale" && input.Text == "A new scale for this model." &&
                handler.Requests.Count == 0 && reopened.History.Count == 2, "Local word and return work without history");
            Console.WriteLine("PASS phrase, mixed text and whitespace privacy, scoped speech and selected passage return");

            reopened.SetOnline(false);
            var bitmap = RenderImage("OCR TEST");
            Field("_ocrImage").SetValue(window, bitmap);
            Field("_isOcrResult").SetValue(window, true);
            typeof(ProbeWindow).GetMethod("DisplayTranslation", flags)!.Invoke(window, [Sample]);
            var image = (Image)window.FindName("OcrPreviewImage");
            Require(ReferenceEquals(image.Source, bitmap), "Synthetic OCR fixture shown");
            ShowEntry(window, Sample);
            Require(window.ActiveCanvasMode != WorkbenchCanvasMode.Ocr && image.Source == null &&
                Field("_ocrImage").GetValue(window) == null && !((Button)window.FindName("MainStickyOcrButton")).IsEnabled,
                "A new record must detach the old OCR image");
            reopened.SetAiSettings("https://example.invalid/v1", "fixture", "test-only");
            var empty = new FixtureResponse(() => new StringContent("data: [DONE]\n\n"));
            using var ai = new HttpClient(empty);
            Field("_aiClient").SetValue(window, new AiSideNoteClient(ai));
            ((TextBox)window.FindName("MainAiFollowUpInput")).Text = "fixture";
            await (Task)typeof(ProbeWindow).GetMethod("SendMainAiFollowUpAsync", flags)!.Invoke(window, null)!;
            Require(empty.Calls == 1 && ((TextBlock)window.FindName("MainAiFollowUpAnswer")).Text == "AI 未返回回答。",
                "An empty mock AI reply does not leave the workbench waiting indefinitely");
            Click("BackToHomeButton");
            Require(input.Text.Length == 0, "Opening a saved entry clears the prior return selection");
            Console.WriteLine("PASS workbench detaches prior OCR and passage, empty mock AI reply ends wait");
        }
        finally { window.CloseForExit(); }
    }
}
