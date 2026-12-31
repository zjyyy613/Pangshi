using System.IO;

namespace WTG0.SelectionProbe.Core;

public static class VocabularyExport
{
    public static void SaveAnkiTsv(string path, IEnumerable<LibraryEntry> entries)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string pending = Path.Combine(directory, $".{Guid.NewGuid():N}.tsv.tmp");
        try
        {
            using (var output = new StreamWriter(pending))
                WriteAnkiTsv(output, entries);
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    public static void WriteAnkiTsv(TextWriter output, IEnumerable<LibraryEntry> entries)
    {
        output.WriteLine("#separator:Tab");
        output.WriteLine("#html:false");
        output.WriteLine("#columns:原文\t译文\tContext");
        foreach (var entry in entries)
        {
            output.Write(Quote(entry.Original));
            output.Write('\t');
            output.Write(Quote(entry.Translation));
            output.Write('\t');
            output.WriteLine(Quote(entry.Context ?? ""));
        }
    }

    public static void SaveMarkdown(string path, IEnumerable<LibraryEntry> entries)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string pending = Path.Combine(directory, $".{Guid.NewGuid():N}.md.tmp");
        try
        {
            using (var output = new StreamWriter(pending))
                WriteMarkdown(output, entries);
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    public static void WriteMarkdown(TextWriter output, IEnumerable<LibraryEntry> entries)
    {
        var list = entries.ToArray();
        output.WriteLine("# 阅读工作台 · 边注索引集");
        output.WriteLine();
        output.WriteLine($"> 导出时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm} · 共 {list.Length} 条");
        output.WriteLine();
        foreach (var entry in list)
        {
            string head = entry.Word?.Headword ?? entry.Original.ReplaceLineEndings(" ");
            string ipa = string.IsNullOrWhiteSpace(entry.Word?.Phonetic) ? "" : $" `{entry.Word.Phonetic}`";
            output.WriteLine($"## {head}{ipa}");
            output.WriteLine();
            output.WriteLine($"- **释义**：{entry.Translation.ReplaceLineEndings(" / ")}");
            if (entry.LookupCount > 1)
                output.WriteLine($"- **遇见次数**：{entry.LookupCount} 次");
            if (!string.IsNullOrWhiteSpace(entry.Context))
                output.WriteLine($"- **原句语境**：> {entry.Context.ReplaceLineEndings(" ")}");
            if (!string.IsNullOrWhiteSpace(entry.UserNote))
                output.WriteLine($"- **个人眉批**：{entry.UserNote.ReplaceLineEndings(" ")}");
            output.WriteLine();
        }
    }

    private static string Quote(string text) =>
        text.TrimStart().StartsWith('#') || text.Contains('\t') || text.Contains('\n') || text.Contains('\r') || text.Contains('"')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
}
