using System.Text.RegularExpressions;

namespace WTG0.SelectionProbe.Core;

public static partial class TextCleanup
{
    public static string JoinWrappedLines(string text)
    {
        text = text.ReplaceLineEndings("\n").Trim();
        text = SplitWord().Replace(text, "$1");
        return SingleBreak().Replace(text, match =>
            IsCjk(match.Groups[1].Value) && IsCjk(match.Groups[2].Value) ? match.Groups[1].Value : match.Groups[1].Value + " ");
    }

    private static bool IsCjk(string value) => value.Length > 0 &&
        (value[0] is >= '\u2e80' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' or >= '\uff01' and <= '\uff60' ||
         char.IsSurrogatePair(value, 0) && char.ConvertToUtf32(value, 0) is >= 0x20000 and <= 0x323af);

    public static string? SentenceAt(string text, int start, int length)
    {
        int left = start;
        int right = start + length;
        while (left > 0 && start - left < 240 && !IsBoundary(text[left - 1])) left--;
        while (right < text.Length && right - start < 240 && !IsBoundary(text[right])) right++;
        if (right < text.Length && text[right] != '\n' && text[right] != '\r' && IsBoundary(text[right])) right++;
        var sentence = text[left..right].Trim();
        return sentence.Length > length + 1 && sentence.Length <= 480 ? sentence : null;
    }

    private static bool IsBoundary(char c) => c is '.' or '!' or '?' or '。' or '！' or '？' or '\n' or '\r';

    [GeneratedRegex(@"([A-Za-z])[-\u00ad][ \t]*\n[ \t]*(?=[a-z])")]
    private static partial Regex SplitWord();

    [GeneratedRegex(@"(\p{Cs}{2}|[^\s])[ \t]*\n[ \t]*(?=(\p{Cs}{2}|[^\s]))")]
    private static partial Regex SingleBreak();
}
