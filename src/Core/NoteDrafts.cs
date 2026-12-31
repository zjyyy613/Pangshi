using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;

namespace WTG0.SelectionProbe.Core;

// All editors share this dispatcher-owned record. Only Entry/BaseNote/Text/Edited/Version go to disk.
internal sealed record NoteDraft(LibraryEntry Entry, string BaseNote, string Text, DateTimeOffset Edited, Guid Version)
{
    [JsonIgnore] public string Key => LocalLibrary.NoteKey(Entry.Original);
    [JsonIgnore] public Guid? DiskVersion { get; set; }
    [JsonIgnore] public bool Pending { get; set; }
    [JsonIgnore] public bool ManualOnly { get; set; }
    [JsonIgnore] public bool Kept { get; set; }
    [JsonIgnore] public bool SaveFailed { get; set; }
    [JsonIgnore] public bool WriteFailed { get; set; }
    [JsonIgnore] public bool Durable => DiskVersion == Version;
    [JsonIgnore] public string Label => Entry.Original.ReplaceLineEndings(" ");
    public override string ToString() => Label;
}

internal sealed class NoteDrafts
{
    private const int Limit = 100;
    private const int MaxBytes = 2 * 1024 * 1024;
    private readonly LocalLibrary _library;
    private readonly string _path;
    private readonly Dictionary<string, NoteDraft> _items = [];
    private readonly Dictionary<string, byte[]> _unreadable = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private long _started;

    internal event Action? Changed;
    internal IReadOnlyCollection<NoteDraft> Items => _items.Values;
    internal bool ReadError { get; private set; }
    internal string Message { get; private set; } = "";
    private NoteDraft? _saving;
    internal bool Saving => _saving is not null;

    internal NoteDrafts(LocalLibrary library, string path)
    {
        _library = library;
        _path = path;
        _timer.Tick += (_, _) => Flush();
        Load();
    }

    internal static FileStream Lock(string path) => new(path + ".readinglab-write.lock", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static bool StorageError(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or InvalidOperationException or JsonException or ArgumentException
        or NotSupportedException or CryptographicException or System.Security.SecurityException;

    private string Pattern => Path.GetFileName(_path) + ".note-*.draft";
    internal string FileFor(string original) => _path + ".note-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(LocalLibrary.NoteKey(original)))) + ".draft";

    private static NoteDraft Read(string file)
    {
        if (new FileInfo(file).Length is <= 0 or > MaxBytes) throw new InvalidDataException();
        string data = SecretProtector.Unprotect(File.ReadAllText(file)) ?? throw new InvalidDataException();
        var item = JsonSerializer.Deserialize<NoteDraft>(data);
        if (item is not { Entry.Original.Length: > 0, Entry.Translation.Length: > 0, Text: not null, BaseNote: not null }
            || item.Version == Guid.Empty || string.IsNullOrWhiteSpace(item.Entry.Original)
            || item.Entry.Word is { } word && (string.IsNullOrWhiteSpace(word.Headword) ||
                word.Senses is null || word.Senses.Any(s => s is not { PartOfSpeech: not null, Definition: not null })))
            throw new InvalidDataException();
        item.DiskVersion = item.Version;
        item.Pending = item.ManualOnly = item.Kept = true;
        return item;
    }

    private void Load()
    {
        string folder = Path.GetDirectoryName(_path)!;
        if (!Directory.Exists(folder)) return;
        try
        {
            if (!Directory.EnumerateFiles(folder, Pattern).Any()) return;
            using var guard = Lock(_path);
            // The library may have changed between Load and the first access to Drafts.
            // If verification fails, still offer every readable draft for review.
            bool current = false;
            try { current = _library.SnapshotMatchesDisk(); }
            catch (Exception ex) when (StorageError(ex)) { ReadError = true; }
            foreach (string file in Directory.EnumerateFiles(folder, Pattern))
            {
                try
                {
                    var item = Read(file);
                    if (!string.Equals(file, FileFor(item.Entry.Original), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException();
                    // A crash may have happened between the library commit and draft cleanup.
                    if (current && item.Text.Trim() == _library.SavedNote(item.Entry.Original))
                        File.Delete(file);
                    else _items[item.Key] = item;
                }
                catch (Exception ex) when (StorageError(ex))
                {
                    ReadError = true;
                    // Preserve damaged data. Only a known, unchanged invalid record may be bypassed
                    // for an explicit library save. A sharing violation does not prove corruption.
                    if (ex is InvalidDataException or JsonException)
                    {
                        try
                        {
                            if (new FileInfo(file).Length > MaxBytes) continue;
                            using var input = File.OpenRead(file);
                            _unreadable[file] = SHA256.HashData(input);
                        }
                        catch (Exception readError) when (StorageError(readError)) { }
                    }
                }
            }
        }
        catch (Exception ex) when (StorageError(ex)) { ReadError = true; }
    }

    internal NoteDraft? Find(string original) => _items.GetValueOrDefault(LocalLibrary.NoteKey(original));
    internal bool Conflict(NoteDraft d) => _library.SavedNote(d.Entry.Original) != d.BaseNote;
    private bool Current(NoteDraft d) => ReferenceEquals(d, _items.GetValueOrDefault(d.Key));

    internal NoteDraft? Edit(LibraryEntry entry, string text, NoteDraft? shown, string baseline)
    {
        var old = Find(entry.Original);
        if (!ReferenceEquals(old, shown) || old?.Pending == true || baseline != _library.SavedNote(entry.Original))
            return old;
        if (text.Trim() == baseline && old is null) return null;
        var d = new NoteDraft(entry with { UserNote = null }, baseline, text, DateTimeOffset.UtcNow, Guid.NewGuid())
        {
            DiskVersion = old?.DiskVersion, ManualOnly = old?.ManualOnly == true
        };
        _items[d.Key] = d;
        if (!_timer.IsEnabled) _started = Environment.TickCount64;
        _timer.Stop();
        // Also checkpoint sustained typing, even if the user never pauses for a full debounce.
        if (Environment.TickCount64 - _started >= 1500) Flush();
        else { _timer.Start(); Changed?.Invoke(); }
        return Find(entry.Original);
    }

    private static void CheckVersion(NoteDraft d, string file)
    {
        if (d.DiskVersion is Guid known ? Read(file).Version != known : File.Exists(file))
            throw new InvalidOperationException("草稿已更改。");
    }

    // Called under the library writer lock, including when an earlier checkpoint failed.
    internal void CheckCommit()
    {
        if (_saving is not { } d) return;
        string file = FileFor(d.Entry.Original);
        if (_unreadable.TryGetValue(file, out var fingerprint) && File.Exists(file))
        {
            using var input = File.OpenRead(file);
            if (SHA256.HashData(input).AsSpan().SequenceEqual(fingerprint)) return;
        }
        CheckVersion(d, file);
    }

    private bool Write(NoteDraft d, bool pruneIfSaved = false)
    {
        if (d.Durable) return true;
        string file = FileFor(d.Entry.Original);
        string folder = Path.GetDirectoryName(file)!;
        try
        {
            Directory.CreateDirectory(folder);
            using var guard = Lock(_path);
            CheckVersion(d, file);
            // Reverting to the editor's baseline only cancels a draft if that baseline is still current.
            if (pruneIfSaved && d.Text.Trim() == _library.SavedNote(d.Entry.Original) && _library.SnapshotMatchesDisk())
            {
                if (d.DiskVersion.HasValue) File.Delete(file);
                _items.Remove(d.Key);
                return true;
            }
            if (d.DiskVersion is null && Directory.EnumerateFiles(folder, Pattern).Take(Limit).Count() >= Limit)
                throw new InvalidOperationException();
            string encoded = SecretProtector.Protect(JsonSerializer.Serialize(d)) ?? throw new InvalidDataException();
            if (encoded.Length > MaxBytes) throw new InvalidDataException();
            string pending = _path + ".note.pending";
            try
            {
                using (var output = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    output.Write(Encoding.ASCII.GetBytes(encoded));
                    output.Flush(flushToDisk: true);
                }
                var check = Read(pending);
                if (check.Version != d.Version || check.Key != d.Key || check.Text != d.Text || check.BaseNote != d.BaseNote)
                    throw new InvalidDataException();
                File.Move(pending, file, overwrite: true);
                d.DiskVersion = d.Version;
                d.WriteFailed = false;
                return true;
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
        catch (Exception ex) when (StorageError(ex)) { d.WriteFailed = true; return false; }
    }

    internal bool Flush()
    {
        _timer.Stop();
        bool ok = true, changed = false;
        foreach (var d in _items.Values.Where(x => !x.Durable).ToArray())
        {
            changed = true;
            ok &= Write(d, pruneIfSaved: true);
        }
        if (changed) Changed?.Invoke();
        return ok;
    }

    private bool Remove(NoteDraft d, bool discard = false)
    {
        if (!Current(d)) return false;
        try
        {
            if (d.DiskVersion.HasValue)
            {
                using var guard = Lock(_path);
                string file = FileFor(d.Entry.Original);
                CheckVersion(d, file);
                // Another writer can commit between the official save and checkpoint cleanup.
                if (!discard && !_library.SnapshotMatchesDisk()) return false;
                File.Delete(file);
            }
            _items.Remove(d.Key);
            return true;
        }
        catch (Exception ex) when (StorageError(ex)) { d.WriteFailed = true; return false; }
    }

    internal bool Discard(NoteDraft d)
    {
        bool ok = Remove(d, discard: true);
        Message = ok ? "已放弃修改" : "草稿未删除，请检查目录或其他窗口";
        Changed?.Invoke();
        return ok;
    }

    internal bool Keep(NoteDraft d)
    {
        if (!Current(d)) return false;
        Flush();
        if (!Current(d)) return true;
        if (!d.Durable) return false;
        try
        {
            using var guard = Lock(_path);
            CheckVersion(d, FileFor(d.Entry.Original));
            d.WriteFailed = false;
        }
        catch (Exception ex) when (StorageError(ex))
        {
            d.WriteFailed = true;
            Changed?.Invoke();
            return false;
        }
        d.Kept = true;
        d.ManualOnly = true;
        Changed?.Invoke();
        return true;
    }

    // User has reviewed both versions. This does not touch the library or change the persisted baseline.
    internal bool Restore(NoteDraft d, string reviewedNote)
    {
        if (!Current(d) || reviewedNote != _library.SavedNote(d.Entry.Original)) return false;
        _items[d.Key] = d with { BaseNote = reviewedNote, Pending = false, ManualOnly = true, Kept = false };
        Changed?.Invoke();
        return true;
    }

    internal bool Save(NoteDraft d, bool saveIfMissing = true)
    {
        if (!Current(d) || d.Pending || Conflict(d) || Saving) return false;
        _saving = d;
        Message = "正在保存…";
        try
        {
            Changed?.Invoke();
            Write(d); // A failed checkpoint must not prevent an explicit save to a healthy library.
            if (!saveIfMissing && !_library.IsFavorite(d.Entry))
                throw new InvalidOperationException("该收藏已移除。");
            _library.UpdateFavoriteNote(d.Entry, d.Text, saveIfMissing);
            if (_library.SavedNote(d.Entry.Original) != d.Text.Trim()) throw new InvalidDataException();
            if (!Remove(d))
            {
                _items.Remove(d.Key);
                ReadError = true;
            }
            Message = "已保存个人眉批";
            return true;
        }
        catch (Exception ex) when (StorageError(ex))
        {
            d.SaveFailed = d.ManualOnly = true;
            Message = d.Durable ? "未保存 · 草稿已暂存" : "未保存 · 仅在内存中";
            return false;
        }
        finally { _saving = null; Changed?.Invoke(); }
    }
}
