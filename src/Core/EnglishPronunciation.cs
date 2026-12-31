using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WTG0.SelectionProbe.Core;

public sealed class EnglishPronunciation : IDisposable
{
    private const int SpeakAsync = 1;
    private const int PurgeBeforeSpeak = 2;
    private const int PlainText = 16;
    private object? _voice;

    public static bool HasEnglishText(string text) =>
        Regex.IsMatch(text, "[A-Za-z]") && !Regex.IsMatch(text, @"\p{IsCJKUnifiedIdeographs}");

    // Index only the packaged data. Never retain queries or misses from the user's text.
    private static readonly Lazy<PhoneticIndex> Phonetics = new(() => new PhoneticIndex());

    public static string? FindPhonetic(string text)
    {
        string word = text.Trim().Replace('’', '\'');
        if (!Regex.IsMatch(word, @"\A[A-Za-z]+(?:['-][A-Za-z]+)*\z")) return null;

        return Phonetics.Value.Find(word);
    }

    private sealed class PhoneticIndex
    {
        // The source isn't strictly sorted (hyphens and apostrophes). Keep one UTF-8
        // buffer and bucket row offsets by prefix, then check the entire spelling.
        private readonly byte[] _data;
        private readonly Dictionary<int, List<int>> _buckets = [];

        public PhoneticIndex()
        {
            using var compressed = typeof(EnglishPronunciation).Assembly.GetManifestResourceStream("EnglishIpa");
            if (compressed is null) { _data = []; return; }
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            gzip.CopyTo(buffer);
            _data = buffer.ToArray();
            for (int start = 0; start < _data.Length;)
            {
                int end = Array.IndexOf(_data, (byte)'\n', start);
                if (end < 0) end = _data.Length;
                int tab = Array.IndexOf(_data, (byte)'\t', start, end - start);
                if (tab > start)
                {
                    int key = Prefix(_data.AsSpan(start, tab - start));
                    if (!_buckets.TryGetValue(key, out var offsets)) _buckets.Add(key, offsets = []);
                    offsets.Add(start);
                }
                start = end + 1;
            }
        }

        private static int Prefix(ReadOnlySpan<byte> word)
        {
            int key = 0;
            foreach (byte b in word[..Math.Min(3, word.Length)])
                key = (key << 8) | (b | 0x20);
            return key;
        }

        public string? Find(string word)
        {
            Span<byte> prefix = stackalloc byte[Math.Min(3, word.Length)];
            Encoding.ASCII.GetBytes(word.AsSpan(0, prefix.Length), prefix);
            if (!_buckets.TryGetValue(Prefix(prefix), out var offsets)) return null;
            foreach (int start in offsets)
            {
                var row = _data.AsSpan(start);
                if (row.Length <= word.Length || row[word.Length] != '\t' ||
                    !Ascii.EqualsIgnoreCase(row[..word.Length], word.AsSpan())) continue;
                var ipa = row[(word.Length + 1)..];
                int end = ipa.IndexOfAny((byte)'\r', (byte)'\n');
                return Encoding.UTF8.GetString(end < 0 ? ipa : ipa[..end]);
            }
            return null;
        }
    }

    public void Speak(string text)
    {
        _voice ??= CreateVoice();
        ((dynamic)_voice).Speak(text, SpeakAsync | PurgeBeforeSpeak | PlainText);
    }

    internal static object CreateVoice()
    {
        var type = Type.GetTypeFromProgID("SAPI.SpVoice");
        if (type is null) throw new InvalidOperationException("Windows 语音合成不可用。");
        dynamic voice = Activator.CreateInstance(type)!;
        try
        {
            dynamic tokens = voice.GetVoices("", "");
            for (int index = 0; index < (int)tokens.Count; index++)
            {
                dynamic token = tokens.Item(index);
                string languages = token.GetAttribute("Language");
                if (languages.Split(';').Any(language => int.TryParse(language, NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out int id) && (id & 0x3ff) == 9))
                {
                    voice.Voice = token;
                    return voice;
                }
            }
            throw new InvalidOperationException("未找到 Windows 英语语音，请检查已安装的语音包。");
        }
        catch
        {
            Marshal.FinalReleaseComObject(voice);
            throw;
        }
    }

    public void Dispose()
    {
        if (_voice is null) return;
        try { ((dynamic)_voice).Speak("", SpeakAsync | PurgeBeforeSpeak | PlainText); }
        catch (COMException) { }
        finally
        {
            Marshal.FinalReleaseComObject(_voice);
            _voice = null;
        }
    }
}
