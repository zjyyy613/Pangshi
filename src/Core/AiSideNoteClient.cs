using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace WTG0.SelectionProbe.Core;

public sealed record AiConfig(string BaseUrl, string Model,
    [property: System.Text.Json.Serialization.JsonIgnore] string ApiKey, string GlossaryDomain)
{
    public const string OpenAiBaseUrl = "https://api.openai.com/v1";
    public const string DefaultOpenAiModel = "gpt-4.1-mini";
    public static bool IsOfficial(string? url) =>
        string.Equals(url?.Trim().TrimEnd('/'), OpenAiBaseUrl, StringComparison.OrdinalIgnoreCase);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) &&
        !string.IsNullOrWhiteSpace(Model) && !string.IsNullOrWhiteSpace(ApiKey);

    public override string ToString() => $"AiConfig (configured: {IsConfigured})";
}

public sealed class AiSideNoteClient(HttpClient http)
{
    internal TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(18);
    private const int MaxStreamChars = 1_048_576;
    private const int MaxOutputChars = 16_384;

    internal static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    public async IAsyncEnumerable<string> StreamSideNoteAsync(
        AiConfig config,
        string sourceText,
        string? context,
        string? baseTranslation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var glossary = GlossaryPresets.Find(config.GlossaryDomain);
        var userPrompt = new StringBuilder();
        userPrompt.AppendLine("请为以下划词/句段撰写简明中文「语境边注」（控制在 90–140 字内，分段清晰，不要寒暄）：");
        userPrompt.AppendLine($"原文：{sourceText.Trim()}");
        if (!string.IsNullOrWhiteSpace(context))
            userPrompt.AppendLine($"所在语境：{context.Trim()}");
        if (!string.IsNullOrWhiteSpace(baseTranslation))
            userPrompt.AppendLine($"基础释义/译文：{baseTranslation.Trim()}");
        userPrompt.AppendLine("要点：1) 结合语境给出最贴切的中文理解；2) 如有细微语感差异或领域用法，一句话点出。");

        string systemPrompt = $"你是桌面阅读助手「阅读工作台」的边注专家。输出克制、准确、易扫读的中文边注，不使用 Markdown 标题。领域术语偏好：{glossary.PromptHint}";
        await foreach (var delta in StreamChatAsync(config, systemPrompt, userPrompt.ToString(), cancellationToken).ConfigureAwait(false))
            yield return delta;
    }

    public async IAsyncEnumerable<string> StreamFollowUpAsync(
        AiConfig config,
        string sourceText,
        string? currentTranslation,
        string? currentSideNote,
        string question,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var glossary = GlossaryPresets.Find(config.GlossaryDomain);
        var userPrompt = new StringBuilder();
        userPrompt.AppendLine($"原文：{sourceText.Trim()}");
        if (!string.IsNullOrWhiteSpace(currentTranslation))
            userPrompt.AppendLine($"译文/释义：{currentTranslation.Trim()}");
        if (!string.IsNullOrWhiteSpace(currentSideNote))
            userPrompt.AppendLine($"已有边注：{currentSideNote.Trim()}");
        userPrompt.AppendLine($"用户追问：{question.Trim()}");

        string systemPrompt = $"你是桌面阅读助手「阅读工作台」。请针对用户的单轮追问给出简洁、直接的中文回答（80–150 字以内，不要套话）。领域术语偏好：{glossary.PromptHint}";
        await foreach (var delta in StreamChatAsync(config, systemPrompt, userPrompt.ToString(), cancellationToken).ConfigureAwait(false))
            yield return delta;
    }

    internal async IAsyncEnumerable<string> StreamChatAsync(
        AiConfig config,
        string systemPrompt,
        string userPrompt,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!config.IsConfigured)
            throw new InvalidOperationException("尚未配置 AI 边注服务。请在设置中填写 Base URL、Model 与 API Key。");

        string endpoint = BuildEndpoint(config.BaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (config.ApiKey.Any(char.IsControl))
            throw new InvalidOperationException("API Key 包含非法控制字符。");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var payload = new Dictionary<string, object>
        {
            ["model"] = config.Model.Trim(),
            ["stream"] = true,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };
        // Keep compatibility endpoints unchanged. Some OpenAI models reject temperature.
        if (AiConfig.IsOfficial(config.BaseUrl)) payload["store"] = false;
        else payload["temperature"] = 0.3;
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(ResponseTimeout);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("AI 边注响应超时，请检查网络或 Base URL。");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("无法连接 AI 服务，请检查网络或 Base URL 配置。");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                int code = (int)response.StatusCode;
                throw new InvalidOperationException(code switch
                {
                    401 or 403 => $"AI 服务鉴权失败（HTTP {code}），请检查 API Key。",
                    404 => "AI 接口地址不存在（HTTP 404），请检查 Base URL 或 Model。",
                    429 => "AI 服务请求达到限额（HTTP 429），请稍后重试。",
                    _ => $"AI 服务返回错误（HTTP {code}）。"
                });
            }

            using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            total.CancelAfter(TimeSpan.FromMinutes(2));
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
            idle.CancelAfter(ResponseTimeout);
            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw StreamFailure(ex);
            }
            using var reader = new StreamReader(stream, Encoding.UTF8);
            int received = 0, output = 0;
            var buffer = new char[4096];
            var pending = new StringBuilder();
            while (true)
            {
                int read;
                try { read = await reader.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw StreamFailure(ex);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if ((received += read) > MaxStreamChars) throw new InvalidOperationException("AI 响应过长，已停止读取。");
                // Scan decoded blocks, preserving CR/LF, split UTF-8 sequences and a final
                // unterminated event. Only a real answer extends the inactivity deadline.
                int start = 0;
                while (start < read || (read == 0 && pending.Length > 0))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (read > 0)
                    {
                        int length = buffer.AsSpan(start, read - start).IndexOfAny('\r', '\n');
                        if (length < 0)
                        {
                            pending.Append(buffer, start, read - start);
                            break;
                        }
                        pending.Append(buffer, start, length);
                        start += length + 1;
                    }
                    if (pending.Length == 0) continue;
                    var line = pending.ToString();
                    pending.Clear();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    string data = line[5..].Trim();
                    if (data == "[DONE]") yield break;
                    string? delta = ExtractDelta(data);
                    if (string.IsNullOrEmpty(delta)) continue;
                    if ((output += delta.Length) > MaxOutputChars) throw new InvalidOperationException("AI 输出过长，已停止生成。");
                    idle.CancelAfter(ResponseTimeout);
                    yield return delta;
                }
                if (read == 0) throw new InvalidOperationException("AI 响应未正常结束，已停止处理。");
            }
        }
    }

    private static InvalidOperationException StreamFailure(Exception ex) =>
        new(ex is OperationCanceledException ? "AI 响应超时，请稍后重试。" : "AI 连接中断，请重试。");

    internal static string BuildEndpoint(string baseUrl)
    {
        string trimmed = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("AI 地址须使用 HTTPS（本机回环可用 HTTP），且不能含账号、查询参数或片段。");
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return trimmed + "/chat/completions";
    }

    internal static string? ExtractDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return null;
            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object) return null;
            if (first.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                return content.GetString();
            if (first.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("content", out var msgContent) && msgContent.ValueKind == JsonValueKind.String)
                return msgContent.GetString();
        }
        catch (JsonException) { }
        return null;
    }
}
