using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

internal static partial class Program
{
    private sealed class OfficialFixture(string marker) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Reject { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Require(request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri == "https://api.openai.com/v1/chat/completions" &&
                request.Headers.Authorization?.Scheme == "Bearer" &&
                request.Headers.Authorization.Parameter == marker, "Official destination and credential");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var json = payload.RootElement;
            Require(json.GetProperty("model").GetString() == AiConfig.DefaultOpenAiModel &&
                json.GetProperty("stream").GetBoolean() && !json.GetProperty("store").GetBoolean() &&
                !json.ToString().Contains(marker), "Model, streaming and non-storage request");
            Calls++;
            if (Reject) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"synthetic response\"}}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static async Task VerifyOfficialApiAsync(string directory)
    {
        string consent = directory;
        string receipt = Path.Combine(consent, "terms.sha256");
        Require(!DistributionTerms.Accept(consent, () => false) && !File.Exists(receipt), "Declining does not persist consent");
        Require(DistributionTerms.Accept(consent, () => true) &&
            DistributionTerms.Accept(consent, () => throw new Exception("Repeated consent")), "Remember exact terms");
        File.WriteAllText(receipt, "old");
        Require(!DistributionTerms.Accept(consent, () => false), "Changed terms require fresh consent");
        Console.WriteLine("PASS Distribution terms decline, accept and revision handling");

        string path = Path.Combine(directory, "official-api.json");
        string marker = Guid.NewGuid().ToString("N");
        var library = new LocalLibrary(path);
        library.Load();
        library.SetOnline(true);
        var other = new TestHandler();
        var official = new OfficialFixture(marker);
        using var otherHttp = new HttpClient(other);
        using var aiHttp = new HttpClient(official);
        var ai = new AiSideNoteClient(aiHttp);
        var client = new TranslationClient(otherHttp, library, ai);
        var window = new ProbeWindow(client, library, "");
        try
        {
            var key = (PasswordBox)window.FindName("AiApiKeyBox");
            var address = (TextBox)window.FindName("AiBaseUrlBox");
            address.Text = "https://example.invalid/v1";
            key.Password = "other-provider";
            ((Button)window.FindName("UseOpenAiButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(key.Password.Length == 0 && address.Text == AiConfig.OpenAiBaseUrl, "Never transfer an unsaved key");
            key.Password = marker;
            ((Button)window.FindName("SaveAiSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(key.Password.Length == 0 && !library.OnlineEnabled && library.TranslateWithOpenAi, "Switch starts offline");
        }
        finally { window.CloseForExit(); }
        var reopened = new LocalLibrary(path);
        reopened.Load();
        Require(!File.ReadAllText(path).Contains(marker) && reopened.GetAiConfig().ApiKey == marker &&
            reopened.TranslateWithOpenAi && !reopened.OnlineEnabled, "Protected local settings round trip");
        await client.PrepareConnectionAsync();
        var word = await client.LookupAsync("went", TranslationDirection.Auto, false, default);
        Require(word.Translation != null && official.Calls == 0 && other.Requests.Count == 0, "Offline first");
        Console.WriteLine("PASS OpenAI settings, endpoint change, protected persistence and offline lookup");

        library.SetOnline(true);
        await client.PrepareConnectionAsync();
        var translation = await client.TranslateAsync("A short message.", TranslationDirection.Auto, default);
        var note = new StringBuilder();
        await foreach (var delta in ai.StreamSideNoteAsync(library.GetAiConfig(), "word", null, null, default))
            note.Append(delta);
        var rewrite = await new InlineRewriteSession("合成测试", client, library, ai).RewriteAsync(RewriteTone.Natural, default);
        Require(official.Calls == 3 && translation.Text == "synthetic response" && note.ToString() == translation.Text &&
            rewrite.UsedAi && rewrite.Text == translation.Text, "Official API responses");
        official.Reject = true;
        try { await client.TranslateAsync("Reject.", TranslationDirection.Auto, default); throw new Exception("Accepted 401"); }
        catch (InvalidOperationException) { }
        try { await client.TranslateAsync("Cancel.", TranslationDirection.Auto, new CancellationToken(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
        library.ClearAiKey();
        Require(!library.OnlineEnabled && library.TranslateWithOpenAi, "Removing a key must not change providers");
        try { await client.TranslateAsync("Disabled.", TranslationDirection.Auto, default); throw new Exception("Used missing key"); }
        catch (InvalidOperationException) { }
        Require(official.Calls == 4 && other.Requests.Count == 0, "No secondary requests or fallback");
        Console.WriteLine("PASS Mocked OpenAI translation, annotation, writing, cancellation and fail-closed routing");
    }
}
