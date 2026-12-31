using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WTG0.SelectionProbe.Core;

public sealed record LibraryEntry(
    string Original,
    string Translation,
    DateTimeOffset SavedAt,
    EnglishWord? Word = null,
    string? Context = null,
    int LookupCount = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastLookedUpAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserNote = null);

public sealed record FamiliarWordInfo(
    int LookupCount,
    DateTimeOffset? LastLookedUpAt,
    string? LastContext,
    string? UserNote,
    bool IsFavorite);

public sealed class LocalLibrary(string path)
{
    private sealed record Snapshot(
        bool OnlineEnabled,
        LibraryEntry[] Favorites,
        LibraryEntry[] History,
        bool PinWindow = true,
        bool RecordHistory = true,
        string? OcrLanguage = null,
        bool JoinWrappedLines = true,
        string? AiBaseUrl = null,
        string? AiModel = null,
        string? AiApiKeyProtected = null,
        string? GlossaryDomain = null,
        bool TripleSpaceRewrite = false,
        bool TranslateWithOpenAi = false);

    private Snapshot _data = new(false, [], []);
    private bool _loaded;
    private byte[]? _diskHash;
    private NoteDrafts? _drafts;
    internal NoteDrafts Drafts => _drafts ??= new NoteDrafts(this, path);
    // Avoid scanning a large vocabulary on every TextChanged event. Invalidated on snapshot replacement.
    private readonly Dictionary<string, string> _editorNotes = new(StringComparer.OrdinalIgnoreCase);
    internal string SavedNote(string original)
    {
        if (_editorNotes.TryGetValue(original, out string? note)) return note;
        if (_editorNotes.Count >= 8) _editorNotes.Clear();
        return _editorNotes[original] = FindExistingUserNote(original)?.Trim() ?? "";
    }
    internal bool HasRecord(string original) => _data.Favorites.Concat(_data.History)
        .Any(entry => SameOriginalKey(entry.Original, original));

    internal static string NoteKey(string original) =>
        (EnglishLexicon.GetHeadword(original) ?? original.Trim()).ToUpperInvariant();
    public bool OnlineEnabled => _data.OnlineEnabled;
    public bool TranslateWithOpenAi => _data.TranslateWithOpenAi;
    public string TranslationService => TranslateWithOpenAi ? "OpenAI" : "MyMemory";
    public bool PinWindow => _data.PinWindow;
    public bool RecordHistory => _data.RecordHistory;
    public string? OcrLanguage => _data.OcrLanguage;
    public bool JoinWrappedLines => _data.JoinWrappedLines;
    public string? AiBaseUrl => _data.AiBaseUrl;
    public string? AiModel => _data.AiModel;
    public bool HasAiApiKey => !string.IsNullOrWhiteSpace(_data.AiApiKeyProtected);
    public string GlossaryDomain => GlossaryPresets.Find(_data.GlossaryDomain).Id;
    public bool TripleSpaceRewrite => _data.TripleSpaceRewrite;
    public IReadOnlyList<LibraryEntry> Favorites => _data.Favorites;
    public IReadOnlyList<LibraryEntry> History => _data.History;
    public event Action? FavoritesChanged;

    public AiConfig GetAiConfig() => new(
        _data.AiBaseUrl ?? "",
        _data.AiModel ?? "",
        SecretProtector.Unprotect(_data.AiApiKeyProtected) ?? "",
        GlossaryDomain);

    public bool IsFavorite(LibraryEntry entry) => _data.Favorites.Any(
        item => item.Original == entry.Original && item.Translation == entry.Translation);

    public void Load()
    {
        _loaded = false;
        try
        {
            // Hash the exact bytes we decode, including any BOM in a legacy file.
            using var input = File.OpenRead(path);
            var digest = SHA256.HashData(input);
            input.Position = 0;
            using var reader = new StreamReader(input);
            var data = JsonSerializer.Deserialize<Snapshot>(reader.ReadToEnd());
            if (data?.Favorites is null || data.History is null ||
                !data.Favorites.All(IsValid) || !data.History.All(IsValid))
                throw new InvalidDataException("本地记录格式无效。");
            _editorNotes.Clear();
            _data = data;
            _diskHash = digest;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        _loaded = true;
    }

    private static bool IsValid(LibraryEntry? entry) => entry is
        { Original.Length: > 0, Translation.Length: > 0 } &&
        (entry.Word is null || (entry.Word is { Headword.Length: > 0, Senses: not null } &&
            entry.Word.Senses.All(s => s is { PartOfSpeech: not null, Definition: not null })));

    public void SetOnline(bool enabled) => Save(_data with { OnlineEnabled = enabled });
    public void SetPinWindow(bool enabled) => Save(_data with { PinWindow = enabled });
    public void SetRecordHistory(bool enabled) => Save(_data with { RecordHistory = enabled });
    public void SetOcrLanguage(string? tag) => Save(_data with { OcrLanguage = tag });
    public void SetJoinWrappedLines(bool enabled) => Save(_data with { JoinWrappedLines = enabled });
    public void SetGlossaryDomain(string? domain) => Save(_data with { GlossaryDomain = GlossaryPresets.Find(domain).Id });
    public void SetTripleSpaceRewrite(bool enabled) => Save(_data with { TripleSpaceRewrite = enabled });

    public void ClearAiKey() => Save(_data with
    {
        AiApiKeyProtected = null,
        OnlineEnabled = _data.OnlineEnabled && !_data.TranslateWithOpenAi
    });

    public void SetAiSettings(string? baseUrl, string? model, string? newPlainApiKey, bool? translateWithOpenAi = null)
    {
        bool official = translateWithOpenAi ?? _data.TranslateWithOpenAi;
        if (official && (!AiConfig.IsOfficial(baseUrl) || string.IsNullOrWhiteSpace(model) ||
            (string.IsNullOrWhiteSpace(newPlainApiKey) && !HasAiApiKey)))
            throw new InvalidOperationException("使用 GPT 翻译需要 OpenAI 官方地址、模型和个人 API Key。");
        if (!string.IsNullOrWhiteSpace(baseUrl)) _ = AiSideNoteClient.BuildEndpoint(baseUrl);
        if (HasAiApiKey && string.IsNullOrWhiteSpace(newPlainApiKey) &&
            !string.Equals(_data.AiBaseUrl?.TrimEnd('/'), baseUrl?.Trim().TrimEnd('/'), StringComparison.Ordinal))
            throw new InvalidOperationException("AI 地址已变化，请重新输入密钥或先清除旧密钥。");
        string? protectedKey = !string.IsNullOrWhiteSpace(newPlainApiKey)
            ? SecretProtector.Protect(newPlainApiKey)
            : _data.AiApiKeyProtected;

        Save(_data with
        {
            AiBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim(),
            AiModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            AiApiKeyProtected = protectedKey,
            TranslateWithOpenAi = official,
            OnlineEnabled = _data.OnlineEnabled && official == _data.TranslateWithOpenAi
        });
    }

    public void AddFavorite(LibraryEntry entry)
    {
        var previous = _data.Favorites.FirstOrDefault(item => SameTranslation(item, entry));
        string? protectedNote = FindExistingUserNote(entry.Original);
        string? incomingNote = string.IsNullOrWhiteSpace(entry.UserNote) ? null : entry.UserNote.Trim();
        var merged = entry with
        {
            Context = entry.Context ?? previous?.Context,
            UserNote = protectedNote ?? incomingNote,
            LastLookedUpAt = entry.LastLookedUpAt ?? previous?.LastLookedUpAt ?? entry.SavedAt
        };
        Save(_data with { Favorites = Prepend(_data.Favorites, merged).ToArray() });
        FavoritesChanged?.Invoke();
    }

    // Explicit edits take precedence over historical notes, in one snapshot write.
    public void UpdateFavoriteNote(LibraryEntry entry, string? userNote, bool saveIfMissing = false)
    {
        string? cleaned = string.IsNullOrWhiteSpace(userNote) ? null : userNote.Trim();
        var updatedFavs = _data.Favorites.Select(item =>
            SameTranslation(item, entry) || SameOriginalKey(item.Original, entry.Original)
                ? item with { UserNote = cleaned } : item).ToArray();
        if (saveIfMissing && cleaned is not null && !IsFavorite(entry))
            updatedFavs = updatedFavs.Prepend(entry with { UserNote = cleaned, SavedAt = DateTimeOffset.Now }).ToArray();
        var updatedHist = _data.History.Select(item =>
            SameTranslation(item, entry) || SameOriginalKey(item.Original, entry.Original)
                ? item with { UserNote = cleaned } : item).ToArray();
        Save(_data with { Favorites = updatedFavs, History = updatedHist }, noteEdit: true);
        FavoritesChanged?.Invoke();
    }

    private static bool HoldsNote(LibraryEntry item, LibraryEntry source) =>
        item.UserNote?.Trim() == source.UserNote?.Trim() && SameOriginalKey(item.Original, source.Original);

    internal bool HistoryHasUncollectedNotes() => _data.History.Any(item =>
        !string.IsNullOrWhiteSpace(item.UserNote) && !_data.Favorites.Any(f => HoldsNote(f, item)));

    // The only other copy may be in the rolling history. Ask against the stored note,
    // not the possibly stale entry held by a result view.
    public bool RemoveFavorite(LibraryEntry entry, Func<bool, bool>? confirmNoteLoss = null)
    {
        var before = _data;
        var remaining = before.Favorites.Where(item => !SameTranslation(item, entry)).ToArray();
        if (remaining.Length == before.Favorites.Length) return false;
        var atRisk = before.Favorites.Where(item => SameTranslation(item, entry) &&
            !string.IsNullOrWhiteSpace(item.UserNote) && !remaining.Any(other => HoldsNote(other, item))).ToArray();
        if (atRisk.Length > 0)
        {
            bool inHistory = atRisk.All(note => before.History.Any(item => HoldsNote(item, note)));
            if (confirmNoteLoss?.Invoke(inHistory) != true || !ReferenceEquals(_data, before)) return false;
        }
        Save(before with { Favorites = remaining });
        FavoritesChanged?.Invoke();
        return true;
    }

    public void AddHistory(LibraryEntry entry)
    {
        var previous = _data.History.FirstOrDefault(item => SameTranslation(item, entry));
        int count = previous is null ? Math.Max(entry.LookupCount, 1) : Math.Min(Math.Max(previous.LookupCount, 1), int.MaxValue - 1) + 1;
        // UserNote write protection: automatic history/online refresh never overwrites or clears an existing non-empty UserNote.
        string? protectedNote = FindExistingUserNote(entry.Original);
        string? incomingNote = string.IsNullOrWhiteSpace(entry.UserNote) ? null : entry.UserNote.Trim();
        Save(_data with
        {
            History = Prepend(_data.History,
                entry with
                {
                    LookupCount = count,
                    LastLookedUpAt = entry.LastLookedUpAt ?? entry.SavedAt,
                    Context = entry.Context ?? previous?.Context,
                    UserNote = protectedNote ?? incomingNote
                }).Take(100).ToArray()
        });
    }

    private string? FindExistingUserNote(string original)
    {
        string? favNote = _data.Favorites
            .Where(item => SameOriginalKey(item.Original, original))
            .Select(item => item.UserNote)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        if (favNote is not null) return favNote;

        return _data.History
            .Where(item => SameOriginalKey(item.Original, original))
            .Select(item => item.UserNote)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
    }

    private static bool SameOriginalKey(string left, string right)
    {
        string l = left.Trim();
        string r = right.Trim();
        if (l.Length == 0 || r.Length == 0) return false;
        string? lh = EnglishLexicon.GetHeadword(l);
        string? rh = EnglishLexicon.GetHeadword(r);
        if (lh is not null && rh is not null)
            return string.Equals(lh, rh, StringComparison.OrdinalIgnoreCase);
        return string.Equals(l, r, StringComparison.OrdinalIgnoreCase);
    }

    public long PreviousLookups(string headword) => _data.History
        .Where(item => string.Equals(EnglishLexicon.GetHeadword(item.Original), headword, StringComparison.OrdinalIgnoreCase))
        .Sum(item => (long)Math.Max(item.LookupCount, 1));

    public FamiliarWordInfo? GetFamiliarWordInfo(string original)
    {
        string trimmed = original.Trim();
        if (trimmed.Length == 0) return null;
        string? headword = EnglishLexicon.GetHeadword(trimmed);

        bool Matches(LibraryEntry item) => headword is not null
            ? string.Equals(EnglishLexicon.GetHeadword(item.Original), headword, StringComparison.OrdinalIgnoreCase)
            : string.Equals(item.Original.Trim(), trimmed, StringComparison.OrdinalIgnoreCase);

        var favMatches = _data.Favorites.Where(Matches).ToArray();
        var histMatches = _data.History.Where(Matches).ToArray();
        bool isFavorite = favMatches.Length > 0;
        long totalCount = histMatches.Sum(item => (long)Math.Max(item.LookupCount, 1));
        if (isFavorite && totalCount == 0) totalCount = 1;
        if (!isFavorite && totalCount < 2) return null;

        DateTimeOffset? lastAt = histMatches.Concat(favMatches)
            .Select(item => item.LastLookedUpAt ?? item.SavedAt)
            .OrderByDescending(ts => ts)
            .Cast<DateTimeOffset?>()
            .FirstOrDefault();

        string? context = favMatches.Select(i => i.Context).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))
            ?? histMatches.Select(i => i.Context).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
        string? note = favMatches.Select(i => i.UserNote).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
            ?? histMatches.Select(i => i.UserNote).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        return new FamiliarWordInfo((int)Math.Min(totalCount, int.MaxValue), lastAt, context, note, isFavorite);
    }

    public void ClearHistory() => Save(_data with { History = [] });

    private static IEnumerable<LibraryEntry> Prepend(IEnumerable<LibraryEntry> entries, LibraryEntry entry) =>
        entries.Where(item => !SameTranslation(item, entry)).Prepend(entry);

    private static bool SameTranslation(LibraryEntry left, LibraryEntry right) =>
        left.Original == right.Original && left.Translation == right.Translation;

    // Caller holds the writer lock. A restored file can retain the old length and timestamp.
    internal bool SnapshotMatchesDisk()
    {
        if (!_loaded) return false;
        try
        {
            using var input = File.OpenRead(path);
            return _diskHash is not null && SHA256.HashData(input).AsSpan().SequenceEqual(_diskHash);
        }
        catch (FileNotFoundException) { return _diskHash is null; }
    }

    // Serialize participating writers. Never let an older editor replace a different on-disk snapshot.
    private void Save(Snapshot next, bool noteEdit = false)
    {
        if (!_loaded) throw new InvalidOperationException("本地记录暂不可写入。");
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string pending = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            string json = JsonSerializer.Serialize(next);
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            var digest = SHA256.HashData(bytes);
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                if (noteEdit) output.Flush(flushToDisk: true);
            }
            using var guard = NoteDrafts.Lock(path);
            if (noteEdit) _drafts?.CheckCommit();
            if (!SnapshotMatchesDisk())
                throw new InvalidOperationException("本地记录已在其他窗口更改，请保留草稿后重新打开。");
            File.Move(pending, path, overwrite: true);
            _diskHash = digest;
            _editorNotes.Clear();
            _data = next;
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }
}
