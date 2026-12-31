using System.IO;
using System.Text;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace WTG0.SelectionProbe.Core;

public sealed record OcrWordBox(string Text, System.Windows.Rect Bounds);
public sealed record OcrLineBox(string Text, System.Windows.Rect Bounds, IReadOnlyList<OcrWordBox> Words);
public sealed record OcrRichResult(string Text, int ImageWidth, int ImageHeight, IReadOnlyList<OcrLineBox> Lines)
{
    public IReadOnlyList<OcrWordBox> AllWords => Lines.SelectMany(l => l.Words).ToArray();
}

public static class OcrTextSelector
{
    public static IReadOnlyList<OcrWordBox> HitTest(IReadOnlyList<OcrWordBox> words, System.Windows.Rect selectionRect) =>
        words.Where(w => w.Bounds.IntersectsWith(selectionRect)).ToArray();

    public static string JoinSelectedWords(IEnumerable<OcrWordBox> selected)
    {
        var ordered = selected
            .OrderBy(w => Math.Round(w.Bounds.Top / Math.Max(8.0, w.Bounds.Height * 0.6)))
            .ThenBy(w => w.Bounds.Left)
            .ToArray();
        if (ordered.Length == 0) return "";

        var sb = new StringBuilder();
        for (int i = 0; i < ordered.Length; i++)
        {
            string word = ordered[i].Text.Trim();
            if (word.Length == 0) continue;
            if (sb.Length > 0)
            {
                bool sameLine = Math.Abs(ordered[i].Bounds.Top - ordered[i - 1].Bounds.Top) <= Math.Max(ordered[i].Bounds.Height, ordered[i - 1].Bounds.Height) * 0.65;
                if (!sameLine)
                {
                    sb.AppendLine();
                }
                else
                {
                    char prev = sb[^1];
                    char next = word[0];
                    bool bothCjk = IsCjk(prev) && IsCjk(next);
                    if (!bothCjk) sb.Append(' ');
                }
            }
            sb.Append(word);
        }
        return sb.ToString().Trim();
    }

    private static bool IsCjk(char c) => c is >= '\u3400' and <= '\u9fff';
}

public static class ImageOcr
{
    public static IReadOnlyList<Language> InstalledLanguages() => OcrEngine.AvailableRecognizerLanguages.ToArray();

    public static async Task<string> ReadPdfPageAsync(
        PdfDocument document, uint pageIndex, TranslationDirection direction, CancellationToken cancellationToken, string? languageTag = null)
    {
        using var page = document.GetPage(pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        var size = page.Dimensions.CropBox;
        double scale = Math.Min(2.5, 2200 / Math.Max(size.Width, size.Height));
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, Math.Round(size.Width * scale)),
            DestinationHeight = (uint)Math.Max(1, Math.Round(size.Height * scale)),
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
        };
        await page.RenderToStreamAsync(stream, options).AsTask(cancellationToken).ConfigureAwait(false);
        stream.Seek(0);
        using var readStream = stream.AsStreamForRead();
        var image = System.Windows.Media.Imaging.BitmapDecoder.Create(readStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
            .Frames[0];
        return await ReadAsync(image, direction, cancellationToken, languageTag).ConfigureAwait(false);
    }

    public static async Task<string> ReadAsync(
        BitmapSource image, TranslationDirection direction, CancellationToken cancellationToken, string? languageTag = null)
    {
        var detailed = await ReadDetailedAsync(image, direction, cancellationToken, languageTag).ConfigureAwait(false);
        return detailed.Text;
    }

    public static async Task<OcrRichResult> ReadDetailedAsync(
        BitmapSource image, TranslationDirection direction, CancellationToken cancellationToken, string? languageTag = null)
    {
        if (image.PixelWidth < 1 || image.PixelHeight < 1)
            throw new InvalidOperationException("图片尺寸无效。");

        var installed = InstalledLanguages();
        string? preferred = languageTag ?? (direction switch
        {
            TranslationDirection.EnglishToChinese => "en",
            TranslationDirection.ChineseToEnglish => "zh-Hans",
            _ => null
        });
        var english = installed.FirstOrDefault(language => Matches(language.LanguageTag, "en"));
        var chinese = installed.FirstOrDefault(language => Matches(language.LanguageTag, "zh-Hans"));
        Language? primary = preferred is null
            ? installed.FirstOrDefault(language => Matches(language.LanguageTag, "en") || Matches(language.LanguageTag, "zh-Hans"))
            : installed.FirstOrDefault(language => Matches(language.LanguageTag, preferred));
        bool missingPreferred = preferred is not null && primary is null;
        if (languageTag is not null && missingPreferred)
            throw new InvalidOperationException(MissingLanguage(languageTag));
        primary ??= chinese ?? english;
        if (primary is null)
            throw new InvalidOperationException("缺少 Windows OCR 语言包。请安装简体中文（zh-Hans）或英语（en-US）的 OCR 功能。");

        var alternate = languageTag is not null ? null : Matches(primary.LanguageTag, "en") ? chinese : english;
        var candidates = alternate is null ? new[] { primary.LanguageTag } : new[] { primary.LanguageTag, alternate.LanguageTag };
        int maxDimension = Math.Min(3200, (int)OcrEngine.MaxImageDimension);
        var raster = OcrRaster.FromImage(image, maxDimension).EnlargeIfSmall(maxDimension);
        double scaleX = raster.Width / (double)image.PixelWidth;
        double scaleY = raster.Height / (double)image.PixelHeight;
        OcrDiagnostics.Write($"ocr image_px={image.PixelWidth}x{image.PixelHeight} prepared_px={raster.Width}x{raster.Height} languages={string.Join(",", candidates)}");

        OcrRichResult? bestDetailed = null;
        string result = await RecognizeWithFallbackAsync(raster, candidates, async (tag, input, token) =>
        {
            var detailed = await ReadLanguageDetailedAsync(tag, input, scaleX, scaleY, image.PixelWidth, image.PixelHeight, token).ConfigureAwait(false);
            if (bestDetailed is null || UsefulLength(detailed.Text) > UsefulLength(bestDetailed.Text))
                bestDetailed = detailed;
            return detailed.Text;
        }, cancellationToken).ConfigureAwait(false);

        if (result.Length > 0 && bestDetailed is not null)
            return bestDetailed with { Text = result };
        if (missingPreferred) throw new InvalidOperationException(MissingLanguage(preferred!));
        if (languageTag is null && (english is null || chinese is null))
            throw new InvalidOperationException("未识别到有效文字。" + MissingLanguage(english is null ? "en" : "zh-Hans"));
        return new OcrRichResult("", image.PixelWidth, image.PixelHeight, []);
    }

    internal static async Task<string> RecognizeWithFallbackAsync(OcrRaster raster, IReadOnlyList<string> candidates,
        Func<string, OcrRaster, CancellationToken, Task<string>> recognize, CancellationToken token)
    {
        async Task<string> TryAsync(string tag, OcrRaster input, string pass)
        {
            token.ThrowIfCancellationRequested();
            string text = await recognize(tag, input, token).ConfigureAwait(false);
            OcrDiagnostics.Write($"ocr attempt={pass} language={tag} useful_chars={UsefulLength(text)}");
            return text;
        }

        string primary = await TryAsync(candidates[0], raster, "initial").ConfigureAwait(false);
        if (UsefulLength(primary) > 0) return primary;

        var enhanced = raster.StretchContrast(out bool inverted);
        OcrDiagnostics.Write($"ocr retry=contrast inverted={inverted}");
        string best = await TryAsync(candidates[0], enhanced, "contrast").ConfigureAwait(false);
        if (candidates.Count > 1)
        {
            string alternate = await TryAsync(candidates[1], enhanced, "alternate-language").ConfigureAwait(false);
            if (UsefulLength(alternate) > UsefulLength(best)) best = alternate;
        }
        return UsefulLength(best) > 0 ? best : "";
    }

    private static async Task<OcrRichResult> ReadLanguageDetailedAsync(
        string tag, OcrRaster input, double scaleX, double scaleY, int origWidth, int origHeight, CancellationToken token)
    {
        var engine = OcrEngine.TryCreateFromLanguage(new Language(tag));
        if (engine is null) throw new InvalidOperationException(MissingLanguage(tag));
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(input.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
            input.Width, input.Height, BitmapAlphaMode.Ignore);
        var result = await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
        var lines = new List<OcrLineBox>(result.Lines.Count);
        var lineTexts = new List<string>(result.Lines.Count);
        foreach (var line in result.Lines)
        {
            string cleaned = Regex.Replace(line.Text,
                @"(?<=\p{IsCJKUnifiedIdeographs})[ \t]+(?=\p{IsCJKUnifiedIdeographs})", "");
            lineTexts.Add(cleaned);
            var words = new List<OcrWordBox>(line.Words.Count);
            System.Windows.Rect lineBounds = System.Windows.Rect.Empty;
            foreach (var w in line.Words)
            {
                var r = w.BoundingRect;
                var mapped = new System.Windows.Rect(
                    Math.Max(0, r.X / scaleX),
                    Math.Max(0, r.Y / scaleY),
                    Math.Max(1, r.Width / scaleX),
                    Math.Max(1, r.Height / scaleY));
                words.Add(new OcrWordBox(w.Text, mapped));
                lineBounds = lineBounds.IsEmpty ? mapped : System.Windows.Rect.Union(lineBounds, mapped);
            }
            lines.Add(new OcrLineBox(cleaned, lineBounds.IsEmpty ? new System.Windows.Rect(0, 0, 0, 0) : lineBounds, words));
        }
        return new OcrRichResult(string.Join(Environment.NewLine, lineTexts).Trim(), origWidth, origHeight, lines);
    }

    private static bool Matches(string tag, string prefix) =>
        tag.Equals(prefix, StringComparison.OrdinalIgnoreCase) || tag.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase);

    private static int UsefulLength(string text) => text.EnumerateRunes().Count(Rune.IsLetterOrDigit);

    private static string MissingLanguage(string tag)
    {
        string name = Matches(tag, "en") ? "英语（en-US）" : Matches(tag, "zh-Hans") ? "简体中文（zh-Hans）" : tag;
        return $"缺少 Windows OCR {name}语言包。请在 Windows 的语言选项中安装 OCR 功能。";
    }
}
