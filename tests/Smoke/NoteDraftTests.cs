using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    private static LocalLibrary LoadDraftLibrary(string file)
    {
        var lib = new LocalLibrary(file);
        lib.Load();
        _ = lib.Drafts;
        return lib;
    }

    private static readonly LibraryEntry Sample = new("scale", "尺度", DateTimeOffset.UtcNow);
    private const string BaselineNote = "合成正式眉批";
    private const string Typed = "  草稿 ✅\r\n第二行，勿发送。  ";

    private static void ShowEntry(ProbeWindow window, LibraryEntry entry) =>
        typeof(ProbeWindow).GetMethod("OpenEntry", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [entry]);

    private static async Task DraftChildAsync(string directory)
    {
        var lib = LoadDraftLibrary(Path.Combine(directory, "kill.json"));
        lib.AddFavorite(Sample with { UserNote = BaselineNote });
        using var http = new HttpClient(new TestHandler());
        var window = new ProbeWindow(new TranslationClient(http), lib, "");
        ShowEntry(window, Sample);
        ((TextBox)window.FindName("MainUserNoteBox")).Text = Typed;
        await Task.Delay(650);
        Require(lib.Drafts.Find("scale")?.Durable == true, "Child reached verified checkpoint");
        Console.WriteLine("READY " + Path.GetFileName(directory));
        Console.Out.Flush();
        await Task.Delay(TimeSpan.FromSeconds(40));
        GC.KeepAlive(window);
    }

    private static async Task<bool> CrashAndReadAsync()
    {
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--fr01-child")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        })!;
        string? line;
        try { line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
        const string prefix = "READY WTG0-Smoke-";
        if (line is null || !line.StartsWith(prefix) || !Guid.TryParseExact(line[prefix.Length..], "N", out _))
            return false;
        var reopened = LoadDraftLibrary(Path.Combine(Path.GetTempPath(), line[6..], "kill.json"));
        var item = reopened.Drafts.Find(Sample.Original);
        return child.ExitCode != 0 && item is { Pending: true } && item.Text == Typed &&
            reopened.SavedNote("scale") == BaselineNote && reopened.Drafts.Restore(item, BaselineNote) &&
            reopened.Drafts.Find("scale")?.Text == Typed;
    }

    private sealed class DraftAiRecorder() : DelegatingHandler(new SseMockHandler(["ok"]))
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            return await base.SendAsync(request, token);
        }
    }

    private static async Task VerifyDraftsAsync(string directory, string shots)
    {
        if (Directory.Exists(shots)) throw new IOException("Use a fresh capture directory.");
        Directory.CreateDirectory(shots);
        int number = 0;
        void Check(bool ok, string label)
        {
            Require(ok, label);
            Console.WriteLine($"PASS {++number:D2} {label}");
        }
        static NoteDraft Change(LocalLibrary lib, LibraryEntry entry, string text) =>
            lib.Drafts.Edit(entry, text, lib.Drafts.Find(entry.Original), lib.SavedNote(entry.Original))!;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string PathFor(string name) => Path.Combine(directory, name + ".json");
        async Task Capture(FrameworkElement visual, string name)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            visual.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth * 1.25),
                (int)Math.Ceiling(visual.ActualHeight * 1.25), 120, 120, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen()) dc.DrawRectangle(Brushes.AliceBlue, null, new Rect(visual.RenderSize));
            bmp.Render(bg);
            bmp.Render(visual);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var output = File.Create(Path.Combine(shots, name + ".png"));
            enc.Save(output);
        }

        var handler = new TestHandler();
        using var http = new HttpClient(handler);
        var translator = new TranslationClient(http);
        string path = PathFor("draft");
        var lib = LoadDraftLibrary(path);
        var other = new LibraryEntry("record", "记录", DateTimeOffset.UtcNow);
        lib.AddHistory(Sample);
        lib.UpdateFavoriteNote(Sample, BaselineNote, true);
        var w = new ProbeWindow(translator, lib, "") { WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -3200, Top = 40, ShowActivated = false };
        w.Show();
        var box = (TextBox)w.FindName("MainUserNoteBox");
        var save = (Button)w.FindName("MainNoteSaveButton");
        var detail = (TextBox)w.FindName("InspectorNoteBox");
        ShowEntry(w, Sample);
        string savedJson = File.ReadAllText(path);
        for (int i = 0; i < 60; i++) box.Text = "synthetic " + i;
        box.Text = Typed;
        var d = lib.Drafts.Find("scale")!;
        string file = lib.Drafts.FileFor("scale");
        Check(!File.Exists(file) && ReferenceEquals(d, lib.Drafts.Find("“SCALE”")) && detail.Text == Typed,
            "one shared key and no disk write during key burst");
        await Task.Delay(650);
        Check(d.Durable && File.ReadAllText(path) == savedJson && !File.ReadAllText(file).Contains("草稿") &&
            LoadDraftLibrary(path).Drafts.Find("scale")?.Text == Typed,
            "debounced encrypted checkpoint round-trips exact whitespace and Unicode, library unchanged");
        await Capture((Border)w.FindName("Surface"), "checkpoint");
        Click(save);
        var reopened = LoadDraftLibrary(path);
        Check(reopened.History.Single().UserNote == Typed.Trim() && reopened.Favorites.Single().UserNote == Typed.Trim()
            && !File.Exists(file) && lib.Drafts.Items.Count == 0 && detail.Text == Typed.Trim(),
            "explicit save updates both collections, clears buffer and durable draft");

        box.Text = "失败后仍可编辑";
        lib.Drafts.Flush();
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Click(save);
            Check(lib.Drafts.Find("scale") is { SaveFailed: true, Durable: true } &&
                box.Text == "失败后仍可编辑" && ((TextBlock)w.FindName("MainSaveState")).Text.Contains("未保存") &&
                LoadDraftLibrary(path).Drafts.Find("scale")?.Text == box.Text &&
                lib.SavedNote("scale") == Typed.Trim() && !Directory.GetFiles(directory, "*.tmp").Any(),
                "real Windows share lock blocks replacement after temp write, no premature success");
        }
        Click(save);
        Check(LoadDraftLibrary(path).SavedNote("scale") == "失败后仍可编辑" && !File.Exists(file),
            "formal retry persists exact edit and retires draft");
        box.Text = "版本一";
        lib.Drafts.Flush();
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            box.Text = "版本二";
            Check(!lib.Drafts.Flush() && LoadDraftLibrary(path).Drafts.Find("scale")?.Text == "版本一"
                && box.Text == "版本二" && lib.Drafts.Find("scale")?.WriteFailed == true &&
                !lib.Drafts.Keep(lib.Drafts.Find("scale")!) && !File.Exists(path + ".note.pending"),
                "locked draft preserves earlier disk version and new memory version, keep refuses false success");
        }
        Check(lib.Drafts.Flush() && LoadDraftLibrary(path).Drafts.Find("scale")?.Text == "版本二",
            "checkpoint retry replaces only the intended version");
        var stale = lib.Drafts.Find("scale")!;
        box.Text = "版本三";
        Check(!lib.Drafts.Discard(stale) && !lib.Drafts.Save(stale) && box.Text == "版本三",
            "stale editor cannot discard or commit a newer draft");
        Check(lib.Drafts.Discard(lib.Drafts.Find("scale")!) && box.Text == "失败后仍可编辑" &&
            LoadDraftLibrary(path).Drafts.Items.Count == 0, "explicit discard restores official value and deletes draft");
        box.Text = "";
        lib.Drafts.Flush();
        Check(LoadDraftLibrary(path).Drafts.Find("scale") is { Text.Length: 0, BaseNote.Length: > 0 },
            "clearing a nonempty note is a recoverable deletion intent");
        lib.Drafts.Discard(lib.Drafts.Find("scale")!);
        ShowEntry(w, other);
        box.Text = "    ";
        lib.Drafts.Flush();
        Check(lib.Drafts.Items.Count == 0 && !File.Exists(lib.Drafts.FileFor("record")), "blank new note allocates no draft");

        ShowEntry(w, Sample);
        box.Text = "快速切换 A";
        ShowEntry(w, other);
        box.Text = "快速切换 B";
        ShowEntry(w, Sample);
        var disk = LoadDraftLibrary(path);
        Check(box.Text == "快速切换 A" && disk.Drafts.Find("scale")?.Text == box.Text &&
            disk.Drafts.Find("record")?.Text == "快速切换 B", "rapid switching isolates both notes");
        w.CloseForExit();

        var loaded = LoadDraftLibrary(path);
        var main = new ProbeWindow(translator, loaded, "") { WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -3200, Top = 50, ShowActivated = false };
        main.Show();
        ShowEntry(main, Sample);
        box = (TextBox)main.FindName("MainUserNoteBox");
        detail = (TextBox)main.FindName("InspectorNoteBox");
        Check(box.IsReadOnly && box.Text == "失败后仍可编辑" && ((Button)main.FindName("DraftButton")).IsVisible &&
            loaded.Drafts.Find("scale") is { Pending: true, Text: "快速切换 A" }, "startup offers review without substituting official text");
        var pick = loaded.Drafts.Find("scale")!;
        Check(loaded.Drafts.Restore(pick, loaded.SavedNote("scale")), "restore reviewed newer draft");
        main.OpenRestoredDraft(pick.Entry);
        detail.Text = "恢复后再次编辑";
        main.ShowInspector(other);
        await Task.Delay(480);
        Check(box.Text == "恢复后再次编辑" && loaded.SavedNote("scale") == "失败后仍可编辑" &&
            LoadDraftLibrary(path).Drafts.Find("scale")?.Text == box.Text, "restored note never auto-commits on blur, switch or timer");
        Click((Button)main.FindName("MainNoteSaveButton"));
        Check(LoadDraftLibrary(path).Drafts.Find("scale") is null &&
            LoadDraftLibrary(path).SavedNote("scale") == "恢复后再次编辑" &&
            loaded.Drafts.Find("record") is { Pending: true }, "repeat startup after explicit save, only matching draft removed");

        main.ShowInspector(Sample);
        var popup = new QuickTranslationPopup(translator, loaded, (_, _) => { }, main.RefreshLibrary);
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        await popup.PresentAsync(new("OK", "synthetic", "scale", 0), TranslationDirection.Auto);
        var card = (TextBox)popup.FindName("FamiliarNoteInput");
        detail.Text = "早期知识库修改";
        card.Text = "浮窗后写入";
        await Task.Delay(520);
        Check(box.Text == card.Text && detail.Text == card.Text && loaded.SavedNote("scale") == "恢复后再次编辑"
            && LoadDraftLibrary(path).Drafts.Find("scale")?.Text == "浮窗后写入", "three actual WPF surfaces synchronize, old inspector timer rejected");
        Click((Button)popup.FindName("SaveNoteButton"));
        Check(loaded.Drafts.Find("scale") is null && detail.Text == "浮窗后写入" && box.Text == detail.Text &&
            LoadDraftLibrary(path).SavedNote("scale") == detail.Text, "popup commit synchronizes inspector and workbench");
        card.Text = "自动收起未存";
        popup.Dismiss();
        Check(LoadDraftLibrary(path).Drafts.Find("scale")?.Text == "自动收起未存" &&
            loaded.SavedNote("scale") == "浮窗后写入", "passive dismiss flushes before clearing popup");
        popup.Release();

        loaded.UpdateFavoriteNote(Sample, "其他窗口新正式内容");
        var conflict = loaded.Drafts.Find("scale")!;
        Check(loaded.Drafts.Conflict(conflict) && !loaded.Drafts.Save(conflict) &&
            !loaded.Drafts.Restore(conflict, "浮窗后写入") && LoadDraftLibrary(path).SavedNote("scale") == "其他窗口新正式内容",
            "conflicting official note blocks write and stale review");
        var view = new DraftReview(loaded, conflict) { WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -3250, Top = 50, ShowActivated = false };
        view.Show();
        await Capture((FrameworkElement)view.Content, "conflict");
        Check(((TextBox)view.FindName("Saved")).Text == "其他窗口新正式内容" &&
            ((TextBox)view.FindName("Preview")).Text == "自动收起未存", "conflict review shows both actual versions");
        view.Close();
        Check(loaded.Drafts.Restore(conflict, "其他窗口新正式内容") && !box.IsReadOnly && box.Text == "自动收起未存" &&
            loaded.SavedNote("scale") == "其他窗口新正式内容", "review consent returns draft to editor only");
        main.CloseForExit();

        var split = LoadDraftLibrary(path);
        var unaffected = split.Drafts.Find("record")!;
        File.WriteAllText(split.Drafts.FileFor("scale"), "corrupted");
        var damaged = LoadDraftLibrary(path);
        Check(damaged.Drafts.ReadError && damaged.Drafts.Find("record")?.Text == unaffected.Text &&
            damaged.SavedNote("scale") == "其他窗口新正式内容" && File.ReadAllText(file) == "corrupted",
            "one corrupt encrypted file isolated without touching other draft or library");
        var fresh = Change(damaged, Sample, "坏草稿旁的新正式内容");
        Check(!damaged.Drafts.Flush() && damaged.Drafts.Save(fresh) &&
            LoadDraftLibrary(path).SavedNote("scale") == fresh.Text && File.ReadAllText(file) == "corrupted",
            "damaged draft cannot prevent a new explicit save, bad file preserved");
        var duplicate = Change(damaged, other with { Original = "unit" }, "写入成功但尚未清理");
        damaged.Drafts.Flush();
        damaged.UpdateFavoriteNote(duplicate.Entry, duplicate.Text, true);
        var clean = LoadDraftLibrary(path);
        Check(clean.Drafts.Find("unit") is null && !File.Exists(clean.Drafts.FileFor("unit")) &&
            clean.SavedNote("unit") == duplicate.Text && clean.Drafts.Find("record")?.Text == unaffected.Text,
            "same-content orphan cleaned after simulated stop between commit and cleanup");
        var unsaved = clean.Drafts.Find("record")!;
        Check(clean.Drafts.Restore(unsaved, "") && clean.Drafts.Save(clean.Drafts.Find("record")!) &&
            LoadDraftLibrary(path).SavedNote("record") == "快速切换 B", "recover a draft with no original favorite or history");

        var latePath = PathFor("external");
        var early = LoadDraftLibrary(latePath);
        early.AddFavorite(Sample);
        var late = LoadDraftLibrary(latePath);
        var earlier = Change(early, Sample, "早期状态");
        late.UpdateFavoriteNote(Sample, "外部更新");
        Check(!early.Drafts.Save(earlier) && LoadDraftLibrary(latePath).SavedNote("scale") == "外部更新"
            && LoadDraftLibrary(latePath).Drafts.Find("scale")?.Text == "早期状态", "stale disk snapshot rejected without dropping checkpoint");
        var external = LoadDraftLibrary(latePath);
        var ext = external.Drafts.Find("scale")!;
        external.Drafts.Restore(ext, "外部更新");
        Change(external, Sample, "外部新草稿");
        external.Drafts.Flush();
        Check(!early.Drafts.Keep(earlier) && earlier.WriteFailed && !early.Drafts.Save(earlier) &&
            LoadDraftLibrary(latePath).Drafts.Find("scale")?.Text == "外部新草稿",
            "stale keep and stale save cannot acknowledge or replace a newer durable checkpoint");
        Check(!early.Drafts.Discard(earlier) && LoadDraftLibrary(latePath).Drafts.Find("scale")?.Text == "外部新草稿",
            "different library instance cannot delete newer disk version");

        var stampPath = PathFor("same-stamp");
        var writer = LoadDraftLibrary(stampPath);
        writer.AddFavorite(Sample with { UserNote = "正式甲" });
        var oldSettings = LoadDraftLibrary(stampPath);
        var stamp = File.GetLastWriteTimeUtc(stampPath);
        long length = new FileInfo(stampPath).Length;
        writer.UpdateFavoriteNote(Sample, "正式乙");
        File.SetLastWriteTimeUtc(stampPath, stamp);
        var newBytes = File.ReadAllBytes(stampPath);
        bool rejected = false;
        try { oldSettings.SetPinWindow(false); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && oldSettings.PinWindow && newBytes.Length == length && File.GetLastWriteTimeUtc(stampPath) == stamp &&
            File.ReadAllBytes(stampPath).SequenceEqual(newBytes) && LoadDraftLibrary(stampPath).SavedNote("scale") == "正式乙",
            "settings write rejects a changed library even when length and write timestamp match");

        var lazyPath = PathFor("lazy-restore");
        var producer = LoadDraftLibrary(lazyPath);
        producer.AddFavorite(Sample with { UserNote = BaselineNote });
        var delayed = new LocalLibrary(lazyPath);
        delayed.Load(); // Deliberately defer the first access to Drafts.
        producer.UpdateFavoriteNote(Sample, "新正式眉批");
        var kept = producer.Drafts.Keep(Change(producer, Sample, BaselineNote));
        var offered = delayed.Drafts.Find("scale");
        var latest = LoadDraftLibrary(lazyPath);
        Check(kept && offered is { Pending: true, Text: BaselineNote } && delayed.Drafts.Conflict(offered) &&
            latest.SavedNote("scale") == "新正式眉批" &&
            latest.Drafts.Find("scale") is { Pending: true, Text: BaselineNote, BaseNote: "新正式眉批" },
            "lazy draft discovery cannot delete a newer checkpoint that matches stale memory");

        var revertPath = PathFor("revert");
        var editing = LoadDraftLibrary(revertPath);
        editing.AddFavorite(Sample with { UserNote = BaselineNote });
        Change(editing, Sample, "临时输入");
        bool written = editing.Drafts.Flush();
        Change(editing, Sample, BaselineNote);
        Check(written && editing.Drafts.Flush() && editing.Drafts.Items.Count == 0 &&
            LoadDraftLibrary(revertPath).Drafts.Items.Count == 0 && editing.SavedNote("scale") == BaselineNote,
            "reverting to a current official note still retires the checkpoint");
        Change(editing, Sample, "暂存后再修改");
        written = editing.Drafts.Flush();
        var concurrent = new LocalLibrary(revertPath);
        concurrent.Load();
        concurrent.UpdateFavoriteNote(Sample, "另一窗口保存");
        Change(editing, Sample, BaselineNote);
        bool flushed = editing.Drafts.Flush();
        var afterRevert = LoadDraftLibrary(revertPath);
        Check(written && flushed && afterRevert.SavedNote("scale") == "另一窗口保存" &&
            afterRevert.Drafts.Find("scale") is { Pending: true, Text: BaselineNote } restored && afterRevert.Drafts.Conflict(restored),
            "reverting to a stale baseline checkpoints the actual edit and preserves the competing note");

        var cleanupPath = PathFor("commit-cleanup");
        var firstWriter = LoadDraftLibrary(cleanupPath);
        firstWriter.AddFavorite(Sample);
        var committing = Change(firstWriter, Sample, "先保存的眉批");
        string? observed = null;
        firstWriter.FavoritesChanged += () =>
        {
            var intervening = new LocalLibrary(cleanupPath);
            intervening.Load();
            observed = intervening.SavedNote("scale");
            intervening.UpdateFavoriteNote(Sample, "后保存的眉批");
        };
        firstWriter.Drafts.Save(committing);
        var afterCommit = LoadDraftLibrary(cleanupPath);
        Check(observed == committing.Text && afterCommit.SavedNote("scale") == "后保存的眉批" &&
            afterCommit.Drafts.Find("scale") is { Pending: true, Text: "先保存的眉批" },
            "a second commit before cleanup leaves the first writer's checkpoint recoverable");

        // Exercise the real dialog buttons using the WPF dispatcher, without desktop input.
        var dialogPath = PathFor("decision");
        var decisions = LoadDraftLibrary(dialogPath);
        decisions.AddFavorite(Sample with { UserNote = BaselineNote });
        var pending = Change(decisions, Sample, "保留未存");
        decisions.Drafts.Flush();
        async Task<bool?> Decide(DraftReview modal, string button, string? capture = null)
        {
            modal.WindowStartupLocation = WindowStartupLocation.Manual;
            modal.Left = -3200;
            modal.Top = 50;
            modal.ShowActivated = false;
            var operation = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (capture is not null) await Capture((FrameworkElement)modal.Content, capture);
                    if (button == "close") modal.Close();
                    else
                    {
                        var action = (Button)modal.FindName(button);
                        Click(action);
                        if (button == "DiscardButton" && modal.IsVisible) Click(action);
                    }
                }
                finally { if (modal.IsVisible) modal.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            var result = modal.ShowDialog();
            await operation.Task.Unwrap();
            return result;
        }
        Check(await Decide(new DraftReview(decisions, pending, true), "close") != true &&
            decisions.Drafts.Find("scale")?.Text == pending.Text && decisions.SavedNote("scale") == BaselineNote,
            "cancel close leaves editor and official value untouched");
        Check(await Decide(new DraftReview(decisions, pending, true), "Keep", "close") == true &&
            pending.Kept && pending.Durable && LoadDraftLibrary(dialogPath).Drafts.Find("scale")?.Text == pending.Text &&
            decisions.SavedNote("scale") == BaselineNote, "keep on close survives restart without an official write");
        var again = LoadDraftLibrary(dialogPath);
        var chooser = new DraftReview(again, again.Drafts.Find("scale")!);
        Check(await Decide(chooser, "Accept", "recover") == true && chooser.Restored?.Original == Sample.Original &&
            again.Drafts.Find("scale") is { Pending: false, Text: "保留未存" } &&
            again.SavedNote("scale") == BaselineNote, "restore button places the reviewed draft in shared editing state");
        var active = again.Drafts.Find("scale")!;
        Check(await Decide(new DraftReview(again, active, true), "Accept") == true &&
            LoadDraftLibrary(dialogPath).SavedNote("scale") == "保留未存" && again.Drafts.Items.Count == 0,
            "save on close persists the actual note");
        var drop = Change(again, Sample, "放弃的修改");
        again.Drafts.Flush();
        Check(await Decide(new DraftReview(again, drop, true), "DiscardButton") == true &&
            LoadDraftLibrary(dialogPath).Drafts.Items.Count == 0 && again.SavedNote("scale") == "保留未存",
            "two-step discard on close retains the saved version");
        var big = new LibraryEntry(string.Concat(Enumerable.Repeat("For the next stage, consider each alternative solution. ", 10)),
            "合成长文", DateTimeOffset.UtcNow);
        var longView = new ProbeWindow(translator, again, "");
        ShowEntry(longView, big with { UserNote = "合成长文原有内容" });
        bool detachedNoteVisible = ((TextBox)longView.FindName("LongUserNoteBox")).Text == "合成长文原有内容" &&
            ((Border)longView.FindName("LongNotePanel")).Visibility == Visibility.Visible;
        ((TextBox)longView.FindName("LongUserNoteBox")).Text = "长段记录";
        longView.CloseForExit();
        Check(detachedNoteVisible && LoadDraftLibrary(dialogPath).Drafts.Find(big.Original)?.Text == "长段记录" &&
            again.SavedNote(big.Original) == "", "long-form workbench flushes on exit inside debounce");
        var capPath = PathFor("capacity");
        var cap = LoadDraftLibrary(capPath);
        for (int i = 0; i < 100; i++) Change(cap, Sample with { Original = $"fixture-{i}" }, $"note {i}");
        bool filled = cap.Drafts.Flush();
        var extra = Change(cap, Sample, "超限仍保留");
        var limited = !cap.Drafts.Flush() && extra.WriteFailed;
        var checkCap = LoadDraftLibrary(capPath);
        Check(filled && limited && checkCap.Drafts.Items.Count == 100 &&
            Enumerable.Range(0, 100).All(i => checkCap.Drafts.Find($"fixture-{i}")?.Text == $"note {i}") &&
            !cap.Drafts.Keep(extra) && cap.Drafts.Save(extra) && LoadDraftLibrary(capPath).SavedNote("scale") == extra.Text,
            "100 draft cap retains all prior values, reports overflow, permits explicit save");
        Check(await CrashAndReadAsync(), "killed real child process after debounce and before commit, recovered exact content");
        Check(handler.Requests.Count == 0, "offline draft operations made zero translator network requests");

        var privacy = LoadDraftLibrary(PathFor("privacy"));
        privacy.AddFavorite(Sample with { UserNote = "official-marker" });
        privacy.SetAiSettings("https://example.invalid/v1", "fixture", "synthetic-only");
        var recorder = new DraftAiRecorder();
        using var aiHttp = new HttpClient(recorder);
        var client = new AiSideNoteClient(aiHttp);
        var reader = new ProbeWindow(translator, privacy, "");
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(ProbeWindow).GetField("_aiClient", instance)!.SetValue(reader, client);
        ShowEntry(reader, Sample);
        var floating = new QuickTranslationPopup(translator, privacy, (_, _) => { }, () => { }, aiClient: client);
        ((FrameworkElement)floating.FindName("QuickSurface")).Opacity = 0;
        await floating.PresentAsync(new("OK", "synthetic", "scale", 0), TranslationDirection.Auto);
        ((TextBox)reader.FindName("MainUserNoteBox")).Text = "private-draft-marker";
        privacy.Drafts.Flush();
        bool noAutoRequest = recorder.Bodies.Count == 0;
        await (Task)typeof(ProbeWindow).GetMethod("RunMainAiSideNoteAsync", instance)!.Invoke(reader, null)!;
        await (Task)typeof(QuickTranslationPopup).GetMethod("StreamSideNoteAsync", instance)!.Invoke(floating, null)!;
        Check(noAutoRequest && recorder.Bodies.Count == 2 && recorder.Bodies.All(b => b.Contains("scale")
            && !b.Contains("private-draft-marker") && !b.Contains("official-marker")) &&
            privacy.Drafts.Find("scale")?.Text == "private-draft-marker" && privacy.SavedNote("scale") == "official-marker",
            "two explicit mock AI payloads exclude draft and official note, editing made no request");
        var markdown = new StringWriter();
        var anki = new StringWriter();
        VocabularyExport.WriteMarkdown(markdown, privacy.Favorites);
        VocabularyExport.WriteAnkiTsv(anki, privacy.Favorites);
        Check(markdown.ToString().Contains("official-marker") && !markdown.ToString().Contains("private-draft-marker")
            && anki.ToString().Contains("scale") && !anki.ToString().Contains("marker")
            && !File.ReadAllText(PathFor("privacy")).Contains("private-draft-marker"),
            "Anki, Markdown and library exclude the draft, Markdown retains the official note");
        floating.Release();
        reader.CloseForExit();
    }
}
