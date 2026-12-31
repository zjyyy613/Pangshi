using System.Text.RegularExpressions;

namespace WTG0.SelectionProbe.Core;

public enum PopupContentMode
{
    Word,
    Sentence,
    LongParagraph
}

public enum WorkbenchCanvasMode
{
    Home,
    Word,
    Phrase,
    Sentence,
    LongParagraph,
    Ocr
}

public enum KnowledgeCategory
{
    All,
    Word,
    Phrase,
    Sentence,
    HasNote
}

public sealed record PopupClassification(
    PopupContentMode Mode,
    int CharCount,
    int EnglishWordCount,
    int SentenceCount,
    string? MetaBadge);

public sealed record DisplayedWordSense(
    string PartOfSpeech,
    string Definition,
    string? Subject,
    bool IsContextMatch);

public sealed record WordSensePresentation(
    IReadOnlyList<DisplayedWordSense> VisibleSenses,
    int TotalCount,
    int HiddenCount,
    bool HasContextMatch);

public sealed record OfflineKeywordChip(string Word, string BriefGloss);

/// <summary>
/// Pure-core 2.1 content classifier, honest context-sense ranker, and offline sentence keyword extractor.
/// Zero UI or network dependencies; deterministic and unit-testable.
/// </summary>
public static class PopupContentClassifier
{
    public const int LongCharThreshold = 220;
    public const int LongEnglishWordThreshold = 40;
    public const int LongSentenceThreshold = 3;
    public const int DefaultMaxPosGroups = 3;
    public const int DefaultMaxSenses = 5;

    private static readonly Regex EnglishWordRegex = new(@"[A-Za-z]+(?:['-][A-Za-z]+)*", RegexOptions.Compiled);
    private static readonly Regex SentenceEndRegex = new(@"(?<![A-Z]\.|[0-9])[.!?。！？]+(?:\s|$|\""|\u201d|）|\))", RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "that", "with", "from", "this", "into", "have", "been", "were", "their", "which",
        "about", "would", "there", "could", "other", "along", "across", "where", "when", "what", "will",
        "your", "they", "them", "these", "those", "only", "also", "more", "most", "very", "such", "than",
        "then", "just", "over", "under", "between", "through", "during", "before", "after", "while",
        "should", "might", "must", "shall", "being", "does", "done", "make", "made", "some", "many",
        "each", "both", "same", "used", "using", "here", "even", "well", "still", "much", "because"
    };

    private static readonly Dictionary<string, string[]> DomainCues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["计"] = ["code", "data", "network", "server", "model", "token", "latency", "algorithm", "software", "system", "api", "query", "memory", "thread", "cpu", "gpu"],
        ["医"] = ["patient", "clinical", "disease", "symptom", "therapy", "diagnosis", "hospital", "cell", "blood", "drug", "dose", "medical"],
        ["法"] = ["court", "legal", "contract", "statute", "law", "clause", "plaintiff", "defendant", "jurisdiction"],
        ["经"] = ["market", "economy", "price", "inflation", "fiscal", "capital", "revenue", "profit", "trade", "finance"],
        ["建"] = ["building", "facade", "courtyard", "plinth", "timber", "spatial", "architecture", "elevation", "section", "urban", "roof", "wall"]
    };

    private static readonly Dictionary<string, string[]> GlossaryKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        [GlossaryPresets.ArchitectureId] = ["scale", "elevation", "facade", "courtyard", "tectonic", "typology", "porosity", "section", "plinth", "vernacular", "timber", "joinery", "resilient", "canopy", "atrium"],
        [GlossaryPresets.CsAiId] = ["token", "latency", "embedding", "inference", "quantization", "throughput", "attention", "prompt", "grounding", "context", "pipeline", "concurrency", "cache", "vector"]
    };

    public static PopupClassification Classify(string source, EnglishWord? word)
    {
        string trimmed = (source ?? "").Trim();
        int charCount = trimmed.Length;
        int engWords = EnglishWordRegex.Matches(trimmed).Count;
        int sentences = CountCompleteSentences(trimmed);

        if (word is { Senses.Count: > 0 })
            return new PopupClassification(PopupContentMode.Word, charCount, engWords, Math.Max(sentences, 1), null);

        if (charCount > LongCharThreshold || engWords > LongEnglishWordThreshold || sentences >= LongSentenceThreshold)
        {
            string meta = engWords >= 12 ? $"约 {engWords} 词" : $"约 {charCount} 字";
            return new PopupClassification(PopupContentMode.LongParagraph, charCount, engWords, sentences, meta);
        }

        return new PopupClassification(PopupContentMode.Sentence, charCount, engWords, Math.Max(sentences, 1), null);
    }

    public static WorkbenchCanvasMode ClassifyWorkbench(string? source, EnglishWord? word, bool isOcr)
    {
        if (isOcr) return WorkbenchCanvasMode.Ocr;
        string trimmed = (source ?? "").Trim();
        if (trimmed.Length == 0) return WorkbenchCanvasMode.Home;

        var baseClass = Classify(trimmed, word);
        if (baseClass.Mode == PopupContentMode.LongParagraph)
            return WorkbenchCanvasMode.LongParagraph;

        if (baseClass.Mode == PopupContentMode.Word)
            return baseClass.EnglishWordCount >= 2 ? WorkbenchCanvasMode.Phrase : WorkbenchCanvasMode.Word;

        bool hasSentencePunct = trimmed.IndexOfAny(['.', '?', '!', '。', '？', '！', ';', '；', ',', '，']) >= 0;
        if (!hasSentencePunct && baseClass.EnglishWordCount is >= 2 and <= 4 && baseClass.CharCount <= 60 &&
            trimmed.All(c => c <= 127))
        {
            return WorkbenchCanvasMode.Phrase;
        }

        return WorkbenchCanvasMode.Sentence;
    }

    public static bool MatchesCategory(LibraryEntry entry, KnowledgeCategory category)
    {
        if (category == KnowledgeCategory.All) return true;
        if (category == KnowledgeCategory.HasNote) return !string.IsNullOrWhiteSpace(entry.UserNote);
        var mode = ClassifyWorkbench(entry.Original, entry.Word, isOcr: false);
        return category switch
        {
            KnowledgeCategory.Word => mode == WorkbenchCanvasMode.Word,
            KnowledgeCategory.Phrase => mode == WorkbenchCanvasMode.Phrase,
            KnowledgeCategory.Sentence => mode is WorkbenchCanvasMode.Sentence or WorkbenchCanvasMode.LongParagraph,
            _ => true
        };
    }

    public static string CategoryDisplayName(LibraryEntry entry) =>
        ClassifyWorkbench(entry.Original, entry.Word, isOcr: false) switch
        {
            WorkbenchCanvasMode.Word => "单词",
            WorkbenchCanvasMode.Phrase => "短语",
            WorkbenchCanvasMode.LongParagraph => "长段落",
            _ => "句子"
        };

    public static int CountCompleteSentences(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int matches = SentenceEndRegex.Matches(text).Count;
        int paragraphs = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        return Math.Max(matches, paragraphs > 1 ? paragraphs : 0);
    }

    public static bool HasValidContext(string headword, string? contextSentence)
    {
        if (string.IsNullOrWhiteSpace(contextSentence) || string.IsNullOrWhiteSpace(headword)) return false;
        string ctx = contextSentence.Trim();
        string hw = headword.Trim();
        if (string.Equals(ctx, hw, StringComparison.OrdinalIgnoreCase)) return false;
        if (ctx.Length <= hw.Length + 3) return false;
        return ctx.Contains(hw, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Honest sense selection:
    /// - Never fabricates a context match when contextSentence is absent or equals the isolated word.
    /// - Default view caps at 3 distinct POS groups and 5 total senses without truncating any shown sense with "...".
    /// </summary>
    public static WordSensePresentation BuildWordSenses(
        EnglishWord word,
        string? contextSentence,
        string? glossaryDomain,
        bool expanded)
    {
        var all = word.Senses;
        if (all.Count == 0)
            return new WordSensePresentation([], 0, 0, false);

        int matchedIndex = -1;
        if (HasValidContext(word.Headword, contextSentence))
        {
            matchedIndex = FindHonestContextMatchIndex(word.Headword, all, contextSentence!, glossaryDomain);
        }

        var ordered = new List<DisplayedWordSense>(all.Count);
        if (matchedIndex >= 0)
        {
            var m = all[matchedIndex];
            ordered.Add(new DisplayedWordSense(m.PartOfSpeech, m.Definition, m.Subject, IsContextMatch: true));
        }

        for (int i = 0; i < all.Count; i++)
        {
            if (i == matchedIndex) continue;
            var s = all[i];
            ordered.Add(new DisplayedWordSense(s.PartOfSpeech, s.Definition, s.Subject, IsContextMatch: false));
        }

        if (expanded)
            return new WordSensePresentation(ordered, ordered.Count, 0, matchedIndex >= 0);

        var visible = new List<DisplayedWordSense>(DefaultMaxSenses);
        var posGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ordered)
        {
            if (visible.Count >= DefaultMaxSenses) break;
            string posKey = item.PartOfSpeech.Length == 0 ? "_none" : item.PartOfSpeech;
            if (!posGroups.Contains(posKey) && posGroups.Count >= DefaultMaxPosGroups)
                continue;
            posGroups.Add(posKey);
            visible.Add(item);
        }

        int hidden = Math.Max(0, ordered.Count - visible.Count);
        return new WordSensePresentation(visible, ordered.Count, hidden, matchedIndex >= 0);
    }

    private static int FindHonestContextMatchIndex(
        string headword,
        IReadOnlyList<WordSense> senses,
        string contextSentence,
        string? glossaryDomain)
    {
        string lowerCtx = contextSentence.ToLowerInvariant();
        string lowerHw = headword.ToLowerInvariant();

        // 1. Check explicit specialist subject cue in context (e.g., [计], [医], [法], [经])
        for (int i = 0; i < senses.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(senses[i].Subject)) continue;
            foreach (var (subjectTag, cues) in DomainCues)
            {
                if (senses[i].Subject!.Contains(subjectTag, StringComparison.Ordinal) &&
                    cues.Any(cue => Regex.IsMatch(lowerCtx, $@"\b{Regex.Escape(cue)}\b")))
                {
                    return i;
                }
            }
        }

        // 2. Check clear grammatical POS cue around headword in the context sentence
        bool nounCue = Regex.IsMatch(lowerCtx, $@"\b(?:the|a|an|this|that|human|urban|local|subtle|new|high|low)\s+{Regex.Escape(lowerHw)}\b");
        bool verbCue = Regex.IsMatch(lowerCtx, $@"\b(?:to|can|will|should|must|could|would)\s+{Regex.Escape(lowerHw)}\b");

        if (verbCue)
        {
            for (int i = 0; i < senses.Count; i++)
            {
                if (senses[i].PartOfSpeech.Contains("vt.", StringComparison.OrdinalIgnoreCase) ||
                    senses[i].PartOfSpeech.Contains("vi.", StringComparison.OrdinalIgnoreCase) ||
                    senses[i].PartOfSpeech.Equals("v.", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        if (nounCue)
        {
            for (int i = 0; i < senses.Count; i++)
            {
                if (senses[i].PartOfSpeech.Equals("n.", StringComparison.OrdinalIgnoreCase) ||
                    senses[i].PartOfSpeech.StartsWith("n.", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        // 3. Check active glossary domain cue when context actually contains domain vocabulary
        if (!string.IsNullOrWhiteSpace(glossaryDomain) &&
            GlossaryKeywords.TryGetValue(glossaryDomain, out var domainTerms) &&
            domainTerms.Contains(lowerHw, StringComparer.OrdinalIgnoreCase) &&
            domainTerms.Any(t => t != lowerHw && Regex.IsMatch(lowerCtx, $@"\b{Regex.Escape(t)}\b")))
        {
            return 0;
        }

        return -1;
    }

    /// <summary>
    /// Extracts 2-4 offline English key terms from a sentence using local offline lexicon,
    /// prioritizing terms matching the currently selected glossary domain.
    /// </summary>
    public static IReadOnlyList<OfflineKeywordChip> ExtractSentenceKeywords(
        string sentence,
        string? glossaryDomain,
        int maxCount = 4)
    {
        if (string.IsNullOrWhiteSpace(sentence)) return [];
        var matches = EnglishWordRegex.Matches(sentence);
        if (matches.Count < 2) return [];

        GlossaryKeywords.TryGetValue(glossaryDomain ?? "", out var domainTerms);
        var domainSet = domainTerms is null
            ? null
            : new HashSet<string>(domainTerms, StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scored = new List<(string Word, string Brief, int Score, int Order)>();
        int order = 0;

        foreach (Match m in matches)
        {
            string token = m.Value;
            if (token.Length < 4 || StopWords.Contains(token) || !seen.Add(token))
                continue;

            var dict = EnglishLexicon.FindKeyword(token);
            if (dict is not { Senses.Count: > 0 })
                continue;

            string rawDef = dict.PrimaryDefinition ?? dict.Senses[0].Definition;
            string brief = rawDef.Split([',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? rawDef;
            if (brief.Length > 10) brief = brief[..10];

            int score = token.Length;
            if (domainSet is not null && domainSet.Contains(token)) score += 100;
            if (dict.Senses.Any(s => s.Subject is not null)) score += 12;
            scored.Add((dict.Headword, brief, score, order++));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .Take(maxCount)
            .Select(x => new OfflineKeywordChip(x.Word, x.Brief))
            .ToArray();
    }
}
