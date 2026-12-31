using System.IO;
using System.IO.Compression;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WTG0.SelectionProbe.Core;

public sealed record WordSense(string PartOfSpeech, string Definition)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subject { get; init; }

    public override string ToString() => PartOfSpeech.Length == 0 ? Definition : $"{PartOfSpeech} {Definition}";
}

// Optional provenance travels with a saved result. Never infer a past result's
// origin from today's network setting or from an updated dictionary.
public sealed record LexicalOrigin(string Layer, string? Lemma = null, string? Form = null, string? Evidence = null)
{
    [JsonIgnore]
    public string Description => Layer switch
    {
        "Reading" => "旁释补充词条",
        "ZhWiki" => "中文维基词典",
        "WikDict" => "WikDict 英汉对译",
        "CedictReverse" => "CC-CEDICT 单词反查，词义需结合语境判断",
        "Synsets" => "WordNet 与中文同义词集，近义词供参考",
        "WikDict+Synsets" => "WikDict 英汉对译，另含 WordNet 近义参考",
        "ZhWiki+Synsets" => "中文维基词典，另含 WordNet 近义参考",
        _ => "本地词典"
    };

    [JsonIgnore]
    public string Caption => Lemma is not null ? $"{Lemma} 的{Form}" : Layer switch
    {
        "CedictReverse" => "反查参考",
        "Synsets" => "近义参考",
        _ => ""
    };
}

public sealed record EnglishWord(string Headword, string? Phonetic, IReadOnlyList<WordSense> Senses)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LexicalOrigin? Origin { get; init; }

    [JsonIgnore]
    public string ReadingLine => Origin?.Caption is { Length: > 0 } caption
        ? string.IsNullOrEmpty(Phonetic) ? caption : $"{Phonetic}  ·  {caption}"
        : Phonetic ?? "";

    [JsonIgnore]
    public string? OriginHint => Origin is null ? null : Origin.Evidence is null
        ? Origin.Description : $"{Origin.Description}\n词形依据 · {Origin.Evidence}";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreferredGloss { get; init; }

    [JsonIgnore]
    public string? PrimaryDefinition => PreferredGloss ?? Senses.FirstOrDefault()?.Definition;

    [JsonIgnore]
    public string Translation => PreferredGloss ?? string.Join(Environment.NewLine, Senses);
}

public static class EnglishLexicon
{
    private static readonly Regex SingleWord = new(@"\A[A-Za-z]+(?:[-'][A-Za-z]+)*\z");
    private const string StandardPart = @"(?:aux|adj|adv|pron|prep|conj|interj|art|num|det|int|abbr|vt|vi|n|v|a|ad)\.";
    private static readonly Regex PartOfSpeech = new($@"^(?<pos>{StandardPart}(?:\s*[,/&]\s*{StandardPart})*)\s*(?<gloss>.*)$");
    private static readonly Regex PartJoin = new(@"\s*[,/&]\s*");
    private static readonly Regex SubjectPrefix = new(@"^(?:\s*\[[\u4e00-\u9fa5]{1,4}\])+\s*");
    private static readonly Lazy<DefinitionIndex> Definitions = new(Load);
    private static readonly Lazy<Dictionary<string, Inflection>> Forms = new(LoadForms);

    public static string? GetHeadword(string text)
    {
        var word = text.Trim().Trim('.', ',', ';', ':', '?', '!', '\u201c', '\u201d', '"', '(', ')', '。', '！', '？')
            .Replace('’', '\'');
        return word.Length <= 64 && SingleWord.IsMatch(word) ? word : null;
    }

    public static Task<EnglishWord?> FindAsync(string text)
    {
        var word = GetHeadword(text);
        return word is null ? Task.FromResult<EnglishWord?>(null) : Task.Run<EnglishWord?>(() => Find(word));
    }

    internal static EnglishWord? FindSync(string text)
    {
        var word = GetHeadword(text);
        return word is null ? null : Find(word);
    }

    internal static EnglishWord? FindKeyword(string text)
    {
        var word = GetHeadword(text);
        return word is null ? null : Find(word, includePhonetic: false);
    }

    private static EnglishWord Find(string word, bool includePhonetic = true)
    {
        var index = Definitions.Value;
        string? ipa = includePhonetic ? EnglishPronunciation.FindPhonetic(word) : null;
        var direct = index.ExactOrLower(word);
        if (direct is null && Forms.Value.TryGetValue(word, out var form) && index.ExactOrLower(form.Lemma) is { } root)
        {
            var filtered = ParseSenses(root.Text).Where(s => form.Accepts(s.PartOfSpeech)).ToArray();
            if (filtered.Length > 0)
                return new EnglishWord(word, ipa, filtered)
                {
                    Origin = new(root.Layer, form.Lemma, form.Label, form.Evidence)
                };
        }
        direct ??= index.OtherCase(word);
        return direct is null ? new EnglishWord(word, ipa, []) :
            new EnglishWord(word, ipa, ParseSenses(direct.Value.Text)) { Origin = new(direct.Value.Layer) };
    }

    private readonly record struct Inflection(string Lemma, string Kind, string Evidence)
    {
        internal bool Accepts(string pos) => pos switch
        {
            "n." => Kind is "plural" or "plural|third",
            "v." or "vt." or "vi." => Kind is "third" or "plural|third" or "ing" or "past" or "pp" or "ed" or "verb",
            "adj." => Kind is "comparative" or "superlative" or "degree",
            _ => false
        };

        public string Label => Kind switch
        {
            "plural" => "复数", "third" => "第三人称单数", "plural|third" => "复数或第三人称单数",
            "ing" => "-ing 形式", "past" => "过去式", "pp" => "过去分词", "ed" => "过去式或过去分词",
            "comparative" => "比较级", "superlative" => "最高级", "degree" => "比较形式",
            _ => "动词变形"
        };
    }

    private static Dictionary<string, Inflection> LoadForms()
    {
        var forms = new Dictionary<string, Inflection>(StringComparer.OrdinalIgnoreCase);
        foreach (string layer in new[] { "WordNet", "UniMorph", "Attested" })
        {
            using var reader = OpenTable("EnglishForms." + layer);
            string evidence = layer == "Attested" ? "WordNet 词目与美式音标表拼写" : layer;
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split('\t', 4);
                if (parts.Length < 3 || !forms.TryAdd(parts[0], new(parts[1], parts[2], evidence)))
                    throw new InvalidDataException("Invalid dictionary form index");
            }
        }
        return forms;
    }

    internal static string StripSubject(string text) => SubjectPrefix.Replace(text, "").Trim();

    internal static string CleanLegacySenseLine(string line)
    {
        string clean = StripSubject(line);
        var part = PartOfSpeech.Match(clean);
        if (!part.Success) return clean;
        string gloss = part.Groups["gloss"].Value;
        if (!SubjectPrefix.IsMatch(gloss)) return clean;
        return $"{part.Groups["pos"].Value} {StripSubject(gloss)}".TrimEnd();
    }

    internal static IReadOnlyList<WordSense> ParseSenses(string raw)
    {
        var senses = new List<WordSense>();
        foreach (string line in raw.ReplaceLineEndings("\n").Replace(@"\n", "\n")
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var leadingSubject = SubjectPrefix.Match(line);
            string gloss = line[leadingSubject.Length..];
            var part = PartOfSpeech.Match(gloss);
            string label = part.Success
                ? string.Join("/", PartJoin.Split(part.Groups["pos"].Value).Select(pos => pos switch
                    { "a." => "adj.", "ad." => "adv.", "interj." => "int.", _ => pos }))
                : "";
            if (part.Success) gloss = part.Groups["gloss"].Value;
            var trailingSubject = SubjectPrefix.Match(gloss);
            string subject = leadingSubject.Value + trailingSubject.Value;
            var fields = subject.Split(['[', ']'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            gloss = gloss[trailingSubject.Length..].Trim();
            if (gloss.Length > 0)
                senses.Add(new WordSense(label, gloss) { Subject = fields.Length == 0 ? null : string.Join("、", fields.Distinct()) });
        }
        return senses.OrderBy(sense => sense.Subject is not null)
            .GroupBy(sense => (sense.PartOfSpeech, sense.Subject))
            .Select(group => new WordSense(group.Key.PartOfSpeech,
                string.Join("；", group.Select(sense => sense.Definition).Distinct())) { Subject = group.Key.Subject })
            .ToArray();
    }

    private static DefinitionIndex Load()
    {
        var index = new DefinitionIndex(TextReader.Null);
        foreach (var layer in new[] { "Reading", "ZhWiki", "WikDict", "CedictReverse", "Synsets" })
        {
            using var reader = OpenTable("EnglishDefinitions." + layer);
            index.Append(reader, layer);
        }
        return index;
    }

    private static StreamReader OpenTable(string name)
    {
        var packed = typeof(EnglishLexicon).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing dictionary layer: {name}");
        return new StreamReader(new GZipStream(packed, CompressionMode.Decompress));
    }

    internal readonly record struct Article(string Text, string Layer);

    internal sealed class DefinitionIndex
    {
        private readonly Dictionary<string, Article> _exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _caseVariants = new(StringComparer.OrdinalIgnoreCase);

        public DefinitionIndex(TextReader reader) => Append(reader, "Reading");

        public void Append(TextReader reader, string layer)
        {
            while (reader.ReadLine() is { } line)
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                string headword = line[..tab];
                int attribution = line.IndexOf('\t', tab + 1);
                string definition = attribution < 0 ? line[(tab + 1)..] : line[(tab + 1)..attribution];
                // The generator permits cross-layer overlap only for distinct parts of speech.
                if (layer == "Synsets" && _exact.TryGetValue(headword, out var current))
                {
                    _exact[headword] = new(current.Text + "\n" + definition, current.Layer + "+Synsets");
                    continue;
                }
                _exact.TryAdd(headword, new(definition, layer));
                if (headword.Any(char.IsUpper)) _caseVariants.TryAdd(headword, headword);
            }
        }

        public Article? ExactOrLower(string word) =>
            _exact.TryGetValue(word, out var hit) || _exact.TryGetValue(word.ToLowerInvariant(), out hit) ? hit : null;

        public Article? OtherCase(string word) =>
            _caseVariants.TryGetValue(word, out string? key) ? _exact[key] : null;

        public string? Find(string word) => (ExactOrLower(word) ?? OtherCase(word))?.Text;
    }
}
