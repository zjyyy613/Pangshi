using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    private sealed class FixtureResponse(Func<HttpContent> create) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = create() });
        }
    }

    private sealed class StalledStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) Stopped.TrySetResult(); }
            return 0;
        }
    }

    private sealed class SplitBytes(string value) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(value))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], token);
    }

    private static async Task VerifyReleaseGuardsAsync(string directory)
    {
        static void Rejected(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected guard to reject operation");
        }

        Rejected(() => ClipboardBackup.Capture(() => throw new ExternalException()));
        Rejected(() => ClipboardBackup.Capture(() => new DataObject("Object Descriptor", "fixture")));
        uint seq = 9;
        int writes = 0;
        var backup = ClipboardBackup.Capture(() => new DataObject(DataFormats.UnicodeText, "before"));
        bool restored = backup.RestoreIfUnchanged(seq, () => seq, _ => { writes++; seq++; throw new ExternalException(); });
        Require(!restored && writes == 1, "Never retry over newer content");
        foreach (bool own in new[] { false, true })
        {
            int reads = 0;
            var selection = await SelectionReader.TryReadViaClipboardCoreAsync(
                (IntPtr)1, _ => false, () => (IntPtr)1, () => Task.CompletedTask, fn => fn(), () => seq,
                () => ClipboardBackup.Capture(() => null), () => seq++,
                () => { reads++; seq++; return "unrelated copy"; }, _ => writes++, pollIntervalMs: 1, ownsCopy: () => own);
            Require(selection is null && writes == 1 && reads == (own ? 1 : 0), "Changed owner or sequence must stop fallback");
        }
        Rejected(default(RewriteTarget).Check);
        Console.WriteLine("PASS clipboard capture failure, owner mismatch, read and retry races, invalid rewrite focus");

        foreach (var factor in new[] { 1d, 1.25d, 1.5d, 2d })
        {
            var area = new Rect(-1920, -160, 1920, 1080);
            var size = new Size(420 * factor, 510 * factor);
            var point = QuickPopupPlacement.Find(area, new Rect(-66, 864, 52, 40), new Point(-5, 890), size, 10);
            Require(area.Contains(new Rect(point, size)), "Negative-origin placement");
        }
        Console.WriteLine("PASS synthetic negative-origin popup geometry 100/125/150/200 percent");

        var path = Path.Combine(directory, "guard.json");
        var lib = new LocalLibrary(path);
        lib.Load();
        lib.SetOnline(false);
        lib.SetAiSettings("https://example.invalid/v1", "model", "test-only");
        Rejected(() => lib.SetAiSettings("https://second.invalid/v1", "model", ""));
        Require(lib.GetAiConfig().BaseUrl == "https://example.invalid/v1", "Endpoint retained");
        foreach (var url in new[] { "http://example.invalid", "https://name@example.invalid", "https://example.invalid/?token=x", "file:///test" })
            Rejected(() => AiSideNoteClient.BuildEndpoint(url));
        Require(AiSideNoteClient.BuildEndpoint("http://127.0.0.1:8080/v1/") == "http://127.0.0.1:8080/v1/chat/completions", "Loopback allowed");
        var handler = new FixtureResponse(() => new StringContent(""));
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        var session = new InlineRewriteSession("fixture", translator, lib, new AiSideNoteClient(http));
        try { await session.RewriteAsync(RewriteTone.Natural, default); throw new Exception("Offline rewrite succeeded"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("联网")) { }
        Require(handler.Calls == 0, "Offline writing must not contact either service");
        Console.WriteLine("PASS offline rewrite sends nothing with AI configured, endpoint validation and key binding");

        async Task StreamGuard(Func<HttpContent> create, string message)
        {
            using var client = new HttpClient(new FixtureResponse(create));
            var ai = new AiSideNoteClient(client) { ResponseTimeout = TimeSpan.FromMilliseconds(120) };
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                await foreach (var _ in ai.StreamChatAsync(lib.GetAiConfig(), "test", "fixture", guard.Token)) { }
                throw new Exception("Invalid stream succeeded");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains(message)) { }
        }
        await StreamGuard(() => new StreamContent(new StalledStream()), "超时");
        await StreamGuard(() => new StringContent("data: {\"choices\":[null]}\n"), "未正常结束");
        await StreamGuard(() => new StringContent(new string('x', 1_048_577)), "过长");
        Console.WriteLine("PASS mock AI stalled body, malformed truncated stream and size ceiling");

        var fixtureConfig = lib.GetAiConfig();
        Require(fixtureConfig.ApiKey == "test-only" && !fixtureConfig.ToString().Contains("test-only") &&
            !JsonSerializer.Serialize(fixtureConfig).Contains("test-only"), "AI key must stay out of default record and JSON formatting");
        Console.WriteLine("PASS AI configuration redacts secrets in ordinary diagnostics and JSON");

        string Event(string value) => "data: {\"choices\":[{\"delta\":{\"content\":\"" + value + "\"}}]}";
        using (var split = new HttpClient(new FixtureResponse(() => new StreamContent(
            new SplitBytes(": heartbeat\r\n" + Event("尺度🏠") + "\r" + Event("𠮷") + "\n\ndata: [DONE]")))))
        {
            var tokens = new List<string>();
            await foreach (var delta in new AiSideNoteClient(split).StreamChatAsync(fixtureConfig, "a", "b", default))
                tokens.Add(delta);
            Require(tokens.SequenceEqual(new[]{"尺度🏠","𠮷"}), "SSE must preserve UTF-8 split across reads and trailing DONE");
        }
        using (var buffered = new HttpClient(new FixtureResponse(() => new StringContent(
            Event("first") + "\n" + Event("ignored") + "\ndata: [DONE]\n"))))
        using (var stop = new CancellationTokenSource())
        {
            var tokens = new List<string>();
            try
            {
                await foreach (var delta in new AiSideNoteClient(buffered).StreamChatAsync(fixtureConfig, "a", "b", stop.Token))
                {
                    tokens.Add(delta);
                    stop.Cancel();
                }
                throw new Exception("Buffered cancellation ignored");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Require(tokens.SequenceEqual(new[]{"first"}), "Cancellation wins over already-buffered deltas");
        }
        await StreamGuard(() => new StringContent(Event(new string('x', 16_385)) + "\ndata: [DONE]\n"), "输出过长");
        Console.WriteLine("PASS fragmented UTF-8 SSE, output cap, final unterminated event and cancellation within a buffered read");

        var stalled = new StalledStream();
        int generated = 0;
        var toggleHandler = new FixtureResponse(() => ++generated == 1
            ? new StreamContent(stalled) : new StringContent(Event("test answer") + "\ndata: [DONE]\n"));
        using (var toggleHttp = new HttpClient(toggleHandler))
        {
            var toggleLibrary = new LocalLibrary(Path.Combine(directory, "toggle-only.json"));
            toggleLibrary.Load();
            toggleLibrary.SetRecordHistory(false);
            toggleLibrary.SetAiSettings("https://example.invalid/v1", "model", "test-only");
            var popup = new QuickTranslationPopup(translator, toggleLibrary, (_, _) => { }, () => { }, new AiSideNoteClient(toggleHttp));
            try
            {
                ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
                await popup.PresentAsync(new("OK", "fixture", "went", 0), TranslationDirection.Auto);
                var button = (Button)popup.FindName("AiNoteFooterButton");
                void Toggle() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(toggleHandler.Calls == 0 && button.Content.ToString()!.Contains("发送"), "No automatic AI request");
                Toggle();
                await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Toggle();
                await stalled.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Require(toggleHandler.Calls == 1 && button.Content.ToString()!.Contains("发送"), "Hide cancels AI work");
                Toggle();
                for (int i = 0; i < 100 && ((TextBlock)popup.FindName("SideNoteText")).Text != "test answer"; i++)
                    await Task.Delay(15);
                Require(((TextBlock)popup.FindName("SideNoteText")).Text == "test answer", "Answer is displayed");
                Toggle();
                Require(button.Content.ToString()!.Contains("查看"), "Completed note can be reopened");
                Toggle();
                Require(toggleHandler.Calls == 2 && handler.Calls == 0, "Viewing a completed note must not resend content");
            }
            finally { popup.Release(); }
        }
        Console.WriteLine("PASS AI stays user-initiated, hiding cancels the pending request, reopening a completed note sends nothing");

        lib.SetAiSettings("https://example.invalid/v1", "", null);
        lib.SetOnline(true);
        try { await session.RewriteAsync(RewriteTone.Natural, default); throw new Exception("Unexpected fallback"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("AI 配置")) { }
        Require(handler.Calls == 0, "Incomplete AI profile must not silently switch provider");

        var first = new LibraryEntry("scale", "尺度", DateTimeOffset.Now, UserNote: "old");
        var next = new LibraryEntry("note", "边注", DateTimeOffset.Now);
        lib.AddHistory(first);
        lib.AddFavorite(first);
        Require(lib.RemoveFavorite(first, inHistory => inHistory), "Confirmed removal retains a history copy");
        lib.UpdateFavoriteNote(first, "explicit", saveIfMissing: true);
        Require(lib.History.Single().UserNote == "explicit" && lib.Favorites.Single().UserNote == "explicit", "Explicit edit wins");
        lib.AddFavorite(next);
        var w = new ProbeWindow(translator, lib, "");
        var editor = (TextBox)w.FindName("InspectorNoteBox");
        w.ShowInspector(lib.Favorites.Last());
        editor.Text = "before switch";
        w.ShowInspector(next);
        editor.Text = "before exit";
        w.CloseForExit();
        var reopened = new LocalLibrary(path);
        reopened.Load();
        Require(reopened.Favorites.Last().UserNote == "before switch" && reopened.Favorites.First().UserNote == "before exit",
            "Pending edits flushed on switch and exit");
        Console.WriteLine("PASS explicit note beats history, immediate inspector switch and exit persist both edits");

        File.WriteAllText(path, "{bad");
        try { reopened.Load(); throw new Exception("Bad JSON accepted"); }
        catch (JsonException) { }
        Rejected(() => reopened.ClearHistory());
        var blocked = new ProbeWindow(translator, reopened, "");
        blocked.ShowInspector(first);
        var input = (TextBox)blocked.FindName("InspectorNoteBox");
        input.Text = "unsaved";
        blocked.SaveInspectorNote();
        blocked.ShowInspector(next);
        blocked.ShowInspector(first);
        Require(((TextBlock)blocked.FindName("InspectorSaveState")).Text.Contains("未保存") &&
            input.Text == "unsaved" && File.ReadAllText(path) == "{bad", "Keep invalid file, display failure and preserve editor");
        blocked.CloseForExit();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Favorites = new[] { first with { Word = new EnglishWord("scale", null, [null!]) } },
            History = Array.Empty<LibraryEntry>()
        }));
        try { reopened.Load(); throw new Exception("Invalid nested sense accepted"); }
        catch (InvalidDataException) { }
        Rejected(() => reopened.SetOnline(false));
        Console.WriteLine("PASS invalid library blocks writes and inspector reports failure without clearing input");
        await VerifyFinalReviewAsync(directory);
    }

    private static async Task VerifyFinalReviewAsync(string directory)
    {
        var limit = new string('a', 5000);
        Require(SelectionReader.CombineSelection([" " + limit]) is null &&
            SelectionReader.CombineSelection([limit + " "]) is null &&
            SelectionReader.CombineSelection([limit, "b"]) is null &&
            SelectionReader.CombineSelection([limit]) == limit &&
            SelectionReader.CombineSelection([" 文 ", "", "abc "]) == "文 \nabc",
            "Check raw UIA length before trimming provider prefixes");
        Console.WriteLine("PASS reject truncated selection prefixes and oversized multi-range input");

        using var detector = new TripleSpaceDetector(System.Windows.Threading.Dispatcher.CurrentDispatcher);
        bool Space(bool down, long tick, int focus = 1, bool ime = false) =>
            detector.FeedKeyEvent(32, down, tick, new RewriteTarget(100, focus), ime, false);
        Require(!Space(true, 0) && !Space(true, 370) && !Space(true, 405), "One held space is not three taps");
        bool Tap(long tick, int focus = 1, bool ime = false)
        {
            var hit = Space(true, tick, focus, ime);
            Space(false, tick + 10, focus);
            return hit;
        }
        Space(false, 450);
        Require(!Tap(500) && !Tap(600) && !Tap(700, 2) && !Tap(800, 2) && Tap(900, 2),
            "Count three deliberate taps only in the same focused control");
        Require(!Tap(1000) && !Tap(1100, ime: true) && !Tap(1200) && !Tap(1300, 0), "IME and missing focus reset");
        Console.WriteLine("PASS triple-space rejects held-key repeats, mixed targets and IME");

        var path = Path.Combine(directory, "final-review.json");
        var library = new LocalLibrary(path);
        library.Load();
        library.SetAiSettings("https://example.invalid/v1", "saved-model", "synthetic");
        var first = new LibraryEntry("record", "记录", DateTimeOffset.Now, Context: "Keep a record of each change.");
        library.AddFavorite(first);
        library.AddHistory(first);
        library.AddHistory(first);
        using var http = new HttpClient(new TestHandler());
        var window = new ProbeWindow(new TranslationClient(http), library, "")
        {
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -3200, Top = 50
        };
        var failures = new List<string>();
        void Check(bool result, string name)
        {
            Console.WriteLine($"{(result ? "PASS" : "FAIL")} {name}");
            if (!result) failures.Add(name);
        }
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            window.Show();
            Click("TranslateButton");
            Check(Find<Border>("BottomStatusBar").IsVisible && Find<TextBlock>("StatusText").Text.Contains("请输入"),
                "Empty translation feedback visible");
            Find<TextBox>("AiBaseUrlBox").Text = "https://example.invalid/?token=unsaved-marker";
            Find<TextBox>("AiModelBox").Text = "unsaved-model";
            Click("ClearAiKeyButton");
            var saved = new LocalLibrary(path);
            saved.Load();
            Check(!saved.HasAiApiKey && saved.AiBaseUrl == "https://example.invalid/v1" && saved.AiModel == "saved-model" &&
                !File.ReadAllText(path).Contains("unsaved-marker"), "Clear key never commits unvalidated form fields");
            var md = Path.Combine(directory, "final-review.md");
            window.ExportMarkdownTo(md);
            Check(File.ReadAllText(md).Contains("**遇见次数**：2 次") && library.Favorites.Single().LookupCount == 1,
                "Markdown uses live lookup count without changing saved snapshot");
            typeof(ProbeWindow).GetMethod("OpenEntry", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance)!.Invoke(window, [first]);
            Check(Find<TextBlock>("ResultTitle").Text == "本地记录", "Reopened item does not infer provider from network setting");
            var search = Find<TextBox>("ResultSearchBox");
            search.Text = "scale";
            search.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!, 0, System.Windows.Input.Key.Enter)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
            for (int i = 0; i < 250 && library.History[0].Original != "scale"; i++) await Task.Delay(20);
            Check(library.History[0] is { Original: "scale", Context: null } && library.Favorites.Single().Context == first.Context,
                "Result search does not inherit another entry's context");
        }
        finally { window.CloseForExit(); }
        Require(failures.Count == 0, string.Join(", ", failures));
    }
}
