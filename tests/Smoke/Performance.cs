using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    // Synthetic, temporary profiles only. No live provider or global input injection.
    private static async Task PerformanceAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var lib = new LocalLibrary(Path.Combine(directory, "bench.json"));
        lib.Load();
        lib.SetRecordHistory(false);
        using var http = new HttpClient(new TestHandler());
        var client = new TranslationClient(http);
        var clock = Stopwatch.StartNew();
        static void Stats(string name, List<double> data)
        {
            data.Sort();
            Console.WriteLine($"{name} n={data.Count} p50={data[(data.Count - 1) / 2]:F3} p95={data[(int)Math.Ceiling(data.Count * .95) - 1]:F3} max={data[^1]:F3} ms");
        }
        Require(await EnglishLexicon.FindAsync("scale") is not null, "dictionary");
        Console.WriteLine($"Dictionary first={clock.Elapsed.TotalMilliseconds:F1} ms");
        List<double> times = [];
        for (int i = 0; i < 100; i++)
        {
            clock.Restart();
            Require(await EnglishLexicon.FindAsync(i % 2 == 0 ? "record" : "scale") is not null, "lookup");
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        Stats("Dictionary warm", times);
        var app = new SelectionFixtureApp();
        clock.Restart();
        var popup = new QuickTranslationPopup(client, lib, (_, _) => { }, () => { });
        Console.WriteLine($"Popup constructor={clock.Elapsed.TotalMilliseconds:F2} ms");
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        using var proc = Process.GetCurrentProcess();
        static void Memory(Process proc, int i)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); proc.Refresh();
            Console.WriteLine($"Popup cycles={i} private={proc.PrivateMemorySize64 / 1048576d:F1} MiB managed={GC.GetTotalMemory(false) / 1048576d:F1} MiB handles={proc.HandleCount}");
        }
        List<double> shows = [], closes = [];
        for (int i = 1; i <= 220; i++)
        {
            clock.Restart();
            await popup.PresentAsync(new("OK", "fixture", "scale", 0), TranslationDirection.Auto);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (i > 20) shows.Add(clock.Elapsed.TotalMilliseconds);
            clock.Restart();
            popup.Dismiss();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (i > 20) closes.Add(clock.Elapsed.TotalMilliseconds);
            if (i is 20 or 120 or 220) Memory(proc, i);
        }
        Stats("Present+idle", shows); Stats("Dismiss+idle", closes);
        using (var keys = new HotkeyService())
        {
            var previous = PresentationSource.CurrentSources.OfType<HwndSource>().ToHashSet();
            keys.Start();
            var handle = PresentationSource.CurrentSources.OfType<HwndSource>().Single(h => !previous.Contains(h)).Handle;
            var t = typeof(WTG0.SelectionProbe.App);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            t.GetField("_quick", flags)!.SetValue(app, popup);
            t.GetField("_selectionCoordinator", flags)!.SetValue(app, new SelectionReadCoordinator(_ => new("OK", "fixture", "scale", 0)));
            keys.Selection.Triggered += t.GetMethod("QueueSelectionRead", flags)!.CreateDelegate<Action>(app);
            bool altQ = keys.Selection.TrySet(HotkeyGesture.AltQ, out _);
            if (!altQ) Console.WriteLine("BLOCKED Alt+Q occupied; using Ctrl+Shift+F23");
            if (altQ || (HotkeyGesture.TryParse("Ctrl+Shift+F23", out var substitute) && keys.Selection.TrySet(substitute, out _)))
            {
                times.Clear();
                for (int i = 0; i < 20; i++)
                {
                    clock.Restart();
                    SendMessage(handle, 0x312, (IntPtr)0xB11, (IntPtr)(altQ ? ((0x51 << 16) | 1) : ((0x86 << 16) | 6)));
                    while ((!popup.IsOpen || ((TextBlock)popup.FindName("HeadwordText")).Text != "scale") && clock.ElapsedMilliseconds < 2000) await Task.Delay(1);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Require(popup.IsOpen && ((TextBlock)popup.FindName("HeadwordText")).Text == "scale", "synthetic WM_HOTKEY");
                    times.Add(clock.Elapsed.TotalMilliseconds);
                    popup.Dismiss();
                }
                Stats((altQ ? "Alt+Q" : "Ctrl+Shift+F23") + " WM_HOTKEY synthetic reader", times);
            }
            else throw new InvalidOperationException("BLOCKED hotkey benchmark");
        }
        popup.Release();
        var fixture = RenderImage("你好世界   HELLO WORLD");
        times.Clear();
        for (int i = 0; i < 5; i++)
        {
            clock.Restart();
            var text = await ImageOcr.ReadAsync(fixture, TranslationDirection.Auto, default);
            Require(text.Length > 0, "OCR");
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        Stats("Windows OCR", times);
        var path = Path.Combine(directory, "large.json");
        var entries = Enumerable.Range(0, 5000).Select(i => new LibraryEntry($"example {i}", "模拟词条", DateTimeOffset.UnixEpoch, UserNote: $"note {i}"));
        File.WriteAllText(path, JsonSerializer.Serialize(new { Favorites = entries, History = Array.Empty<LibraryEntry>() }));
        var large = new LocalLibrary(path); large.Load();
        var w = new ProbeWindow(client, large, "") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -3200, Top = 50, ShowActivated = false };
        w.Show();
        ((TabControl)w.FindName("Tabs")).SelectedIndex = 1;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var search = (TextBox)w.FindName("FavoriteSearch");
        times.Clear();
        for (int i = 0; i < 12; i++)
        {
            clock.Restart();
            search.Text = i % 2 == 0 ? "note 4999" : "note";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        Stats("5000 list search+idle", times);
        w.CloseForExit();

        using var aiHttp = new HttpClient(new SseMockHandler(Enumerable.Repeat("增量", 100).ToArray()));
        var ai = new AiSideNoteClient(aiHttp);
        var output = new TextBlock();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        var watch = Stopwatch.StartNew();
        var last = 0d;
        times.Clear();
        timer.Tick += (_, _) => { var now = watch.Elapsed.TotalMilliseconds; times.Add(now - last); last = now; };
        timer.Start();
        await foreach (var delta in ai.StreamSideNoteAsync(new("https://example.invalid/v1", "mock", "fixture", "general"), "scale", null, null, default))
        {
            output.Text += delta;
            output.Measure(new Size(300, 200));
            await Task.Delay(10);
        }
        timer.Stop();
        Require(times.Count > 0 && output.Text.Length == 200, "SSE UI heartbeat");
        Stats("Mock SSE 100 deltas dispatcher interval target 16", times);
    }
}
