using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Data;
using System.Windows.Automation;
using System.Windows.Threading;
using Windows.Data.Pdf;
using Windows.Storage;
using WTG0.SelectionProbe.Core;

namespace WTG0.SelectionProbe.UI;

// A saved count is a snapshot, not another lookup. Never add it to the history total.
public sealed class FamiliarCountConverter : IValueConverter
{
    private IReadOnlyList<LibraryEntry>? _history, _favorites;
    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);
    private static string Key(string text) => EnglishLexicon.GetHeadword(text) ?? text.Trim();

    internal void Refresh(LocalLibrary library)
    {
        if (ReferenceEquals(_history, library.History) && ReferenceEquals(_favorites, library.Favorites)) return;
        _history = library.History;
        _favorites = library.Favorites;
        _counts.Clear();
        foreach (var item in _history)
        {
            string key = Key(item.Original);
            _counts[key] = (int)Math.Min(int.MaxValue, (long)_counts.GetValueOrDefault(key) + Math.Max(1, item.LookupCount));
        }
        foreach (var item in _favorites)
        {
            string key = Key(item.Original);
            _counts[key] = Math.Max(_counts.GetValueOrDefault(key), item.LookupCount);
        }
    }

    internal int Count(string source, int stored = 0) => Math.Max(stored, _counts.GetValueOrDefault(Key(source)));
    internal static string Label(int count) => count >= 2 ? $"{count}×" : "";

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is LibraryEntry item ? Label(Count(item.Original, item.LookupCount)) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SingleLineTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text ? text.ReplaceLineEndings(" ") : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class HistoryTimestampConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset saved) return "";
        var local = saved.LocalDateTime;
        return local.ToString(local.Date < DateTime.Today.AddDays(-1) ? "MM-dd" : "HH:mm", CultureInfo.InvariantCulture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DefinitionSummaryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text
            ? string.Join(parameter is "SingleLine" ? " " : Environment.NewLine,
                text.ReplaceLineEndings("\n").Split('\n')
                    .Select(line => CleanSenseConverter.Format(EnglishLexicon.CleanLegacySenseLine(line))))
            : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class ProbeWindow : Window
{
    private readonly TranslationClient _translator;
    private readonly LocalLibrary _library;
    private readonly EnglishPronunciation _pronunciation = new();
    private bool _allowClose;
    private CancellationTokenSource? _pending;
    private LibraryEntry? _current;
    private string? _sourceContext;
    private string? _contextHeadword;
    private (string Text, int Start, int Length)? _inputSelection;
    private int _phoneticVersion;
    private string _english = "";
    private bool _loadingOcrOptions;
    private bool _loadingAiOptions;
    private bool _isCardView;
    private KnowledgeCategory _kbCategory = KnowledgeCategory.All;
    private bool _loadingInspector;
    private readonly NoteEditor _mainNote;
    private readonly NoteEditor _longNote;
    private readonly NoteEditor _inspectorNote;
    private NoteDraft? _scheduledNote;
    private NoteEditor WorkbenchNote => ActiveCanvasMode == WorkbenchCanvasMode.LongParagraph ? _longNote : _mainNote;
    private readonly DispatcherTimer _inspectorCopyFeedback = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private LibraryEntry? _inspectedEntry;
    private string? _exportFolder;
    private IReadOnlyList<PaletteCommand> _allCommands = [];
    private BitmapSource? _ocrImage;
    private OcrRichResult? _ocrRichResult;
    private bool _isOcrResult;
    private bool _suppressSourceChanged;
    private CancellationTokenSource? _aiPending;
    private System.Net.Http.HttpClient? _aiHttp;
    private AiSideNoteClient? _aiClient;
    private string _mainAiSideNote = "";
    internal WorkbenchCanvasMode ActiveCanvasMode { get; private set; } = WorkbenchCanvasMode.Home;
    private readonly DispatcherTimer _exportNoticeTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _statusClearTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _noteSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    public event Action? OnlineDisabled;
    public event Action? ClipboardTranslationRequested;
    public event Action? RegionCaptureRequested;
    public event Action? EditSelectionHotkeyRequested;
    public event Action? EditCaptureHotkeyRequested;
    public event Action? EditRewriteHotkeyRequested;
    public event Action? PreferencesChanged;

    public ProbeWindow(TranslationClient translator, LocalLibrary library, string startupStatus)
    {
        _translator = translator;
        _library = library;
        InitializeComponent();
        _mainNote = new(library, MainUserNoteBox, MainSaveState);
        _longNote = new(library, LongUserNoteBox, LongSaveState);
        _inspectorNote = new(library, InspectorNoteBox, InspectorSaveState);
        _inspectorNote.Edited += ScheduleInspectorSave;
        library.Drafts.Changed += UpdateDraftButton;
        UpdateDraftButton();
        _copyFeedback.Tick += (_, _) => ResetCopyFeedback();
        _inspectorCopyFeedback.Tick += (_, _) =>
        {
            _inspectorCopyFeedback.Stop();
            if (InspectorCopyBtn is not null) InspectorCopyBtn.Content = "复制";
        };
        SetActiveHotkeys("未注册", "未注册");
        _exportNoticeTimer.Tick += (_, _) =>
        {
            _exportNoticeTimer.Stop();
            ExportNotice.Visibility = Visibility.Collapsed;
        };
        _statusClearTimer.Tick += (_, _) =>
        {
            _statusClearTimer.Stop();
            StatusText.Text = "";
            UpdateBottomStatusBarVisibility();
        };
        _noteSaveTimer.Tick += (_, _) =>
        {
            FlushInspector();
        };
        _library.FavoritesChanged += OnFavoritesChangedExternal;
        SourceInitialized += (_, _) =>
        {
            if (!Win11Backdrop.TryApplyLightMica(this))
                Background = (System.Windows.Media.Brush)FindResource("MicaFallback");
        };
        Topmost = library.PinWindow;
        SetStatus(library.Drafts.ReadError && string.IsNullOrEmpty(startupStatus)
            ? "部分草稿暂不可读，原文件已保留。" : startupStatus, transient: false);
        InitGlossaryAndAiFields();
        SetKnowledgeCategory(KnowledgeCategory.All);
        SetFavoritesViewMode(cardView: false);
        RefreshLibrary();
        UpdateEmptyWorkbenchVisibility();
    }

    private void OnFavoritesChangedExternal()
    {
        UpdateFavorite();
        if (_current is not null) _current = _current with { UserNote = _library.SavedNote(_current.Original) };
        if (!_library.Drafts.Saving && _inspectedEntry is not null && !_loadingInspector && !InspectorNoteBox.IsKeyboardFocusWithin)
        {
            var fresh = _library.Favorites.FirstOrDefault(f =>
                f.Original == _inspectedEntry.Original && f.Translation == _inspectedEntry.Translation);
            if (fresh is not null) ShowInspector(fresh);
            else CloseInspector();
        }
    }

    internal void SetStatus(string text, bool transient = true)
    {
        if (StatusText is null) return;
        _statusClearTimer.Stop();
        StatusText.Text = text;
        UpdateBottomStatusBarVisibility();
        if (transient && text.Length > 0 && !text.Contains('…'))
            _statusClearTimer.Start();
    }

    private void UpdateBottomStatusBarVisibility()
    {
        if (BottomStatusBar is null || StatusText is null) return;
        BottomStatusBar.Visibility = string.IsNullOrWhiteSpace(StatusText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void InitGlossaryAndAiFields()
    {
        _loadingAiOptions = true;
        GlossaryDomainBox.ItemsSource = GlossaryPresets.All;
        GlossaryDomainBox.SelectedValue = _library.GlossaryDomain;
        AiBaseUrlBox.Text = _library.AiBaseUrl ?? "";
        AiModelBox.Text = _library.AiModel ?? "";
        OpenAiTranslationBox.IsChecked = _library.TranslateWithOpenAi;
        AiApiKeyBox.Password = "";
        UpdateAiKeyStatus();
        _loadingAiOptions = false;
    }

    private void UpdateAiKeyStatus()
    {
        AiKeyStatusText.Text = _library.HasAiApiKey
            ? "API Key 已通过 Windows DPAPI 加密保存（留空保存将保留现有 Key）"
            : "未配置 API Key · 保持零配置模式";
        ClearAiKeyButton.IsEnabled = _library.HasAiApiKey;
    }

    public TranslationDirection SelectedDirection => Direction.SelectedIndex switch
    {
        1 => TranslationDirection.EnglishToChinese,
        2 => TranslationDirection.ChineseToEnglish,
        _ => TranslationDirection.Auto
    };

    public void OpenInput(bool favorites = false, string? source = null, LibraryEntry? entry = null, string? handoffStatus = null,
        string? context = null)
    {
        Tabs.SelectedItem = favorites ? FavoritesTab : TranslateTab;
        if (source is { Length: > 0 })
        {
            ForgetInputSelection();
            ClearOcr();
            ResetTranslation();
            SourceText.Text = source;
            RememberContext(source, entry?.Context ?? context);
            if (entry is not null) DisplayTranslationWithSource(entry, "边笺译文");
            SetStatus(entry is null
                ? handoffStatus is null ? "已带入选中文字" : $"已带入原文。{(handoffStatus == "正在翻译…" ? "可在这里继续翻译。" : handoffStatus)}"
                : "已打开当前译文");
        }
        ShowAndActivate();
        if (!favorites)
        {
            SourceText.Focus();
            if (_library.OnlineEnabled) _ = _translator.PrepareConnectionAsync();
        }
        else FavoriteSearch.Focus();
    }

    public void OpenHistory()
    {
        Tabs.SelectedItem = HistoryTab;
        ShowAndActivate();
        HistorySearch.Focus();
    }

    public void OpenSettings()
    {
        Tabs.SelectedItem = SettingsTab;
        ShowAndActivate();
    }

    internal void ShowAndActivate()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
    }

    public void SetActiveHotkeys(string selection, string capture, string selectionError = "", string captureError = "",
        string rewrite = "Alt+W", string rewriteError = "")
    {
        SetGesture(SelectionHotkeyButton, "修改划词快捷键", selection);
        ChangeSelectionHotkeyButton.Visibility = selection == "未注册" ? Visibility.Visible : Visibility.Collapsed;
        SelectionHintText.Text = selection == "未注册"
            ? "请更换快捷键，或手动复制后点「翻译剪贴板」。"
            : "选中文字后按快捷键。不支持时，手动复制后点「翻译剪贴板」。";
        HomeCaptureButton.Content = capture == "未注册" ? "截图识字" : $"截图识字 ({capture})";
        SelectionHintKeys.Content = selection;
        SelectionHintKeys.Tag = SelectionHotkeyButton.Tag;
        SetGesture(CaptureHotkeyButton, "修改截图快捷键", capture);
        SetGesture(RewriteHotkeyButton, "修改双语写作预览快捷键", rewrite);
        SetHotkeyStatus(SelectionHotkeyError, selectionError);
        SetHotkeyStatus(CaptureHotkeyError, captureError);
        SetHotkeyStatus(RewriteHotkeyError, rewriteError);
    }

    private static void SetGesture(System.Windows.Controls.Button button, string action, string gesture)
    {
        button.Content = gesture;
        button.Tag = HotkeyRecorder.Keycaps(gesture);
        AutomationProperties.SetName(button, $"{action}，当前 {gesture}");
    }

    private static void SetHotkeyStatus(System.Windows.Controls.TextBlock label, string error)
    {
        label.Text = error.Length > 0 ? "未生效 · " + error : "";
        label.Visibility = error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public Task ContinueLookupAsync(Task<LookupResponse> lookup, Action cancel) => TranslateCurrentAsync(lookup, cancel);

    public Task ContinueRecognitionAsync(Task<string> recognition, TranslationDirection direction, Action cancel)
    {
        SourceText.Text = "";
        return RecognizeAsync(async (_, token) => await recognition.WaitAsync(token), translate: true,
            directionOverride: direction, cancelExisting: cancel);
    }

    public void ShowStatus(string status)
    {
        SetStatus(status);
        if (!IsVisible) Show();
    }

    private async Task TranslateCurrentAsync(Task<LookupResponse>? existing = null, Action? cancelExisting = null,
        TranslationDirection? directionOverride = null, bool fromInput = false)
    {
        // Only an explicit workbench query uses the editor selection. Handoffs own their entire input.
        bool selected = fromInput && SourceText.SelectionLength > 0;
        string original = (selected ? SourceText.SelectedText : SourceText.Text).Trim();
        if (original.Length == 0)
        {
            SetStatus(selected ? "选区只有空白，请重新选取文字。" : "请输入或选取要翻译的文字。");
            return;
        }
        if (fromInput)
        {
            ClearOcr();
            _inputSelection = selected ? (SourceText.Text, SourceText.SelectionStart, SourceText.SelectionLength) : null;
        }
        // Programmatic searches can bypass SourceText_Changed. Never attach a previous word's sentence.
        string? context = _contextHeadword is not null &&
            string.Equals(_contextHeadword, EnglishLexicon.GetHeadword(original), StringComparison.OrdinalIgnoreCase)
            ? _sourceContext : null;
        if (selected && EnglishLexicon.GetHeadword(original) is not null)
            context = TextCleanup.SentenceAt(SourceText.Text, SourceText.SelectionStart, SourceText.SelectionLength);
        ResetTranslation();
        using var operation = new CancellationTokenSource();
        _pending = operation;
        SetStatus("正在翻译…");
        ResultHint.Text = "正在翻译…";
        TranslateButton.IsEnabled = false;
        RefreshPronunciation(original);
        var elapsed = Stopwatch.StartNew();
        try
        {
            string input = _library.JoinWrappedLines ? TextCleanup.JoinWrappedLines(original) : original;
            var lookup = await (existing ?? _translator.LookupAsync(input, directionOverride ?? SelectedDirection, _library.OnlineEnabled, operation.Token))
                .WaitAsync(operation.Token);
            if (operation.IsCancellationRequested) return;
            if (lookup.Translation is not { } translated)
            {
                SetStatus("可启用联网翻译以查看结果。");
                ResultHint.Text = "离线词典未命中。可选中一个英文单词重试。";
                return;
            }
            var entry = new LibraryEntry(original, translated.Text, DateTimeOffset.Now, lookup.Word,
                EnglishLexicon.GetHeadword(original) is null ? null : context);
            string duration = elapsed.ElapsedMilliseconds < 1000
                ? $"{elapsed.ElapsedMilliseconds} ms"
                : $"{elapsed.Elapsed.TotalSeconds:0.0} 秒";
            string sourceLabel = _isOcrResult ? "OCR"
                : lookup.Word is { Senses.Count: > 0, PreferredGloss: null } ? "本地词典"
                : translated.FromCache ? "已用缓存" : "联网翻译";
            DisplayTranslationWithSource(entry, sourceLabel);
            SetStatus($"{sourceLabel} · {duration}");
            if (_library.RecordHistory && TryUpdateLibrary(() => _library.AddHistory(entry))) UpdateMainCount(entry);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            cancelExisting?.Invoke();
        }
        catch (InvalidOperationException ex)
        {
            if (!operation.IsCancellationRequested)
            {
                SetStatus(ex.Message);
                ResultHint.Text = "点击「翻译」可重试";
            }
        }
        finally
        {
            if (ReferenceEquals(_pending, operation))
            {
                _pending = null;
                TranslateButton.IsEnabled = true;
                if (operation.IsCancellationRequested) ResultHint.ClearValue(System.Windows.Controls.TextBlock.TextProperty);
            }
        }
    }

    public async Task ReadScreenshotAsync(bool translate)
    {
        try
        {
            var image = System.Windows.Clipboard.GetImage();
            if (image is null && System.Windows.Clipboard.GetData("PNG") is Stream png)
            {
                using (png)
                    image = BitmapDecoder.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            }
            if (image is null)
            {
                SetStatus("未找到截图。按 Win+Shift+S 截图，再点击截图识别。");
                return;
            }
            await RecognizeScreenshotAsync(image, translate);
        }
        catch (Exception ex) when (ex is ExternalException or IOException or InvalidOperationException or NotSupportedException or FormatException)
        {
            SetStatus("无法读取剪贴板中的图片，请截图后重试。");
        }
    }

    public async Task RecognizeScreenshotAsync(BitmapSource image, bool translate)
    {
        if (!image.IsFrozen) image.Freeze();
        string? language = _library.OcrLanguage;
        await RecognizeAsync(async (direction, token) =>
        {
            var rich = await Task.Run(() => ImageOcr.ReadDetailedAsync(image, direction, token, language), token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rich.Text)) return "";
            _ocrImage = image;
            _ocrRichResult = rich;
            _isOcrResult = true;
            return rich.Text;
        }, translate);
    }

    private async void FileOcr_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图片和 PDF|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.pdf"
        };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        string? language = _library.OcrLanguage;
        await RecognizeAsync(async (direction, token) =>
        {
            if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
                var pdf = await PdfDocument.LoadFromFileAsync(file).AsTask(token);
                token.ThrowIfCancellationRequested();
                uint? page = pdf.PageCount == 1 ? 1u : ChoosePdfPage(pdf.PageCount);
                return page is uint number
                    ? await Task.Run(() => ImageOcr.ReadPdfPageAsync(pdf, number - 1, direction, token, language), token)
                    : null;
            }
            return await Task.Run(async () =>
            {
                using var stream = File.OpenRead(path);
                var image = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                return await ImageOcr.ReadAsync(image, direction, token, language);
            }, token);
        });
    }

    private uint? ChoosePdfPage(uint count)
    {
        uint page = 0;
        string? selected = TextPrompt.Show(this, "选择 PDF 页码", $"输入页码（共 {count} 页）", "1",
            text => uint.TryParse(text, out page) && page >= 1 && page <= count ? null : $"请输入 1 到 {count} 之间的整数");
        return selected is null ? null : page;
    }

    private async Task RecognizeAsync(Func<TranslationDirection, CancellationToken, Task<string?>> recognize, bool translate = false,
        TranslationDirection? directionOverride = null, Action? cancelExisting = null)
    {
        ForgetInputSelection();
        ClearOcr();
        ResetTranslation();
        using var operation = new CancellationTokenSource();
        _pending = operation;
        SetStatus("正在本地识别…");
        if (cancelExisting is not null) ResultHint.Text = StatusText.Text;
        try
        {
            string? text = await recognize(directionOverride ?? SelectedDirection, operation.Token);
            if (operation.IsCancellationRequested || !ReferenceEquals(_pending, operation)) return;
            if (cancelExisting is not null) ResultHint.ClearValue(System.Windows.Controls.TextBlock.TextProperty);
            _pending = null;
            if (text is { Length: > 0 })
            {
                RememberContext("", null);
                _suppressSourceChanged = true;
                try { SourceText.Text = text; }
                finally { _suppressSourceChanged = false; }
            }
            SetStatus(text switch
            {
                null => "已取消识别",
                "" => "未识别到文字",
                _ => "识别完成。可编辑原文，再点击翻译。"
            });
            if (translate && text is { Length: > 0 })
            {
                if (_library.OnlineEnabled || directionOverride is not null)
                    await TranslateCurrentAsync(directionOverride: directionOverride);
                else SetStatus("已识别截图。启用联网后可翻译。");
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            cancelExisting?.Invoke();
        }
        catch (Exception ex) when (ex is ExternalException or IOException or InvalidOperationException or ArgumentException or
                                     NotSupportedException or FormatException or UnauthorizedAccessException)
        {
            if (!operation.IsCancellationRequested)
                SetStatus(ex is InvalidOperationException ? ex.Message : $"无法完成 OCR（0x{ex.HResult:X8}）。");
        }
        finally
        {
            if (ReferenceEquals(_pending, operation))
            {
                _pending = null;
                if (cancelExisting is not null) ResultHint.ClearValue(System.Windows.Controls.TextBlock.TextProperty);
            }
        }
    }

    private void Online_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = !_library.OnlineEnabled;
        if (enabled && _library.TranslateWithOpenAi && !_library.HasAiApiKey)
        {
            SetStatus("请先在设置中填写 OpenAI API Key，或取消勾选 GPT 联网翻译并保存。");
            return;
        }
        string notice = _library.TranslateWithOpenAi
            ? "联网翻译、写作预览会把待处理的原文或 OCR 识别结果发给 OpenAI，使用你的 API 额度，可能产生费用。不会回退到 MyMemory。请勿提交敏感内容。继续启用？"
            : "联网翻译会把待译文字（包括 OCR 识别结果）发给 MyMemory。提交的片段可能被长期保存，也可能由外部翻译合作方处理。\n\n写作预览会把选区发给已配置的 AI 服务，未配置时使用 MyMemory。请勿提交敏感内容。继续启用？";
        if (enabled && System.Windows.MessageBox.Show(this,
                notice,
                "启用联网翻译", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (!TryUpdateLibrary(() => _library.SetOnline(enabled))) return;
        if (enabled) _ = _translator.PrepareConnectionAsync();
        else
        {
            _pending?.Cancel();
            OnlineDisabled?.Invoke();
        }
        SetStatus(enabled ? "联网翻译已启用" : "联网翻译已停用");
    }

    private FamiliarCountConverter Counts => (FamiliarCountConverter)FindResource("FamiliarCount");

    public void RefreshLibrary()
    {
        OnlineState.Text = _library.OnlineEnabled ? (_library.TranslateWithOpenAi ? "GPT 翻译" : "联网翻译") : "离线查词";
        OnlineDot.Fill = (System.Windows.Media.Brush)FindResource(_library.OnlineEnabled ? "OnlineGreen" : "OfflineDot");
        OnlineDot.Stroke = OnlineDot.Fill;
        string networkHint = (_library.OnlineEnabled
            ? $"允许使用{_library.TranslationService} 翻译。点击切回离线查词。"
            : $"查词仅使用本地词典。点击启用{_library.TranslationService} 翻译。") +
            "\nAI 边注与追问独立于此开关，点击后会向已配置的服务发送内容。";
        AutomationProperties.SetName(OnlineButton, networkHint);
        OnlineButton.ToolTip = networkHint;
        RefreshFavoritesList();
        RefreshHistory();
        RefreshHomeFootprints();
        ClearHistoryButton.IsEnabled = _library.History.Count > 0;
        ExportFavoritesButton.IsEnabled = _library.Favorites.Count > 0;
        ExportMarkdownButton.IsEnabled = _library.Favorites.Count > 0;
        SettingsExportButton.IsEnabled = ExportFavoritesButton.IsEnabled;
        ExportFavoritesButton.Content = $"导出 Anki TSV · 全部 {_library.Favorites.Count} 条";
        RecordHistoryBox.IsChecked = _library.RecordHistory;
        PinWindowBox.IsChecked = _library.PinWindow;
        JoinLinesBox.IsChecked = _library.JoinWrappedLines;
        TripleSpaceBox.IsChecked = _library.TripleSpaceRewrite;
    }

    private void Favorite_SearchChanged(object sender, RoutedEventArgs e)
    {
        if (FavoriteSearchClearBtn is not null)
            FavoriteSearchClearBtn.Visibility = string.IsNullOrEmpty(FavoriteSearch.Text) ? Visibility.Collapsed : Visibility.Visible;
        RefreshFavoritesList();
    }

    internal KnowledgeCategory ActiveKnowledgeCategory => _kbCategory;
    internal bool IsCardViewMode => _isCardView;

    internal void SetKnowledgeCategory(KnowledgeCategory category)
    {
        _kbCategory = category;
        StyleKbFilterButton(FilterAllBtn, category == KnowledgeCategory.All);
        StyleKbFilterButton(FilterWordBtn, category == KnowledgeCategory.Word);
        StyleKbFilterButton(FilterPhraseBtn, category == KnowledgeCategory.Phrase);
        StyleKbFilterButton(FilterSentenceBtn, category == KnowledgeCategory.Sentence);
        StyleKbFilterButton(FilterNoteBtn, category == KnowledgeCategory.HasNote);
        RefreshFavoritesList();
    }

    private void StyleKbFilterButton(System.Windows.Controls.Button? btn, bool active)
    {
        if (btn is null) return;
        if (active)
        {
            btn.Foreground = (System.Windows.Media.Brush)FindResource("HeadingInk");
            btn.FontWeight = FontWeights.SemiBold;
            btn.BorderBrush = (System.Windows.Media.Brush)FindResource("HeadingInk");
        }
        else
        {
            btn.Foreground = (System.Windows.Media.Brush)FindResource("MutedInk");
            btn.FontWeight = FontWeights.Normal;
            btn.BorderBrush = System.Windows.Media.Brushes.Transparent;
        }
    }

    private void KbFilter_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string tag && Enum.TryParse<KnowledgeCategory>(tag, out var cat))
            SetKnowledgeCategory(cat);
    }

    private void FavoriteSearchClear_Click(object sender, RoutedEventArgs e)
    {
        FavoriteSearch.Text = "";
        FavoriteSearch.Focus();
    }

    internal void ResetKbFilters()
    {
        FavoriteSearch.Text = "";
        SetKnowledgeCategory(KnowledgeCategory.All);
    }

    private void ResetKbFilters_Click(object sender, RoutedEventArgs e) => ResetKbFilters();

    private void GoToWorkbench_Click(object sender, RoutedEventArgs e)
    {
        Tabs.SelectedItem = TranslateTab;
        SourceText.Focus();
    }

    private static bool MatchesLibraryQuery(LibraryEntry entry, string query)
    {
        bool Contains(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        if (query.Length == 0 || Contains(entry.Original) || Contains(entry.Translation) ||
            Contains(entry.Context) || Contains(entry.UserNote)) return true;

        // A preferred gloss can be shorter than the dictionary article stored with the entry.
        if (entry.Word is not { } word) return false;
        if (Contains(word.Headword) || Contains(word.Origin?.Lemma) || Contains(word.PreferredGloss)) return true;
        foreach (var sense in word.Senses)
            if (Contains(sense.Definition) || Contains(sense.Subject)) return true;
        return false;
    }

    private void RefreshFavoritesList()
    {
        if (FavoritesList is null || KbContentGrid is null) return;
        string query = FavoriteSearch.Text.Trim();
        var previous = FavoritesList.SelectedItem as LibraryEntry;
        Counts.Refresh(_library);
        var all = _library.Favorites;

        var matching = all.Where(item =>
            PopupContentClassifier.MatchesCategory(item, _kbCategory) && MatchesLibraryQuery(item, query)).ToArray();

        FavoritesList.ItemsSource = matching;

        bool hasAnySaved = all.Count > 0;
        bool isFiltered = query.Length > 0 || _kbCategory != KnowledgeCategory.All;
        if (KbMatchCountText is not null)
        {
            KbMatchCountText.Text = !hasAnySaved ? "共 0 条"
                : isFiltered ? $"匹配 {matching.Length} / {all.Count} 条"
                : $"共 {all.Count} 条";
        }

        if (!hasAnySaved)
        {
            KbContentGrid.Visibility = Visibility.Collapsed;
            KbEmptyState.Visibility = Visibility.Visible;
            KbNoMatchState.Visibility = Visibility.Collapsed;
            CloseInspector();
            return;
        }

        if (matching.Length == 0)
        {
            KbContentGrid.Visibility = Visibility.Collapsed;
            KbEmptyState.Visibility = Visibility.Collapsed;
            KbNoMatchState.Visibility = Visibility.Visible;
            CloseInspector();
            return;
        }

        KbContentGrid.Visibility = Visibility.Visible;
        KbEmptyState.Visibility = Visibility.Collapsed;
        KbNoMatchState.Visibility = Visibility.Collapsed;

        var target = previous is null ? matching[0] :
            matching.FirstOrDefault(i => i.Original == previous.Original && i.Translation == previous.Translation) ?? matching[0];
        FavoritesList.SelectedItem = target;
        if (!_isCardView) ShowInspector(target);
    }

    private void History_SearchChanged(object sender, RoutedEventArgs e) => RefreshHistory();

    private void RefreshHistory() =>
        UpdateList(HistoryList, HistorySearch, HistoryEmptyText, _library.History, "暂无翻译历史。", groupHistory: true);

    private static void UpdateList(System.Windows.Controls.ListBox? list, System.Windows.Controls.TextBox search,
        System.Windows.Controls.TextBlock empty, IReadOnlyList<LibraryEntry> entries, string emptyMessage, bool groupHistory = false)
    {
        if (list is null || empty is null) return;
        string query = search.Text.Trim();
        var previous = list.SelectedItem as LibraryEntry;
        var matching = query.Length == 0 ? entries : entries.Where(item => MatchesLibraryQuery(item, query)).ToArray();
        if (groupHistory)
        {
            var view = new ListCollectionView(matching.ToArray());
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LibraryEntry.SavedAt), HistoryDayGroup.Instance));
            list.ItemsSource = view;
        }
        else list.ItemsSource = matching;
        list.SelectedItem = previous;
        empty.Text = query.Length == 0 ? emptyMessage : "没有找到匹配的条目。";
    }

    private sealed class HistoryDayGroup : IValueConverter
    {
        public static HistoryDayGroup Instance { get; } = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var day = ((DateTimeOffset)value).LocalDateTime.Date;
            var today = DateTime.Today;
            return day >= today ? "今天" : day == today.AddDays(-1) ? "昨天" : "更早";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    public bool SetPinWindow(bool enabled)
    {
        if (!TryUpdateLibrary(() => _library.SetPinWindow(enabled))) return false;
        Topmost = enabled;
        PreferencesChanged?.Invoke();
        return true;
    }

    public bool SetRecordHistory(bool enabled)
    {
        if (!TryUpdateLibrary(() => _library.SetRecordHistory(enabled))) return false;
        PreferencesChanged?.Invoke();
        return true;
    }

    private bool TryUpdateLibrary(Action update)
    {
        try
        {
            update();
            RefreshLibrary();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus("本地记录未保存，请检查目录权限及记录文件。", transient: false);
            return false;
        }
    }

    private void RefreshHomeFootprints()
    {
        if (HonestExamplesSection is null || RealFootprintsSection is null) return;
        bool hasRealData = _library.History.Count > 0 || _library.Favorites.Count > 0;
        HonestExamplesSection.Visibility = hasRealData ? Visibility.Collapsed : Visibility.Visible;
        RealFootprintsSection.Visibility = hasRealData ? Visibility.Visible : Visibility.Collapsed;

        if (!hasRealData)
        {
            RecentHistoryBlock.Visibility = Visibility.Collapsed;
            RecentFavoritesBlock.Visibility = Visibility.Collapsed;
            return;
        }

        var recentHistory = _library.History.Take(3).ToArray();
        RecentHistoryItems.ItemsSource = recentHistory;
        RecentHistoryBlock.Visibility = recentHistory.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Prioritize favorites with UserNote, up to 3
        var recentFavs = _library.Favorites
            .OrderByDescending(f => !string.IsNullOrWhiteSpace(f.UserNote))
            .ThenByDescending(f => f.SavedAt)
            .Take(3)
            .ToArray();
        RecentFavoritesItems.ItemsSource = recentFavs;
        RecentFavoritesBlock.Visibility = recentFavs.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DisplayTranslation(LibraryEntry entry) => DisplayTranslationWithSource(entry, "本地记录");

    private void DisplayTranslationWithSource(LibraryEntry entry, string sourceLabel)
    {
        CancelMainAi();
        ResetCopyFeedback();
        TranslationText.Text = entry.Translation;
        _current = entry;
        UpdateFavorite();
        CopyButton.IsEnabled = true;

        bool isOcr = _isOcrResult && _ocrImage is not null;
        var mode = PopupContentClassifier.ClassifyWorkbench(entry.Original, entry.Word, isOcr);
        ActiveCanvasMode = mode;

        // Top retrieval bar sync
        ResultSearchBox.Text = entry.Original.ReplaceLineEndings(" ");
        ResultTitle.Text = sourceLabel;

        // Switch Home -> Dynamic Result Canvas
        WorkbenchHomeView.Visibility = Visibility.Collapsed;
        WorkbenchResultView.Visibility = Visibility.Visible;
        SingleColumnResultScroll.Visibility = Visibility.Collapsed;
        MainDefinitions.Visibility = Visibility.Collapsed;
        SentenceCanvasSection.Visibility = Visibility.Collapsed;
        LongSplitCanvas.Visibility = Visibility.Collapsed;
        OcrCanvas.Visibility = Visibility.Collapsed;

        var familiar = _library.GetFamiliarWordInfo(entry.Original);
        string? noteContext = entry.Context ?? familiar?.LastContext;
        _mainNote.Bind(mode is WorkbenchCanvasMode.LongParagraph or WorkbenchCanvasMode.Ocr ? null : entry);
        _longNote.Bind(mode == WorkbenchCanvasMode.LongParagraph ? entry : null);
        string existingNote = LongUserNoteBox.Text;
        MainNoteContextText.Text = noteContext ?? "";
        MainNoteContextQuote.Visibility = !string.IsNullOrWhiteSpace(noteContext) && mode is WorkbenchCanvasMode.Word or WorkbenchCanvasMode.Phrase
            ? Visibility.Visible : Visibility.Collapsed;

        // Reset on-demand AI side-note card (collapsed until user explicitly clicks)
        _mainAiSideNote = "";
        MainAiNoteText.Text = "";
        MainAiFollowUpInput.Text = "";
        MainAiFollowUpAnswer.Text = "";
        MainAiFollowUpPanel.Visibility = Visibility.Collapsed;
        MainAiNoteCard.Visibility = Visibility.Collapsed;
        MainAiTriggerButton.Visibility = Visibility.Visible;

        switch (mode)
        {
            case WorkbenchCanvasMode.Word:
            case WorkbenchCanvasMode.Phrase:
            {
                SingleColumnContainer.MaxWidth = 680;
                SingleColumnResultScroll.Visibility = Visibility.Visible;
                MainDefinitions.Visibility = Visibility.Visible;

                bool hasSenses = entry.Word is { Senses.Count: > 0 };
                MainHeadword.Text = entry.Word?.Headword ?? entry.Original.Trim();
                PhraseBadge.Visibility = mode == WorkbenchCanvasMode.Phrase ? Visibility.Visible : Visibility.Collapsed;

                UpdateMainCount(entry);

                if (hasSenses)
                {
                    SetSenses(MainSenses, MainMoreSenses, entry.Word);
                    MainSenses.Visibility = Visibility.Visible;
                    PhraseCoreTranslation.Visibility = Visibility.Collapsed;
                }
                else
                {
                    SetSenses(MainSenses, MainMoreSenses, null);
                    MainSenses.Visibility = Visibility.Collapsed;
                    PhraseCoreTranslation.Text = entry.Translation;
                    PhraseCoreTranslation.Visibility = Visibility.Visible;
                }
                break;
            }
            case WorkbenchCanvasMode.Sentence:
            {
                SingleColumnContainer.MaxWidth = 720;
                SingleColumnResultScroll.Visibility = Visibility.Visible;
                SentenceCanvasSection.Visibility = Visibility.Visible;

                SentenceTranslationText.Text = entry.Translation;
                SentenceOriginalText.Text = entry.Original.Trim();

                var chips = PopupContentClassifier.ExtractSentenceKeywords(entry.Original, _library.GlossaryDomain, 5);
                MainKeywordChips.ItemsSource = chips;
                MainKeywordSection.Visibility = chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                break;
            }
            case WorkbenchCanvasMode.LongParagraph:
            {
                LongSplitCanvas.Visibility = Visibility.Visible;
                LongSourceBox.Text = entry.Original;
                var info = PopupContentClassifier.Classify(entry.Original, null);
                LongWordCountLabel.Text = info.MetaBadge ?? $"{entry.Original.Length} 字";
                LongNotePanel.Visibility = existingNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                LongNoteToggleBtn.Content = existingNote.Length > 0 ? "✎ 收起我的眉批 ▴" : "✎ 展开我的眉批 ▾";
                break;
            }
            case WorkbenchCanvasMode.Ocr:
            {
                OcrCanvas.Visibility = Visibility.Visible;
                OcrPreviewImage.Source = _ocrImage;
                OcrSourceBox.Text = entry.Original;
                OcrTranslationText.Text = entry.Translation;
                MainStickyOcrButton.IsEnabled = _ocrImage is not null;
                break;
            }
        }

        if (entry.Word is { } word)
        {
            _phoneticVersion++;
            _english = word.Headword;
            SpeakButton.IsEnabled = true;
            PhoneticText.Text = word.ReadingLine;
            PhoneticText.ToolTip = word.OriginHint;
            MainHeadword.ToolTip = word.OriginHint;
            PhoneticText.Visibility = PhoneticText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else RefreshPronunciation(entry.Original);
        UpdateBottomStatusBarVisibility();
    }

    private async void RefreshPronunciation(string source)
    {
        string translated = TranslationText.Text.Trim();
        string english = EnglishPronunciation.HasEnglishText(source) ? source :
            EnglishPronunciation.HasEnglishText(translated) ? translated : "";
        PhoneticText.ToolTip = null;
        MainHeadword.ToolTip = null;
        int version = ++_phoneticVersion;
        _english = english;
        SpeakButton.IsEnabled = _english.Length > 0;
        PhoneticText.Text = "";
        if (_english.Length == 0) return;
        string? phonetic;
        try { phonetic = await Task.Run(() => EnglishPronunciation.FindPhonetic(english)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { phonetic = null; }
        if (version == _phoneticVersion)
        {
            PhoneticText.Text = phonetic ?? "";
            PhoneticText.Visibility = PhoneticText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Speak_Click(object sender, RoutedEventArgs e)
    {
        if (_english.Length > 0) SpeakEnglish(_english);
    }

    private void SpeakEnglish(string text)
    {
        try { _pronunciation.Speak(text); }
        catch (InvalidOperationException ex) { SetStatus(ex.Message); }
        catch (COMException) { SetStatus("英语发音暂不可用，请检查 Windows 语音和音频输出。"); }
    }

    private void UpdateMainCount(LibraryEntry entry)
    {
        Counts.Refresh(_library);
        int count = Counts.Count(entry.Original, entry.LookupCount);
        MainFamiliarText.Text = FamiliarCountConverter.Label(count);
        MainFamiliarBadge.Visibility = MainFamiliarText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MainFamiliarBadge.ToolTip = $"已遇见 {count} 次";
    }

    // Both article views start unabridged. Only an explicit collapse uses the popup's compact rules.
    private static void SetSenses(System.Windows.Controls.ItemsControl rows, System.Windows.Controls.Button toggle,
        EnglishWord? word, bool full = true)
    {
        toggle.Tag = word;
        toggle.Visibility = Visibility.Collapsed;
        rows.ItemsSource = word?.Senses;
        if (word is null) return;
        var compact = PopupContentClassifier.BuildWordSenses(word, null, null, expanded: false);
        if (compact.HiddenCount == 0) return;
        if (!full) rows.ItemsSource = compact.VisibleSenses;
        toggle.Content = full ? $"收起部分释义 ▴ · 共 {compact.TotalCount} 项" : $"展开全部 {compact.TotalCount} 项释义 ▾";
        toggle.Visibility = Visibility.Visible;
    }

    private void ToggleSenses_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: EnglishWord word } toggle) return;
        var rows = toggle == MainMoreSenses ? MainSenses : InspectorSenses;
        SetSenses(rows, toggle, word, full: rows.Items.Count < word.Senses.Count);
    }

    private void ResetTranslation()
    {
        if (_pending is not null && StatusText.Text is "正在翻译…" or "正在本地识别…") SetStatus("");
        _pending?.Cancel();
        CancelMainAi();
        if (TranslateButton is null) return;
        TranslationText.Text = "";
        MainDefinitions.Visibility = Visibility.Collapsed;
        SetSenses(MainSenses, MainMoreSenses, null);
        ResultTitle.Text = "本地词典";
        ResultHint.ClearValue(System.Windows.Controls.TextBlock.TextProperty);
        TranslateButton.IsEnabled = true;
        _mainNote.Bind(null);
        _longNote.Bind(null);
        _current = null;
        UpdateFavorite();
        ResetCopyFeedback();
        CopyButton.IsEnabled = false;
        _phoneticVersion++;
        _english = "";
        PhoneticText.Text = "";
        SpeakButton.IsEnabled = false;
        UpdateEmptyWorkbenchVisibility();
    }

    private void OpenEntry(LibraryEntry? entry)
    {
        if (entry is null) return;
        ForgetInputSelection();
        ClearOcr();
        ResetTranslation();
        _suppressSourceChanged = true;
        SourceText.Text = entry.Original;
        _suppressSourceChanged = false;
        RememberContext(entry.Original, entry.Context);
        DisplayTranslation(entry);
        Tabs.SelectedItem = TranslateTab;
        SetStatus($"保存于 {entry.SavedAt.LocalDateTime:g}", transient: false);
    }

    private void SourceSelection_Changed(object sender, RoutedEventArgs e) => UpdateInputHint();

    private void UpdateInputHint()
    {
        if (TranslateButton is null || ResultHint is null) return;
        bool selected = SourceText.SelectionLength > 0;
        TranslateButton.Content = selected ? "翻译选区" : "翻译";
        if (_current is null && _pending is not { IsCancellationRequested: false })
            ResultHint.Text = selected ? "仅翻译选区。查英文单词时，所在句会作为语境保留。" : "Ctrl+Enter 翻译全文 · Shift+Enter 换行";
    }

    private async void Translate_Click(object sender, RoutedEventArgs e)
    {
        await TranslateCurrentAsync(fromInput: true);
    }

    private void UpdateEmptyWorkbenchVisibility()
    {
        if (WorkbenchHomeView is null || WorkbenchResultView is null) return;
        if (_current is null)
        {
            ActiveCanvasMode = WorkbenchCanvasMode.Home;
            WorkbenchHomeView.Visibility = Visibility.Visible;
            WorkbenchResultView.Visibility = Visibility.Collapsed;
            ResultHint.Visibility = !string.IsNullOrWhiteSpace(SourceText.Text) ? Visibility.Visible : Visibility.Collapsed;
            UpdateInputHint();
            RefreshHomeFootprints();
        }
        else
        {
            WorkbenchHomeView.Visibility = Visibility.Collapsed;
            WorkbenchResultView.Visibility = Visibility.Visible;
            ResultHint.Visibility = Visibility.Collapsed;
        }
        UpdateBottomStatusBarVisibility();
    }

    private void ForgetInputSelection() => _inputSelection = null;

    private void ClearOcr()
    {
        if (!_isOcrResult && _ocrImage is null && _ocrRichResult is null) return;
        _isOcrResult = false;
        _ocrImage = null;
        _ocrRichResult = null;
        if (OcrPreviewImage is null) return;
        OcrPreviewImage.Source = null;
        OcrSourceBox.Clear();
        OcrTranslationText.Text = "";
        MainStickyOcrButton.IsEnabled = false;
    }

    private void BackToHome_Click(object sender, RoutedEventArgs e)
    {
        var selection = _inputSelection;
        ForgetInputSelection();
        ClearOcr();
        RememberContext("", null);
        _suppressSourceChanged = true;
        try { SourceText.Text = selection?.Text ?? ""; }
        finally { _suppressSourceChanged = false; }
        ResetTranslation();
        SourceText.Focus();
        if (selection is { } previous)
        {
            SourceText.Select(previous.Start, previous.Length);
            int line = SourceText.GetLineIndexFromCharacterIndex(previous.Start);
            if (line >= 0) SourceText.ScrollToLine(line);
        }
    }

    private async void SourceText_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        if (ctrl || (!shift && !SourceText.Text.Contains('\n')))
        {
            e.Handled = true;
            await TranslateCurrentAsync(fromInput: true);
        }
    }

    private async void ResultSearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        string q = ResultSearchBox.Text.Trim();
        if (q.Length == 0) return;
        e.Handled = true;
        ClearOcr();
        _suppressSourceChanged = true;
        RememberContext("", null);
        SourceText.Text = q;
        _suppressSourceChanged = false;
        await TranslateCurrentAsync();
    }

    private async void DemoSelectionCard_Click(object sender, RoutedEventArgs e) => await PreviewDemoAsync(isWord: true);

    private async void DemoSentenceCard_Click(object sender, RoutedEventArgs e) => await PreviewDemoAsync(isWord: false);

    private async Task PreviewDemoAsync(bool isWord)
    {
        const string sampleSrc = "The timber plinth calibrates the building to human scale along the lane.";
        const string sampleTrans = "木质基座沿巷道将建筑校准至亲切的人体尺度。";
        const string sampleNote = "建筑语境示例眉批：human scale 译作「人体尺度」，calibrates 强调精细调节。";
        string original = isWord ? "scale" : sampleSrc;
        ForgetInputSelection();
        ClearOcr();
        ResetTranslation();
        RememberContext(original, isWord ? sampleSrc : null);
        _suppressSourceChanged = true;
        try { SourceText.Text = original; }
        finally { _suppressSourceChanged = false; }

        LibraryEntry sampleEntry;
        if (isWord)
        {
            using var preview = new CancellationTokenSource();
            _pending = preview;
            try
            {
                var lookup = await _translator.LookupAsync(original, TranslationDirection.EnglishToChinese, online: false, preview.Token);
                if (preview.IsCancellationRequested) return;
                if (lookup.Translation is not { } result)
                {
                    SetStatus("本地词典示例暂不可用，请试试句子示例。");
                    return;
                }
                sampleEntry = new(original, result.Text, DateTimeOffset.Now, lookup.Word, sampleSrc);
            }
            catch (OperationCanceledException) when (preview.IsCancellationRequested) { return; }
            finally { if (ReferenceEquals(_pending, preview)) _pending = null; }
        }
        else sampleEntry = new(original, sampleTrans, DateTimeOffset.Now, UserNote: sampleNote);

        DisplayTranslationWithSource(sampleEntry, "示例");
        SetStatus("示例预览（未写入个人历史，可自由编辑体验）");
    }

    private void HomeFootprint_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LibraryEntry entry)
            OpenEntry(entry);
    }

    private void ViewAllFavorites_Click(object sender, RoutedEventArgs e) => Tabs.SelectedItem = FavoritesTab;

    private async void MainKeywordChip_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string word || word.Length == 0) return;
        string? ctx = _current?.Original;
        ClearOcr();
        _suppressSourceChanged = true;
        SourceText.Text = word;
        _suppressSourceChanged = false;
        RememberContext(word, ctx);
        await TranslateCurrentAsync();
    }

    private void MainSaveNote_Click(object sender, RoutedEventArgs e) => SaveWorkbenchNote(_mainNote);
    private void LongSaveNote_Click(object sender, RoutedEventArgs e) => SaveWorkbenchNote(_longNote);

    private void MainUserNoteBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            SaveWorkbenchNote(sender == LongUserNoteBox ? _longNote : _mainNote);
        }
    }

    private void SaveWorkbenchNote(NoteEditor editor)
    {
        if (_current is null || editor != WorkbenchNote) return;
        if (editor.Shown is { } d && (d.Pending || _library.Drafts.Conflict(d))) { ReviewDraft(d); return; }
        if (!editor.Save()) { SetStatus(_library.Drafts.Message, transient: false); return; }
        RefreshLibrary();
        SetStatus("已保存个人眉批");
    }

    private void UpdateDraftButton()
    {
        int count = _library.Drafts.Items.Count;
        DraftButton.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DraftButton.Content = _library.Drafts.Items.Any(x => x.WriteFailed) ? $"暂存失败 · {count}" :
            _library.Drafts.Items.Any(x => x.Pending) ? $"恢复草稿 · {count}" : $"眉批草稿 · {count}";
    }

    private void Drafts_Click(object sender, RoutedEventArgs e)
    {
        var first = _library.Drafts.Items.OrderByDescending(x => x.Pending).ThenByDescending(x => x.Edited).FirstOrDefault();
        if (first is not null) ReviewDraft(first);
    }

    private void ReviewDraft(NoteDraft d)
    {
        var view = new DraftReview(_library, d) { Owner = this };
        if (view.ShowDialog() == true && view.Restored is { } entry) OpenRestoredDraft(entry);
    }

    internal void OpenRestoredDraft(LibraryEntry entry)
    {
        OpenEntry(entry);
        if (ActiveCanvasMode == WorkbenchCanvasMode.LongParagraph && LongNotePanel.Visibility != Visibility.Visible)
            LongNoteToggle_Click(LongNoteToggleBtn, new RoutedEventArgs());
        var editor = ActiveCanvasMode == WorkbenchCanvasMode.LongParagraph ? LongUserNoteBox : MainUserNoteBox;
        editor.BringIntoView();
        editor.Focus();
        SetStatus("已恢复上次未保存的草稿，请核对后手动保存。");
    }

    private void LongNoteToggle_Click(object sender, RoutedEventArgs e)
    {
        bool open = LongNotePanel.Visibility != Visibility.Visible;
        LongNotePanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        LongNoteToggleBtn.Content = open ? "✎ 收起我的眉批 ▴" : "✎ 展开我的眉批 ▾";
    }

    private void LongCleanLines_Click(object sender, RoutedEventArgs e)
    {
        string cleaned = TextCleanup.JoinWrappedLines(LongSourceBox.Text);
        if (cleaned == LongSourceBox.Text) { SetStatus("未发现需要合并的断行"); return; }
        LongSourceBox.Text = cleaned;
        SetStatus("已整理段内换行");
    }

    private async void LongRetranslate_Click(object sender, RoutedEventArgs e)
    {
        ClearOcr();
        _suppressSourceChanged = true;
        SourceText.Text = LongSourceBox.Text;
        _suppressSourceChanged = false;
        await TranslateCurrentAsync();
    }

    private async void OcrRetranslate_Click(object sender, RoutedEventArgs e)
    {
        _isOcrResult = true;
        _suppressSourceChanged = true;
        SourceText.Text = OcrSourceBox.Text;
        _suppressSourceChanged = false;
        await TranslateCurrentAsync();
    }

    private void MainStickyOcr_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveCanvasMode != WorkbenchCanvasMode.Ocr || _ocrImage is null || _current is null) return;
        var rich = _ocrRichResult ?? new OcrRichResult(_current.Original, _ocrImage.PixelWidth, _ocrImage.PixelHeight, []);
        var sticky = new OcrStickyWindow(_ocrImage, rich, _current.Translation);
        sticky.Show();
    }

    private void CancelMainAi()
    {
        _aiPending?.Cancel();
        _aiPending = null;
    }

    private AiSideNoteClient GetOrCreateMainAiClient()
    {
        if (_aiClient is not null) return _aiClient;
        _aiHttp ??= AiSideNoteClient.CreateHttpClient();
        _aiClient = new AiSideNoteClient(_aiHttp);
        return _aiClient;
    }

    private async void MainAiGenerate_Click(object sender, RoutedEventArgs e) => await RunMainAiSideNoteAsync();
    private async void MainAiRegenerate_Click(object sender, RoutedEventArgs e) => await RunMainAiSideNoteAsync();

    private async Task RunMainAiSideNoteAsync()
    {
        if (_current is not { } entry) return;
        var config = _library.GetAiConfig();
        var glossary = GlossaryPresets.Find(config.GlossaryDomain);
        string modelTag = string.IsNullOrWhiteSpace(config.Model) ? glossary.DisplayName : $"{config.Model} · {glossary.DisplayName}";
        MainAiGlossaryBadge.Text = $"AI 语境边注 · {modelTag}";
        MainAiTriggerButton.Visibility = Visibility.Collapsed;
        MainAiNoteCard.Visibility = Visibility.Visible;

        if (!config.IsConfigured)
        {
            MainAiNoteText.Text = "未配置 AI 服务。前往「设置 → AI 语境边注」填入兼容接口后即可按需生成（API Key 使用 Windows DPAPI 加密存储）。";
            return;
        }

        CancelMainAi();
        using var cts = new CancellationTokenSource();
        _aiPending = cts;
        _mainAiSideNote = "";
        MainAiNoteText.Text = "正在生成语境边注…";
        try
        {
            var sb = new System.Text.StringBuilder();
            await foreach (var delta in GetOrCreateMainAiClient().StreamSideNoteAsync(
                config, entry.Original, entry.Context, entry.Translation, cts.Token))
            {
                if (cts.IsCancellationRequested) return;
                sb.Append(delta);
                _mainAiSideNote = sb.ToString();
                MainAiNoteText.Text = _mainAiSideNote;
            }
            if (!cts.IsCancellationRequested && sb.Length == 0) MainAiNoteText.Text = "AI 未返回内容，请点击「重新生成」。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            if (!cts.IsCancellationRequested) MainAiNoteText.Text = $"AI 边注请求失败：{ex.Message}";
        }
        finally { if (ReferenceEquals(_aiPending, cts)) _aiPending = null; }
    }

    private void MainAiToggleFollowUp_Click(object sender, RoutedEventArgs e)
    {
        bool open = MainAiFollowUpPanel.Visibility != Visibility.Visible;
        MainAiFollowUpPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) MainAiFollowUpInput.Focus();
    }

    private async void MainAiFollowUpInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendMainAiFollowUpAsync();
        }
    }

    private async void MainAiFollowUpSend_Click(object sender, RoutedEventArgs e) => await SendMainAiFollowUpAsync();

    private async Task SendMainAiFollowUpAsync()
    {
        string question = MainAiFollowUpInput.Text.Trim();
        if (question.Length == 0 || _current is not { } entry) return;
        var config = _library.GetAiConfig();
        if (!config.IsConfigured)
        {
            MainAiFollowUpAnswer.Text = "请先在设置页配置 AI 接口。";
            return;
        }
        CancelMainAi();
        using var cts = new CancellationTokenSource();
        _aiPending = cts;
        MainAiFollowUpAnswer.Text = "思考中…";
        try
        {
            var sb = new System.Text.StringBuilder();
            await foreach (var delta in GetOrCreateMainAiClient().StreamFollowUpAsync(
                config, entry.Original, entry.Translation, _mainAiSideNote, question, cts.Token))
            {
                if (cts.IsCancellationRequested) return;
                sb.Append(delta);
                MainAiFollowUpAnswer.Text = sb.ToString();
            }
            if (!cts.IsCancellationRequested && sb.Length == 0) MainAiFollowUpAnswer.Text = "AI 未返回回答。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            if (!cts.IsCancellationRequested) MainAiFollowUpAnswer.Text = $"追问失败：{ex.Message}";
        }
        finally { if (ReferenceEquals(_aiPending, cts)) _aiPending = null; }
    }

    private void SettingsNav_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private void SourceText_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSourceChanged) return;
        ForgetInputSelection();
        ClearOcr();
        if (_sourceContext is not null &&
            !string.Equals(_contextHeadword, EnglishLexicon.GetHeadword(SourceText.Text), StringComparison.OrdinalIgnoreCase))
            RememberContext("", null);
        ResetTranslation();
    }

    private void RememberContext(string original, string? context)
    {
        _sourceContext = context;
        _contextHeadword = context is null ? null : EnglishLexicon.GetHeadword(original);
    }
    private void Direction_Changed(object sender, RoutedEventArgs e) => ResetTranslation();
    private void OpenFavorite_Click(object sender, RoutedEventArgs e) =>
        OpenEntry((sender as FrameworkElement)?.DataContext as LibraryEntry ?? FavoritesList.SelectedItem as LibraryEntry);
    private void OpenHistory_Click(object sender, RoutedEventArgs e) => OpenEntry(HistoryList.SelectedItem as LibraryEntry);
    private void TranslateClipboard_Click(object sender, RoutedEventArgs e) => ClipboardTranslationRequested?.Invoke();
    private void RegionCapture_Click(object sender, RoutedEventArgs e) => RegionCaptureRequested?.Invoke();
    private void EditSelectionHotkey_Click(object sender, RoutedEventArgs e) => EditSelectionHotkeyRequested?.Invoke();
    private void EditCaptureHotkey_Click(object sender, RoutedEventArgs e) => EditCaptureHotkeyRequested?.Invoke();
    private void EditRewriteHotkey_Click(object sender, RoutedEventArgs e) => EditRewriteHotkeyRequested?.Invoke();
    private void TripleSpaceSetting_Click(object sender, RoutedEventArgs e)
    {
        if (!TryUpdateLibrary(() => _library.SetTripleSpaceRewrite(TripleSpaceBox.IsChecked == true)))
            TripleSpaceBox.IsChecked = _library.TripleSpaceRewrite;
        else PreferencesChanged?.Invoke();
    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OpenListedEntry_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not System.Windows.Controls.ListBox list) return;
        OpenEntry(list.SelectedItem as LibraryEntry);
        e.Handled = true;
    }

    private void PinSetting_Click(object sender, RoutedEventArgs e)
    {
        if (!SetPinWindow(PinWindowBox.IsChecked == true)) PinWindowBox.IsChecked = _library.PinWindow;
    }

    private void HistorySetting_Click(object sender, RoutedEventArgs e)
    {
        if (!SetRecordHistory(RecordHistoryBox.IsChecked == true)) RecordHistoryBox.IsChecked = _library.RecordHistory;
    }

    private void JoinLinesSetting_Click(object sender, RoutedEventArgs e)
    {
        if (!TryUpdateLibrary(() => _library.SetJoinWrappedLines(JoinLinesBox.IsChecked == true)))
            JoinLinesBox.IsChecked = _library.JoinWrappedLines;
    }

    private sealed record OcrOption(string Tag, string Name)
    {
        public override string ToString() => Name;
    }

    private void Tabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (e.Source != Tabs) return;
        SetStatus("", transient: false);
        if (ActiveSectionTitle is not null)
        {
            ActiveSectionTitle.Text = Tabs.SelectedItem == FavoritesTab ? "边注知识库"
                : Tabs.SelectedItem == HistoryTab ? "历史"
                : Tabs.SelectedItem == SettingsTab ? "设置"
                : "工作台";
        }
        UpdateBottomStatusBarVisibility();
        if (SettingsTab?.IsSelected != true || OcrLanguageBox?.ItemsSource is not null) return;
        var options = new List<OcrOption> { new("", "按原文方向") };
        try
        {
            options.AddRange(ImageOcr.InstalledLanguages().Select(language => new OcrOption(language.LanguageTag, language.NativeName)));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            SetStatus("暂时无法读取 Windows OCR 语言。");
        }
        _loadingOcrOptions = true;
        OcrLanguageBox!.ItemsSource = options;
        OcrLanguageBox.SelectedValue = _library.OcrLanguage ?? "";
        if (OcrLanguageBox.SelectedIndex < 0) OcrLanguageBox.SelectedIndex = 0;
        _loadingOcrOptions = false;
    }

    private void OcrLanguage_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loadingOcrOptions || OcrLanguageBox?.SelectedItem is not OcrOption option) return;
        if (!TryUpdateLibrary(() => _library.SetOcrLanguage(option.Tag.Length == 0 ? null : option.Tag)))
        {
            _loadingOcrOptions = true;
            OcrLanguageBox.SelectedValue = _library.OcrLanguage ?? "";
            _loadingOcrOptions = false;
        }
    }

    internal static bool ConfirmNoteLoss(Window? owner, bool inHistory)
    {
        string warning = inHistory
            ? "取消收藏后，这条眉批只保留在最近 100 条历史中。清空历史或记录过期后，眉批也会丢失。仍要取消收藏吗？"
            : "取消收藏会一并删除这条个人眉批，且无法撤销。仍要取消收藏吗？";
        return System.Windows.MessageBox.Show(owner, warning, "取消收藏", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private bool TryRemoveFavorite(LibraryEntry entry)
    {
        bool removed = false;
        return TryUpdateLibrary(() => removed = _library.RemoveFavorite(entry,
            inHistory => ConfirmNoteLoss(this, inHistory))) && removed;
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { } entry) return;
        if (_library.IsFavorite(entry))
        {
            if (TryRemoveFavorite(entry))
                SetStatus("已取消收藏");
        }
        else if (TryUpdateLibrary(() => _library.AddFavorite(entry with { SavedAt = DateTimeOffset.Now })))
        {
            SetStatus("已收藏到生词本");
        }
    }

    private void UpdateFavorite()
    {
        bool saved = _current is { } entry && _library.IsFavorite(entry);
        FavoriteButton.IsEnabled = _current is not null;
        FavoriteLabel.Text = saved ? "已收藏" : "收藏";
        if (saved)
        {
            var brass = (System.Windows.Media.Brush)FindResource("Brass");
            MainStarIcon.Stroke = brass;
            MainStarIcon.Fill = brass;
            FavoriteButton.ToolTip = "点击取消收藏";
        }
        else
        {
            MainStarIcon.ClearValue(System.Windows.Shapes.Shape.StrokeProperty);
            MainStarIcon.Fill = System.Windows.Media.Brushes.Transparent;
            FavoriteButton.ToolTip = "收藏到生词本";
        }
    }

    private void GlossaryDomain_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loadingAiOptions || GlossaryDomainBox?.SelectedItem is not GlossaryPreset preset) return;
        if (TryUpdateLibrary(() => _library.SetGlossaryDomain(preset.Id)))
            SetStatus($"术语表已切换为「{preset.DisplayName}」");
    }

    private void UseOpenAi_Click(object sender, RoutedEventArgs e)
    {
        AiBaseUrlBox.Text = AiConfig.OpenAiBaseUrl;
        AiModelBox.Text = AiConfig.DefaultOpenAiModel;
        OpenAiTranslationBox.IsChecked = true;
        AiApiKeyBox.Focus();
        SetStatus("请输入个人 OpenAI API Key 并保存。启用联网翻译后才会使用 GPT 翻译。");
    }

    private void AiEndpoint_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loadingAiOptions || AiApiKeyBox is null) return;
        AiApiKeyBox.Clear();
        if (!AiConfig.IsOfficial(AiBaseUrlBox.Text)) OpenAiTranslationBox.IsChecked = false;
    }

    private void StopPreviousService()
    {
        _pending?.Cancel();
        _aiPending?.Cancel();
        OnlineDisabled?.Invoke();
        UpdateAiKeyStatus();
        RefreshLibrary();
    }

    private void SaveAiSettings_Click(object sender, RoutedEventArgs e)
    {
        string baseUrl = AiBaseUrlBox.Text.Trim();
        string model = AiModelBox.Text.Trim();
        string newKey = AiApiKeyBox.Password.Trim();
        try
        {
            _library.SetAiSettings(baseUrl, model, newKey, OpenAiTranslationBox.IsChecked == true);
        }
        catch (InvalidOperationException ex) { SetStatus(ex.Message); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("AI 配置未保存，请检查本地记录权限。");
            return;
        }
        AiApiKeyBox.Password = "";
        StopPreviousService();
        SetStatus(_library.OnlineEnabled ? "AI 配置已保存。" : $"配置已保存。需要联网翻译时，请点击「离线查词」启用 {_library.TranslationService}。");
    }

    private void ClearAiKey_Click(object sender, RoutedEventArgs e)
    {
        if (TryUpdateLibrary(_library.ClearAiKey))
        {
            AiApiKeyBox.Password = "";
            StopPreviousService();
            SetStatus("已清除 API Key，未保存其他设置");
        }
    }

    private void ViewLicenses_Click(object sender, RoutedEventArgs e)
    {
        var viewer = new Window
        {
            Icon = App.WindowIcon,
            Owner = this,
            Title = "关于阅读工作台与开源许可",
            Width = 540,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("Shell"),
            Foreground = (System.Windows.Media.Brush)FindResource("Ink"),
            FontFamily = (System.Windows.Media.FontFamily)FindResource("InterfaceFont")
        };
        var box = new System.Windows.Controls.TextBox
        {
            Text = EmbeddedLicenses.FormatBundle(),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            Margin = new Thickness(14),
            Padding = new Thickness(12),
            Background = (System.Windows.Media.Brush)FindResource("Paper"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
            BorderThickness = new Thickness(1)
        };
        viewer.Content = box;
        viewer.ShowDialog();
    }

    private readonly DispatcherTimer _copyFeedback = new() { Interval = TimeSpan.FromSeconds(1.2) };

    private void ResetCopyFeedback()
    {
        _copyFeedback.Stop();
        CopyButton.Content = "复制";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_current is { } entry) CopyTranslation(entry, showFeedback: true);
    }

    private void CopyTranslation(LibraryEntry entry, bool showFeedback = false)
    {
        try
        {
            System.Windows.Clipboard.SetText(entry.Translation);
            if (showFeedback)
            {
                _copyFeedback.Stop();
                CopyButton.Content = "已复制 ✓";
                _copyFeedback.Start();
            }
            SetStatus("译文已复制");
        }
        catch (ExternalException)
        {
            SetStatus("剪贴板暂不可用，请重试。");
        }
    }

    private void HistoryCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryEntry entry }) CopyTranslation(entry);
    }

    private void HistoryFill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryEntry entry }) OpenEntry(entry);
    }

    private void HistoryFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LibraryEntry entry }) return;
        if (_library.IsFavorite(entry)) SetStatus("这条译文已收藏");
        else if (TryUpdateLibrary(() => _library.AddFavorite(entry with { SavedAt = DateTimeOffset.Now })))
            SetStatus("已收藏到生词本");
    }

    private void VocabularySpeak_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LibraryEntry { Word.Headword: var word } })
            SpeakEnglish(word);
    }

    private void RemoveFavorite_Click(object sender, RoutedEventArgs e)
    {
        var entry = (sender as FrameworkElement)?.DataContext as LibraryEntry ?? FavoritesList.SelectedItem as LibraryEntry;
        if (entry is not null && TryRemoveFavorite(entry))
            SetStatus("已取消收藏");
    }

    private void ExportFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (_library.Favorites.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "生词本.tsv",
            DefaultExt = ".tsv",
            Filter = "Anki TSV|*.tsv",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        ExportFavoritesTo(dialog.FileName);
    }

    private void ExportFavoritesTo(string filename)
    {
        try
        {
            VocabularyExport.SaveAnkiTsv(filename, _library.Favorites);
            SetStatus($"已导出 {_library.Favorites.Count} 条收藏");
            _exportFolder = Path.GetDirectoryName(filename);
            Tabs.SelectedItem = FavoritesTab;
            ExportNoticeText.Text = $"已导出全部 {_library.Favorites.Count} 条收藏";
            ExportNotice.Visibility = Visibility.Visible;
            _exportNoticeTimer.Stop();
            _exportNoticeTimer.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("导出失败。请检查文件是否被占用，或换一个可写入的目录。");
        }
    }

    private void OpenExportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_exportFolder is not { } folder) return;
        try { using var process = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetStatus("无法打开导出目录。");
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_library.History.Count == 0) return;
        HistoryNoteWarning.Visibility = _library.HistoryHasUncollectedNotes() ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryConfirm.IsOpen = true;
    }

    private void CancelClearHistory_Click(object sender, RoutedEventArgs e) => ClearHistoryConfirm.IsOpen = false;

    private void ConfirmClearHistory_Click(object sender, RoutedEventArgs e)
    {
        ClearHistoryConfirm.IsOpen = false;
        if (_library.History.Count > 0 && TryUpdateLibrary(_library.ClearHistory))
            SetStatus("已清空历史");
    }

    private void CleanText_Click(object sender, RoutedEventArgs e)
    {
        SourceText.Text = TextCleanup.JoinWrappedLines(SourceText.Text).ReplaceLineEndings();
        SetStatus("已合并段内换行");
    }

    public void CloseForExit()
    {
        _library.FavoritesChanged -= OnFavoritesChangedExternal;
        _exportNoticeTimer.Stop();
        _statusClearTimer.Stop();
        FlushInspector();
        _library.Drafts.Flush();
        _library.Drafts.Changed -= UpdateDraftButton;
        _mainNote.Dispose();
        _longNote.Dispose();
        _inspectorNote.Dispose();
        _inspectorCopyFeedback.Stop();
        _aiPending?.Cancel();
        _aiHttp?.Dispose();
        _allowClose = true;
        _pending?.Cancel();
        _phoneticVersion++;
        _pronunciation.Dispose();
        Close();
    }

    // --- Side-Note Knowledge Base (默认列表+详情 + 可选卡片视图 + 实时眉批 + Markdown 导出) ---
    public void SetFavoritesViewMode(bool cardView)
    {
        _isCardView = cardView;
        FavoritesList.ItemTemplate = (DataTemplate)FindResource(cardView ? "VocabularyCardTemplate" : "KbListRowTemplate");
        FavoritesList.ItemsPanel = (System.Windows.Controls.ItemsPanelTemplate)FindResource(cardView ? "CardGridPanel" : "DirectoryStackPanel");
        if (cardView)
        {
            FavoritesList.ItemContainerStyle = (Style)FindResource("CardListItemStyle");
            FavoritesList.Padding = new Thickness(20, 14, 10, 14);
            KbListColumn.Width = new GridLength(1, GridUnitType.Star);
            KbListColumn.MinWidth = 0;
            KbDetailColumn.Width = new GridLength(0);
            NoteInspectorPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            FavoritesList.ItemContainerStyle = (Style)FindResource("KbListItemStyle");
            FavoritesList.Padding = new Thickness(0);
            KbListColumn.Width = new GridLength(36, GridUnitType.Star);
            KbListColumn.MinWidth = 260;
            KbDetailColumn.Width = new GridLength(64, GridUnitType.Star);
            if (FavoritesList.SelectedItem is LibraryEntry selected) ShowInspector(selected);
            else if (FavoritesList.Items.Count > 0 && FavoritesList.Items[0] is LibraryEntry first)
            {
                FavoritesList.SelectedItem = first;
                ShowInspector(first);
            }
        }
        StyleViewButton(ViewCardBtn, cardView);
        StyleViewButton(ViewListBtn, !cardView);
    }

    private void StyleViewButton(System.Windows.Controls.Button btn, bool active)
    {
        if (active)
        {
            btn.Background = System.Windows.Media.Brushes.White;
            btn.BorderBrush = (System.Windows.Media.Brush)FindResource("SegmentActiveBorder");
            btn.Foreground = (System.Windows.Media.Brush)FindResource("HeadingInk");
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = System.Windows.Media.Brushes.Transparent;
            btn.BorderBrush = System.Windows.Media.Brushes.Transparent;
            btn.Foreground = (System.Windows.Media.Brush)FindResource("MutedInk");
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void ViewCard_Click(object sender, RoutedEventArgs e) => SetFavoritesViewMode(cardView: true);
    private void ViewList_Click(object sender, RoutedEventArgs e) => SetFavoritesViewMode(cardView: false);

    private void FavoritesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_isCardView && FavoritesList.SelectedItem is LibraryEntry entry) ShowInspector(entry);
    }

    internal void ShowInspector(LibraryEntry entry)
    {
        if (_noteSaveTimer.IsEnabled && _inspectedEntry is { } previous)
        {
            FlushInspector();
            if (previous.Original == entry.Original && previous.Translation == entry.Translation)
                entry = _inspectedEntry ?? entry;
        }
        _loadingInspector = true;
        _inspectedEntry = entry;

        var mode = PopupContentClassifier.ClassifyWorkbench(entry.Original, entry.Word, isOcr: false);
        bool hasDictSenses = entry.Word is { Senses.Count: > 0 };

        bool shortTitle = hasDictSenses || mode is WorkbenchCanvasMode.Word or WorkbenchCanvasMode.Phrase;
        System.Windows.Controls.DockPanel.SetDock(InspectorActions, shortTitle
            ? System.Windows.Controls.Dock.Right : System.Windows.Controls.Dock.Top);
        InspectorActions.Margin = shortTitle ? new Thickness(16, 0, 0, 0) : new Thickness(0, 0, 0, 8);
        InspectorTitleScroll.ScrollToTop();
        if (shortTitle)
        {
            InspectorHeadword.Text = entry.Word?.Headword ?? entry.Original.ReplaceLineEndings(" ");
            InspectorHeadword.FontSize = 22;
            InspectorHeadword.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            InspectorHeadword.Text = entry.Translation.ReplaceLineEndings(" ");
            InspectorHeadword.FontSize = 17;
            InspectorHeadword.FontWeight = FontWeights.Medium;
        }

        string? spoken = entry.Word?.Headword ?? (EnglishPronunciation.HasEnglishText(entry.Original) ? entry.Original : null);
        InspectorSpeakBtn.Visibility = spoken is not null ? Visibility.Visible : Visibility.Collapsed;
        InspectorSpeakBtn.Tag = spoken;

        InspectorIpa.Text = entry.Word?.ReadingLine ?? "";
        InspectorIpa.ToolTip = entry.Word?.OriginHint;
        InspectorIpa.Visibility = InspectorIpa.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        Counts.Refresh(_library);
        InspectorCount.Text = FamiliarCountConverter.Label(Counts.Count(entry.Original, entry.LookupCount));
        InspectorCountBadge.Visibility = InspectorCount.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        string catName = PopupContentClassifier.CategoryDisplayName(entry);
        InspectorMetaText.Text = $"{catName} · 保存于 {entry.SavedAt.LocalDateTime:MM/dd HH:mm}";

        if (hasDictSenses)
        {
            SetSenses(InspectorSenses, InspectorMoreSenses, entry.Word);
            InspectorSenses.Visibility = Visibility.Visible;
            InspectorMeaning.Visibility = Visibility.Collapsed;
            InspectorOriginalQuoteBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            SetSenses(InspectorSenses, InspectorMoreSenses, null);
            InspectorSenses.Visibility = Visibility.Collapsed;
            if (mode is WorkbenchCanvasMode.Word or WorkbenchCanvasMode.Phrase)
            {
                InspectorMeaning.Text = CleanSenseConverter.Format(entry.Translation);
                InspectorMeaning.Visibility = Visibility.Visible;
                InspectorOriginalQuoteBox.Visibility = Visibility.Collapsed;
            }
            else
            {
                InspectorMeaning.Visibility = Visibility.Collapsed;
                InspectorOriginalQuote.Text = entry.Original.Trim();
                InspectorOriginalQuoteBox.Visibility = Visibility.Visible;
            }
        }

        bool hasCtx = !string.IsNullOrWhiteSpace(entry.Context);
        InspectorContextBox.Visibility = hasCtx ? Visibility.Visible : Visibility.Collapsed;
        InspectorContext.Text = entry.Context ?? "";

        _inspectorNote.Bind(entry);
        InspectorCopyBtn.Content = "复制";
        NoteInspectorPanel.Visibility = Visibility.Visible;
        _loadingInspector = false;
    }

    private void InspectorSpeak_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorSpeakBtn.Tag is string text && text.Length > 0) SpeakEnglish(text);
    }

    private void InspectorCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedEntry is not { } entry) return;
        try
        {
            System.Windows.Clipboard.SetText(entry.Translation);
            InspectorCopyBtn.Content = "已复制 ✓";
            _inspectorCopyFeedback.Stop();
            _inspectorCopyFeedback.Start();
        }
        catch (ExternalException) { SetStatus("剪贴板暂不可用，请重试。"); }
    }

    private void InspectorNoteBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            _noteSaveTimer.Stop();
            SaveInspectorNote();
        }
    }

    private void CloseInspector()
    {
        FlushInspector();
        _inspectorNote.Bind(null);
        _inspectedEntry = null;
        NoteInspectorPanel.Visibility = Visibility.Collapsed;
    }

    private void CloseInspector_Click(object sender, RoutedEventArgs e) => CloseInspector();

    private void ScheduleInspectorSave(NoteDraft? d)
    {
        _noteSaveTimer.Stop();
        // Restored text and edits originating on another surface require an explicit save.
        _scheduledNote = d is { Pending: false, ManualOnly: false } ? d : null;
        if (_scheduledNote is not null) _noteSaveTimer.Start();
    }

    private void InspectorNote_LostFocus(object sender, RoutedEventArgs e) => FlushInspector();

    internal void FlushInspector()
    {
        _noteSaveTimer.Stop();
        var expected = _scheduledNote;
        _scheduledNote = null;
        if (expected is { ManualOnly: false } && ReferenceEquals(expected, _inspectorNote.Shown)
            && !_library.Drafts.Saving && !_library.Drafts.Conflict(expected))
            SaveInspectorNote();
    }

    internal void SaveInspectorNote()
    {
        _noteSaveTimer.Stop();
        _scheduledNote = null;
        if (_inspectedEntry is not { } entry || _inspectorNote.Shown is not { } draft) return;
        if (draft.Pending || _library.Drafts.Conflict(draft)) { ReviewDraft(draft); return; }
        _loadingInspector = true;
        try
        {
            if (!_inspectorNote.Save(saveIfMissing: false)) { SetStatus(_library.Drafts.Message, transient: false); return; }
            _inspectedEntry = entry with { UserNote = _library.SavedNote(entry.Original) };
            InspectorSaveState.Text = "已保存";
        }
        finally { _loadingInspector = false; }
        if (!_allowClose)
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_allowClose && !_noteSaveTimer.IsEnabled && !InspectorNoteBox.IsKeyboardFocusWithin)
                    RefreshLibrary();
            }, DispatcherPriority.Background);
    }

    private void OpenSelectedFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedEntry is { } entry) OpenEntry(entry);
    }

    private void RemoveSelectedFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedEntry is not { } entry) return;
        if (TryRemoveFavorite(entry))
        {
            CloseInspector();
            SetStatus("已取消收藏");
        }
    }

    private void ExportMarkdown_Click(object sender, RoutedEventArgs e)
    {
        if (_library.Favorites.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "阅读工作台边注集.md",
            DefaultExt = ".md",
            Filter = "Markdown 文档|*.md",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        ExportMarkdownTo(dialog.FileName);
    }

    internal void ExportMarkdownTo(string filename)
    {
        try
        {
            Counts.Refresh(_library);
            VocabularyExport.SaveMarkdown(filename, _library.Favorites.Select(entry => entry with
            {
                LookupCount = Counts.Count(entry.Original, entry.LookupCount)
            }));
            SetStatus($"已导出 {_library.Favorites.Count} 条 Markdown 边注");
            _exportFolder = Path.GetDirectoryName(filename);
            Tabs.SelectedItem = FavoritesTab;
            ExportNoticeText.Text = $"已导出 Markdown 边注集（全部 {_library.Favorites.Count} 条）";
            ExportNotice.Visibility = Visibility.Visible;
            _exportNoticeTimer.Stop();
            _exportNoticeTimer.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("导出 Markdown 失败，请检查文件是否被占用。");
        }
    }

    // --- Ctrl+K Command Palette (极速命令面板) ---
    public bool IsPaletteOpen => CommandPaletteOverlay.Visibility == Visibility.Visible;

    private IReadOnlyList<PaletteCommand> BuildPaletteCommands() =>
    [
        new("glossary.general", "切换领域术语表：通用", "术语", "ty tongyong general 通用 术语", "", () => SwitchGlossaryFromPalette(GlossaryPresets.GeneralId)),
        new("glossary.arch", "切换领域术语表：建筑与空间", "术语", "jz jzkj jianzhu architecture 建筑 空间 术语", "", () => SwitchGlossaryFromPalette(GlossaryPresets.ArchitectureId)),
        new("glossary.csai", "切换领域术语表：计算机与 AI", "术语", "jsj ai cs computer 计算机 术语", "", () => SwitchGlossaryFromPalette(GlossaryPresets.CsAiId)),
        new("toggle.online", _library.OnlineEnabled ? "切换为离线查词（停用联网翻译）" : $"启用联网翻译（{_library.TranslationService}）", "网络", "lw lx lianwang lixian online offline 联网 离线 gpt", "", () => Online_Click(OnlineButton, new RoutedEventArgs())),
        new("action.ocr", "立即启动区域截图 OCR", "动作", "jt ocr jietu screenshot 截图 识别", CaptureHotkeyButton.Content as string ?? "", () => RegionCaptureRequested?.Invoke()),
        new("action.clipboard", "翻译剪贴板已复制文本", "动作", "jtb fy clipboard 剪贴板 复制 翻译", "", () => ClipboardTranslationRequested?.Invoke()),
        new("toggle.pin", _library.PinWindow ? "取消主窗口置顶" : "开启主窗口置顶", "窗口", "zd zhiding pin topmost 置顶", "", () => { SetPinWindow(!_library.PinWindow); SetStatus(_library.PinWindow ? "主窗口已置顶" : "已取消主窗口置顶"); }),
        new("export.md", "导出 Markdown 边注集", "导出", "dc md markdown 导出 边注", "", () => ExportMarkdown_Click(ExportMarkdownButton, new RoutedEventArgs())),
        new("export.anki", "导出 Anki TSV 词表", "导出", "dc anki tsv 导出 生词本", "", () => ExportFavorites_Click(ExportFavoritesButton, new RoutedEventArgs())),
        new("nav.translate", "打开工作台", "导航", "fy fanyi translate 翻译", "", () => Tabs.SelectedItem = TranslateTab),
        new("nav.notes", "打开边注知识库", "导航", "bz scb bianzhu notes vocabulary 边注 生词本", "", () => Tabs.SelectedItem = FavoritesTab),
        new("nav.history", "跳转到历史记录", "导航", "ls lishi history 历史", "", () => Tabs.SelectedItem = HistoryTab),
        new("nav.settings", "跳转到设置页", "导航", "sz shezhi settings 设置", "", () => Tabs.SelectedItem = SettingsTab),
        new("about.licenses", "查看关于与开源许可", "关于", "gy xk license mit bsd 开源 许可 关于", "", () => ViewLicenses_Click(ViewLicensesButton, new RoutedEventArgs()))
    ];

    private void SwitchGlossaryFromPalette(string domainId)
    {
        if (TryUpdateLibrary(() => _library.SetGlossaryDomain(domainId)))
        {
            _loadingAiOptions = true;
            GlossaryDomainBox.SelectedValue = domainId;
            _loadingAiOptions = false;
            SetStatus($"术语表已切换为「{GlossaryPresets.Find(domainId).DisplayName}」");
        }
    }

    public void OpenCommandPalette(string initialQuery = "")
    {
        _allCommands = BuildPaletteCommands();
        PaletteSearchBox.Text = initialQuery;
        ApplyPaletteFilter(initialQuery);
        CommandPaletteOverlay.Visibility = Visibility.Visible;
        _ = Dispatcher.InvokeAsync(() => PaletteSearchBox.Focus(), DispatcherPriority.Input);
    }

    public void CloseCommandPalette()
    {
        CommandPaletteOverlay.Visibility = Visibility.Collapsed;
    }

    internal IReadOnlyList<PaletteCommand> ApplyPaletteFilter(string query)
    {
        var filtered = CommandPaletteFilter.Match(_allCommands, query);
        string term = query.Trim();
        // Search only on execution. Never preview private notes in the command list.
        if (term.Length > 0 && _library.Favorites.Count > 0)
            filtered = [.. filtered, new PaletteCommand("notes.search", "搜索全部边注", "本机", "", "原文 · 释义 · 眉批", () =>
            {
                Tabs.SelectedItem = FavoritesTab;
                if (_kbCategory != KnowledgeCategory.All) SetKnowledgeCategory(KnowledgeCategory.All);
                FavoriteSearch.Text = term;
                FavoriteSearch.Focus();
                FavoriteSearch.SelectAll();
            })];
        PaletteList.ItemsSource = filtered;
        if (filtered.Count > 0) PaletteList.SelectedIndex = 0;
        return filtered;
    }

    internal bool ExecuteSelectedPaletteCommand()
    {
        if (PaletteList.SelectedItem is not PaletteCommand cmd) return false;
        CloseCommandPalette();
        cmd.Execute();
        return true;
    }

    private void OpenPalette_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();
    private void PaletteScrim_MouseDown(object sender, MouseButtonEventArgs e) => CloseCommandPalette();
    private void PaletteCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
    private void PaletteSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ApplyPaletteFilter(PaletteSearchBox.Text);
    private void PaletteList_DoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelectedPaletteCommand();

    private void PaletteSearch_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseCommandPalette();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && PaletteList.Items.Count > 0)
        {
            PaletteList.SelectedIndex = Math.Min(PaletteList.Items.Count - 1, PaletteList.SelectedIndex + 1);
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && PaletteList.Items.Count > 0)
        {
            PaletteList.SelectedIndex = Math.Max(0, PaletteList.SelectedIndex - 1);
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ExecuteSelectedPaletteCommand();
            e.Handled = true;
        }
    }

    private void HideButton_Click(object sender, RoutedEventArgs e) => RequestHide();
    internal IEnumerable<NoteDraft?> ActiveNotes => [WorkbenchNote.Shown, _inspectorNote.Shown];

    private void RequestHide()
    {
        FlushInspector();
        if (DraftReview.CanClose(_library, this, WorkbenchNote.Shown, _inspectorNote.Shown)) Hide();
    }
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (IsPaletteOpen) CloseCommandPalette();
            else OpenCommandPalette();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control &&
            (FavoritesTab.IsSelected || HistoryTab.IsSelected) && !IsPaletteOpen)
        {
            var search = FavoritesTab.IsSelected ? FavoriteSearch : HistorySearch;
            search.Focus();
            search.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (IsPaletteOpen) CloseCommandPalette();
            else if (ClearHistoryConfirm.IsOpen) ClearHistoryConfirm.IsOpen = false;
            else RequestHide();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control &&
            TranslateTab.IsSelected && WorkbenchHomeView.Visibility == Visibility.Visible &&
            TranslateButton.IsEnabled && !IsPaletteOpen)
        {
            _ = TranslateCurrentAsync(fromInput: true);
            e.Handled = true;
        }
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose) { e.Cancel = true; RequestHide(); }
    }
}
