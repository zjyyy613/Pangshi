using System.IO;
using System.Reflection;

namespace WTG0.SelectionProbe.Core;

public sealed record LicenseDocument(string Title, string Summary, string Text);

public static class EmbeddedLicenses
{
    private static readonly (string Resource, string Title, string Summary)[] Entries =
    [
        ("License.Sources", "离线数据来源与改编说明", "各层分别授权 · 含旁释补充词条"),
        ("License.ShareAlike", "中文维基词典、WikDict 与 CC-CEDICT", "CC BY-SA 4.0 · 署名、标注修改、相同方式共享"),
        ("License.UniMorph", "UniMorph English", "CC BY-SA 3.0 · 英语词形数据"),
        ("License.WordNet", "WordNet 3.0", "英文同义词集、词形与义项顺序"),
        ("License.COW", "Chinese Open Wordnet", "中文同义词集与完整许可"),
        ("License.IpaDict", "ipa-dict en_US（美式音标表）", "MIT License · Copyright (c) 2016 dohliam"),
        ("License.CmuDictIpa", "cmudict-ipa（美式音标数据来源）", "MIT License · Copyright (c) 2016 Lingliang Zhang"),
        ("License.CmuDict", "CMU Pronouncing Dictionary", "BSD-2-Clause · Copyright (C) 1993-2015 Carnegie Mellon University")
    ];

    public static IReadOnlyList<LicenseDocument> LoadAll()
    {
        var assembly = typeof(EmbeddedLicenses).Assembly;
        var docs = new List<LicenseDocument>(Entries.Length);
        foreach (var (resource, title, summary) in Entries)
        {
            using var stream = assembly.GetManifestResourceStream(resource);
            string text = stream is null
                ? "(未能读取内嵌许可文本)"
                : new StreamReader(stream).ReadToEnd().Trim();
            docs.Add(new LicenseDocument(title, summary, text));
        }
        return docs;
    }

    public static string FormatBundle()
    {
        string bundle = string.Join(Environment.NewLine + Environment.NewLine + "────────────────────────────────────" + Environment.NewLine + Environment.NewLine,
            LoadAll().Select(doc => $"{doc.Title}{Environment.NewLine}{doc.Summary}{Environment.NewLine}{Environment.NewLine}{doc.Text}"));
        using var runtime = typeof(EmbeddedLicenses).Assembly.GetManifestResourceStream("License.Runtime");
        bundle = DistributionTerms.Text + Environment.NewLine + Environment.NewLine + bundle;
        if (runtime is null) return bundle;
        using var reader = new StreamReader(runtime);
        return bundle + Environment.NewLine + Environment.NewLine + reader.ReadToEnd();
    }
}
