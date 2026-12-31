using System.Runtime.InteropServices;

namespace WTG0.SelectionProbe.Core;

public static class ClipboardTextReader
{
    internal static SelectionResult ReadStable(Func<uint> sequence, Func<string> readText)
    {
        var before = sequence();
        if (before != 0)
        {
            var result = Read(readText);
            if (sequence() == before) return result;
        }
        return new("CLIPBOARD_CHANGED", "剪贴板已变化或不可用，请重新复制后重试。", "", 0);
    }

    public static SelectionResult Read(Func<string> readText)
    {
        try
        {
            string text = readText().Trim();
            return text.Length switch
            {
                0 => new("CLIPBOARD_EMPTY", "剪贴板中没有可翻译的文字。", "", 0),
                > TranslationClient.MaxInputLength => new("TOO_LONG", "剪贴板文字超过翻译长度限制。", "", 0),
                _ => new("OK", "剪贴板文字", text, 0)
            };
        }
        catch (ExternalException)
        {
            return new("CLIPBOARD_BUSY", "暂时无法读取剪贴板。", "", 0);
        }
    }
}
