using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    private static async Task VerifyPopupLifetimeAsync(string directory)
    {
        var library = new LocalLibrary(Path.Combine(directory, "popup-lifetime.json"));
        library.Load();
        library.SetAiSettings("https://example.invalid/v1", "fixture", "test-only");
        var wait = TimeSpan.FromSeconds(4);
        var first = RenderImage("record");
        var second = RenderImage("scale");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<OcrRichResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bounds = new Rect(30, 32, 110, 48);
        var current = new OcrRichResult("scale", second.PixelWidth, second.PixelHeight,
            [new OcrLineBox("scale", bounds, [new OcrWordBox("scale", bounds)])]);
        Task<OcrRichResult> Read(BitmapSource image, TranslationDirection direction, CancellationToken token, string? language)
        {
            if (ReferenceEquals(image, second)) return Task.FromResult(current);
            started.SetResult(token);
            return late.Task; // The old provider finishes even when cancelled.
        }

        bool stall = true;
        var handler = new FixtureResponse(() => stall
            ? new StreamContent(new StalledStream()) : new StringContent("data: [DONE]\n\n"));
        using var aiHttp = new HttpClient(handler);
        using var http = new HttpClient(new TestHandler());
        var popup = new QuickTranslationPopup(new TranslationClient(http), library, (_, _) => { }, () => { },
            Read, new AiSideNoteClient(aiHttp));
        ((FrameworkElement)popup.FindName("QuickSurface")).Opacity = 0;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Task Request(string method) => (Task)typeof(QuickTranslationPopup).GetMethod(method, flags)!.Invoke(popup, null)!;
        try
        {
            var old = popup.PresentImageAsync(first, TranslationDirection.Auto);
            var token = await started.Task.WaitAsync(wait);
            await popup.PresentImageAsync(second, TranslationDirection.Auto).WaitAsync(wait);
            late.SetResult(new OcrRichResult("record", first.PixelWidth, first.PixelHeight, []));
            await old.WaitAsync(wait);
            var rich = typeof(QuickTranslationPopup).GetField("_ocrRichResult", flags)!.GetValue(popup) as OcrRichResult;
            Require(token.IsCancellationRequested && ReferenceEquals(current, rich) &&
                library.History.Single().Original == "scale" && handler.Calls == 0,
                "Late OCR cannot replace the newer screenshot's word boxes, record old text or trigger AI");
            Console.WriteLine("PASS popup ignores delayed OCR metadata from a cancelled screenshot");

            var regenerate = (Button)popup.FindName("RegenerateSideNoteButton");
            var send = (Button)popup.FindName("FollowUpSendButton");
            var question = (TextBox)popup.FindName("FollowUpInput");
            var note = (TextBlock)popup.FindName("SideNoteText");
            var answer = (TextBlock)popup.FindName("FollowUpAnswer");
            foreach (bool followUp in new[] { false, true })
            {
                if (followUp) question.Text = "fixture";
                var pending = Request(followUp ? "StreamFollowUpAsync" : "StreamSideNoteAsync");
                Require(!pending.IsCompleted && !(followUp ? send : regenerate).IsEnabled,
                    "AI control waits for the simulated stream");
                popup.Dismiss();
                await popup.PresentAsync(new("OK", "fixture", "record", 0), TranslationDirection.Auto).WaitAsync(wait);
                await pending.WaitAsync(wait);
                Require(regenerate.IsEnabled && send.IsEnabled && note.Text.Length == 0 && answer.Text.Length == 0,
                    "Reopening a popup releases both AI controls and drops stale results");
            }
            stall = false;
            await Request("StreamSideNoteAsync").WaitAsync(wait);
            question.Text = "fixture";
            await Request("StreamFollowUpAsync").WaitAsync(wait);
            Require(handler.Calls == 4 && note.Text == "AI 未返回边注内容。" && answer.Text == "AI 未返回回答。" &&
                regenerate.IsEnabled && send.IsEnabled, "Empty streams finish with a retryable message");
            Console.WriteLine("PASS popup AI controls recover after cancellation and empty streams");
        }
        finally
        {
            late.TrySetResult(current);
            popup.Release();
        }
    }
}
