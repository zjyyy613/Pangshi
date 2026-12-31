using System.Runtime.InteropServices;
using System.Text;

namespace WTG0.SelectionProbe.Core;

public enum RewriteTone
{
    Natural,
    Academic,
    Concise
}

public sealed record RewriteOutput(string Text, RewriteTone Tone, bool UsedAi, bool FromCache);

public sealed class InlineRewriteSession
{
    private readonly TranslationClient _translator;
    private readonly AiSideNoteClient? _aiClient;
    private readonly LocalLibrary _library;
    private readonly Dictionary<RewriteTone, RewriteOutput> _cache = new();

    public string OriginalText { get; }
    public RewriteTone CurrentTone { get; private set; } = RewriteTone.Natural;
    public RewriteOutput? CurrentOutput { get; private set; }
    public bool IsConfirmed { get; private set; }
    public bool IsUndone { get; private set; }

    public InlineRewriteSession(string originalText, TranslationClient translator, LocalLibrary library, AiSideNoteClient? aiClient = null)
    {
        OriginalText = originalText;
        _translator = translator;
        _library = library;
        _aiClient = aiClient;
    }

    public static string ToneLabel(RewriteTone tone) => tone switch
    {
        RewriteTone.Natural => "自然日常",
        RewriteTone.Academic => "学术书面",
        RewriteTone.Concise => "极简专业",
        _ => "自然日常"
    };

    public static RewriteTone NextTone(RewriteTone tone) => tone switch
    {
        RewriteTone.Natural => RewriteTone.Academic,
        RewriteTone.Academic => RewriteTone.Concise,
        _ => RewriteTone.Natural
    };

    public async Task<RewriteOutput> RewriteAsync(RewriteTone tone, CancellationToken cancellationToken)
    {
        if (!_library.OnlineEnabled) throw new InvalidOperationException("写作预览需要先启用联网翻译。");
        CurrentTone = tone;
        if (_cache.TryGetValue(tone, out var cached))
        {
            CurrentOutput = cached with { FromCache = true };
            return CurrentOutput;
        }

        var aiConfig = _library.GetAiConfig();
        if (_library.TranslateWithOpenAi && (!AiConfig.IsOfficial(aiConfig.BaseUrl) || !aiConfig.IsConfigured || _aiClient is null))
            throw new InvalidOperationException("请在设置中检查 OpenAI 地址、模型和 API Key。未发送到其他服务。");
        if (_library.HasAiApiKey && (!aiConfig.IsConfigured || _aiClient is null))
            throw new InvalidOperationException("AI 配置不完整或密钥不可用，已停止写作。请检查设置。");
        if (aiConfig.IsConfigured && _aiClient is not null)
        {
            var glossary = GlossaryPresets.Find(aiConfig.GlossaryDomain);
            string stylePrompt = tone switch
            {
                RewriteTone.Natural => "natural, idiomatic, conversational English suitable for everyday work messages or emails",
                RewriteTone.Academic => "formal, precise academic English suitable for papers, reports, or architectural/technical critiques",
                RewriteTone.Concise => "crisp, minimal, executive professional English — concise and direct with zero fluff",
                _ => "natural English"
            };
            string systemPrompt = $"You are an inline bilingual writing assistant. Translate or polish the user's text into {stylePrompt}. Output ONLY the final English text with no quotes, no explanation, and no markdown. Domain preference: {glossary.PromptHint}";
            var sb = new StringBuilder();
            await foreach (string delta in _aiClient.StreamChatAsync(aiConfig, systemPrompt, OriginalText, cancellationToken).ConfigureAwait(false))
                sb.Append(delta);
            string polished = sb.ToString().Trim().Trim('"');
            if (polished.Length == 0)
                throw new InvalidOperationException("AI 未返回改写结果。");
            var output = new RewriteOutput(polished, tone, UsedAi: true, FromCache: false);
            _cache[tone] = output;
            CurrentOutput = output;
            return output;
        }

        // Zero-config fallback: free online translation (Chinese -> English)
        var fallback = await _translator.TranslateAsync(OriginalText, TranslationDirection.ChineseToEnglish, cancellationToken).ConfigureAwait(false);
        var fallbackOut = new RewriteOutput(fallback.Text, tone, UsedAi: false, FromCache: fallback.FromCache);
        _cache[tone] = fallbackOut;
        CurrentOutput = fallbackOut;
        return fallbackOut;
    }

    public Task<RewriteOutput> CycleToneAsync(CancellationToken cancellationToken) =>
        RewriteAsync(NextTone(CurrentTone), cancellationToken);

    public string Undo()
    {
        IsUndone = true;
        return OriginalText;
    }

    public void Confirm() => IsConfirmed = true;
}

// Capture the original foreground and keyboard focus before the first await.
internal readonly record struct RewriteTarget(IntPtr Window, IntPtr Focus)
{
    internal static RewriteTarget Current()
    {
        var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        return GetGUIThreadInfo(0, ref info) ? new(info.Active, info.Focus) : default;
    }

    internal void Check()
    {
        if (Window == IntPtr.Zero || Focus == IntPtr.Zero || this != Current() ||
            Window != SelectionReader.GetForegroundWindow() || TripleSpaceDetector.IsImeComposing())
            throw new InvalidOperationException("输入焦点已变化，请重新选择文字。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint id, ref GuiInfo info);
}
