namespace WTG0.SelectionProbe.Core;

public sealed record PaletteCommand(
    string Id,
    string Title,
    string Category,
    string Keywords,
    string ShortcutHint,
    Action Execute);

public static class CommandPaletteFilter
{
    public static IReadOnlyList<PaletteCommand> Match(IReadOnlyList<PaletteCommand> commands, string? query)
    {
        string trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return commands;

        string[] tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return commands
            .Select(cmd => (Command: cmd, Score: Score(cmd, trimmed, tokens)))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .Select(item => item.Command)
            .ToArray();
    }

    private static int Score(PaletteCommand cmd, string raw, string[] tokens)
    {
        string haystack = $"{cmd.Title} {cmd.Category} {cmd.Keywords} {cmd.ShortcutHint}";
        if (cmd.Title.Contains(raw, StringComparison.OrdinalIgnoreCase)) return 100;
        if (cmd.Keywords.Contains(raw, StringComparison.OrdinalIgnoreCase)) return 80;
        if (tokens.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase))) return 65;

        // Subsequence fuzzy match (e.g. "jzkj" or "md")
        if (IsSubsequence(raw, haystack)) return 40;
        return 0;
    }

    private static bool IsSubsequence(string needle, string haystack)
    {
        int n = 0;
        for (int h = 0; h < haystack.Length && n < needle.Length; h++)
        {
            if (char.ToLowerInvariant(haystack[h]) == char.ToLowerInvariant(needle[n]))
                n++;
        }
        return n == needle.Length;
    }
}
