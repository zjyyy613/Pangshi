using System.Globalization;
using System.Windows.Data;

namespace WTG0.SelectionProbe.UI;

/// <summary>
/// Display-only formatter that preserves Chinese semicolons ("；") while converting
/// ASCII commas (",") into breathable Chinese enumeration punctuation ("、").
/// Optionally caps floating-card sense lines to the first 5 core meanings.
/// Never mutates underlying lexicon data or persisted library.json.
/// </summary>
public sealed class CleanSenseConverter : IValueConverter
{
    private static readonly char[] CommaSeparators = [',', '，', '、'];

    public static string Format(string? text, int maxItems = 0)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        // Split by Chinese/ASCII semicolons first so "；" clause boundaries are preserved.
        var clauses = text.Split(['；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clauses.Length == 0) return text.Trim();

        int remaining = maxItems > 0 ? maxItems : int.MaxValue;
        bool truncated = false;
        var formattedClauses = new List<string>(clauses.Length);

        foreach (string clause in clauses)
        {
            var items = clause.Split(CommaSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (items.Length == 0) continue;

            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            if (items.Length > remaining)
            {
                formattedClauses.Add(string.Join("、", items.Take(remaining)));
                remaining = 0;
                truncated = true;
                break;
            }

            formattedClauses.Add(string.Join("、", items));
            if (maxItems > 0) remaining -= items.Length;
        }

        string joined = string.Join("；", formattedClauses);
        return truncated ? joined + "…" : joined;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string text) return "";
        int limit = parameter is "Compact5" ? 5 : 0;
        return Format(text, limit);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
