using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Data.Pdf;
using Windows.Storage;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int exitCode = 1;
        dispatcher.BeginInvoke(async () =>
        {
            string directory = Path.Combine(Path.GetTempPath(), "WTG0-Smoke-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (args is ["--fr01", var shots]) await VerifyDraftsAsync(directory, shots);
                else if (args is ["--fr01-child"]) await DraftChildAsync(directory);
                else if (args.Contains("--performance")) await PerformanceAsync(directory);
                else if (args is ["--review", var destination]) await ReviewAsync(directory, destination);
                else await RunAsync(directory, args);
                exitCode = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                foreach (var file in Directory.Exists(directory) ? Directory.GetFiles(directory) : [])
                    File.Delete(file);
                if (Directory.Exists(directory)) Directory.Delete(directory);
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            }
        });
        Dispatcher.Run();
        return exitCode;
    }

    private static async Task RunAsync(string directory, string[] args)
    {
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var result = await translator.TranslateAsync("Hello", TranslationDirection.Auto, default);
        Require(result.Text == "测试译文 & 示例" && !result.FromCache, "HTML entity decoding");
        var repeat = await translator.TranslateAsync(" Hello ", TranslationDirection.EnglishToChinese, default);
        Require(repeat.FromCache && repeat.Text == result.Text && handler.Requests.Count == 1, "Equivalent direction and normalized text use cache");
        Require(handler.Requests.Single() == ("Hello", "en|zh-CN"), "English to Chinese route");
        handler.Requests.Clear();
        string longChinese = string.Concat(Enumerable.Repeat("𠀀", 160)) + "结束";
        await translator.TranslateAsync(longChinese, TranslationDirection.Auto, default);
        Require(handler.Requests.Count == 2 &&
            handler.Requests.All(r => Encoding.UTF8.GetByteCount(r.Text) <= 500 && r.Pair == "zh-CN|en") &&
            handler.Requests.Sum(r => r.Text.Length) == longChinese.Length, "Unicode chunking and Chinese to English route");
        handler.Response = """{"responseStatus":"429"}""";
        try
        {
            await translator.TranslateAsync("test", TranslationDirection.Auto, default);
            throw new Exception("Quota response was accepted.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("限额")) { }
        handler.Response = TestHandler.OkResponse;
        handler.Requests.Clear();
        var batchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = batchGate.Task;
        handler.Echo = true;
        var batch = translator.TranslateAsync("first\nsecond\n\nthird\nfourth", TranslationDirection.EnglishToChinese, default);
        Require(handler.Requests.Count == 1 && handler.Requests.Single().Text == "first",
            "Never start another paragraph while the first is pending");
        using (var cancel = new CancellationTokenSource())
        {
            var other = translator.TranslateAsync("queued lookup", TranslationDirection.EnglishToChinese, cancel.Token);
            Require(handler.Requests.Count == 1, "A second client surface must wait its turn");
            cancel.Cancel();
            try { await other; throw new Exception("Queued cancellation ignored"); }
            catch (OperationCanceledException) { }
        }
        batchGate.SetResult();
        var batchResult = await batch;
        Require(handler.Requests.Count == 4 && batchResult.Text == "first\nsecond\n\nthird\nfourth".ReplaceLineEndings(),
            "All chunks retain line order and empty lines");
        Console.WriteLine("PASS translation paragraphs run separately and cancelled waiting text stays local");
        handler.Requests.Clear();
        var fragmentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = fragmentGate.Task;
        string longParagraph = new string('x', 1501);
        var fragments = translator.TranslateAsync(longParagraph, TranslationDirection.EnglishToChinese, default);
        Require(handler.Requests.Count == 3, "Exactly three requests start before the first batch completes");
        fragmentGate.SetResult();
        Require((await fragments).Text == longParagraph && handler.Requests.Count == 4, "All four fragments survive");
        handler.Gate = null;
        handler.Echo = false;
        Console.WriteLine("PASS translation routing, cache, bounded concurrency, Unicode chunking and quota handling");
        await VerifyDictionaryAsync();
        await VerifyWordFormsAsync(directory);
        await VerifyOnlineDeadlineAsync();
        await VerifyReadingLab20Milestone1Async(directory);
        await VerifyReadingLab20Milestone2Async(directory);
        await VerifyReadingLab20Milestone3Async(directory);

        Require(HotkeyGesture.TryParse("CTRL+shift+9", out var custom) &&
            custom.ToString() == "Ctrl+Shift+9" && HotkeyGesture.TryParse(custom.ToString(), out var parsed) &&
            parsed == custom && HotkeyGesture.TryParse("AltQ", out var old) && old == HotkeyGesture.AltQ &&
            !HotkeyGesture.TryParse("F12", out _) && !HotkeyGesture.TryParse("Q", out _) &&
            !HotkeyGesture.TryParse("Ctrl+Ctrl+Q", out _), "Custom and legacy hotkey settings");
        Require(EnglishPronunciation.FindPhonetic("RESILIENT") is { Length: > 0 } &&
            EnglishPronunciation.FindPhonetic("Hello world") is null, "Local IPA lookup for words");
        Console.WriteLine("PASS custom shortcut parsing and local IPA");
        VerifyClipboardAndExport(directory);
        VerifyRegionCrop();

        string path = Path.Combine(directory, "library.json");
        var library = new LocalLibrary(path);
        library.Load();
        Require(!library.OnlineEnabled, "Network disabled by default");
        var window = new ProbeWindow(translator, library, "");
        var source = (TextBox)window.FindName("SourceText");
        var output = (TranslationTextView)window.FindName("TranslationText");
        var translate = (Button)window.FindName("TranslateButton");
        var favorite = (Button)window.FindName("FavoriteButton");
        source.Text = "Hello world";
        int requests = handler.Requests.Count;
        translate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(handler.Requests.Count == requests, "Network not contacted before opt-in");
        library.SetOnline(true);
        translate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(output.Text == "测试译文 & 示例", "Manual translation displays output");
        favorite.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = pending.Task;
        source.Text = "Old request";
        translate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        source.Text = "New input";
        pending.SetResult();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(output.Text.Length == 0 && library.History.Count == 1, "Edited input rejects stale response");
        Require(window.SetPinWindow(false) && !window.Topmost && window.SetRecordHistory(false), "Tray preference changes");
        var speaker = (Button)window.FindName("SpeakButton");
        Require(speaker.Content is System.Windows.Shapes.Path &&
            System.Windows.Automation.AutomationProperties.GetName(speaker) == "朗读英文", "Icon-only pronunciation has a readable name");
        Require(window.FindName("RecentFavoritesLink") is null && window.FindName("RecentHistoryLink") is null,
            "The translation workspace has no duplicated navigation");
        window.SetActiveHotkeys("未注册", "Alt+Shift+S", "该快捷键已被其他程序占用，请换一组组合键。");
        Require(((TextBlock)window.FindName("SelectionHotkeyError")).Visibility == Visibility.Visible &&
            ((TextBlock)window.FindName("CaptureHotkeyError")).Visibility == Visibility.Collapsed,
            "Only the failed shortcut shows an inline warning");
        if (args.FirstOrDefault(arg => arg.StartsWith("--preview=", StringComparison.Ordinal)) is { } preview)
        {
            handler.Gate = null;
            handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"外部模拟释义"}}""";
            source.Text = "record";
            translate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            string previewPath = preview["--preview=".Length..];
            CaptureWindow(window, previewPath, window.Width, window.Height, 0);
            CaptureWindow(window, Path.ChangeExtension(previewPath, ".compact.png"), window.MinWidth, window.MinHeight, 0);
            CaptureWindow(window, Path.ChangeExtension(previewPath, ".favorites.png"), window.Width, window.Height, 1);
            window.SetActiveHotkeys("Alt+Q", "Alt+Shift+S");
            CaptureWindow(window, Path.ChangeExtension(previewPath, ".settings.png"), window.Width, window.Height, 3);

            handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"在阅读时选中任意一句话，按下快捷键，即可在原文附近看到译文。较长的译文可以滚动阅读，查完后按 Esc 返回。"}}""";
            source.Text = "Select any sentence while reading and press the shortcut to see its translation near the original text. Scroll to read longer results, then press Esc to return. The full passage also remains available in the main window.";
            translate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            Require(output.Text.Contains("按下快捷键"), "Sentence preview uses a translated fixture");
            CaptureWindow(window, previewPath, window.Width, window.Height, 0);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CaptureWindow(window, Path.ChangeExtension(previewPath, ".sentence.png"), window.MinWidth, window.MinHeight, 0);
            Require(source.ExtentHeight > source.ViewportHeight, $"Long text scroll viewport: {source.ExtentHeight} > {source.ViewportHeight}");
            source.ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(source.VerticalOffset > 0, "Long text scrolls with the shared scrollbar style");
        }
        window.CloseForExit();

        var reopened = new LocalLibrary(path);
        reopened.Load();
        Require(reopened.OnlineEnabled && !reopened.PinWindow && !reopened.RecordHistory &&
            reopened.Favorites.Single().Original == "Hello world" &&
            reopened.History.Single().Original == "Hello world", "Saved options, history and favorites reopen");
        reopened.RemoveFavorite(reopened.Favorites.Single());
        reopened.ClearHistory();
        reopened.Load();
        Require(reopened.Favorites.Count == 0 && reopened.History.Count == 0, "Removal persists");
        Console.WriteLine("PASS WPF manual translation, cancellation, favorites and history persistence");
        await VerifyTieredSelectionFallbackAsync();
        await VerifyEmptySelectionGuidanceAndWorkbenchAsync(directory);

        if (args.Contains("--ocr"))
        {
            await VerifyOcrRecoveryAsync(directory);
            var fixture = RenderImage("你好世界   HELLO WORLD");
            string recognized = await ImageOcr.ReadAsync(fixture, TranslationDirection.Auto, default);
            Console.WriteLine("OCR fixture output: " + recognized);
            Require(recognized.Contains("你好世界") &&
                recognized.Contains("HELLO WORLD", StringComparison.OrdinalIgnoreCase), "Real Windows OCR on synthetic image");
            var pdfFile = await StorageFile.GetFileFromPathAsync(CreatePdfFixture(directory));
            var pdf = await PdfDocument.LoadFromFileAsync(pdfFile);
            Require(pdf.PageCount == 2, "Synthetic PDF fixture");
            string pdfText = await ImageOcr.ReadPdfPageAsync(pdf, 1, TranslationDirection.Auto, default);
            Console.WriteLine("PDF fixture output: " + pdfText);
            Require(pdfText.Replace(" ", "").Contains("SECONDPAGE", StringComparison.OrdinalIgnoreCase),
                "Real OCR on selected PDF page, ignoring engine word spacing");
            Console.WriteLine("PASS local Windows OCR and PDF page OCR: " + pdfText);
        }
        if (args.Contains("--hotkey")) VerifyHotkeys();
        if (args.Contains("--voice")) VerifySpeechWithoutAudioOutput();
        if (args.Contains("--quick"))
        {
            await VerifyQuickPopupAsync(directory, args);
            await VerifyPopupLifetimeAsync(directory);
            await VerifyDemoSearchAsync(directory);
            await VerifyReadingSafetyAsync(directory);
            await VerifyStage1PopupEnhancementsAsync(directory);
            await VerifyStage2WorkbenchAsync(directory);
            await VerifyStage3KnowledgeBaseAsync(directory);
            await VerifyStage4HardeningAsync(directory);
            await VerifyReleaseGuardsAsync(directory);
            await VerifyOfficialApiAsync(directory);
        }
        if (args.Contains("--selection-timeout")) await VerifySelectionTimeoutAsync(directory);

        if (args.Contains("--live"))
        {
            using var liveHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var live = new TranslationClient(liveHttp);
            var time = Stopwatch.StartNew();
            var chinese = await live.TranslateAsync("Hello world", TranslationDirection.Auto, default);
            double first = time.Elapsed.TotalMilliseconds;
            time.Restart();
            var cached = await live.TranslateAsync("Hello world", TranslationDirection.Auto, default);
            double repeatMs = time.Elapsed.TotalMilliseconds;
            var english = await live.TranslateAsync("你好世界", TranslationDirection.Auto, default);
            Require(chinese.Text.Contains("你好") && english.Text.Contains("hello", StringComparison.OrdinalIgnoreCase) &&
                cached.FromCache && cached.Text == chinese.Text, "Live English / Chinese translations and cache hit");
            Console.WriteLine($"PASS live translation: {chinese.Text} / {english.Text}. First {first:F0} ms, cached {repeatMs:F2} ms");
            using var preconnectHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var preconnected = new TranslationClient(preconnectHttp);
            await preconnected.PrepareConnectionAsync();
            time.Restart();
            var after = await preconnected.TranslateAsync("Hello world", TranslationDirection.Auto, default);
            Require(!after.FromCache && after.Text == chinese.Text, "Live translation after preconnect");
            Console.WriteLine($"PASS first content request after preconnect: {time.Elapsed.TotalMilliseconds:F0} ms");
        }
    }

    private static async Task VerifyWordFormsAsync(string directory)
    {
        var fixture = new TestHandler();
        using var http = new HttpClient(fixture);
        var client = new TranslationClient(http);
        foreach (var (surface, lemma, expected) in new[] {
            ("Went", "go", "去"), ("wrote", "write", "写"), ("feet", "foot", "脚"),
            ("architects", "architect", "建筑师"), ("buildings", "building", "建筑"),
            ("improved", "improve", "改"), ("cities", "city", "城市"), ("largest", "large", "大") })
        {
            var item = await client.LookupAsync(surface, TranslationDirection.Auto, false, default);
            Require(item.Word?.Headword == surface && item.Word.Origin?.Lemma == lemma &&
                item.Word.Phonetic == EnglishPronunciation.FindPhonetic(surface) &&
                item.Word.ReadingLine.Contains(lemma) && item.Translation?.Text.Contains(expected) == true &&
                !item.Translation.Text.Contains("https://") && !item.Translation.Text.Contains('\t'),
                "Headword, surface pronunciation and attributed inflection: " + surface);
        }
        Require(EnglishLexicon.FindSync("went")!.Senses.All(x => x.PartOfSpeech == "v.") &&
            EnglishLexicon.FindSync("feet")!.Senses.All(x => x.PartOfSpeech == "n."), "Filter unrelated source parts of speech");
        Console.WriteLine("PASS inflections retain spelling, sound, lemma and compatible POS");

        foreach (var (word, needed) in new[] { ("leaves","叶子"),("leaves","离开"),("axes","坐标轴"),("axes","斧头"),
            ("US","美国"),("us","我们"),("May","五月"),("may","可能"),("windows","窗口"),("Windows","操作系统") })
            Require(EnglishLexicon.FindSync(word)?.Translation.Contains(needed) == true, "Preserve homographs: " + word);
        foreach (var bad in new[]{"projectss","runned","goed","walkeding","zzzzfixtureunknown","word@email.invalid"})
            Require((await client.LookupAsync(bad, TranslationDirection.Auto, false, default)).Translation is null, "No guessed meaning for " + bad);
        Require(fixture.Requests.Count == 0, "Offline hit and miss must both stay offline");
        Console.WriteLine("PASS case-sensitive readings, ambiguous forms and no guessed suffix fallback");

        var localPath = Path.Combine(directory, "forms.json");
        var lib = new LocalLibrary(localPath);
        lib.Load();
        var hit = EnglishLexicon.FindSync("went")!;
        lib.AddFavorite(new LibraryEntry("went", hit.Translation, DateTimeOffset.Now, hit, UserNote: "synthetic note"));
        var reopened = new LocalLibrary(localPath);
        reopened.Load();
        var saved = reopened.Favorites.Single();
        Require(saved.Original == "went" && saved.Word is { Origin: not null } reopenedWord &&
            reopenedWord.Origin == hit.Origin && reopenedWord.ReadingLine.Contains("go 的过去式") &&
            saved.UserNote == "synthetic note" && reopened.SavedNote("go") == "", "Do not merge lemma and original note keys");
        Require(EnglishLexicon.FindKeyword("went") is { Phonetic: null, Origin.Lemma: "go" }, "Keyword lookup avoids IPA");
        Console.WriteLine("PASS independent note identity and inflection evidence survive save and reopen");
    }

    private static async Task VerifyDictionaryAsync()
    {
        using var rows = new StringReader("diastole\t[医] 舒张期, 心室放松并充盈的阶段\nDiastole\t自造专名\nAC\t空调");
        var index = new EnglishLexicon.DefinitionIndex(rows);
        Require(index.Find("Diastole") == "自造专名" && index.Find("diastole") == "[医] 舒张期, 心室放松并充盈的阶段" &&
            index.Find("DIASTOLE") == index.Find("diastole") && index.Find("ac") == index.Find("AC"),
            "Exact dictionary case wins, with a case-insensitive fallback");
        var parsed = EnglishLexicon.ParseSenses(@"[医] n. 专业义项\nn. 通用义项\n[计] 编程义项\nadj. [法] 法律义项\n[化] [药] 药品\n[医]");
        Require(parsed.Select(sense => (sense.PartOfSpeech, sense.Definition, sense.Subject)).SequenceEqual(
            new (string, string, string?)[] { ("n.", "通用义项", null), ("n.", "专业义项", "医"), ("", "编程义项", "计"),
                ("adj.", "法律义项", "法"), ("", "药品", "化、药") }),
            "General definitions sort first without merging specialist tags into parts of speech");

        var handler = new TestHandler { Response = """{"responseStatus":200,"responseData":{"translatedText":"心脏舒张阶段"}}""" };
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var offline = await translator.LookupAsync("Diastole", TranslationDirection.Auto, false, default);
        Require(offline.Translation?.Text == "舒张期, 心室放松并充盈的阶段" && offline.Word?.Senses.Single().Subject == "医" &&
            handler.Requests.Count == 0, "Bundled Diastole has a medical gloss and offline lookup stays local");
        var online = await translator.LookupAsync("Diastole", TranslationDirection.Auto, true, default);
        Require(online.Translation?.Text == "心脏舒张阶段" && online.Word?.PrimaryDefinition == "心脏舒张阶段" &&
            online.Word.Senses.Single().Subject == "医" && handler.Requests.Single().Text == "Diastole",
            "An online gloss takes priority while keeping the specialist definition");
        handler.Response = """{"responseStatus":429}""";
        var unavailable = await translator.LookupAsync("diastole", TranslationDirection.Auto, true, default);
        Require(unavailable.Translation?.Text == offline.Translation?.Text && unavailable.Word?.PreferredGloss is null,
            "A failed online lookup preserves the local specialist definition");
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"[医] 心搏"}}""";
        var specialized = await translator.LookupAsync("DIASTOLE", TranslationDirection.Auto, true, default);
        Require(specialized.Translation?.Text == offline.Translation?.Text && specialized.Word?.PreferredGloss is null,
            "An explicitly labelled specialist response does not replace the local gloss");
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":" dIaStOlE "}}""";
        var echo = await translator.LookupAsync("DiAsToLe", TranslationDirection.Auto, true, default);
        Require(echo.Translation?.Text == offline.Translation?.Text && echo.Word?.PreferredGloss is null,
            "A case-insensitive online echo yields the local definition");
        int requests = handler.Requests.Count;
        await translator.LookupAsync("record", TranslationDirection.Auto, true, default);
        Require(handler.Requests.Count == requests, "General local word senses do not trigger network calls");
        Console.WriteLine("PASS dictionary case priority, standard parts of speech, subject order and online fallback");
    }

    private static async Task VerifyOnlineDeadlineAsync()
    {
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new TestHandler { Gate = unblock.Task });
        var translator = new TranslationClient(http);
        var timer = Stopwatch.StartNew();
        try
        {
            var result = await translator.LookupAsync("Diastole", TranslationDirection.Auto, true, default);
            Require(result.Translation?.Text == "舒张期, 心室放松并充盈的阶段" && result.Word?.PreferredGloss is null &&
                timer.ElapsedMilliseconds is >= 2800 and < 3800,
                $"A stalled HTTP handler must fall back around 3000 ms, elapsed: {timer.ElapsedMilliseconds} ms");
            Console.WriteLine($"PASS stalled online request falls back after {timer.ElapsedMilliseconds} ms");
        }
        finally { unblock.TrySetResult(); }
    }

    private static void VerifyClipboardAndExport(string directory)
    {
        Require(ClipboardTextReader.Read(() => "  Hello\r\nworld  ").Text == "Hello\r\nworld", "Clipboard text preserves internal lines");
        Require(ClipboardTextReader.Read(() => "  ").Code == "CLIPBOARD_EMPTY", "Empty clipboard text rejected");
        Require(ClipboardTextReader.Read(() => new string('x', TranslationClient.MaxInputLength + 1)).Code == "TOO_LONG",
            "Oversized clipboard text rejected");
        Require(ClipboardTextReader.Read(() => throw new ExternalException()).Code == "CLIPBOARD_BUSY", "Clipboard busy handled");

        var entry = new LibraryEntry("# 原文\t\"引用\"\n继续", "<b>译文</b>\r\n第二行", DateTimeOffset.Now,
            Context: "原句\t\"摘录\"\n后半句");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "vocabulary.tsv");
        VocabularyExport.SaveAnkiTsv(path, [entry, new("empty context", "空上下文", DateTimeOffset.Now)]);
        using var input = new StreamReader(path, new UTF8Encoding(false, true));
        Require(input.ReadLine() == "#separator:Tab" && input.ReadLine() == "#html:false" &&
                input.ReadLine() == "#columns:原文\t译文\tContext", "Anki TSV field metadata");
        using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(input);
        parser.SetDelimiters("\t");
        parser.HasFieldsEnclosedInQuotes = true;
        parser.TrimWhiteSpace = false;
        var fields = parser.ReadFields();
        Require(fields is { Length: 3 } && fields[0].ReplaceLineEndings() == entry.Original.ReplaceLineEndings() &&
                fields[1].ReplaceLineEndings() == entry.Translation.ReplaceLineEndings() &&
                fields[2].ReplaceLineEndings() == entry.Context!.ReplaceLineEndings() &&
                parser.ReadFields() is { Length: 3 } empty && empty[2] == "" && parser.EndOfData,
            "Anki TSV handles tabs, multiline text, quotes, comments and CJK");
        Require(TextCleanup.JoinWrappedLines("A trans-\r\nlation across\nlines.\n\n中文换\n行。") ==
            "A translation across lines.\n\n中文换行。", "Wrapped text keeps paragraphs, joins words and handles each script");
        Require(TextCleanup.SentenceAt("First. Keep a record of each change. Then save.", 14, 6) ==
            "Keep a record of each change.", "Context contains the selected word's sentence");
        var legacyPath = Path.Combine(directory, "legacy-options.json");
        File.WriteAllText(legacyPath, """{"OnlineEnabled":false,"Favorites":[],"History":[]}""");
        var legacy = new LocalLibrary(legacyPath);
        legacy.Load();
        Require(legacy.JoinWrappedLines, "Line cleanup defaults on for existing profiles");
        legacy.SetJoinWrappedLines(false);
        legacy.Load();
        Require(!legacy.JoinWrappedLines, "The line-cleanup preference remains off after reopening");
        Console.WriteLine("PASS explicit clipboard input validation and Anki TSV round-trip");
    }

    private static void VerifyRegionCrop()
    {
        Require(AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new IntPtr(-4)),
            "Capture host uses Per-Monitor V2 screen coordinates");
        var bounds = new System.Drawing.Rectangle(0, 0, 120, 80);
        var region = RegionCaptureDialog.GetSelection(new(110, 70), new(-20, 10), bounds);
        Require(region == new System.Drawing.Rectangle(0, 10, 110, 60), "Reverse drag and clipping to physical pixels");
        Require(RegionCaptureDialog.GetSelection(new(25, 25), new(25, 25), bounds).Width == 0, "Click without drag has no area");
        using var bitmap = new System.Drawing.Bitmap(120, 80, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        bitmap.SetPixel(7, 11, System.Drawing.Color.FromArgb(255, 51, 102, 153));
        var cropped = RegionCaptureDialog.Crop(bitmap, new(7, 11, 20, 25));
        var pixels = new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        pixels.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        Require(cropped.IsFrozen && cropped.Format == PixelFormats.Bgr32 && cropped.PixelWidth == 20 && cropped.PixelHeight == 25 &&
            pixel.SequenceEqual(new byte[] { 153, 102, 51, 255 }), "GDI crop returns the selected pixel and dimensions");
        foreach (double scale in new[] { 1.25, 1.5, 2.0 })
        {
            var monitor = new System.Drawing.Rectangle(-2560, -200, 2560, 1440);
            var start = new System.Drawing.Point(monitor.X + (int)(80 * scale), monitor.Y + (int)(120 * scale));
            var end = new System.Drawing.Point(monitor.X + (int)(200 * scale), monitor.Y + (int)(160 * scale));
            var selection = RegionCaptureDialog.GetSelection(end, start, monitor);
            Require(selection.Location == start && selection.Width == (int)(120 * scale) && selection.Height == (int)(40 * scale),
                $"Physical selection does not rescale at {scale:P0}, including negative origins");
        }
        Console.WriteLine("PASS screenshot region clipping and actual bitmap crop");
    }

    private static async Task VerifyOcrRecoveryAsync(string directory)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 300, 42));
            drawing.DrawText(new FormattedText("SAVE A COPY", CultureInfo.GetCultureInfo("en-US"),
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 26, Brushes.White, 1), new Point(18, 3));
        }
        var small = new RenderTargetBitmap(300, 42, 96, 96, PixelFormats.Pbgra32);
        small.Render(visual);
        small.Freeze();
        var raster = OcrRaster.FromImage(small, 3200).EnlargeIfSmall(3200);
        Require(raster is { Width: 624, Height: 108 } && raster.Pixels[0] < 10,
            "Small screenshots get 2× enlargement and 12 px dark padding");
        var enhanced = raster.StretchContrast(out bool inverted);
        Require(inverted && enhanced.Pixels[0] > 245 && enhanced.Pixels.Min() < 10,
            "Contrast fallback maps a dark background to white and keeps dark text");
        var attempts = new List<string>();
        string result = await ImageOcr.RecognizeWithFallbackAsync(raster, ["en-US", "zh-Hans-CN"], (tag, input, _) =>
        {
            attempts.Add(tag);
            return Task.FromResult(attempts.Count == 1 ? "" : tag == "en-US" ? "AB" : "完整文字");
        }, default);
        Require(attempts.SequenceEqual(new[] { "en-US", "en-US", "zh-Hans-CN" }) && result == "完整文字",
            "Blank primary result retries preprocessing and compares the second installed language");
        OcrDiagnostics.LogPath = Path.Combine(directory, "ocr-debug.log");
        try
        {
            var real = await ImageOcr.ReadAsync(small, TranslationDirection.EnglishToChinese, default);
            Require(real.Replace(" ", "").Contains("SAVEACOPY", StringComparison.OrdinalIgnoreCase),
                $"Windows OCR recognizes the small dark screenshot: {real}");
            Require(File.ReadAllText(OcrDiagnostics.LogPath).Contains("prepared_px=624x108"), "OCR records dimensions and attempts locally");
            try
            {
                await ImageOcr.ReadAsync(small, TranslationDirection.Auto, default, "zz-ZZ");
                throw new Exception("Missing language unexpectedly succeeded");
            }
            catch (InvalidOperationException ex)
            {
                Require(ex.Message.Contains("缺少 Windows OCR") && ex.Message.Contains("zz-ZZ"), "A missing language has actionable feedback");
            }
        }
        finally { OcrDiagnostics.LogPath = null; }
        Console.WriteLine("PASS small dark OCR, fallback language selection and missing-pack feedback");
    }

    private static async Task VerifyQuickPopupAsync(string directory, string[] args)
    {
        var library = new LocalLibrary(Path.Combine(directory, "quick-library.json"));
        library.Load();
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var main = new ProbeWindow(translator, library, "");
        var search = (TextBox)main.FindName("FavoriteSearch");
        var favorites = (ListBox)main.FindName("FavoritesList");
        LibraryEntry? opened = null;
        var popup = new QuickTranslationPopup(translator, library, (_, entry) => opened = entry, main.RefreshLibrary);
        main.OnlineDisabled += popup.Dismiss;
        var surface = (FrameworkElement)popup.FindName("QuickSurface");
        var output = (TranslationTextView)popup.FindName("QuickText");
        var save = (Button)popup.FindName("SaveButton");
        var close = (Button)popup.FindName("CloseButton");
        var details = (Button)popup.FindName("OpenButton");
        var clipboard = (Button)popup.FindName("ClipboardButton");
        string? copied = null;
        typeof(QuickTranslationPopup).GetField("_writeClipboard", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(popup, (Action<string>)(text => copied = text));
        var shortcut = typeof(QuickTranslationPopup).GetMethod("ResolveShortcut", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Action? Resolve(int key, bool control, bool overCard) => (Action?)shortcut.Invoke(popup, [key, control, overCard]);
        int clipboardCommands = 0;
        popup.ClipboardRequested += () => clipboardCommands++;
        surface.Opacity = 0; // Exercise the real popup HWND without covering the user's work.

        await popup.PresentAsync(new("NO_TEXT_PATTERN", "UIA unavailable", "", 0), TranslationDirection.Auto);
        Require(clipboard.Visibility == Visibility.Visible && handler.Requests.Count == 0,
            "Failed selection offers an explicit fallback without starting translation");
        clipboard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(clipboardCommands == 1, "Fallback button invokes the clipboard command");
        await popup.PresentAsync(new("PROTECTED", "", "", 0), TranslationDirection.Auto);
        Require(clipboard.Visibility == Visibility.Collapsed, "Protected fields do not offer a clipboard fallback shortcut");

        await popup.PresentAsync(new("OK", "", "Look up a sentence", 21), TranslationDirection.Auto);
        Require(popup.IsOpen && !save.IsEnabled && handler.Requests.Count == 0 &&
            output.Text.Contains("启用联网"), "Quick card respects offline preference");
        popup.Dismiss();
        library.SetOnline(true);

        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"外部模拟释义"}}""";
        GetCursorPos(out var before);
        await popup.PresentAsync(new("OK", "", "resilient", 21), TranslationDirection.Auto);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        GetCursorPos(out var after);
        Require(popup.IsOpen && !main.IsVisible && output.Text.Contains("迅速恢复") && save.IsEnabled && handler.Requests.Count == 0,
            "Selected text displays in the quick card without opening the main window");
        Require(PresentationSource.FromVisual(surface) is HwndSource host && host.Handle != IntPtr.Zero,
            "Quick card has a real popup HWND");
        var native = (HwndSource)PresentationSource.FromVisual(surface)!;
        Require((GetWindowLong(native.Handle, -20) & 0x08000000) != 0, "Popup uses the Win32 no-activate style");
        Require(GetWindowRect(native.Handle, out var rect), "Quick card has native bounds");
        Require(IsNear(before, rect) || IsNear(after, rect), $"Quick card is near the mouse. Bounds {rect.Left},{rect.Top},{rect.Right},{rect.Bottom}");
        Console.WriteLine($"PASS native quick popup placement and no-activate style at {rect.Left},{rect.Top} ({rect.Right - rect.Left} × {rect.Bottom - rect.Top} px)");

        using (File.Open(Path.Combine(directory, "quick-library.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(library.Favorites.Count == 0 && popup.IsOpen && save.IsEnabled &&
                ((TextBlock)popup.FindName("QuickStatus")).Text == "本地记录保存失败",
                "Failed write keeps the card open with a retry");
        }
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(library.Favorites.Count == 1 && !popup.IsOpen && output.Text.Length == 0,
            "Successful save dismisses the quick card");
        search.Text = "迅速恢复";
        Require(favorites.Items.Count == 1, "Find the new favorite by translation");
        search.Text = "RESILIENT";
        Require(favorites.Items.Count == 1, "Find the new favorite by source text");
        search.Text = "missing";
        Require(favorites.Items.Count == 0, "No unrelated favorites match the query");

        await popup.PresentAsync(new("OK", "", "resilient", 21), TranslationDirection.Auto);
        Require(save.IsEnabled && System.Windows.Automation.AutomationProperties.GetName(save) == "取消收藏",
            "Returning to a saved entry shows the active star");
        var saved = library.Favorites.Single();
        Require(Resolve(0x44, true, false) is null && Resolve(0x1b, false, false) is not null,
            "Ctrl+D is scoped to the card and Escape remains available");
        Resolve(0x44, true, true)!();
        Require(popup.IsOpen && library.Favorites.Count == 0 &&
            System.Windows.Automation.AutomationProperties.GetName(save) == "收藏", "The card can remove an existing favorite");
        library.AddFavorite(saved);
        var reopened = new LocalLibrary(Path.Combine(directory, "quick-library.json"));
        var mainFavorite = (Button)main.FindName("FavoriteButton");
        typeof(ProbeWindow).GetMethod("DisplayTranslation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(main, [saved]);
        search.Text = "";
        favorites.SelectedItem = saved;
        typeof(ProbeWindow).GetMethod("RemoveFavorite_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(main, [main, new RoutedEventArgs(Button.ClickEvent)]);
        reopened.Load();
        Require(mainFavorite.IsEnabled && save.IsEnabled && popup.IsOpen && reopened.Favorites.Count == 0,
            "Removing the current favorite restores both buttons and updates disk");
        mainFavorite.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        reopened.Load();
        Require(mainFavorite.IsEnabled && ((TextBlock)main.FindName("FavoriteLabel")).Text == "已收藏" &&
            System.Windows.Automation.AutomationProperties.GetName(save) == "取消收藏" && reopened.Favorites.Count == 1,
            "Resaving the current item keeps the main toggle enabled and synchronizes both buttons and disk");
        details.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!popup.IsOpen && opened?.Original == "resilient" && opened.Word is { Senses.Count: > 0 },
            "Details passes the existing result to the main window");
        await popup.PresentAsync(new("OK", "", "resilient", 21), TranslationDirection.Auto);
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!popup.IsOpen && output.Text.Length == 0, "Close hides the quick card and clears its text");
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = delayed.Task;
        var pending = popup.PresentAsync(new("OK", "", "Late response", 21), TranslationDirection.Auto);
        Require(popup.IsOpen && output.Text == "正在翻译…", "Quick card shows progress");
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        handler.Gate = null;
        delayed.SetResult();
        await pending;
        Require(!popup.IsOpen && library.History.Count == 1 && output.Text.Length == 0,
            "Late response does not reopen the card or save to history");
        delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = delayed.Task;
        pending = popup.PresentAsync(new("OK", "", "Turn off networking", 21), TranslationDirection.Auto);
        ((Button)main.FindName("OnlineButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        delayed.SetResult();
        handler.Gate = null;
        await pending;
        Require(!library.OnlineEnabled && !popup.IsOpen && library.History.Count == 1,
            "Disabling online translation also cancels the quick card");
        library.SetOnline(true);
        reopened.Load();
        Require(reopened.Favorites.Single().Original == "resilient", "Quick favorite persists");
        Console.WriteLine("PASS quick translation, favorite, search, close and cancel");

        library.SetRecordHistory(false);
        var reportWord = (await EnglishLexicon.FindAsync("record"))!;
        library.AddHistory(new("record", reportWord.Translation, DateTimeOffset.Now, reportWord));
        library.AddHistory(new("record", reportWord.Translation, DateTimeOffset.Now, reportWord));
        delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = delayed.Task;
        Task<LookupResponse>? transferred = null;
        popup.TranslationHandedOff += (source, operation, _) =>
        {
            Require(source == "Continue this sentence", "Pending lookup retains its original text");
            transferred = operation;
        };
        int requestsBeforeHandoff = handler.Requests.Count;
        pending = popup.PresentAsync(new("OK", "", "Continue this sentence", 5), TranslationDirection.Auto);
        details.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!popup.IsOpen && transferred is { IsCompleted: false }, "Opening the main view transfers the live request");
        handler.Gate = null;
        delayed.SetResult();
        await pending;
        Require((await transferred!).Translation is not null && handler.Requests.Count == requestsBeforeHandoff + 1,
            "Opening the main view finishes the same translation without a second request");
        var senses = (ItemsControl)popup.FindName("QuickSenses");
        var headword = (TextBlock)popup.FindName("HeadwordText");
        var core = (TextBlock)popup.FindName("CoreMeaning");
        var divider = (Border)popup.FindName("SenseDivider");
        library.SetOnline(false);
        await popup.PresentAsync(new("OK", "", "Diastole", 5), TranslationDirection.Auto);
        Require(core.Text == "舒张期、心室放松并充盈的阶段" && divider.Visibility == Visibility.Collapsed && senses.Items.Count == 0,
            "An unlabelled single definition is shown once despite punctuation differences");
        await popup.PresentAsync(new("OK", "", "AC", 5), TranslationDirection.Auto);
        var compactDefinition = SenseRow(0, "SenseDefinition");
        Require(SenseRow(0, "PartLabel").Visibility == Visibility.Hidden &&
            Math.Abs((compactDefinition.TranslatePoint(new Point(), surface).X - headword.TranslatePoint(new Point(), surface).X) - 32) < 1 &&
            new System.Windows.Documents.TextRange(((TextBlock)SenseRow(1, "SenseDefinition")).ContentStart,
                ((TextBlock)SenseRow(1, "SenseDefinition")).ContentEnd).Text.EndsWith("· 电"),
            "Unlabelled definitions stay aligned to the 32px sense column and field notes follow their definitions");
        library.SetOnline(true);
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"心脏舒张阶段"}}""";
        await popup.PresentAsync(new("OK", "", "Diastole", 5), TranslationDirection.Auto);
        Require(core.Text == "心脏舒张阶段" && senses.Items.Count == 1 &&
            divider.Visibility == Visibility.Visible && handler.Requests[^1].Text == "Diastole",
            "An online gloss appears above the different local specialist sense");

        const string sampleContext = "Keep a record of each change.";
        await popup.PresentAsync(new("OK", "", "record", 5, Context: sampleContext), TranslationDirection.Auto);
        var expandSenses = (Button)popup.FindName("MoreSenses");
        Require(senses.Items.Count == 3 && expandSenses.Visibility == Visibility.Visible &&
            ((TextBlock)popup.FindName("WordIpa")).Text.Length > 0, "Real word senses are capped to <=3 POS groups and IPA is visible");
        var labels = senses.Items.Cast<DisplayedWordSense>().Select(sense => sense.PartOfSpeech).ToArray();
        double headwordX = headword.TranslatePoint(new Point(), surface).X;
        var offsets = Enumerable.Range(0, 3).Select(index =>
            SenseRow(index, "SenseDefinition").TranslatePoint(new Point(), surface).X - headwordX).ToArray();
        Require(labels.SequenceEqual(["n.", "vt.", "vi."]) && offsets.All(x => Math.Abs(x - 32) < 1),
            $"Record keeps three default aligned quiet POS columns. Labels: {string.Join(" ", labels)}. Offsets: {string.Join(", ", offsets)}");
        Console.WriteLine("PASS WPF word card core fallback, detail deduplication, left alignment and specialist notes");

        FrameworkElement SenseRow(int index, string name)
        {
            surface.UpdateLayout();
            var row = (ContentPresenter)senses.ItemContainerGenerator.ContainerFromIndex(index);
            return (FrameworkElement)senses.ItemTemplate.FindName(name, row);
        }
        var ipa = (TextBlock)popup.FindName("WordIpa");
        Require(ipa.TranslatePoint(new Point(), surface).Y > headword.TranslatePoint(new Point(), surface).Y,
            "Multiple pronunciations sit on their own line");
        var familiarBar = (Border)popup.FindName("FamiliarBar");
        var familiarText = (TextBlock)popup.FindName("FamiliarSummaryText");
        Require(familiarBar.Visibility == Visibility.Visible && familiarText.Text == "2×", "Repeated lookups show the inline 2× familiar micro-badge");
        expandSenses.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(senses.Items.Count > 3 && popup.IsOpen, "All senses expand inside the card");
        await VerifyCardAtWorkAreaEdgeAsync(surface, "expanded word");
        expandSenses.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(senses.Items.Count == 3, "Senses collapse inside the card");
        var popupSpeaker = (Button)popup.FindName("WordSpeak");
        Require(popupSpeaker.Content is System.Windows.Shapes.Path &&
            System.Windows.Automation.AutomationProperties.GetName(popupSpeaker) == "朗读英文", "The popup exposes the same speaker control");
        string? preview = args.FirstOrDefault(arg => arg.StartsWith("--quick-preview=", StringComparison.Ordinal))?["--quick-preview=".Length..];
        async Task CaptureCardAsync(string path)
        {
            popup.IsOpen = false;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            surface.Opacity = 1;
            surface.Measure(new Size(500, 400));
            surface.Arrange(new Rect(surface.DesiredSize));
            SaveVisual(surface, surface.DesiredSize, path);
            surface.Opacity = 0;
            popup.IsOpen = true;
        }
        if (preview is not null) await CaptureCardAsync(preview);
        Require(Resolve(0x50, false, false) is null, "Pin shortcut requires card focus");
        Resolve(0x50, false, true)!();
        Require(System.Windows.Automation.AutomationProperties.GetName((Button)popup.FindName("PinButton")) == "取消钉住并关闭",
            "Pin action changes the state");
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(popup.IsOpen && ((TextBlock)popup.FindName("RepeatHint")).Visibility == Visibility.Collapsed &&
            library.Favorites.Single(item => item.Original == "record").Context == sampleContext,
            "Pin preserves the card on save, the repeat hint hides, and the context persists");
        Resolve(0x50, false, true)!();
        Require(!popup.IsOpen, "Unpin closes the card");
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"给每次修订留一份简短记录。记下日期，用一句话说明改了什么，再写下想回头核对的问题。"}}""";
        await popup.PresentAsync(new("OK", "", "Keep a brief record of each revision. Include the date, one sentence about what changed, and any question you want to revisit.", 0), TranslationDirection.Auto);
        var sourcePreview = (TextBlock)popup.FindName("SourceLabel");
        var sourceToggle = (Button)popup.FindName("SourceToggle");
        Require(sourcePreview.MaxHeight == 44 && sourceToggle.Visibility == Visibility.Visible && output.FontSize == 14.5, "Sentence shows a two-line source preview");
        var resultIcon = (System.Windows.Shapes.Path)popup.FindName("CopyIcon");
        var initialGeometry = resultIcon.Data;
        Resolve(0x43, true, true)!();
        Require(copied == output.Text && resultIcon.Data != initialGeometry, "Copy shortcut copies the result and applies inline feedback");
        var start = output.Document.ContentStart.GetNextInsertionPosition(System.Windows.Documents.LogicalDirection.Forward)!;
        output.Selection.Select(start, start.GetPositionAtOffset(3)!);
        string selected = output.Selection.Text;
        Resolve(0x43, true, true)!();
        Require(selected.Length > 0 && copied == selected, "Copy respects an active text selection");
        output.Selection.Select(start, start);
        await Task.Delay(1400);
        Require(resultIcon.Data == initialGeometry, "Copy feedback returns to the original icon");
        if (preview is not null) await CaptureCardAsync(Path.ChangeExtension(preview, ".sentence.png"));
        var direction = (Button)popup.FindName("DirectionButton");
        direction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(((TextBlock)popup.FindName("DirectionLabel")).Text == "中 → 英" &&
            handler.Requests[^1].Pair == "zh-CN|en" && popup.IsOpen, "Reversing direction starts a new lookup in the existing card");
        await popup.PresentAsync(new("OK", "", "A trans-\nlation line.", 0), TranslationDirection.EnglishToChinese);
        Require(handler.Requests[^1].Text == "A translation line.", "The popup submits cleaned wrapped text");
        sourceToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(sourcePreview.MaxHeight > 44, "The source preview expands");
        handler.Response = JsonSerializer.Serialize(new
        {
            responseStatus = 200,
            responseData = new
            {
                translatedText = "做阅读笔记时，可以先写下作者试图回答的问题，再用自己的话复述主要观点。保留一两个最有说服力的例子，就足以在下次回顾时恢复上下文。\n\n遇到含义不明确的术语时，先标记所在的句子。相同的词在不同段落中可能指向不同的对象，把解释单独抄下来有时反而会丢失关键线索。\n\n如果准备引用原文，记下出处和页码，并在整理时把摘录与自己的判断分开。这样即使过了几周，也能辨认哪些内容需要回到原文核对。\n\n最后留出几分钟检查笔记。可以删去重复的句子，把相关内容并到同一个小节，保留仍然没有答案的问题。"
            }
        });
        await popup.PresentAsync(new("OK", "", string.Concat(Enumerable.Repeat("Read the original sentence. ", 8)), 0), TranslationDirection.Auto);
        Require(surface.Width <= 500 && surface.Width > 400 && output.MaxHeight <= 400 &&
            ((Border)popup.FindName("SourceFrame")).Visibility == Visibility.Collapsed &&
            ((Border)popup.FindName("LongHint")).Visibility == Visibility.Visible, "Long paragraphs widen the card and keep the source in the main window");
        if (preview is not null) await CaptureCardAsync(Path.ChangeExtension(preview, ".long.png"));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var fade = (Border)popup.FindName("ScrollFade");
        var longExpand = (Button)popup.FindName("LongExpandButton");
        await VerifyCardAtWorkAreaEdgeAsync(surface, "long paragraph");
        Require(fade.Visibility == Visibility.Collapsed &&
            output.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled &&
            output.OpacityMask is System.Windows.Media.LinearGradientBrush,
            "Collapsed long card disables scrollbar and uses OpacityMask fade without white overlay strip");
        longExpand.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(output.VerticalScrollBarVisibility == ScrollBarVisibility.Auto && output.OpacityMask is null,
            "Expanded long card enables Auto scrollbar and clears OpacityMask");
        popup.Dismiss();
        main.SetActiveHotkeys("Ctrl+Shift+Q", "Alt+Shift+S");
        Require(Equals(((Button)main.FindName("SelectionHotkeyButton")).Content, "Ctrl+Shift+Q"), "Settings shows the active shortcut");
        var tabs = (TabControl)main.FindName("Tabs");
        tabs.SelectedIndex = 3;
        Require(((ComboBox)main.FindName("OcrLanguageBox")).Items.Count > 0, "Settings shows detected OCR choices");

        var work = new Rect(-1920, 0, 1920, 1040);
        var selection = new Rect(-460, 160, 410, 72);
        var size = new Size(430, 230);
        var position = QuickPopupPlacement.Find(work, selection, new Point(-72, 176), size, 10);
        var area = new Rect(position, size);
        Require(work.Contains(area) && !selection.IntersectsWith(area), "Placement fits a negative-coordinate monitor and avoids selected text");

        if (args.Contains("--ocr"))
        {
            var fixture = RenderImage("你好世界");
            var translated = (TranslationTextView)main.FindName("TranslationText");
            var original = (TextBox)main.FindName("SourceText");
            handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"Hello world"}}""";
            await main.RecognizeScreenshotAsync(fixture, translate: true);
            Require(original.Text.Contains("你好世界") && translated.Text == "Hello world", "Screenshot OCR automatically feeds translation");
            await popup.PresentImageAsync(fixture, TranslationDirection.Auto);
            Require(popup.IsOpen && output.Text == "Hello world" && save.IsEnabled, "Region OCR arrives in the compact popup");
            Require(((Border)popup.FindName("OcrBadge")).Visibility == Visibility.Visible &&
                ((Border)popup.FindName("SourceFrame")).Visibility == Visibility.Visible && sourcePreview.Text.Contains("你好世界"),
                "OCR retains the recognized source next to the translation");
            Resolve(0x0d, false, true)!();
            Require(opened?.Original.Contains("你好世界") == true && opened.Translation == "Hello world" && !popup.IsOpen,
                "Opening the main window passes the recognized source and translation");
            if (preview is not null)
            {
                var ocrLanguage = library.OcrLanguage;
                var englishOcr = ImageOcr.InstalledLanguages().FirstOrDefault(language => language.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
                if (englishOcr is not null) library.SetOcrLanguage(englishOcr.LanguageTag);
                handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"保存一份副本。"}}""";
                await popup.PresentImageAsync(RenderImage("SAVE A COPY", "Segoe UI"), TranslationDirection.EnglishToChinese);
                library.SetOcrLanguage(ocrLanguage);
                Require(sourcePreview.Text.Replace(" ", "").Equals("SAVEACOPY", StringComparison.OrdinalIgnoreCase) &&
                    output.Text == "保存一份副本。", $"OCR preview source: {sourcePreview.Text}");
                await CaptureCardAsync(Path.ChangeExtension(preview, ".ocr.png"));
            }
            var canceled = popup.PresentImageAsync(RenderImage("请勿发送这条识别测试"), TranslationDirection.Auto);
            int beforeCancel = handler.Requests.Count;
            popup.Dismiss();
            await canceled;
            Require(!popup.IsOpen && handler.Requests.Count == beforeCancel, "Closing the OCR popup cancels the handoff to translation");
            library.SetOnline(false);
            int previous = handler.Requests.Count;
            await main.RecognizeScreenshotAsync(fixture, translate: true);
            Require(original.Text.Contains("你好世界") && translated.Text.Length == 0 && handler.Requests.Count == previous,
                "Screenshot OCR respects offline preference");
            Console.WriteLine("PASS synthetic screenshot through WPF OCR-to-translation flow");
        }
        popup.Release();
        main.CloseForExit();
        if (args.Contains("--ocr")) await VerifyOcrHandoffAsync(directory);
        await VerifyLibraryPagesAsync(directory, args);
    }

    private static async Task VerifyLibraryPagesAsync(string directory, string[] args)
    {
        var converter = new DefinitionSummaryConverter();
        const string legacy = "[医] 心搏\r\nn. [计] 记录\r\n保留正文 [附注]";
        Require((string)converter.Convert(legacy, typeof(string), "SingleLine", CultureInfo.InvariantCulture) ==
            "心搏 n. 记录 保留正文 [附注]" &&
            (string)converter.Convert(legacy, typeof(string), "", CultureInfo.InvariantCulture) ==
            "心搏\r\nn. 记录\r\n保留正文 [附注]", "Legacy labels only disappear from summary rendering");
        var library = new LocalLibrary(Path.Combine(directory, "page-library.json"));
        library.Load();
        var now = new DateTimeOffset(DateTime.Today.AddHours(14).AddMinutes(26));
        var word = await EnglishLexicon.FindAsync("record");
        var old = new LibraryEntry("Keep the original notes.", "保留原始笔记。", now.AddDays(-3).AddMinutes(21));
        var yesterday = new LibraryEntry("Read the preceding paragraph.", "阅读上一段。", now.AddDays(-1).AddHours(-4));
        var today = new LibraryEntry("record", word!.Translation, now, word, "Keep a record of each change.");
        foreach (var entry in new[] { old, yesterday, today }) library.AddHistory(entry);
        library.AddFavorite(today);
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var window = new ProbeWindow(new TranslationClient(http), library, "");
        try
        {
            var history = (ListBox)window.FindName("HistoryList");
            Require(history.Items.Groups?.Cast<System.Windows.Data.CollectionViewGroup>().Select(group => group.Name).SequenceEqual(
                new[] { "今天", "昨天", "更早" }) == true, "History groups entries by local day");
            var search = (TextBox)window.FindName("HistorySearch");
            search.Text = "preceding";
            Require(history.Items.Count == 1 && Equals(history.Items.GetItemAt(0), yesterday with { LastLookedUpAt = yesterday.SavedAt }), "History search preserves the grouped result");
            search.Text = "";
            var page = args.FirstOrDefault(arg => arg.StartsWith("--preview=", StringComparison.Ordinal));
            if (page is not null)
            {
                var path = page["--preview=".Length..];
                history.SelectedItem = yesterday;
                CaptureWindow(window, Path.ChangeExtension(path, ".history.png"), window.Width, window.Height, 2);
                var examples = new List<LibraryEntry>();
                foreach (var headword in new[] { "context", "resilient" })
                {
                    var definition = (await EnglishLexicon.FindAsync(headword))!;
                    var example = new LibraryEntry(headword, definition.Translation, now, definition);
                    library.AddFavorite(example);
                    examples.Add(example);
                }
                window.RefreshLibrary();
                CaptureWindow(window, Path.ChangeExtension(path, ".favorites.png"), window.Width, window.Height, 1);
                window.SetActiveHotkeys("Alt+Q", "Alt+Shift+S");
                CaptureWindow(window, Path.ChangeExtension(path, ".settings.png"), window.Width, window.Height, 3);
                foreach (var example in examples) library.RemoveFavorite(example);
                window.RefreshLibrary();
            }
            var action = new Button { DataContext = yesterday };
            var eventArgs = new RoutedEventArgs(Button.ClickEvent);
            var handlers = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(ProbeWindow).GetMethod("HistoryFill_Click", handlers)!.Invoke(window, [action, eventArgs]);
            Require(((TextBox)window.FindName("SourceText")).Text == yesterday.Original, "History row can fill the translation workspace");
            typeof(ProbeWindow).GetMethod("HistoryFavorite_Click", handlers)!.Invoke(window, [action, eventArgs]);
            Require(library.IsFavorite(yesterday), "History row can add a favorite");
            var export = (Button)window.FindName("ExportFavoritesButton");
            Require(((string)export.Content).Contains("全部 2 条"), "The export button shows the complete export count");
            string filename = Path.Combine(directory, "export-from-page.tsv");
            typeof(ProbeWindow).GetMethod("ExportFavoritesTo", handlers)!.Invoke(window, [filename]);
            var notice = (Border)window.FindName("ExportNotice");
            Require(notice.Visibility == Visibility.Visible && File.ReadAllText(filename).Contains(yesterday.Original),
                "Export writes the file and shows the inline confirmation");
            await Task.Delay(3200);
            Require(notice.Visibility == Visibility.Collapsed, "Export confirmation dismisses after three seconds");
            library.SetOnline(true);
            var source = (TextBox)window.FindName("SourceText");
            var translate = (Button)window.FindName("TranslateButton");
            source.Text = "A trans-\nlation in the workspace.";
            translate.RaiseEvent(eventArgs);
            Require(handler.Requests[^1].Text == "A translation in the workspace.", "Main translation submits cleaned text");
            library.SetJoinWrappedLines(false);
            source.Text = "Separate\nlines";
            translate.RaiseEvent(eventArgs);
            Require(handler.Requests.Any(call => call.Text == "Separate") && handler.Requests.Any(call => call.Text == "lines"),
                "Disabling line cleanup preserves separate original lines");
            source.Text = "First. Check each context before saving. Continue.";
            source.Select(18, 7);
            translate.RaiseEvent(eventArgs);
            var save = (Button)window.FindName("FavoriteButton");
            for (int i = 0; i < 100 && !save.IsEnabled; i++) await Task.Delay(20);
            Require(save.IsEnabled, "Selected word is ready to save");
            save.RaiseEvent(eventArgs);
            var latest = new LocalLibrary(Path.Combine(directory, "page-library.json"));
            latest.Load();
            Require(latest.Favorites.Single(item => item.Original == "context").Context == "Check each context before saving.",
                "Selecting a word in the main input saves its sentence context");
            Console.WriteLine("PASS history day groups and row actions, vocabulary export scope and timed confirmation");
        }
        finally { window.CloseForExit(); }
    }

    private static async Task VerifyOcrHandoffAsync(string directory)
    {
        var library = new LocalLibrary(Path.Combine(directory, "ocr-handoff-library.json"));
        library.Load();
        library.SetOnline(true);
        var handler = new TestHandler { Response = """{"responseStatus":200,"responseData":{"translatedText":"测试交接译文"}}""" };
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var main = new ProbeWindow(translator, library, "");
        var source = (TextBox)main.FindName("SourceText");
        var output = (TranslationTextView)main.FindName("TranslationText");
        var status = (TextBlock)main.FindName("StatusText");
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<BitmapSource, TranslationDirection, CancellationToken, string?, Task<string>> read = (_, _, token, _) =>
        {
            started.SetResult(token);
            return gate.Task;
        };
        var popup = new QuickTranslationPopup(translator, library, (_, _) => { }, main.RefreshLibrary, read);
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        var open = (Button)popup.FindName("OpenButton");
        Task? handoff = null;
        popup.RecognitionHandedOff += (task, direction, cancel) => handoff = main.ContinueRecognitionAsync(task, direction, cancel);
        var fixture = RenderImage("测试截图内容");
        try
        {
            var presented = popup.PresentImageAsync(fixture, TranslationDirection.EnglishToChinese);
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(handoff is { IsCompleted: false } && !token.IsCancellationRequested && !popup.IsOpen &&
                status.Text == "正在本地识别…", "Opening the main window takes ownership and shows OCR progress");
            gate.SetResult("测试截图内容");
            await Task.WhenAll(presented, handoff!).WaitAsync(TimeSpan.FromSeconds(4));
            Require(source.Text == "测试截图内容" && output.Text == "测试交接译文" && !popup.IsOpen &&
                handler.Requests.Single() == ("测试截图内容", "en|zh-CN") && library.History.Count == 1,
                "The main window receives the OCR and translation exactly once with the original direction");

            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            presented = popup.PresentImageAsync(fixture, TranslationDirection.Auto);
            token = await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            source.Text = "keep the newer source";
            await handoff!.WaitAsync(TimeSpan.FromSeconds(4));
            Require(token.IsCancellationRequested, "Changing input cancels the transferred request");
            gate.SetResult("过时 OCR 结果");
            await presented.WaitAsync(TimeSpan.FromSeconds(4));
            Require(source.Text == "keep the newer source" && output.Text.Length == 0 && !popup.IsOpen &&
                handler.Requests.Count == 1 && library.History.Count == 1, "A late OCR result cannot overwrite new input");
            Console.WriteLine("PASS OCR handoff keeps the original task, direction and result, and rejects stale output");
        }
        finally
        {
            gate.TrySetResult("");
            popup.Release();
            main.CloseForExit();
        }
    }

    private static bool IsNear(NativePoint point, NativeRect rect) =>
        point.X >= rect.Left - 90 && point.X <= rect.Right + 90 &&
        point.Y >= rect.Top - 90 && point.Y <= rect.Bottom + 90;

    private static async Task VerifyCardAtWorkAreaEdgeAsync(FrameworkElement surface, string mode)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var work = new NativeRect();
        Require(SystemParametersInfo(0x0030, 0, ref work, 0), "Native work area is available");
        var corner = new System.Drawing.Point(work.Right - 2, work.Bottom - 2);
        typeof(QuickPopupPlacement).GetMethod("Move", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [surface, new Rect(corner.X - 60, corner.Y - 24, 60, 24), corner]);
        var host = (HwndSource)PresentationSource.FromVisual(surface)!;
        Require(GetWindowRect(host.Handle, out var rect) && rect.Left >= work.Left && rect.Top >= work.Top &&
                rect.Right <= work.Right && rect.Bottom <= work.Bottom, $"{mode} popup fits the taskbar-aware work area");
        Console.WriteLine($"PASS {mode} at native edge: card [{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}] within work [{work.Left},{work.Top},{work.Right},{work.Bottom}]");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, ref NativeRect rect, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

    private static void CaptureWindow(ProbeWindow window, string path, double width, double height, int tab)
    {
        var surface = (FrameworkElement)window.FindName("Surface");
        var tabs = (TabControl)window.FindName("Tabs");
        tabs.SelectedIndex = tab;
        var size = new Size(width, height);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
        surface.UpdateLayout();
        surface.InvalidateMeasure();
        surface.Measure(size);
        surface.Arrange(new Rect(size));
        if (tab == 0)
        {
            var action = (FrameworkElement)window.FindName("TranslateButton");
            var bottom = action.TransformToAncestor(surface).Transform(new Point(0, action.ActualHeight));
            Require(action.ActualHeight > 0 && bottom.Y < height - 5, "Action button fits preview");
        }
        SaveVisual(surface, size, path);
    }

    private static void SaveVisual(Visual surface, Size size, string path)
    {
        const int scale = 2;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        png.Save(stream);
    }

    private static string CreatePdfFixture(string directory)
    {
        string path = Path.Combine(directory, "two-pages.pdf");
        string Stream(string text)
        {
            string commands = $"BT /F1 26 Tf 28 110 Td ({text}) Tj ET\n";
            return $"<< /Length {commands.Length} >>\nstream\n{commands}endstream";
        }
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 200] /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 200] /Resources << /Font << /F1 5 0 R >> >> /Contents 7 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            Stream("FIRST PAGE"),
            Stream("SECOND PAGE")
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int index = 0; index < objects.Length; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllText(path, pdf.ToString(), Encoding.ASCII);
        return path;
    }

    private static void VerifyHotkeys()
    {
        // Use keys absent from standard keyboards and release them before returning.
        HotkeyGesture.TryParse("Ctrl+Shift+F23", out var original);
        HotkeyGesture.TryParse("Ctrl+Shift+F24", out var occupied);
        using var service = new HotkeyService();
        var first = service.Selection;
        var second = service.Capture;
        var existing = PresentationSource.CurrentSources.OfType<HwndSource>().Select(source => source.Handle).ToHashSet();
        service.Start();
        var receiver = PresentationSource.CurrentSources.OfType<HwndSource>().Single(source => !existing.Contains(source.Handle));
        Require(FindWindowEx(new IntPtr(-3), IntPtr.Zero, null, "ReadingLab-HotkeySink") == receiver.Handle,
            "Selection and capture use one HWND_MESSAGE sink");
        Require(first.TrySet(original, out var error), "Register original hotkey " + error);
        Require(first.TrySet(original, out error), "Repeated registration is idempotent " + error);
        HotkeyGesture.TryParse("Ctrl+Alt+F23", out var replacement);
        Require(UnregisterHotKey(receiver.Handle, 0xB11), "Fixture drops the old native registration behind the app");
        Require(first.TrySet(replacement, out error), "Switch an already unregistered shortcut: " + error);
        Require(first.TrySet(original, out error), "Restore original test hotkey");
        Require(second.TrySet(occupied, out error), "Register competing hotkey " + error);
        Require(!first.TrySet(occupied, out error) && first.ActiveGesture == original &&
            error.Contains("其他程序占用") && !error.Contains("1409"),
            "Win32 collision restores working shortcut");
        int selectionTriggers = 0, captureTriggers = 0;
        first.Triggered += () => selectionTriggers++;
        second.Triggered += () => captureTriggers++;
        // Send messages to the test window only, without injecting keys into the desktop.
        SendMessage(receiver.Handle, 0x0312, (IntPtr)0xB11, (IntPtr)((0x87 << 16) | 6));
        SendMessage(receiver.Handle, 0x0312, (IntPtr)0xB11, (IntPtr)((0x86 << 16) | 6));
        SendMessage(receiver.Handle, 0x0312, (IntPtr)0xB12, (IntPtr)((0x87 << 16) | 6));
        Require(selectionTriggers == 1 && captureTriggers == 1, "Both slots are routed and stale chords are skipped");
        service.DispatchSuspended = true;
        Require(first.TryDeactivate(out error) && second.TryDeactivate(out error), "Both original chords are free during recording");
        using (var competitor = new HotkeyService())
        {
            competitor.Start();
            Require(competitor.Selection.TrySet(original, out error), "Recording releases the native chord " + error);
        }
        Require(first.TrySet(original, out error), "Can revalidate a recorded chord against Win32 " + error);
        SendMessage(receiver.Handle, 0x0312, (IntPtr)0xB11, (IntPtr)((0x86 << 16) | 6));
        Require(selectionTriggers == 1, "Recorded chord does not trigger while the dialog is still open");
        service.DispatchSuspended = false;
        SendMessage(receiver.Handle, 0x0312, (IntPtr)0xB11, (IntPtr)((0x86 << 16) | 6));
        Require(selectionTriggers == 2, "Routing resumes after recording");
        service.Dispose();
        using var after = new HotkeyService();
        after.Start();
        Require(after.Selection.TrySet(original, out error) && after.Capture.TrySet(occupied, out error), "Disposal releases native chords");
        Require(first.ActiveGesture is null && second.ActiveGesture is null, "Disposed shortcut state");
        Require(HotkeyRecorder.ValidateKey(Key.Q, ModifierKeys.Alt, out var captured) is null && captured == HotkeyGesture.AltQ &&
            HotkeyRecorder.ValidateKey(Key.F8, ModifierKeys.None, out _) is null &&
            HotkeyRecorder.ValidateKey(Key.F12, ModifierKeys.Alt, out _)!.Contains("F12") &&
            HotkeyRecorder.ValidateKey(Key.Enter, ModifierKeys.None, out _) is not null &&
            HotkeyRecorder.ValidateKey(Key.Q, ModifierKeys.None, out _) is not null &&
            HotkeyRecorder.ValidateKey(Key.Q, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt, out _) is not null,
            "Recording validates keyboard chords and rejects reserved keys");
        Console.WriteLine("PASS one Win32 hotkey sink, 1419, collision rollback, recording suspension and key validation");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string title);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    private static async Task VerifySelectionTimeoutAsync(string directory)
    {
        var library = new LocalLibrary(Path.Combine(directory, "selection-library.json"));
        library.Load();
        // All three hotkeys must refer to the same synthetic provider even when the
        // user switches foreground windows during the two-second timeout.
        var app = new SelectionFixtureApp { FixedForeground = new IntPtr(0x1234) };
        using var http = new HttpClient(new TestHandler());
        var popup = new QuickTranslationPopup(new TranslationClient(http), library, (_, _) => { }, () => { });
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        var output = (TranslationTextView)popup.FindName("QuickText");
        using var hotkey = new HotkeyService();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var appType = typeof(WTG0.SelectionProbe.App);
        appType.GetField("_quick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, popup);
        var coordinator = new SelectionReadCoordinator(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return new("OK", "", "resilient", 0);
            }
            return new("OK", "", "record", 0);
        }, TimeSpan.FromSeconds(2));
        appType.GetField("_selectionCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, coordinator);
        hotkey.Selection.Triggered += appType.GetMethod("QueueSelectionRead", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action>(app);
        var existing = PresentationSource.CurrentSources.OfType<HwndSource>().Select(source => source.Handle).ToHashSet();
        hotkey.Start();
        var receiver = PresentationSource.CurrentSources.OfType<HwndSource>().Single(source => !existing.Contains(source.Handle));
        HotkeyGesture.TryParse("Ctrl+Shift+F23", out var gesture);
        Require(hotkey.Selection.TrySet(gesture, out var error), error);
        void Trigger() => SendMessage(receiver.Handle, 0x0312, (IntPtr)0xB11, (IntPtr)((0x86 << 16) | 6));
        async Task<bool> WaitForAsync(Func<bool> condition, int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition() && elapsed.ElapsedMilliseconds < milliseconds) await Task.Delay(20);
            return condition();
        }
        try
        {
            Trigger();
            Require(await WaitForAsync(() => output.Text.Contains("超时"), 4000),
                $"The slow provider times out (reads={Volatile.Read(ref calls)}, open={popup.IsOpen}, output={output.Text})");
            Trigger();
            var sourceLabel = (TextBlock)popup.FindName("SourceLabel");
            Require(await WaitForAsync(() => $"{sourceLabel.ToolTip}".Contains("仍在等待"), 1500) && Volatile.Read(ref calls) == 1,
                "Repeated hotkey on the same hung window immediately returns guidance without spawning a second stuck read");
            release.Set();
            Require(await WaitForAsync(() => coordinator.PendingCount == 0, 1500), "Blocked provider finishes in the fixture");
            Require(output.Text.Contains("超时"), "Late results cannot replace the current card");
            Trigger();
            Require(await WaitForAsync(() => ((TextBlock)popup.FindName("HeadwordText")).Text == "record", 1500),
                "Completing stalled read restores selection for that window");
            Console.WriteLine("PASS selection timeout isolates hung window, bounds stalled work and ignores stale results");
        }
        finally
        {
            release.Set();
            popup.Release();
        }
    }

    private sealed class SelectionFixtureApp : WTG0.SelectionProbe.App
    {
        internal IntPtr? FixedForeground { get; init; }
        internal override IntPtr SelectionForeground => FixedForeground ?? base.SelectionForeground;

        // Exercise the actual message path without opening the production tray or profile.
        protected override void OnStartup(StartupEventArgs e) { }
    }

    private static void VerifySpeechWithoutAudioOutput()
    {
        var factory = typeof(EnglishPronunciation).GetMethod("CreateVoice", BindingFlags.Static | BindingFlags.NonPublic)!;
        dynamic voice = factory.Invoke(null, null)!;
        dynamic stream = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpMemoryStream")!)!;
        try
        {
            voice.AudioOutputStream = stream;
            voice.Speak("Hello world", 16);
            Require(((Array)stream.GetData()).Length > 1000, "Windows English speech synthesis produced audio");
        }
        finally
        {
            Marshal.FinalReleaseComObject(voice);
            Marshal.FinalReleaseComObject(stream);
        }
        Console.WriteLine("PASS Windows English speech synthesis to memory");
    }

    private static BitmapSource RenderImage(string text, string family = "Microsoft YaHei")
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 900, 150));
            drawing.DrawText(new FormattedText(text, CultureInfo.GetCultureInfo("zh-CN"),
                FlowDirection.LeftToRight, new Typeface(family), 48, Brushes.Black, 1),
                new Point(30, 32));
        }
        var bitmap = new RenderTargetBitmap(900, 150, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void Require(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException("FAIL " + label);
    }

    private static async Task VerifyReadingLab20Milestone1Async(string directory)
    {
        // 1. UIA anti-deadlock: hung windows A & C never block healthy window B
        using var releaseHung = new ManualResetEventSlim();
        int hungACalls = 0;
        var coordinator = new SelectionReadCoordinator(hwnd =>
        {
            if (hwnd == (IntPtr)0x1111)
            {
                Interlocked.Increment(ref hungACalls);
                releaseHung.Wait(TimeSpan.FromSeconds(5));
                return new("OK", "", "late-A", 0);
            }
            if (hwnd == (IntPtr)0x3333)
            {
                releaseHung.Wait(TimeSpan.FromSeconds(5));
                return new("OK", "", "late-C", 0);
            }
            return new("OK", "", "healthy-B", 2);
        }, TimeSpan.FromMilliseconds(120));

        try
        {
            var rA1 = await coordinator.ReadAsync((IntPtr)0x1111);
            Require(rA1.Code == "TIMEOUT" && Volatile.Read(ref hungACalls) == 1, "Hung window A times out");
            var rA2 = await coordinator.ReadAsync((IntPtr)0x1111);
            Require(rA2.Code == "TIMEOUT" && Volatile.Read(ref hungACalls) == 1, "Re-triggering hung window A is deduplicated");
            var rC = await coordinator.ReadAsync((IntPtr)0x3333);
            Require(rC.Code == "TIMEOUT", "Second hung window C also times out");
            var rB = await coordinator.ReadAsync((IntPtr)0x2222);
            Require(rB.Code == "OK" && rB.Text == "healthy-B", "Healthy window B succeeds even with two other windows hung");
        }
        finally { releaseHung.Set(); }
        Console.WriteLine("PASS UIA per-window isolation with simulated hung and healthy providers");

        // 2. Long-paragraph dynamic chunk timeout (short=3000ms, multi-chunk per-batch=3500ms, total cap=10000ms)
        var slowHandler = new DelayedEchoHandler(delayMs: 140);
        using var slowHttp = new HttpClient(slowHandler);
        var dynamicClient = new TranslationClient(slowHttp)
        {
            ShortTimeout = TimeSpan.FromMilliseconds(90),
            BatchTimeout = TimeSpan.FromMilliseconds(260),
            LongTotalTimeout = TimeSpan.FromMilliseconds(700)
        };
        string multiBatchText = new string('b', 2000) + "line5";
        var multiResult = await dynamicClient.TranslateAsync(multiBatchText, TranslationDirection.EnglishToChinese, default);
        Require(multiResult.Text.Contains("line5"), "Multi-chunk translation uses per-batch + total cap instead of short timeout");

        // Total cap exceeded across batches
        var totalCapClient = new TranslationClient(new HttpClient(new DelayedEchoHandler(delayMs: 180)))
        {
            ShortTimeout = TimeSpan.FromMilliseconds(90),
            BatchTimeout = TimeSpan.FromMilliseconds(400),
            LongTotalTimeout = TimeSpan.FromMilliseconds(260)
        };
        bool timedOutCap = false;
        try { await totalCapClient.TranslateAsync("a\nb\nc\nd\ne", TranslationDirection.EnglishToChinese, default); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("超时")) { timedOutCap = true; }
        Require(timedOutCap, "Multi-chunk translation enforces total timeout cap");
        Console.WriteLine("PASS dynamic chunk timeout (short vs multi-batch per-batch & total cap)");

        // 3. Embedded licenses
        var licenses = EmbeddedLicenses.LoadAll();
        Require(licenses.Count == 8 && licenses.All(l => l.Text.Length > 100) &&
            licenses.Any(l => l.Text.Contains("Attribution-ShareAlike 3.0 Unported")) &&
            licenses.Any(l => l.Text.Contains("zh.wiktionary.org") && l.Text.Contains("unimorph/eng")),
            "All eight embedded notices and the new dataset attributions");
        foreach (var credit in new[] { "Karl Bartel", "Attribution-ShareAlike 4.0 International", "Copyright 2006 by Princeton University", "Francis Bond", "2016 dohliam", "2016 Lingliang Zhang", "Carnegie Mellon University" })
            Require(licenses.Count(l => l.Text.Contains(credit, StringComparison.Ordinal)) == 1, $"License credit: {credit}");
        Console.WriteLine("PASS eight embedded license and attribution documents");
        var blocked = new TestHandler();
        using var offlineClient = new HttpClient(blocked);
        var reader = new TranslationClient(offlineClient);
        foreach (var (word, expected) in new[] { ("apple", "苹果"), ("abutment", "支座"),
            ("thermal", "热量"), ("resilient", "迅速恢复"), ("scale", "尺度"),
            ("doctor", "医生"), ("device", "设备"), ("interest", "兴趣") })
        {
            var lookup = await reader.LookupAsync(word, TranslationDirection.Auto, false, default);
            Require(lookup.Translation?.Text.Contains(expected) == true &&
                !lookup.Translation.Text.Contains('\t') && !lookup.Translation.Text.Contains("https://"),
                "Offline dictionary resource and attribution separation: " + word);
        }
        var both = EnglishLexicon.FindSync("boat")!.Senses;
        Require(both.Any(s => s.PartOfSpeech == "n.") && both.Any(s => s.PartOfSpeech == "v.") &&
            (await reader.LookupAsync("zzzzfixtureunknown", TranslationDirection.Auto, false, default)).Translation is null &&
            blocked.Requests.Count == 0, "Complementary senses, offline miss and zero requests");
        Require(EnglishLexicon.FindSync("apple")?.PrimaryDefinition?.Split('；')[0] == "苹果", "Primary fruit sense first");
        Require(EnglishLexicon.FindSync("meitnerium")!.Translation.Contains('䥑') &&
            EnglishLexicon.FindSync("tennessine")!.Translation.Contains('鿬') &&
            !EnglishLexicon.FindSync("okapi")!.Translation.Contains('?') &&
            !EnglishLexicon.FindSync("benzodiazepine")!.Translation.Contains('?'), "Rare glyph conversion must preserve input");
        Console.WriteLine("PASS offline dictionary layers, complementary readings, leading fruit sense and no network fallback");

        // 4. v1.0 library.json backward compatibility + familiar word count + LastLookedUpAt + UserNote + DPAPI AI config
        Directory.CreateDirectory(directory);
        string compatPath = Path.Combine(directory, "v1-compat-library.json");
        string v1Json = """
            {
              "OnlineEnabled": false,
              "PinWindow": true,
              "RecordHistory": true,
              "JoinWrappedLines": true,
              "Favorites": [
                { "Original": "resilient", "Translation": "adj. 迅速恢复的", "SavedAt": "2026-11-21T10:00:00+08:00", "LookupCount": 2 }
              ],
              "History": [
                { "Original": "scale", "Translation": "n. 尺度", "SavedAt": "2026-11-21T09:00:00+08:00", "Context": "The courtyard defines human scale.", "LookupCount": 1 }
              ]
            }
            """;
        File.WriteAllText(compatPath, v1Json);
        var lib = new LocalLibrary(compatPath);
        lib.Load();
        Require(lib.Favorites.Count == 1 && lib.History.Count == 1 && lib.GlossaryDomain == GlossaryPresets.GeneralId,
            "v1.0 library.json loads losslessly with defaults for new fields");

        lib.AddHistory(new("scale", "n. 尺度", DateTimeOffset.Now, Context: "The courtyard defines human scale."));
        var familiar = lib.GetFamiliarWordInfo("scale");
        Require(familiar is { LookupCount: 2, LastLookedUpAt: not null } && familiar.LastContext == "The courtyard defines human scale.",
            "Familiar word returns lookup count, last timestamp, and previous context");

        lib.AddFavorite(new("scale", "n. 尺度", DateTimeOffset.Now, Context: "The courtyard defines human scale."));
        lib.UpdateFavoriteNote(new("scale", "n. 尺度", DateTimeOffset.Now), "建筑语境常译作尺度");
        lib.SetGlossaryDomain(GlossaryPresets.ArchitectureId);
        const string secretKey = "sk-readinglab-dpapi-verify-12345";
        lib.SetAiSettings("https://api.example.com/v1", "gpt-4o-mini", secretKey);

        string rawSaved = File.ReadAllText(compatPath);
        Require(!rawSaved.Contains(secretKey, StringComparison.Ordinal) && rawSaved.Contains("AiApiKeyProtected"),
            "DPAPI encrypted API key is never written in plaintext to library.json");

        var reloaded = new LocalLibrary(compatPath);
        reloaded.Load();
        var cfg = reloaded.GetAiConfig();
        Require(cfg.IsConfigured && cfg.ApiKey == secretKey && cfg.BaseUrl == "https://api.example.com/v1" &&
            cfg.Model == "gpt-4o-mini" && cfg.GlossaryDomain == GlossaryPresets.ArchitectureId,
            "DPAPI encrypted AI config round-trips cleanly");
        var familiarReloaded = reloaded.GetFamiliarWordInfo("scale");
        Require(familiarReloaded?.UserNote == "建筑语境常译作尺度" && familiarReloaded.IsFavorite,
            "UserNote persists across reloads");
        Console.WriteLine("PASS v1.0 library compatibility, familiar word metadata, UserNote and DPAPI encrypted AI config");

        // 5. OpenAI-compatible SSE streaming client
        using var sseHttp = new HttpClient(new SseMockHandler(["建筑语境中，", "scale 通常译为", "「尺度」。"]));
        var aiClient = new AiSideNoteClient(sseHttp);
        var chunks = new List<string>();
        await foreach (var delta in aiClient.StreamSideNoteAsync(cfg, "scale", "human scale", "n. 尺度", default))
            chunks.Add(delta);
        Require(string.Concat(chunks) == "建筑语境中，scale 通常译为「尺度」。" && chunks.Count == 3,
            "SSE streaming side-note parses token deltas cleanly");
        Console.WriteLine("PASS OpenAI-compatible SSE streaming side-note client");

        // 6. Edge bookmark collapse & restore
        using var dummyHttp = new HttpClient(new TestHandler());
        var popup = new QuickTranslationPopup(new TranslationClient(dummyHttp), reloaded, (_, _) => { }, () => { }, aiClient: aiClient);
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        await popup.PresentAsync(new("OK", "", "scale", 4), TranslationDirection.Auto);
        popup.CollapseToBookmark();
        Require(popup.IsDocked && ((FrameworkElement)popup.FindName("EdgeBookmark")).Visibility == Visibility.Visible &&
            ((FrameworkElement)popup.FindName("ExpandedCard")).Visibility == Visibility.Collapsed,
            "Card collapses into right-edge bookmark strip");
        popup.ExpandFromBookmark();
        Require(!popup.IsDocked && ((FrameworkElement)popup.FindName("ExpandedCard")).Visibility == Visibility.Visible,
            "Bookmark restores back to expanded card");
        popup.Release();
        Console.WriteLine("PASS right-edge bookmark collapse and restore");
    }

    private static async Task VerifyReadingLab20Milestone2Async(string directory)
    {
        // 1. Clipboard lossless backup & restore (in-memory DataObject store, never touches host clipboard)
        const string originalClip = "User's original clipboard content — 保留原有内容 123";
        var initialObj = new System.Windows.DataObject();
        initialObj.SetData(System.Windows.DataFormats.UnicodeText, originalClip, autoConvert: false);
        initialObj.SetData("CustomReadingLabFormat", "meta-42", autoConvert: false);
        System.Windows.IDataObject? simulatedClipboard = initialObj;

        var backup = ClipboardBackup.Capture(() => simulatedClipboard);
        simulatedClipboard = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "TEMPORARY_INLINE_REPLACEMENT");
        Require((string)simulatedClipboard.GetData(System.Windows.DataFormats.UnicodeText)! == "TEMPORARY_INLINE_REPLACEMENT", "Temp clipboard written");
        backup.Restore(obj => simulatedClipboard = obj);
        Require(simulatedClipboard is not null &&
            (string)simulatedClipboard.GetData(System.Windows.DataFormats.UnicodeText, autoConvert: false)! == originalClip &&
            (string)simulatedClipboard.GetData("CustomReadingLabFormat", autoConvert: false)! == "meta-42",
            "ClipboardBackup restores original text and extra formats losslessly");
        Console.WriteLine("PASS legacy clipboard backup and restore (in-memory DataObject only)");

        // 2. Triple-space detector & Win32 IME composition suppression
        var detector = new TripleSpaceDetector(Dispatcher.CurrentDispatcher);
        Require(!detector.FeedKeyDown(0x20, 1000, imeComposing: false), "1st space does not trigger");
        Require(!detector.FeedKeyDown(0x20, 1180, imeComposing: false), "2nd space does not trigger");
        Require(detector.FeedKeyDown(0x20, 1360, imeComposing: false), "3rd rapid space triggers");
        Require(!detector.FeedKeyDown(0x20, 2000, imeComposing: false) &&
            !detector.FeedKeyDown(0x20, 2150, imeComposing: true) &&
            !detector.FeedKeyDown(0x20, 2300, imeComposing: false), "IME composition resets and suppresses triple-space");
        Require(!detector.FeedKeyDown(0x20, 3000, imeComposing: false) &&
            !detector.FeedKeyDown(0x20, 3400, imeComposing: false) &&
            !detector.FeedKeyDown(0x20, 3800, imeComposing: false), "Slow spaces beyond 650ms window do not trigger");
        Console.WriteLine("PASS triple-space detector and IME composition suppression (synthetic states)");

        // 3. Inline Rewrite tone state machine, AI vs fallback, and Esc undo
        Directory.CreateDirectory(directory);
        var lib = new LocalLibrary(Path.Combine(directory, "m2-rewrite-library.json"));
        lib.Load();
        using var mockHttp = new HttpClient(new TestHandler { Echo = true });
        var translator = new TranslationClient(mockHttp);
        var fallbackSession = new InlineRewriteSession("我们需要简化这个流程", translator, lib);
        try { await fallbackSession.RewriteAsync(RewriteTone.Natural, default); throw new Exception("Offline rewrite sent"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("启用联网")) { }
        lib.SetOnline(true);
        var fbOut = await fallbackSession.RewriteAsync(RewriteTone.Natural, default);
        Require(!fbOut.UsedAi && fbOut.Text.Length > 0, "Zero-config inline rewrite falls back cleanly to free translation");

        lib.SetAiSettings("https://api.example.com/v1", "gpt-4o-mini", "sk-m2-test-key");
        using var sseHttp = new HttpClient(new SseMockHandler(["Let's streamline this workflow."]));
        var aiClient = new AiSideNoteClient(sseHttp);
        var aiSession = new InlineRewriteSession("我们需要简化这个流程", translator, lib, aiClient);
        var r1 = await aiSession.RewriteAsync(RewriteTone.Natural, default);
        Require(r1.UsedAi && r1.Tone == RewriteTone.Natural && r1.Text == "Let's streamline this workflow.", "AI Natural tone rewrite works");
        var r2 = await aiSession.CycleToneAsync(default);
        Require(r2.Tone == RewriteTone.Academic && aiSession.CurrentTone == RewriteTone.Academic, "Tab cycles to Academic tone");
        var r3 = await aiSession.CycleToneAsync(default);
        Require(r3.Tone == RewriteTone.Concise, "Tab cycles to Concise tone");
        var r4 = await aiSession.CycleToneAsync(default);
        Require(r4.Tone == RewriteTone.Natural && r4.FromCache, "Cycling back to Natural uses per-tone cache");
        string undone = aiSession.Undo();
        Require(aiSession.IsUndone && undone == "我们需要简化这个流程", "Esc undo returns exact original Chinese text");

        var toneBar = new InlineToneBar();
        ((FrameworkElement)toneBar.FindName("ToneSurface")).Opacity = 0;
        await toneBar.StartAsync(aiSession, new System.Drawing.Point(300, 300), watchTarget: false);
        Require(toneBar.IsOpen, "InlineToneBar opens");
        string? copied = null;
        toneBar.CopyResult = text => copied = text;
        var preview = (TextBlock)toneBar.FindName("PreviewText");
        var copy = (Button)toneBar.FindName("CopyPreview");
        Require(preview.Text == aiSession.CurrentOutput?.Text && preview.Text.Length > 0 && copy.IsEnabled && copied is null,
            "Tone preview ready without automatic copy");
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(copied == preview.Text, "Only explicit copy exports the tone result");
        await toneBar.UndoAsync();
        Require(aiSession.IsUndone && preview.Text.Length == 0 && !copy.IsEnabled, "Cancel clears the preview");
        Require(!toneBar.IsOpen, "InlineToneBar closes on Esc undo");
        Console.WriteLine("PASS writing preview tones, mock fallback and Esc session reset (no external edits)");

        // 4. OCR coordinate mapping, selection join, opacity clamping, and bitmap release on close
        var words = new OcrWordBox[]
        {
            new("Human", new Rect(20, 20, 60, 22)),
            new("scale", new Rect(88, 20, 50, 22)),
            new("in", new Rect(146, 20, 20, 22)),
            new("合", new Rect(20, 56, 22, 22)),
            new("院", new Rect(44, 56, 22, 22)),
            new("空间", new Rect(68, 56, 44, 22))
        };
        var line1 = new OcrLineBox("Human scale in", new Rect(20, 20, 146, 22), words[..3]);
        var line2 = new OcrLineBox("合院空间", new Rect(20, 56, 92, 22), words[3..]);
        var rich = new OcrRichResult("Human scale in\r\n合院空间", 400, 160, [line1, line2]);

        var hitEng = OcrTextSelector.HitTest(rich.AllWords, new Rect(18, 18, 125, 26));
        Require(OcrTextSelector.JoinSelectedWords(hitEng) == "Human scale", "English words join with single spaces");
        var hitCjk = OcrTextSelector.HitTest(rich.AllWords, new Rect(18, 52, 100, 30));
        Require(OcrTextSelector.JoinSelectedWords(hitCjk) == "合院空间", "CJK characters join without spurious spaces");

        var bmp = RenderImage("Human scale 合院空间");
        var sticky = new OcrStickyWindow(bmp, rich, "人体尺度与合院空间");
        sticky.ShowActivated = false;
        sticky.Left = -2400;
        sticky.Top = 100;
        sticky.Show();
        sticky.SetViewMode(imageMode: true);
        sticky.SetStickyOpacity(0.20);
        Require(Math.Abs(sticky.Opacity - 0.45) < 0.01, "Sticky opacity clamps at 45% lower bound");
        sticky.SetStickyOpacity(1.0);
        Require(Math.Abs(sticky.Opacity - 0.98) < 0.01, "Sticky opacity clamps at 98% upper bound");
        string selected = sticky.SelectRegionAndJoin(new Rect(18, 18, 130, 68));
        Require(selected.Contains("Human scale") && selected.Contains("合院空间"), "Multi-line drag selection joins both lines");
        sticky.Close();
        Require(sticky.IsBitmapReleased, "Closing OcrStickyWindow releases in-memory bitmap cleanly");
        Console.WriteLine("PASS OCR coordinate mapping, multi-select text join, opacity bounds and bitmap release");
    }

    private static async Task VerifyReadingLab20Milestone3Async(string directory)
    {
        Directory.CreateDirectory(directory);

        // 1. Markdown export format
        var word = (await EnglishLexicon.FindAsync("scale"))!;
        var entry = new LibraryEntry("scale", word.Translation, DateTimeOffset.Now, word,
            "The plinth calibrates human scale.", LookupCount: 3, LastLookedUpAt: DateTimeOffset.Now, UserNote: "建筑语境译作尺度");
        string mdPath = Path.Combine(directory, "readinglab-notes.md");
        VocabularyExport.SaveMarkdown(mdPath, [entry]);
        string md = File.ReadAllText(mdPath);
        Require(md.Contains("# 阅读工作台 · 边注索引集") && md.Contains("## scale") && md.Contains(word.Phonetic!) &&
            md.Contains("遇见次数") && md.Contains("The plinth calibrates human scale.") && md.Contains("建筑语境译作尺度"),
            "Markdown export contains headword, IPA, lookup count, context and UserNote");
        Console.WriteLine("PASS Markdown side-note export format");

        // 2. Bidirectional UserNote sync between Side-Note Workbench and LocalLibrary/QuickPopup
        var lib = new LocalLibrary(Path.Combine(directory, "m3-library.json"));
        lib.Load();
        lib.AddHistory(entry);
        lib.AddFavorite(entry);
        using var http = new HttpClient(new TestHandler());
        var translator = new TranslationClient(http);
        var window = new ProbeWindow(translator, lib, "");
        try
        {
            window.SetFavoritesViewMode(cardView: true);
            window.ShowInspector(entry);
            var noteBox = (TextBox)window.FindName("InspectorNoteBox");
            Require(noteBox.Text == "建筑语境译作尺度", "Inspector loads existing UserNote");
            noteBox.Text = "更新后的个人眉批：强调空间人体尺度";
            window.SaveInspectorNote();
            var info = lib.GetFamiliarWordInfo("scale");
            Require(info?.UserNote == "更新后的个人眉批：强调空间人体尺度", "Main inspector note saves and syncs to LocalLibrary");

            // Simulate floating card updating the note externally
            lib.UpdateFavoriteNote(entry, "浮窗回写的新眉批");
            Require(noteBox.Text == "浮窗回写的新眉批", "External note update syncs back into main inspector");
            Console.WriteLine("PASS bidirectional UserNote sync between main workbench and floating card");

            // 3. Ctrl+K Command Palette fuzzy/pinyin filter & execution
            window.OpenCommandPalette();
            Require(window.IsPaletteOpen, "Command palette opens");
            var archMatches = window.ApplyPaletteFilter("jz");
            Require(archMatches.Count > 0 && archMatches[0].Id == "glossary.arch", "Pinyin initial 'jz' matches Architecture glossary");
            Require(window.ExecuteSelectedPaletteCommand() && !window.IsPaletteOpen && lib.GlossaryDomain == GlossaryPresets.ArchitectureId,
                "Executing palette command updates glossary domain and closes palette");

            window.OpenCommandPalette("bz");
            Require(window.ExecuteSelectedPaletteCommand() && ((TabItem)window.FindName("FavoritesTab")).IsSelected,
                "Pinyin initial 'bz' jumps to Side-Note Index Workbench");
            Console.WriteLine("PASS Ctrl+K command palette fuzzy/pinyin filtering and execution");
        }
        finally
        {
            window.CloseForExit();
        }

        // 4. OCR Sticky Note resting overlay has zero noisy gray boxes
        var bmp = RenderImage("Scale");
        var rich = new OcrRichResult("Scale", 200, 80, [new OcrLineBox("Scale", new Rect(10, 10, 80, 30), [new OcrWordBox("Scale", new Rect(10, 10, 80, 30))])]);
        var sticky = new OcrStickyWindow(bmp, rich, "尺度");
        Require(sticky.HasCleanRestingOverlay, "Unselected OCR word boxes are transparent at rest");
        sticky.Close();
        Console.WriteLine("PASS OCR sticky note clean resting overlay");
    }

    private sealed class DelayedEchoHandler(int delayMs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            var query = request.RequestUri!.Query[1..].Split('&').Select(item => item.Split('=', 2))
                .ToDictionary(item => item[0], item => Uri.UnescapeDataString(item[1]));
            string payload = JsonSerializer.Serialize(new { responseStatus = 200, responseData = new { translatedText = query["q"] } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class SseMockHandler(string[] deltas) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            foreach (string d in deltas)
            {
                string json = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = d } } } });
                sb.Append("data: ").Append(json).Append("\n\n");
            }
            sb.Append("data: [DONE]\n\n");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream")
            });
        }
    }

    private static async Task VerifyTieredSelectionFallbackAsync()
    {
        // 1. UIA NO_TEXT_PATTERN -> Tier-2 Ctrl+C lossless fallback + clipboard restore
        uint seq = 100;
        string clipboardState = "user-original-clip";
        bool ctrlCSent = false;
        var backupData = new DataObject();
        backupData.SetData(DataFormats.UnicodeText, clipboardState);
        string? restoredText = null;

        var coordinator = new SelectionReadCoordinator(
            _ => new("NO_TEXT_PATTERN", "No UIA TextPattern", "", 3),
            TimeSpan.FromSeconds(1),
            clipboardFallback: hwnd => SelectionReader.TryReadViaClipboardCoreAsync(
                hwnd,
                isElevatedBlocked: _ => false,
                getForeground: () => hwnd,
                waitModifiersRelease: () => Task.CompletedTask,
                runOnSta: fn => fn(),
                getClipboardSeq: () => seq,
                captureBackup: () =>
                {
                    var b = ClipboardBackup.Capture(() => backupData);
                    return b;
                },
                sendCtrlC: () =>
                {
                    ctrlCSent = true;
                    clipboardState = "tectonic";
                    seq++;
                },
                readClipboardText: () => clipboardState,
                restoreBackup: b => b.Restore(obj => restoredText = obj?.GetData(DataFormats.UnicodeText) as string),
                pollIntervalMs: 5,
                maxWaitMs: 60));

        var res = await coordinator.ReadAsync(new IntPtr(0x1234));
        Require(ctrlCSent && res.Code == "OK" && res.Text == "tectonic" && restoredText == "user-original-clip",
            $"Tier-2 Ctrl+C fallback & lossless restore: code={res.Code}, text={res.Text}, restored={restoredText}");

        // 2. UIPI Elevated target -> returns ELEVATED without sending Ctrl+C
        bool elevatedCtrlC = false;
        var elevatedCoord = new SelectionReadCoordinator(
            _ => new("EMPTY_SELECTION", "Empty UIA", "", 2),
            TimeSpan.FromSeconds(1),
            clipboardFallback: hwnd => SelectionReader.TryReadViaClipboardCoreAsync(
                hwnd,
                isElevatedBlocked: _ => true,
                getForeground: () => hwnd,
                waitModifiersRelease: () => Task.CompletedTask,
                runOnSta: fn => fn(),
                getClipboardSeq: () => 1u,
                captureBackup: () => ClipboardBackup.Capture(() => null),
                sendCtrlC: () => elevatedCtrlC = true,
                readClipboardText: () => ""));
        var elevRes = await elevatedCoord.ReadAsync(new IntPtr(0x5678));
        Require(elevRes.Code == "ELEVATED" && !elevatedCtrlC, $"UIPI elevated detection: code={elevRes.Code}");

        // 3. PROTECTED field -> never triggers Tier-2 fallback
        bool protectedFallbackCalled = false;
        var protCoord = new SelectionReadCoordinator(
            _ => new("PROTECTED", "Password field", "", 1),
            TimeSpan.FromSeconds(1),
            clipboardFallback: _ => { protectedFallbackCalled = true; return Task.FromResult<SelectionResult?>(null); });
        var protRes = await protCoord.ReadAsync(new IntPtr(0x9999));
        Require(protRes.Code == "PROTECTED" && !protectedFallbackCalled, "Protected field bypasses Tier-2 fallback");

        Console.WriteLine("PASS legacy injected clipboard protocol, UIPI and protected fields (fixture only)");
    }

    private static async Task VerifyEmptySelectionGuidanceAndWorkbenchAsync(string directory)
    {
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var lib = new LocalLibrary(Path.Combine(directory, "rc1-ui-guide-library.json"));
        lib.Load();
        lib.SetOnline(false);

        // 1. QuickTranslationPopup empty-selection / elevated guidance & hidden top icons
        var popup = new QuickTranslationPopup(translator, lib, (_, _) => { }, () => { });
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        bool ocrTriggered = false;
        popup.RegionCaptureRequested += () => ocrTriggered = true;

        var saveBtn = (Button)popup.FindName("SaveButton");
        var copyBtn = (Button)popup.FindName("CopyResultButton");
        var pinBtn = (Button)popup.FindName("PinButton");
        var dockBtn = (Button)popup.FindName("DockButton");
        var openBtn = (Button)popup.FindName("OpenButton");
        var emptyGuide = (StackPanel)popup.FindName("EmptyGuideActions");
        var emptyOcrBtn = (Button)popup.FindName("EmptyOcrButton");
        var clipBtn = (Button)popup.FindName("ClipboardButton");

        await popup.PresentAsync(new("NO_TEXT_PATTERN", "No UIA", "", 5), TranslationDirection.Auto);
        Require(saveBtn.Visibility == Visibility.Collapsed && copyBtn.Visibility == Visibility.Collapsed &&
                pinBtn.Visibility == Visibility.Collapsed && dockBtn.Visibility == Visibility.Collapsed &&
                openBtn.Visibility == Visibility.Collapsed,
            "Empty selection hides meaningless top-bar action icons");
        Require(emptyGuide.Visibility == Visibility.Visible && emptyOcrBtn.Visibility == Visibility.Visible &&
                clipBtn.Visibility == Visibility.Visible,
            "Empty selection exposes primary OCR button and secondary Clipboard button");

        emptyOcrBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(ocrTriggered && !popup.IsOpen, "Clicking EmptyOcrButton dismisses popup and triggers OCR capture");

        await popup.PresentAsync(new("OK", "TextPattern", "scale", 4), TranslationDirection.Auto);
        Require(saveBtn.Visibility == Visibility.Visible && copyBtn.Visibility == Visibility.Visible &&
                emptyGuide.Visibility == Visibility.Collapsed,
            "Valid selection restores top-bar icons and hides empty guide");
        popup.Release();

        // 2. ProbeWindow Reading Side-Note Workbench Home & Honest Examples transitions
        var emptyLib = new LocalLibrary(Path.Combine(directory, "rc1-ui-empty-workbench.json"));
        emptyLib.Load();
        emptyLib.SetOnline(false);
        var win = new ProbeWindow(translator, emptyLib, "");
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.ShowActivated = false;
        win.Left = -3200;
        win.Top = 100;
        win.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var homeView = (ScrollViewer)win.FindName("WorkbenchHomeView");
        var resultView = (Grid)win.FindName("WorkbenchResultView");
        var honestExamples = (StackPanel)win.FindName("HonestExamplesSection");
        var realFootprints = (StackPanel)win.FindName("RealFootprintsSection");
        var sourceBox = (TextBox)win.FindName("SourceText");
        var demoSelBtn = (Button)win.FindName("DemoSelectionCard");

        Require(homeView.Visibility == Visibility.Visible && resultView.Visibility == Visibility.Collapsed &&
                honestExamples.Visibility == Visibility.Visible && realFootprints.Visibility == Visibility.Collapsed,
            "Fresh empty library shows Workbench Home with explicitly labelled Honest Examples");

        demoSelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(sourceBox.Text == "scale" && homeView.Visibility == Visibility.Collapsed &&
                resultView.Visibility == Visibility.Visible && win.ActiveCanvasMode == WorkbenchCanvasMode.Word,
            "DemoSelectionCard loads example word and transitions into Word Article canvas");
        win.CloseForExit();

        Console.WriteLine("PASS empty-selection OCR guidance and Workbench Home honest-example transitions");
    }

    private static async Task VerifyStage1PopupEnhancementsAsync(string directory)
    {
        // 1. Polysemous word: zero ellipsis truncation + "展开全部 N 项释义" full toggle
        var scaleWord = EnglishLexicon.FindSync("scale");
        Require(scaleWord is { Senses.Count: > 3 }, "scale exists in local offline lexicon with multiple senses");
        var defaultPres = PopupContentClassifier.BuildWordSenses(scaleWord!, null, "general", expanded: false);
        Require(defaultPres.VisibleSenses.Count <= PopupContentClassifier.DefaultMaxSenses &&
                defaultPres.VisibleSenses.Select(s => s.PartOfSpeech).Distinct(StringComparer.OrdinalIgnoreCase).Count() <= PopupContentClassifier.DefaultMaxPosGroups &&
                defaultPres.HiddenCount > 0 && defaultPres.TotalCount == scaleWord!.Senses.Count,
            "Polysemous word default view caps at <=3 POS groups and <=5 senses");
        foreach (var s in defaultPres.VisibleSenses)
        {
            string formatted = CleanSenseConverter.Format(s.Definition);
            Require(!formatted.Contains("...") && !formatted.Contains('…'),
                $"Shown sense must never be truncated with ellipsis: {formatted}");
        }

        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var lib = new LocalLibrary(Path.Combine(directory, "v21-s1-library.json"));
        lib.Load();
        lib.SetOnline(false);

        var popup = new QuickTranslationPopup(translator, lib, (_, _) => { }, () => { });
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        await popup.PresentAsync(new("OK", "TextPattern", "scale", 4), TranslationDirection.Auto);
        var senses = (ItemsControl)popup.FindName("QuickSenses");
        var moreBtn = (Button)popup.FindName("MoreSenses");
        Require(moreBtn.Visibility == Visibility.Visible &&
                moreBtn.Content?.ToString() == $"展开全部 {scaleWord!.Senses.Count} 项释义 ▾" &&
                senses.Items.Count == defaultPres.VisibleSenses.Count,
            $"Default polysemous card exposes expand-all toggle (got '{moreBtn.Content}')");

        moreBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(senses.Items.Count == scaleWord!.Senses.Count &&
                moreBtn.Content?.ToString() == "收起部分释义 ▴",
            "Clicking expand-all displays all senses without truncation and toggles label");
        Console.WriteLine("PASS Stage 1 polysemous word zero-ellipsis display and expand-all toggle");

        // 2. Honest context matching: NEVER fabricates match on isolated word; triggers ONLY on real ContextSentence
        var noCtx = PopupContentClassifier.BuildWordSenses(scaleWord, null, "architecture", expanded: false);
        var selfCtx = PopupContentClassifier.BuildWordSenses(scaleWord, "scale", "architecture", expanded: false);
        Require(!noCtx.HasContextMatch && !selfCtx.HasContextMatch &&
                noCtx.VisibleSenses.All(s => !s.IsContextMatch) && selfCtx.VisibleSenses.All(s => !s.IsContextMatch),
            "Isolated word selection must never fabricate a context match");

        var realCtx = PopupContentClassifier.BuildWordSenses(
            scaleWord,
            "The timber plinth calibrates the elevation to human scale along the street.",
            "architecture",
            expanded: false);
        Require(realCtx.HasContextMatch && realCtx.VisibleSenses[0].IsContextMatch,
            "Real context sentence promotes matching sense with honest ContextMatch flag");
        Console.WriteLine("PASS Stage 1 honest context-match guard (isolated word off, real sentence on)");

        // 3. UserNote highest write protection: repeated lookups, online refreshes & AI side-note flows never overwrite
        const string protectedNote = "建筑语境中优先指尺度/比例，区别于鱼鳞或天平。";
        var initialEntry = new LibraryEntry(
            "scale", "刻度；规模", DateTimeOffset.Now,
            Word: scaleWord, Context: "Human scale matters in civic spaces.", UserNote: protectedNote);
        lib.AddFavorite(initialEntry);
        lib.AddHistory(initialEntry with { UserNote = null, Translation = "刻度" });
        lib.AddHistory(initialEntry with { UserNote = "", Translation = "规模" });
        lib.AddFavorite(initialEntry with { UserNote = null, Translation = "尺度（联网刷新）" });
        var familiarAfter = lib.GetFamiliarWordInfo("scale");
        var scaleFavs = lib.Favorites.Where(f => f.Original == "scale").ToArray();
        Require(familiarAfter is { UserNote: protectedNote } && scaleFavs.Length >= 1 &&
                scaleFavs.All(f => f.UserNote == protectedNote),
            "Existing non-empty UserNote survives repeated lookups and online refreshes");

        lib.UpdateFavoriteNote(scaleFavs[0], "用户显式更新的眉批");
        Require(lib.GetFamiliarWordInfo("scale")?.UserNote == "用户显式更新的眉批",
            "Only explicit UpdateFavoriteNote modifies UserNote");
        Console.WriteLine("PASS Stage 1 UserNote highest write protection");

        // 4. Long-paragraph threshold classification, preview/full-expand toggle, offline sentence keywords, More menu guard
        var shortSent = PopupContentClassifier.Classify("The facade uses local limestone and deep timber eaves.", null);
        Require(shortSent.Mode == PopupContentMode.Sentence, "Short sentence classified as Sentence");

        var keywords = PopupContentClassifier.ExtractSentenceKeywords(
            "The timber facade calibrates the pavilion scale along the courtyard.", "architecture", 4);
        Require(keywords.Count >= 2 && keywords.Any(k => k.Word.Equals("scale", StringComparison.OrdinalIgnoreCase)),
            $"Offline sentence keywords extracted from offline lexicon (count={keywords.Count})");

        var longByChars = PopupContentClassifier.Classify(new string('a', 225), null);
        var longByWords = PopupContentClassifier.Classify(string.Join(' ', Enumerable.Repeat("scale", 42)), null);
        var longBySentences = PopupContentClassifier.Classify("First sentence here. Second sentence follows. Third sentence ends it.", null);
        Require(longByChars.Mode == PopupContentMode.LongParagraph &&
                longByWords.Mode == PopupContentMode.LongParagraph &&
                longBySentences.Mode == PopupContentMode.LongParagraph,
            "Long paragraph triggers on >220 chars, >40 English words, or >=3 complete sentences");

        lib.SetOnline(true);
        handler.Response = JsonSerializer.Serialize(new
        {
            responseStatus = 200,
            responseData = new
            {
                translatedText = "第一段测试译文，用来验证长段落预览模式在四到五行处自动折叠，并在底部保留柔和渐隐提示。\n\n第二段测试译文继续延展，确保点击展开全文预览按钮后可以平滑扩大视口并支持卡片内滚动阅读。\n\n第三段测试译文用于确认默认主操作按钮已经提升为在主窗口对照阅读。"
            }
        });
        await popup.PresentAsync(
            new("OK", "TextPattern", "First sentence here. Second sentence follows carefully. Third sentence completes the paragraph with enough length.", 4),
            TranslationDirection.Auto);
        var quickText = (TranslationTextView)popup.FindName("QuickText");
        var longExpandBtn = (Button)popup.FindName("LongExpandButton");
        var moreMenuBtn = (Button)popup.FindName("MoreButton");
        Require(quickText.MaxHeight == 110 && longExpandBtn.Visibility == Visibility.Visible &&
                longExpandBtn.Content?.ToString() == "展开全文预览 ▾",
            "Long paragraph defaults to 4-5 line preview with expand toggle");
        longExpandBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(quickText.MaxHeight > 110 && longExpandBtn.Content?.ToString() == "收起预览 ▴",
            "Long paragraph expand toggle switches to scrollable full preview");

        moreMenuBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(popup.IsMoreMenuOpen && popup.IsOpen,
            "Clicking MoreButton opens MoreMenuPopup and guards against auto-dismiss");
        popup.Release();
        Console.WriteLine("PASS Stage 1 long-paragraph thresholds, preview/expand toggle, offline keywords and More menu guard");
    }

    private static async Task VerifyStage2WorkbenchAsync(string directory)
    {
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var lib = new LocalLibrary(Path.Combine(directory, "v21-s2-workbench-library.json"));
        lib.Load();
        lib.SetOnline(true);
        lib.SetRecordHistory(true);
        lib.SetGlossaryDomain("architecture");

        var win = new ProbeWindow(translator, lib, "");
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.ShowActivated = false;
        win.Left = -3200;
        win.Top = 100;
        win.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var homeView = (ScrollViewer)win.FindName("WorkbenchHomeView");
        var resultView = (Grid)win.FindName("WorkbenchResultView");
        var honestExamples = (StackPanel)win.FindName("HonestExamplesSection");
        var realFootprints = (StackPanel)win.FindName("RealFootprintsSection");
        var singleColScroll = (ScrollViewer)win.FindName("SingleColumnResultScroll");
        var mainDefs = (StackPanel)win.FindName("MainDefinitions");
        var phraseBadge = (Border)win.FindName("PhraseBadge");
        var sentenceSection = (StackPanel)win.FindName("SentenceCanvasSection");
        var longSplit = (Grid)win.FindName("LongSplitCanvas");
        var ocrCanvas = (Grid)win.FindName("OcrCanvas");
        var sourceBox = (TextBox)win.FindName("SourceText");
        var translateBtn = (Button)win.FindName("TranslateButton");
        var backBtn = (Button)win.FindName("BackToHomeButton");

        // 1. Honest examples rule: empty -> examples visible; add 1 real history -> examples hidden, real footprints visible
        Require(honestExamples.Visibility == Visibility.Visible && realFootprints.Visibility == Visibility.Collapsed,
            "Empty library displays HonestExamplesSection and hides RealFootprintsSection");

        var wScale = EnglishLexicon.FindSync("scale")!;
        lib.AddHistory(new("scale", wScale.Translation, DateTimeOffset.Now, wScale));
        win.RefreshLibrary();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(honestExamples.Visibility == Visibility.Collapsed && realFootprints.Visibility == Visibility.Visible,
            "Adding 1 real history entry immediately hides HonestExamplesSection and reveals RealFootprintsSection");
        Console.WriteLine("PASS Stage 2 honest examples rule (auto-hide on first real history entry)");

        // 2. Dynamic 5-mode result canvas switching without cross-mode leakage
        // Mode A: Word article
        sourceBox.Text = "scale";
        translateBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(win.ActiveCanvasMode == WorkbenchCanvasMode.Word &&
                singleColScroll.Visibility == Visibility.Visible && mainDefs.Visibility == Visibility.Visible &&
                phraseBadge.Visibility == Visibility.Collapsed && sentenceSection.Visibility == Visibility.Collapsed &&
                longSplit.Visibility == Visibility.Collapsed && ocrCanvas.Visibility == Visibility.Collapsed,
            "Word lookup activates single-column Word Article canvas cleanly");

        // Mode B: Phrase / Term
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"人体尺度"}}""";
        sourceBox.Text = "human scale";
        translateBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(win.ActiveCanvasMode == WorkbenchCanvasMode.Phrase &&
                singleColScroll.Visibility == Visibility.Visible && mainDefs.Visibility == Visibility.Visible &&
                phraseBadge.Visibility == Visibility.Visible && longSplit.Visibility == Visibility.Collapsed,
            "2-4 word term activates Phrase/Term canvas with PhraseBadge");

        // Mode C: Single Sentence
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"木质立面沿庭院校准了展亭尺度。"}}""";
        sourceBox.Text = "The timber facade calibrates the pavilion scale along the courtyard.";
        translateBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var keywordChips = (ItemsControl)win.FindName("MainKeywordChips");
        Require(win.ActiveCanvasMode == WorkbenchCanvasMode.Sentence &&
                singleColScroll.Visibility == Visibility.Visible && sentenceSection.Visibility == Visibility.Visible &&
                mainDefs.Visibility == Visibility.Collapsed && longSplit.Visibility == Visibility.Collapsed &&
                keywordChips.Items.Count >= 2,
            "Single sentence activates top-to-bottom Sentence canvas with offline offline lexicon keyword chips");

        // Mode D: Long Paragraph -> automatic 50:50 split view
        handler.Response = """{"responseStatus":200,"responseData":{"translatedText":"第一句长段落译文。第二句长段落译文。第三句长段落译文。"}}""";
        sourceBox.Text = "First sentence establishes the spatial frame. Second sentence explains the material tectonic system. Third sentence concludes the architectural analysis.";
        translateBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(win.ActiveCanvasMode == WorkbenchCanvasMode.LongParagraph &&
                longSplit.Visibility == Visibility.Visible && singleColScroll.Visibility == Visibility.Collapsed &&
                ocrCanvas.Visibility == Visibility.Collapsed,
            "Long paragraph automatically activates 50:50 split view");

        // Mode E: OCR linked canvas
        var ocrBitmap = RenderImage("HELLO SCALE");
        typeof(ProbeWindow).GetField("_ocrImage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(win, ocrBitmap);
        typeof(ProbeWindow).GetField("_isOcrResult", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(win, true);
        typeof(ProbeWindow).GetMethod("DisplayTranslation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(win, [new LibraryEntry("HELLO SCALE", "你好尺度", DateTimeOffset.Now)]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(win.ActiveCanvasMode == WorkbenchCanvasMode.Ocr &&
                ocrCanvas.Visibility == Visibility.Visible && longSplit.Visibility == Visibility.Collapsed &&
                singleColScroll.Visibility == Visibility.Collapsed,
            "OCR result activates linked image+text OcrCanvas");

        // Return to Workbench Home
        backBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(win.ActiveCanvasMode == WorkbenchCanvasMode.Home &&
                homeView.Visibility == Visibility.Visible && resultView.Visibility == Visibility.Collapsed,
            "BackToHomeButton returns cleanly to Workbench Home");
        win.CloseForExit();
        Console.WriteLine("PASS Stage 2 5-mode dynamic result canvas switching (Word, Phrase, Sentence, LongSplit, OCR)");
    }

    private static async Task VerifyStage3KnowledgeBaseAsync(string directory)
    {
        // 1. Stage 2 Home micro-fixes: comma->Chinese enumeration cleanup & hidden empty bottom status bar on Home
        var summaryConv = new DefinitionSummaryConverter();
        string cleanedSummary = (string)summaryConv.Convert("n. 刻度, 衡量, 比例; 天平", typeof(string), "SingleLine", System.Globalization.CultureInfo.InvariantCulture);
        Require(!cleanedSummary.Contains(',') && cleanedSummary.Contains("刻度、衡量、比例；天平"),
            $"Home recent-note summary cleans ASCII commas and keeps semicolons (got '{cleanedSummary}')");

        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var lib = new LocalLibrary(Path.Combine(directory, "v21-s3-kb-library.json"));
        lib.Load();
        lib.SetOnline(false);

        var win = new ProbeWindow(translator, lib, "");
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.ShowActivated = false;
        win.Left = -3200;
        win.Top = 100;
        win.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var bottomBar = (Border)win.FindName("BottomStatusBar");
        Require(bottomBar.Visibility == Visibility.Collapsed, "Empty Workbench Home hides blank bottom status bar");

        // 2. Empty Knowledge Base honest empty state
        var tabs = (TabControl)win.FindName("Tabs");
        tabs.SelectedIndex = 1; // FavoritesTab
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var emptyState = (StackPanel)win.FindName("KbEmptyState");
        var noMatchState = (StackPanel)win.FindName("KbNoMatchState");
        var contentGrid = (Grid)win.FindName("KbContentGrid");
        Require(emptyState.Visibility == Visibility.Visible && contentGrid.Visibility == Visibility.Collapsed,
            "Empty Knowledge Base displays honest empty state");

        // Populate Word, Phrase, Sentence (some with UserNote & Context)
        var wScale = EnglishLexicon.FindSync("scale")!;
        var wNuance = EnglishLexicon.FindSync("nuance")!;
        var eWord = new LibraryEntry("scale", wScale.Translation, DateTimeOffset.Now.AddMinutes(-5), wScale,
            "The timber plinth calibrates the building elevation to human scale.", 3, DateTimeOffset.Now, "建筑空间语境译作尺度。");
        var ePhrase = new LibraryEntry("human scale", "人体尺度", DateTimeOffset.Now.AddMinutes(-15));
        var eSent = new LibraryEntry("The timber facade calibrates the pavilion scale along the courtyard.",
            "木质立面沿着庭院将展亭的尺度校准得恰如其分。", DateTimeOffset.Now.AddMinutes(-30),
            UserNote: "calibrates 译作校准更贴合建筑语感。");
        var eWordNoNote = new LibraryEntry("nuance", wNuance.Translation, DateTimeOffset.Now.AddHours(-2), wNuance);

        lib.AddFavorite(eWordNoNote);
        lib.AddFavorite(eSent);
        lib.AddFavorite(ePhrase);
        lib.AddFavorite(eWord);
        win.RefreshLibrary();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        // 3. Default List + Detail mode, toggle to Card and back to List
        var list = (ListBox)win.FindName("FavoritesList");
        var inspector = (Border)win.FindName("NoteInspectorPanel");
        var viewCardBtn = (Button)win.FindName("ViewCardBtn");
        var viewListBtn = (Button)win.FindName("ViewListBtn");
        Require(!win.IsCardViewMode && contentGrid.Visibility == Visibility.Visible &&
                inspector.Visibility == Visibility.Visible && list.Items.Count == 4,
            "Knowledge Base defaults to List + Detail with first entry inspected");

        viewCardBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(win.IsCardViewMode && inspector.Visibility == Visibility.Collapsed,
            "Switching to Card view hides right detail pane and renders card grid");

        viewListBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(!win.IsCardViewMode && inspector.Visibility == Visibility.Visible,
            "Switching back to List view restores List + Detail");
        Console.WriteLine("PASS Stage 3 Knowledge Base default List+Detail and Card toggle");

        // 4. Category filters (All / Word / Phrase / Sentence / HasNote) + Search + Zero-Match Reset
        var filterWord = (Button)win.FindName("FilterWordBtn");
        var filterPhrase = (Button)win.FindName("FilterPhraseBtn");
        var filterSentence = (Button)win.FindName("FilterSentenceBtn");
        var filterNote = (Button)win.FindName("FilterNoteBtn");
        var searchBox = (TextBox)win.FindName("FavoriteSearch");
        var resetBtn = (Button)win.FindName("ResetKbFiltersButton");

        filterWord.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(list.Items.Count == 2, $"Word filter matches 2 words (got {list.Items.Count})");
        filterPhrase.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(list.Items.Count == 1, $"Phrase filter matches 1 phrase (got {list.Items.Count})");
        filterSentence.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(list.Items.Count == 1, $"Sentence filter matches 1 sentence (got {list.Items.Count})");
        filterNote.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(list.Items.Count == 2, $"HasNote filter matches 2 entries with UserNote (got {list.Items.Count})");

        // Search matches UserNote / Context
        win.ResetKbFilters();
        searchBox.Text = "庭院";
        Require(list.Items.Count == 1, "Keyword search matches translation/sentence");
        searchBox.Text = "plinth";
        Require(list.Items.Count == 1, "Keyword search matches saved context sentence");
        searchBox.Text = "建筑语感";
        Require(list.Items.Count == 1, "Keyword search matches UserNote");

        // Zero-match state + one-click reset
        searchBox.Text = "nonexistent_term_xyz";
        Require(noMatchState.Visibility == Visibility.Visible && contentGrid.Visibility == Visibility.Collapsed,
            "Zero-match query displays KbNoMatchState");
        resetBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(searchBox.Text == "" && win.ActiveKnowledgeCategory == KnowledgeCategory.All &&
                list.Items.Count == 4 && contentGrid.Visibility == Visibility.Visible,
            "ResetKbFiltersButton clears search and category filter cleanly");
        Console.WriteLine("PASS Stage 3 category filters, multi-field search and zero-match reset");

        // 5. Selection sync to right detail + UserNote edit persistence
        var headwordText = (TextBlock)win.FindName("InspectorHeadword");
        var inspectorNote = (TextBox)win.FindName("InspectorNoteBox");
        var storedSent = list.Items.Cast<LibraryEntry>().First(x => x.Original.Contains("courtyard"));
        var storedWord = list.Items.Cast<LibraryEntry>().First(x => x.Original == "scale");
        list.SelectedItem = storedSent;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(headwordText.Text.Contains("木质立面") && inspectorNote.Text.Contains("校准"),
            "Selecting sentence entry updates right editorial detail immediately");

        list.SelectedItem = storedWord;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(headwordText.Text == "scale", "Selecting word entry updates right detail to word article");
        inspectorNote.Text = "阶段 3 右栏编辑后的个人眉批";
        win.SaveInspectorNote();
        Require(lib.GetFamiliarWordInfo("scale")?.UserNote == "阶段 3 右栏编辑后的个人眉批",
            "Right-detail UserNote edit persists and syncs cleanly");

        win.CloseForExit();
        Console.WriteLine("PASS Stage 3 list-to-detail sync, UserNote persistence and Stage 2 Home fixes");
    }

    private static async Task VerifyStage4HardeningAsync(string directory)
    {
        // 1. Clipboard race protection: external sequence change abandons restore & preserves fresh external content
        uint seq = 100;
        System.Windows.IDataObject? store = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "Original user clip");
        var backup = ClipboardBackup.Capture(() => store);

        // Simulate our Ctrl+C / paste advancing sequence to 101
        seq = 101;
        store = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "ReadingLab temporary copy");

        // Simulate external app/user copying fresh text before finally runs (sequence advances to 102)
        seq = 102;
        store = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "Fresh user copy after race");

        bool restoredOnRace = backup.RestoreIfUnchanged(expectedSequence: 101, () => seq, obj => store = obj);
        Require(!restoredOnRace &&
                (string)store!.GetData(System.Windows.DataFormats.UnicodeText, autoConvert: false)! == "Fresh user copy after race",
            "ClipboardBackup.RestoreIfUnchanged abandons restore when sequence changed externally");

        // Verify unchanged sequence restores cleanly
        var backup2 = ClipboardBackup.Capture(() => store);
        seq = 200;
        store = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "Temp");
        bool restoredClean = backup2.RestoreIfUnchanged(expectedSequence: 200, () => seq, obj => store = obj);
        Require(restoredClean &&
                (string)store!.GetData(System.Windows.DataFormats.UnicodeText, autoConvert: false)! == "Fresh user copy after race",
            "ClipboardBackup.RestoreIfUnchanged restores cleanly when sequence is unchanged");
        Console.WriteLine("PASS Stage 4 clipboard sequence race guard");

        // 2. Inline rewrite default config: TripleSpaceRewrite defaults to false; manual toggle persists; detector works
        string freshPath = Path.Combine(directory, "v21-s4-defaults-library.json");
        var freshLib = new LocalLibrary(freshPath);
        freshLib.Load();
        Require(!freshLib.TripleSpaceRewrite, "Fresh default config keeps TripleSpaceRewrite disabled (false)");
        freshLib.SetTripleSpaceRewrite(true);
        var reloaded = new LocalLibrary(freshPath);
        reloaded.Load();
        Require(reloaded.TripleSpaceRewrite, "Manual TripleSpaceRewrite opt-in persists");
        reloaded.SetTripleSpaceRewrite(false);
        // A second instance just changed the disk snapshot. Do not re-enable the option from stale state.
        freshLib.Load();
        Require(!freshLib.TripleSpaceRewrite, "Refresh stale fixture before the next favorite write");
        var det = new TripleSpaceDetector(Dispatcher.CurrentDispatcher);
        Require(!det.FeedKeyDown(0x20, 100, true) && !det.FeedKeyDown(0x20, 200, false) &&
                !det.FeedKeyDown(0x20, 300, false) && det.FeedKeyDown(0x20, 400, false),
            "TripleSpaceDetector suppresses IME composition and triggers on 3 clean spaces");
        Console.WriteLine("PASS Stage 4 inline rewrite default-off config and IME guard");

        // 3. All-tab blank bottom status bar collapse & reveal on non-empty status
        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var wScale = EnglishLexicon.FindSync("scale")!;
        var wNuance = EnglishLexicon.FindSync("nuance")!;
        freshLib.AddFavorite(new("nuance", wNuance.Translation, DateTimeOffset.Now, wNuance, LookupCount: 1));
        freshLib.AddFavorite(new("scale", wScale.Translation, DateTimeOffset.Now, wScale, LookupCount: 3));
        reloaded.Load();
        Require(!reloaded.TripleSpaceRewrite && reloaded.Favorites.Count == 2, "Favorite writes preserve latest settings");

        var win = new ProbeWindow(translator, freshLib, "");
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.ShowActivated = false;
        win.Left = -3200;
        win.Top = 100;
        win.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var tabs = (TabControl)win.FindName("Tabs");
        var bottomBar = (Border)win.FindName("BottomStatusBar");
        tabs.SelectedIndex = 1; // FavoritesTab (Knowledge Base)
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(bottomBar.Visibility == Visibility.Collapsed, "Knowledge Base collapses blank bottom status bar");

        tabs.SelectedIndex = 2; // HistoryTab
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(bottomBar.Visibility == Visibility.Collapsed, "History tab collapses blank bottom status bar");

        win.SetStatus("已导出 2 条边注", transient: false);
        Require(bottomBar.Visibility == Visibility.Visible, "Non-empty status message reveals bottom status bar");
        win.SetStatus("", transient: false);
        Require(bottomBar.Visibility == Visibility.Collapsed, "Clearing status collapses bottom status bar again");
        Console.WriteLine("PASS Stage 4 all-tab blank bottom status bar collapse");

        // 4. Card view familiar count visibility rule: hidden for <=1, visible for >=2
        tabs.SelectedIndex = 1;
        win.SetFavoritesViewMode(cardView: true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var list = (ListBox)win.FindName("FavoritesList");
        list.UpdateLayout();

        bool checkedOne = false, checkedThree = false;
        for (int i = 0; i < list.Items.Count; i++)
        {
            var item = (LibraryEntry)list.Items[i];
            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(i);
            container.ApplyTemplate();
            var presenter = FindVisualChild<ContentPresenter>(container)!;
            presenter.ApplyTemplate();
            var countBlock = (TextBlock)list.ItemTemplate.FindName("CardLookupCount", presenter);
            if (item.LookupCount <= 1)
            {
                Require(countBlock.Visibility == Visibility.Collapsed, "Card view hides familiar count when LookupCount <= 1");
                checkedOne = true;
            }
            else if (item.LookupCount >= 2)
            {
                Require(countBlock.Visibility == Visibility.Visible && countBlock.Text == $"{item.LookupCount}×",
                    "Card view shows familiar count badge when LookupCount >= 2");
                checkedThree = true;
            }
        }
        Require(checkedOne && checkedThree, "Both <=1 and >=2 card items verified");
        win.CloseForExit();
        Console.WriteLine("PASS Stage 4 Card view familiar count visibility rule (>=2 only)");
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private sealed class TestHandler : HttpMessageHandler
    {
        public const string OkResponse = """{"responseStatus":200,"responseData":{"translatedText":"测试译文 &amp; 示例"}}""";
        public string Response { get; set; } = OkResponse;
        public Task? Gate { get; set; }
        public bool Echo { get; set; }
        public List<(string Text, string Pair)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query[1..].Split('&').Select(item => item.Split('=', 2))
                .ToDictionary(item => item[0], item => Uri.UnescapeDataString(item[1]));
            lock (Requests) Requests.Add((query["q"], query["langpair"]));
            if (Gate is not null) await Gate.ConfigureAwait(false);
            string response = Echo
                ? JsonSerializer.Serialize(new { responseStatus = 200, responseData = new { translatedText = query["q"] } })
                : Response;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }
}
