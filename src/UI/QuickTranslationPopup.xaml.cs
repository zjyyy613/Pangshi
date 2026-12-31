using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WTG0.SelectionProbe.Core;

namespace WTG0.SelectionProbe.UI;

public partial class QuickTranslationPopup : Popup
{
    private readonly TranslationClient _translator;
    private readonly LocalLibrary _library;
    private readonly Action<string, LibraryEntry?> _openMain;
    private readonly Action _refreshLibrary;
    private readonly AiSideNoteClient? _aiClient;
    private CancellationTokenSource? _pending;
    private CancellationTokenSource? _aiPending;
    private Task<LookupResponse>? _lookup;
    private Task<string>? _recognition;
    private TranslationDirection _recognitionDirection;
    private readonly Func<BitmapSource, TranslationDirection, CancellationToken, string?, Task<OcrRichResult>> _readImage;
    private readonly Action<string> _writeClipboard = System.Windows.Clipboard.SetText;
    private LibraryEntry? _entry;
    private string _source = "";
    private readonly EnglishPronunciation _pronunciation = new();
    private readonly PopupKeyboard _keyboard;
    private readonly DispatcherTimer _copyFeedback = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private readonly DispatcherTimer _foregroundCheck = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private System.Drawing.Point _mouse;
    private Rect? _selectionBounds;
    private string? _spokenWord;
    private DispatcherOperation? _positionUpdate;
    private EnglishWord? _word;
    private WordSensePresentation? _sensePresentation;
    private PopupClassification _classification = new(PopupContentMode.Sentence, 0, 0, 0, null);
    private bool _isOcr;
    private BitmapSource? _ocrImage;
    private OcrRichResult? _ocrRichResult;
    private bool _allSenses;
    private bool _sourceExpanded;
    private bool _long;
    private bool _longExpanded;
    private bool _isPinned;
    private bool _isDocked;
    private bool _isMoreMenuOpen;
    private bool _enteredCard;
    private IntPtr _originForeground;
    private string? _sourceContext;
    private string? _inputLabel;
    private TranslationDirection _direction;
    private long _priorLookups;
    private FamiliarWordInfo? _familiarInfo;
    private readonly NoteEditor _note;
    private bool _reviewingNote;
    private readonly FamiliarCountConverter _counts = new();
    private bool _familiarExpanded;
    private bool _aiVisible;
    private string _sideNoteContent = "";
    private bool _sideNoteLoaded;
    private string? _selectedKeyword;

    public QuickTranslationPopup(TranslationClient translator, LocalLibrary library,
        Action<string, LibraryEntry?> openMain, Action refreshLibrary, AiSideNoteClient? aiClient = null) :
        this(translator, library, openMain, refreshLibrary, ImageOcr.ReadDetailedAsync, aiClient) { }

    internal QuickTranslationPopup(TranslationClient translator, LocalLibrary library,
        Action<string, LibraryEntry?> openMain, Action refreshLibrary,
        Func<BitmapSource, TranslationDirection, CancellationToken, string?, Task<string>> readImage,
        AiSideNoteClient? aiClient = null) :
        this(translator, library, openMain, refreshLibrary, async (image, direction, token, language) =>
            new OcrRichResult(await readImage(image, direction, token, language).ConfigureAwait(false),
                image.PixelWidth, image.PixelHeight, []), aiClient) { }

    internal QuickTranslationPopup(TranslationClient translator, LocalLibrary library,
        Action<string, LibraryEntry?> openMain, Action refreshLibrary,
        Func<BitmapSource, TranslationDirection, CancellationToken, string?, Task<OcrRichResult>> readImage,
        AiSideNoteClient? aiClient = null)
    {
        _translator = translator;
        _library = library;
        _openMain = openMain;
        _refreshLibrary = refreshLibrary;
        _readImage = readImage;
        _aiClient = aiClient;
        _keyboard = new PopupKeyboard(Dispatcher);
        InitializeComponent();
        _note = new(library, FamiliarNoteInput, UserNoteHintText);
        _library.Drafts.Changed += RefreshNoteAction;
        _copyFeedback.Tick += (_, _) => ResetCopyFeedback();
        _foregroundCheck.Tick += (_, _) => CheckForeground();
        _library.FavoritesChanged += UpdateFavorite;
        Opened += (_, _) =>
        {
            if (QuickSurface.Opacity > 0)
            {
                _keyboard.Attach((key, control) => ResolveShortcut(key, control, HasCardFocus));
                _foregroundCheck.Start();
                PlayEntranceAnimation();
            }
            UpdateDynamicMaxHeight();
            PositionCard();
        };
        Closed += (_, _) =>
        {
            if (IsOpen) return;
            _library.Drafts.Flush();
            MoreMenuPopup.IsOpen = false;
            _isMoreMenuOpen = false;
            _keyboard.Dispose();
            _foregroundCheck.Stop();
        };
        QuickSurface.SizeChanged += (_, _) => PositionCard();
    }

    public event Action? ClipboardRequested;
    public event Action? RegionCaptureRequested;
    public event Action<string, Task<LookupResponse>, Action>? TranslationHandedOff;
    public event Action<Task<string>, TranslationDirection, Action>? RecognitionHandedOff;
    public string? HandoffStatus { get; private set; }
    public string? HandoffContext { get; private set; }
    public bool IsDocked => _isDocked;
    internal bool IsMoreMenuOpen => _isMoreMenuOpen;
    internal PopupContentMode CurrentMode => _classification.Mode;
    internal WordSensePresentation? CurrentSensePresentation => _sensePresentation;

    private void PlayEntranceAnimation()
    {
        if (QuickSurface.Opacity <= 0) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slide = new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease };
        SurfaceTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
        CardShell.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void UpdateDynamicMaxHeight()
    {
        try
        {
            var screen = System.Windows.Forms.Screen.FromPoint(_mouse);
            var dpi = VisualTreeHelper.GetDpi(QuickSurface);
            double workHeightDip = screen.WorkingArea.Height / Math.Max(1.0, dpi.DpiScaleY);
            QuickSurface.MaxHeight = Math.Clamp(workHeightDip * 0.65, 340, 520);
        }
        catch
        {
            QuickSurface.MaxHeight = 520;
        }
    }

    public async Task PresentImageAsync(BitmapSource image, TranslationDirection direction)
    {
        Dismiss();
        _mouse = System.Windows.Forms.Control.MousePosition;
        _originForeground = SelectionReader.GetForegroundWindow();
        _isOcr = true;
        _ocrImage = image;
        _ocrRichResult = null;
        SetHeaderActionVisibility(hasContent: true);
        UpdateCardLayout(direction);
        SourceLabel.Text = "框选翻译";
        QuickText.Text = "正在本地识别…";
        IsOpen = true;
        using var operation = new CancellationTokenSource();
        _pending = operation;
        string? language = _library.OcrLanguage;
        _recognitionDirection = direction;
        // A handed-off or cancelled reader may finish after the next screenshot is open.
        OcrRichResult? detailed = null;
        var recognition = Task.Run(async () =>
        {
            detailed = await _readImage(image, direction, operation.Token, language).ConfigureAwait(false);
            return detailed.Text;
        }, operation.Token);
        _recognition = recognition;
        try
        {
            string text = await recognition;
            if (operation.IsCancellationRequested || !ReferenceEquals(_pending, operation)) return;
            _ocrRichResult = detailed;
            _pending = null;
            _recognition = null;
            if (text.Length == 0) QuickText.Text = "框选区域没有识别到文字。";
            else await PresentSelectionAsync(new("OK", "本地 OCR", text, 0), direction, "截图文字", keepCard: true);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            if (ReferenceEquals(_pending, operation) && !operation.IsCancellationRequested)
                QuickText.Text = ex is InvalidOperationException ? ex.Message : "截图识别失败。请检查 Windows OCR 语言功能。";
        }
        finally
        {
            if (ReferenceEquals(_pending, operation))
            {
                _pending = null;
                _recognition = null;
            }
        }
    }

    public Task PresentAsync(SelectionResult selection, TranslationDirection direction, string? inputLabel = null) =>
        PresentSelectionAsync(selection, direction, inputLabel);

    private async Task PresentSelectionAsync(SelectionResult selection, TranslationDirection direction, string? inputLabel, bool keepCard = false)
    {
        if (!keepCard)
        {
            Dismiss();
            _mouse = System.Windows.Forms.Control.MousePosition;
            _originForeground = SelectionReader.GetForegroundWindow();
        }
        _selectionBounds = selection.Bounds;
        _sourceContext = selection.Context;
        _inputLabel = inputLabel;
        _isOcr = inputLabel is "截图文字" or "框选翻译";
        _source = selection.Code == "OK" ? selection.Text : "";
        SourceLabel.Text = _source.Length > 0 ? _source : inputLabel ?? "划词翻译";
        SourceLabel.ToolTip = inputLabel is null
            ? $"{selection.Code} · UIA {selection.ElapsedMilliseconds} ms\n{selection.Status}"
            : selection.Status;
        SetStatus(_isOcr ? "" : inputLabel ?? "");
        UpdateCardLayout(direction);
        if (_source.Length == 0)
        {
            SetHeaderActionVisibility(hasContent: false);
            QuickText.Text = selection.Code switch
            {
                "ELEVATED" => "目标应用以管理员权限运行，系统安全机制阻断了跨权限取词。\n可使用「框选截屏识字」，或先手动复制再点「翻译剪贴板」。",
                "NO_TEXT_PATTERN" => "当前位置不支持直接划选文字。\n可直接使用「框选截屏识字」，或复制后点击「翻译剪贴板」。",
                "EMPTY_SELECTION" or "NO_FOCUS" => "当前未检测到选中文字，或该软件不支持直接划选。\n可使用「框选截屏识字」，或复制后点击「翻译剪贴板」。",
                "SELF" => "请在其他应用中选中文字。",
                "PROTECTED" => "受保护的隐私/密码输入框无法读取。",
                "FOCUS_CHANGED" or "ELEMENT_GONE" => "选区已变化，请重新选中文字。",
                "TOO_LONG" => "选区太长，请缩短后重试。",
                "TIMEOUT" => "读取选区超时。请手动复制后点「翻译剪贴板」，或框选识字。",
                "ERROR" when inputLabel is null => "无法读取选区。请手动复制后点「翻译剪贴板」，或框选识字。",
                _ => selection.Status
            };
            if (string.IsNullOrEmpty(inputLabel) && selection.Code is "EMPTY_SELECTION" or "NO_TEXT_PATTERN" or "NO_FOCUS" or "TIMEOUT" or "ELEVATED" or "ERROR")
            {
                EmptyGuideActions.Visibility = Visibility.Visible;
                ClipboardButton.Visibility = Visibility.Visible;
            }
            IsOpen = true;
            return;
        }
        SetHeaderActionVisibility(hasContent: true);
        await LookupAsync(direction);
    }

    private async Task LookupAsync(TranslationDirection direction)
    {
        _pending?.Cancel();
        CancelAi();
        _note.Bind(null);
        _entry = null;
        _allSenses = false;
        _sourceExpanded = false;
        _longExpanded = false;
        _priorLookups = 0;
        _familiarInfo = null;
        _familiarExpanded = false;
        _aiVisible = false;
        _sideNoteContent = "";
        _sideNoteLoaded = false;
        _selectedKeyword = null;
        SideNoteText.Text = "";
        FollowUpInput.Text = "";
        FollowUpAnswer.Text = "";
        FollowUpPanel.Visibility = Visibility.Collapsed;
        AiSideNoteContainer.Visibility = Visibility.Collapsed;
        KeywordSection.Visibility = Visibility.Collapsed;
        KeywordInlineBox.Visibility = Visibility.Collapsed;
        CopyResultButton.IsEnabled = false;
        ResetCopyFeedback();
        ShowWord(null);
        UpdateFamiliarBar();
        UpdateFavorite();
        UpdateCardLayout(direction);
        SetStatus(_isOcr ? "" : _inputLabel ?? "");
        using var operation = new CancellationTokenSource();
        _pending = operation;
        try
        {
            string input = _library.JoinWrappedLines ? TextCleanup.JoinWrappedLines(_source) : _source;
            var request = _translator.LookupAsync(input, direction, _library.OnlineEnabled, operation.Token);
            _lookup = request;
            if (!request.IsCompleted)
            {
                QuickText.Text = "正在翻译…";
                IsOpen = true;
            }
            var response = await request;
            if (operation.IsCancellationRequested || !ReferenceEquals(_pending, operation)) return;
            ShowWord(response.Word);
            if (response.Translation is not { } translation)
            {
                UpdateCardLayout(direction);
                QuickText.Text = "请在主窗启用联网翻译。";
                IsOpen = true;
                return;
            }
            _entry = new LibraryEntry(_source, translation.Text, DateTimeOffset.Now, response.Word, _sourceContext);
            QuickText.Text = translation.Text;
            UpdateCardLayout(direction);
            CopyResultButton.IsEnabled = true;
            if (translation.FromCache && _inputLabel is null) SetStatus("来自缓存");
            if (response.Word is { } word) _priorLookups = _library.PreviousLookups(word.Headword);
            _note.Bind(_entry);
            _familiarInfo = _library.GetFamiliarWordInfo(_source);
            UpdateFamiliarBar();
            UpdateFavorite();
            UpdateBookmarkVisual();
            IsOpen = true;
            if (_library.RecordHistory)
            {
                Persist(() => _library.AddHistory(_entry));
                UpdateCountBadge();
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (InvalidOperationException ex)
        {
            if (operation.IsCancellationRequested || !ReferenceEquals(_pending, operation)) return;
            QuickText.Text = ex.Message;
            IsOpen = true;
        }
        finally
        {
            if (ReferenceEquals(_pending, operation))
            {
                _pending = null;
                _lookup = null;
            }
        }
    }

    public void Dismiss()
    {
        _note.Bind(null);
        _pending?.Cancel();
        _pending = null;
        CancelAi();
        _lookup = null;
        _recognition = null;
        MoreMenuPopup.IsOpen = false;
        _isMoreMenuOpen = false;
        IsOpen = false;
        _keyboard.Dispose();
        _foregroundCheck.Stop();
        _enteredCard = false;
        _originForeground = IntPtr.Zero;
        _isPinned = false;
        _isDocked = false;
        ExpandedCard.Visibility = Visibility.Visible;
        EdgeBookmark.Visibility = Visibility.Collapsed;
        UpdatePin();
        _selectionBounds = null;
        _entry = null;
        _source = "";
        _sourceContext = null;
        _priorLookups = 0;
        _familiarInfo = null;
        _familiarExpanded = false;
        _aiVisible = false;
        _sideNoteContent = "";
        _sideNoteLoaded = false;
        _selectedKeyword = null;
        SideNoteText.Text = "";
        FollowUpInput.Text = "";
        FollowUpAnswer.Text = "";
        FollowUpPanel.Visibility = Visibility.Collapsed;
        AiSideNoteContainer.Visibility = Visibility.Collapsed;
        KeywordSection.Visibility = Visibility.Collapsed;
        KeywordInlineBox.Visibility = Visibility.Collapsed;
        SourceLabel.Text = "";
        SourceLabel.ToolTip = null;
        SourceMetaLabel.Text = "";
        _isOcr = false;
        _ocrImage = null;
        _ocrRichResult = null;
        StickyOcrButton.Visibility = Visibility.Collapsed;
        _sourceExpanded = false;
        _allSenses = false;
        _longExpanded = false;
        SourceFrame.Visibility = Visibility.Collapsed;
        QuickText.Text = "";
        ScrollFade.Visibility = Visibility.Collapsed;
        SetStatus("");
        ShowWord(null);
        UpdateFamiliarBar();
        ResetCopyFeedback();
        CopyResultButton.IsEnabled = false;
        EmptyGuideActions.Visibility = Visibility.Collapsed;
        ClipboardButton.Visibility = Visibility.Collapsed;
        FooterBar.Visibility = Visibility.Collapsed;
        LongHint.Visibility = Visibility.Collapsed;
        SetHeaderActionVisibility(hasContent: true);
        UpdateFavorite();
    }

    public void Release()
    {
        _library.FavoritesChanged -= UpdateFavorite;
        _library.Drafts.Changed -= RefreshNoteAction;
        _note.Dispose();
        Dismiss();
        _pronunciation.Dispose();
    }

    private void SetHeaderActionVisibility(bool hasContent)
    {
        var vis = hasContent ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = vis;
        CopyResultButton.Visibility = vis;
        MoreButton.Visibility = vis;
        PinButton.Visibility = vis;
        DockButton.Visibility = vis;
        OpenButton.Visibility = vis;
        HeaderDivider.Visibility = vis;
        if (!hasContent) FooterBar.Visibility = Visibility.Collapsed;
    }

    private void EmptyOcr_Click(object sender, RoutedEventArgs e)
    {
        Dismiss();
        RegionCaptureRequested?.Invoke();
    }

    private void CancelAi()
    {
        _aiPending?.Cancel();
        _aiPending = null;
        RegenerateSideNoteButton.IsEnabled = true;
        FollowUpSendButton.IsEnabled = true;
    }

    private void SetStatus(string text)
    {
        QuickStatus.Text = text;
        QuickStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowWord(EnglishWord? word)
    {
        _word = word;
        _spokenWord = word?.Headword;
        HeadwordText.Text = word?.Headword ?? "";
        HeadwordText.ToolTip = word?.Headword;
        WordIpa.Text = word?.ReadingLine ?? "";
        WordIpa.ToolTip = word?.OriginHint ?? word?.Phonetic;
        WordIpa.Visibility = WordIpa.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        WordHeading.Visibility = word is null ? Visibility.Collapsed : Visibility.Visible;

        bool senses = word is { Senses.Count: > 0 };
        string firstSense = word?.PrimaryDefinition ?? "";
        CoreMeaning.Text = string.Join("、", SplitMeanings(firstSense).Take(2));
        CoreMeaning.ToolTip = senses ? firstSense : null;

        bool singleNoPos = word is { Senses: [{ PartOfSpeech.Length: 0 } only] } &&
            SplitMeanings(only.Definition).SequenceEqual(SplitMeanings(CoreMeaning.Text));
        bool showDetails = senses && !singleNoPos;
        bool hideCoreBecauseCovered = showDetails && word is { PreferredGloss: null };
        CoreMeaning.Visibility = senses && !hideCoreBecauseCovered ? Visibility.Visible : Visibility.Collapsed;

        if (showDetails && word is not null)
        {
            _sensePresentation = PopupContentClassifier.BuildWordSenses(
                word, _sourceContext, _library.GlossaryDomain, _allSenses);
            QuickSenses.ItemsSource = _sensePresentation.VisibleSenses;
            QuickSenses.Visibility = Visibility.Visible;
            SenseDivider.Visibility = Visibility.Visible;
            UpdateMoreSensesButton();
        }
        else
        {
            _sensePresentation = null;
            QuickSenses.ItemsSource = null;
            QuickSenses.Visibility = Visibility.Collapsed;
            SenseDivider.Visibility = Visibility.Collapsed;
            MoreSenses.Visibility = Visibility.Collapsed;
        }

        QuickText.Visibility = senses ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateMoreSensesButton()
    {
        if (_sensePresentation is not { } pres || pres.TotalCount <= PopupContentClassifier.DefaultMaxSenses && pres.HiddenCount == 0 && !_allSenses)
        {
            MoreSenses.Visibility = Visibility.Collapsed;
            return;
        }
        if (!_allSenses && pres.HiddenCount > 0)
        {
            MoreSenses.Content = $"展开全部 {pres.TotalCount} 项释义 ▾";
            MoreSenses.Visibility = Visibility.Visible;
        }
        else if (_allSenses)
        {
            MoreSenses.Content = "收起部分释义 ▴";
            MoreSenses.Visibility = Visibility.Visible;
        }
        else
        {
            MoreSenses.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateCountBadge()
    {
        _counts.Refresh(_library);
        int count = _counts.Count(_source);
        FamiliarSummaryText.Text = FamiliarCountConverter.Label(count);
        FamiliarBar.Visibility = FamiliarSummaryText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FamiliarBar.ToolTip = $"已遇见 {count} 次 · 点击查看上次语境与个人眉批";
    }

    private void UpdateFamiliarBar()
    {
        UpdateCountBadge();
        RefreshNoteAction();

        string? contextToShow = !string.IsNullOrWhiteSpace(_familiarInfo?.LastContext)
            ? _familiarInfo.LastContext
            : _sourceContext;
        bool hasContext = !string.IsNullOrWhiteSpace(contextToShow) &&
            (_word is null || PopupContentClassifier.HasValidContext(_word.Headword, contextToShow));

        FamiliarContextBox.Visibility = hasContext ? Visibility.Visible : Visibility.Collapsed;
        FamiliarContextText.Text = hasContext ? contextToShow! : "";


        FamiliarDetailPanel.Visibility = _familiarExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetFamiliarExpandedForPreview(bool expanded)
    {
        _familiarExpanded = expanded;
        UpdateFamiliarBar();
        PositionCard();
    }

    internal void SetPreviewStateForCapture(bool expandSenses = false, bool showUserNote = false,
        bool showAiNote = false, string? aiPreviewText = null, bool openMoreMenu = false)
    {
        if (expandSenses && _word is not null)
        {
            _allSenses = true;
            ShowWord(_word);
        }
        if (showUserNote)
        {
            _familiarExpanded = true;
            UpdateFamiliarBar();
        }
        if (showAiNote)
        {
            _aiVisible = true;
            AiSideNoteContainer.Visibility = Visibility.Visible;
            var glossary = GlossaryPresets.Find(_library.GlossaryDomain);
            var cfg = _library.GetAiConfig();
            string modelTag = string.IsNullOrWhiteSpace(cfg.Model) ? glossary.DisplayName : $"{cfg.Model} · {glossary.DisplayName}";
            SideNoteGlossaryLabel.Text = $"AI 语境边注 · {modelTag}";
            if (aiPreviewText is not null)
            {
                _sideNoteContent = aiPreviewText;
                _sideNoteLoaded = true;
                SideNoteText.Text = aiPreviewText;
            }
        }
        if (openMoreMenu)
        {
            MoreMenuPopup.IsOpen = true;
        }
        PositionCard();
    }

    private void FamiliarBar_Click(object sender, MouseButtonEventArgs e)
    {
        _familiarExpanded = !_familiarExpanded;
        UpdateFamiliarBar();
        PositionCard();
    }

    private void RefreshNoteAction()
    {
        var d = _note.Shown;
        WriteNoteFooterButton.Content = d is not null
            ? (d.Pending || _library.Drafts.Conflict(d) ? "恢复草稿" : d.WriteFailed ? "暂存失败" : "✎ 眉批草稿")
            : _entry is not null && _library.SavedNote(_entry.Original).Length > 0 ? "✎ 编辑眉批" : "✎ 写眉批";
    }

    private bool ReviewIfNeeded()
    {
        if (_note.Shown is not { } d || !d.Pending && !_library.Drafts.Conflict(d)) return false;
        _reviewingNote = true;
        try
        {
            var view = new DraftReview(_library, d, single: true) { WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
            if (view.ShowDialog() == true && view.Restored is not null)
            {
                _familiarExpanded = true;
                UpdateFamiliarBar();
                SetStatus("已恢复上次未保存的草稿");
                PositionCard();
            }
        }
        finally { _reviewingNote = false; }
        return true;
    }

    private void WriteNoteFooter_Click(object sender, RoutedEventArgs e)
    {
        if (ReviewIfNeeded()) return;
        _familiarExpanded = !_familiarExpanded;
        UpdateFamiliarBar();
        if (_familiarExpanded)
            _ = Dispatcher.InvokeAsync(() => { FamiliarNoteInput.Focus(); FamiliarNoteInput.CaretIndex = FamiliarNoteInput.Text.Length; }, DispatcherPriority.Input);
        PositionCard();
    }

    private void SaveNote_Click(object sender, RoutedEventArgs e) => SaveCurrentNote();

    private void FamiliarNoteInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SaveCurrentNote();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Keyboard.Focus(QuickSurface);
            e.Handled = true;
        }
    }

    private void SaveCurrentNote()
    {
        if (_entry is null || ReviewIfNeeded()) return;
        if (!_note.Save()) { SetStatus(_library.Drafts.Message); return; }
        _refreshLibrary();
        _familiarInfo = _library.GetFamiliarWordInfo(_source);
        UpdateFamiliarBar();
        SetStatus("已保存个人眉批");
    }

    private static string[] SplitMeanings(string text) => text.Split([',', '，', '、', ';', '；'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void UpdateCardLayout(TranslationDirection direction)
    {
        _direction = direction;
        DirectionButton.IsEnabled = _source.Length > 0;
        DirectionLabel.Text = direction == TranslationDirection.Auto && _source.Length == 0 ? "自动中英" :
            TranslationClient.ResolvesToEnglish(_source, direction) ? "中 → 英" : "英 → 中";

        _classification = PopupContentClassifier.Classify(_source, _word);
        _long = _classification.Mode == PopupContentMode.LongParagraph;

        // Explicit source / privacy meta tag in top bar
        if (_source.Length == 0)
        {
            SourceMetaLabel.Text = "";
        }
        else if (_isOcr)
        {
            SourceMetaLabel.Text = _classification.MetaBadge is { } mb ? $"· {mb}" : "";
        }
        else if (_word is { Senses.Count: > 0 } && _word.PreferredGloss is null)
        {
            SourceMetaLabel.Text = "· 本地词典";
        }
        else
        {
            string engine = _library.OnlineEnabled ? "联网翻译" : "本地词典";
            SourceMetaLabel.Text = _classification.MetaBadge is { } mb ? $"· {engine} · {mb}" : $"· {engine}";
        }

        OcrBadge.Visibility = _isOcr ? Visibility.Visible : Visibility.Collapsed;
        StickyOcrButton.Visibility = _isOcr && _ocrImage is not null ? Visibility.Visible : Visibility.Collapsed;

        // Width: 388px for word & sentence, 420px for long paragraph
        if (!_isDocked)
            QuickSurface.Width = _long ? 420 : 388;

        // Long paragraph 4-5 line preview (~110px) vs expanded preview
        if (_long)
        {
            QuickText.MaxHeight = _longExpanded ? 280 : 110;
            QuickText.FontSize = 14;
            QuickText.FontWeight = FontWeights.Normal;
            QuickText.VerticalScrollBarVisibility = _longExpanded
                ? System.Windows.Controls.ScrollBarVisibility.Auto
                : System.Windows.Controls.ScrollBarVisibility.Disabled;
            QuickText.OpacityMask = _longExpanded ? null : (Brush)FindResource("LongPreviewFadeMask");
        }
        else
        {
            QuickText.MaxHeight = _isOcr ? 156 : 168;
            QuickText.FontSize = 14.5;
            QuickText.FontWeight = FontWeights.Medium;
            QuickText.VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
            QuickText.OpacityMask = null;
        }
        QuickText.Margin = new Thickness(-5, 0, 0, 0);
        ScrollFade.Visibility = Visibility.Collapsed;

        LongHint.Visibility = _long && !_isOcr ? Visibility.Visible : Visibility.Collapsed;
        SourceFrame.Visibility = _source.Length > 0 && ((_word is null && !_long) || _isOcr)
            ? Visibility.Visible : Visibility.Collapsed;
        OcrSourceTitle.Visibility = OcrBadge.Visibility;
        SourceLabel.MaxHeight = 44;
        SourceScroll.MaxHeight = 44;
        SourceScroll.VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled;
        SourceScroll.ScrollToTop();
        SourceToggle.Content = "展开原文 ▾";
        SourceToggle.Visibility = SourceFrame.Visibility == Visibility.Visible &&
            ExceedsLines(_source, SourceLabel.FontSize, 20, QuickSurface.Width - 52, 2)
            ? Visibility.Visible : Visibility.Collapsed;

        // Sentence mode: pure offline key expressions (zero AI)
        if (_classification.Mode == PopupContentMode.Sentence && _entry is not null)
        {
            var chips = PopupContentClassifier.ExtractSentenceKeywords(_source, _library.GlossaryDomain, 4);
            if (chips.Count > 0)
            {
                KeywordChips.ItemsSource = chips;
                KeywordSection.Visibility = Visibility.Visible;
            }
            else
            {
                KeywordChips.ItemsSource = null;
                KeywordSection.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            KeywordChips.ItemsSource = null;
            KeywordSection.Visibility = Visibility.Collapsed;
            KeywordInlineBox.Visibility = Visibility.Collapsed;
        }

        // Footer bar layout: explicit Open in Main Window; elevated to primary button in Long Paragraph mode
        bool hasResult = _source.Length > 0 && _entry is not null;
        FooterBar.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        LongExpandButton.Visibility = _long && hasResult ? Visibility.Visible : Visibility.Collapsed;
        LongExpandButton.Content = _longExpanded ? "收起预览 ▴" : "展开全文预览 ▾";
        AiNoteFooterButton.Visibility = hasResult && !_long ? Visibility.Visible : Visibility.Collapsed;
        UpdateAiAction();
        OpenButtonLabel.Text = _long ? "在主窗口对照阅读 ↗" : "在主窗口打开 ↗";
        OpenButton.Style = (Style)FindResource(_long ? "PrimaryButton" : "FooterTextBtn");
        OpenButton.Foreground = _long ? Brushes.White : (Brush)FindResource("HeadingInk");
        if (_long)
        {
            OpenButton.Padding = new Thickness(11, 4, 11, 4);
            OpenButton.MinHeight = 27;
        }
        else
        {
            OpenButton.Padding = new Thickness(8, 4, 8, 4);
            OpenButton.MinHeight = 26;
        }
    }

    private void KeywordChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string word }) return;
        if (string.Equals(_selectedKeyword, word, StringComparison.OrdinalIgnoreCase) && KeywordInlineBox.Visibility == Visibility.Visible)
        {
            KeywordInlineBox.Visibility = Visibility.Collapsed;
            _selectedKeyword = null;
            return;
        }
        var found = EnglishLexicon.FindSync(word);
        if (found is not { Senses.Count: > 0 }) return;
        _selectedKeyword = found.Headword;
        KeywordInlineWord.Text = found.ReadingLine.Length == 0 ? found.Headword : $"{found.Headword}  {found.ReadingLine}";
        KeywordInlineWord.ToolTip = found.OriginHint;
        var first = found.Senses[0];
        string cleanDef = CleanSenseConverter.Format(first.Definition);
        KeywordInlineGloss.Text = string.IsNullOrEmpty(first.PartOfSpeech) ? cleanDef : $"{first.PartOfSpeech} {cleanDef}";
        KeywordInlineBox.Visibility = Visibility.Visible;
        PositionCard();
    }

    private async void KeywordLookup_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedKeyword)) return;
        string target = _selectedKeyword;
        string? ctx = _source;
        await PresentSelectionAsync(new("OK", "关键表达", target, 0, _selectionBounds, ctx), TranslationDirection.Auto, null, keepCard: true);
    }

    private void LongExpand_Click(object sender, RoutedEventArgs e)
    {
        _longExpanded = !_longExpanded;
        UpdateCardLayout(_direction);
        PositionCard();
    }

    private void UpdateAiAction()
    {
        AiNoteFooterButton.Content = _aiVisible ? "收起 AI 边注" : _sideNoteLoaded ? "查看 AI 边注" : "✦ 发送给 AI";
        AiNoteFooterButton.ToolTip = _aiVisible ? "收起边注并停止尚未完成的请求" : _sideNoteLoaded
            ? "查看已有边注，不会再次发送"
            : "生成边注会将原文、语境和译文发送给已配置的 AI 服务，独立于联网翻译开关。";
    }

    private void AiNoteFooter_Click(object sender, RoutedEventArgs e)
    {
        _aiVisible = !_aiVisible;
        AiSideNoteContainer.Visibility = _aiVisible ? Visibility.Visible : Visibility.Collapsed;
        if (!_aiVisible && _aiPending is not null)
        {
            CancelAi();
            if (_sideNoteLoaded) FollowUpAnswer.Text = "已停止追问。";
        }
        UpdateAiAction();
        if (_aiVisible && !_sideNoteLoaded)
            _ = StreamSideNoteAsync();
        PositionCard();
    }

    private void ToggleFollowUp_Click(object sender, RoutedEventArgs e)
    {
        bool show = FollowUpPanel.Visibility != Visibility.Visible;
        FollowUpPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            var cfg = _library.GetAiConfig();
            if (!cfg.IsConfigured && string.IsNullOrEmpty(FollowUpAnswer.Text))
                FollowUpAnswer.Text = "尚未配置 AI 服务。请在主窗口「设置」填写 Base URL、Model 与 API Key 后再使用追问。";
            _ = Dispatcher.InvokeAsync(() => FollowUpInput.Focus(), DispatcherPriority.Input);
        }
        PositionCard();
    }

    private void RegenerateSideNote_Click(object sender, RoutedEventArgs e) => _ = StreamSideNoteAsync();

    private async Task StreamSideNoteAsync()
    {
        if (_source.Length == 0) return;
        var config = _library.GetAiConfig();
        var glossary = GlossaryPresets.Find(config.GlossaryDomain);
        string modelTag = string.IsNullOrWhiteSpace(config.Model) ? glossary.DisplayName : $"{config.Model} · {glossary.DisplayName}";
        SideNoteGlossaryLabel.Text = $"AI 语境边注 · {modelTag}";

        if (!config.IsConfigured || _aiClient is null)
        {
            SideNoteText.Text = "尚未配置 AI 边注服务。本地词典与基础翻译零配置可用；如需按需生成语境边注，请点击右下角「在主窗口打开」前往「设置」填写 Base URL、Model 与 API Key（Windows DPAPI 本机加密保存）。";
            return;
        }

        CancelAi();
        using var cts = new CancellationTokenSource();
        _aiPending = cts;
        _sideNoteContent = "";
        _sideNoteLoaded = false;
        SideNoteText.Text = "正在生成语境边注…";
        RegenerateSideNoteButton.IsEnabled = false;
        try
        {
            bool first = true;
            await foreach (string delta in _aiClient.StreamSideNoteAsync(config, _source, _sourceContext, _entry?.Translation, cts.Token))
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(_aiPending, cts)) return;
                if (first) { SideNoteText.Text = ""; first = false; }
                _sideNoteContent += delta;
                SideNoteText.Text = _sideNoteContent;
            }
            if (cts.IsCancellationRequested || !ReferenceEquals(_aiPending, cts)) return;
            _sideNoteLoaded = true;
            if (string.IsNullOrWhiteSpace(_sideNoteContent)) SideNoteText.Text = "AI 未返回边注内容。";
            PositionCard();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (InvalidOperationException ex)
        {
            if (!cts.IsCancellationRequested) SideNoteText.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_aiPending, cts))
            {
                RegenerateSideNoteButton.IsEnabled = true;
                _aiPending = null;
            }
        }
    }

    private void FollowUpSend_Click(object sender, RoutedEventArgs e) => _ = StreamFollowUpAsync();

    private void FollowUpInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = StreamFollowUpAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Keyboard.Focus(QuickSurface);
            e.Handled = true;
        }
    }

    private async Task StreamFollowUpAsync()
    {
        string question = FollowUpInput.Text.Trim();
        if (question.Length == 0 || _source.Length == 0) return;
        var config = _library.GetAiConfig();
        if (!config.IsConfigured || _aiClient is null)
        {
            FollowUpAnswer.Text = "尚未配置 AI 服务。请在主窗口「设置」中配置 Base URL、Model 与 API Key。";
            return;
        }

        CancelAi();
        using var cts = new CancellationTokenSource();
        _aiPending = cts;
        FollowUpAnswer.Text = "正在思考…";
        FollowUpSendButton.IsEnabled = false;
        try
        {
            string buffer = "";
            await foreach (string delta in _aiClient.StreamFollowUpAsync(config, _source, _entry?.Translation, _sideNoteContent, question, cts.Token))
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(_aiPending, cts)) return;
                buffer += delta;
                FollowUpAnswer.Text = buffer;
            }
            if (cts.IsCancellationRequested || !ReferenceEquals(_aiPending, cts)) return;
            if (string.IsNullOrWhiteSpace(buffer)) FollowUpAnswer.Text = "AI 未返回回答。";
            PositionCard();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (InvalidOperationException ex)
        {
            if (!cts.IsCancellationRequested) FollowUpAnswer.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_aiPending, cts))
            {
                FollowUpSendButton.IsEnabled = true;
                _aiPending = null;
            }
        }
    }

    // --- More Menu (···) with Deactivated / Foreground-Check Guard ---
    private void More_Click(object sender, RoutedEventArgs e)
    {
        MoreMenuPopup.IsOpen = !MoreMenuPopup.IsOpen;
    }

    private void MoreMenuPopup_Opened(object? sender, EventArgs e)
    {
        _isMoreMenuOpen = true;
    }

    private void MoreMenuPopup_Closed(object? sender, EventArgs e)
    {
        _isMoreMenuOpen = false;
    }

    private void CopySource_Click(object sender, RoutedEventArgs e)
    {
        MoreMenuPopup.IsOpen = false;
        if (_source.Length == 0) return;
        try
        {
            _writeClipboard(_source);
            SetStatus("原文已复制");
        }
        catch (ExternalException) { SetStatus("剪贴板暂不可用，请重试。"); }
    }

    // --- Edge Bookmark Collapsed State ---
    public void ToggleDock()
    {
        if (_isDocked) ExpandFromBookmark();
        else CollapseToBookmark();
    }

    public void CollapseToBookmark()
    {
        if (!IsOpen || _isDocked) return;
        MoreMenuPopup.IsOpen = false;
        _isDocked = true;
        _isPinned = true;
        UpdatePin();
        UpdateBookmarkVisual();
        ExpandedCard.Visibility = Visibility.Collapsed;
        EdgeBookmark.Visibility = Visibility.Visible;
        QuickSurface.Width = 30;
        QuickSurface.Margin = new Thickness(8, 8, 0, 8);
        PositionCard();
    }

    public void ExpandFromBookmark()
    {
        if (!_isDocked) return;
        _isDocked = false;
        EdgeBookmark.Visibility = Visibility.Collapsed;
        ExpandedCard.Visibility = Visibility.Visible;
        QuickSurface.Margin = new Thickness(16, 14, 16, 24);
        QuickSurface.Width = _long ? 420 : 388;
        PositionCard();
    }

    private void UpdateBookmarkVisual()
    {
        string raw = _word?.Headword ?? _source.Trim();
        if (raw.Length == 0) raw = "阅读工作台";
        BookmarkLabel.Text = raw.Length > 7 ? raw[..7] : raw;
        BookmarkFavDot.Visibility = _entry is { } e && _library.IsFavorite(e) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Dock_Click(object sender, RoutedEventArgs e) => CollapseToBookmark();

    private void EdgeBookmark_Click(object sender, MouseButtonEventArgs e) => ExpandFromBookmark();

    private void StickyOcr_Click(object sender, RoutedEventArgs e)
    {
        if (_ocrImage is null || _entry is null) return;
        var img = _ocrImage;
        var rich = _ocrRichResult ?? new OcrRichResult(_source, img.PixelWidth, img.PixelHeight, []);
        var translation = _entry.Translation;
        Dismiss();
        var sticky = new OcrStickyWindow(img, rich, translation);
        sticky.Show();
    }

    private bool ExceedsLines(string text, double fontSize, double lineHeight, double width, int maxLines)
    {
        var measured = MeasureText(text, fontSize, width);
        return measured.Height > lineHeight * maxLines + 2;
    }

    private FormattedText MeasureText(string text, double size, double? maxWidth = null)
    {
        var typeface = new Typeface(QuickSurface.GetValue(System.Windows.Documents.TextElement.FontFamilyProperty) as System.Windows.Media.FontFamily
            ?? new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
            typeface, size, Brushes.Black, VisualTreeHelper.GetDpi(QuickSurface).PixelsPerDip);
        if (maxWidth is > 0) formatted.MaxTextWidth = maxWidth.Value;
        return formatted;
    }

    private void MoreSenses_Click(object sender, RoutedEventArgs e)
    {
        if (_word is null) return;
        _allSenses = !_allSenses;
        ShowWord(_word);
        BodyScroll.ScrollToTop();
        PositionCard();
    }

    private void SourceToggle_Click(object sender, RoutedEventArgs e)
    {
        _sourceExpanded = !_sourceExpanded;
        SourceLabel.MaxHeight = _sourceExpanded ? double.PositiveInfinity : 44;
        SourceScroll.MaxHeight = _sourceExpanded ? 116 : 44;
        SourceScroll.VerticalScrollBarVisibility = _sourceExpanded
            ? System.Windows.Controls.ScrollBarVisibility.Auto : System.Windows.Controls.ScrollBarVisibility.Disabled;
        if (!_sourceExpanded) SourceScroll.ScrollToTop();
        SourceToggle.Content = _sourceExpanded ? "收起原文 ▴" : "展开原文 ▾";
        PositionCard();
    }

    private void PositionCard()
    {
        if (!IsOpen || _positionUpdate?.Status == DispatcherOperationStatus.Pending) return;
        _positionUpdate = Dispatcher.InvokeAsync(() =>
        {
            if (!IsOpen) return;
            UpdateDynamicMaxHeight();
            if (_isDocked) QuickPopupPlacement.DockRightEdge(QuickSurface, _mouse);
            else QuickPopupPlacement.Move(QuickSurface, _selectionBounds, _mouse);
        }, DispatcherPriority.Loaded);
    }

    private IntPtr CardHandle => (PresentationSource.FromVisual(QuickSurface) as HwndSource)?.Handle ?? IntPtr.Zero;
    private bool HasCardFocus => CardHandle is var hwnd && hwnd != IntPtr.Zero &&
        SelectionReader.GetForegroundWindow() == hwnd && QuickSurface.IsKeyboardFocusWithin;
    private bool IsEditingText => Keyboard.FocusedElement is System.Windows.Controls.TextBox;

    private void QuickSurface_Focus(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var hwnd = CardHandle;
        if (hwnd == IntPtr.Zero || SelectionReader.GetForegroundWindow() == hwnd) return;
        const int extendedStyle = -20;
        const int noActivate = 0x08000000;
        SetWindowLong(hwnd, extendedStyle, GetWindowLong(hwnd, extendedStyle) & ~noActivate);
        if (!SetForegroundWindow(hwnd)) return;
        _enteredCard = true;
        if (e.OriginalSource is not DependencyObject dep || !IsInsideTextBox(dep))
            Keyboard.Focus(QuickSurface);
    }

    private static bool IsInsideTextBox(DependencyObject? dep)
    {
        while (dep is not null)
        {
            if (dep is System.Windows.Controls.TextBox) return true;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return false;
    }

    private void CheckForeground()
    {
        // Guard: pause auto-dismiss while the "···" MoreMenuPopup is open!
        if (!IsOpen || _isPinned || _isDocked || _isMoreMenuOpen || _reviewingNote) return;
        var active = SelectionReader.GetForegroundWindow();
        if (active == IntPtr.Zero) return;
        if (active == CardHandle) _enteredCard = true;
        else if (_enteredCard || _originForeground != IntPtr.Zero && active != _originForeground) Dismiss();
    }

    private void UpdatePin()
    {
        var action = _isPinned ? "取消钉住并关闭" : "钉住";
        PinButton.ToolTip = _isPinned ? "取消钉在屏幕最前并关闭 (P)" : "钉在屏幕最前 (P)";
        PinMenuLabel.Text = _isPinned ? "取消置顶并关闭" : "钉在屏幕最前";
        PinnedDot.Visibility = _isPinned ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(PinButton, action);
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        MoreMenuPopup.IsOpen = false;
        if (_isPinned) Dismiss();
        else { _isPinned = true; UpdatePin(); }
    }

    private async void Direction_Click(object sender, RoutedEventArgs e)
    {
        if (_source.Length == 0) return;
        await LookupAsync(TranslationClient.ResolvesToEnglish(_source, _direction)
            ? TranslationDirection.EnglishToChinese : TranslationDirection.ChineseToEnglish);
    }

    private void QuickText_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        ScrollFade.Visibility = Visibility.Collapsed;
    }

    private void UpdateScrollFade() => ScrollFade.Visibility = Visibility.Collapsed;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    private void UpdateFavorite()
    {
        RefreshNoteAction();
        bool saved = _entry is { } entry && _library.IsFavorite(entry);
        SaveButton.IsEnabled = _entry is not null;
        if (saved)
        {
            SaveButton.Foreground = (Brush)FindResource("Brass");
            StarIcon.Fill = (Brush)FindResource("Brass");
        }
        else
        {
            SaveButton.Foreground = (Brush)FindResource("CardHeaderIcon");
            StarIcon.Fill = Brushes.Transparent;
        }
        var action = saved ? "取消收藏" : "收藏";
        AutomationProperties.SetName(SaveButton, action);
        SaveButton.ToolTip = saved ? "已收藏 · 点击取消 (S)" : "收藏并收起 (S) · 想记录想法可直接写眉批";
        bool showRepeat = _priorLookups >= 2 && _word is { } word && !_library.Favorites.Any(item =>
            string.Equals(EnglishLexicon.GetHeadword(item.Original), word.Headword, StringComparison.OrdinalIgnoreCase));
        RepeatHint.Text = showRepeat ? $"· 查过 {_priorLookups} 次" : "";
        RepeatHint.Visibility = showRepeat && FamiliarBar.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        BookmarkFavDot.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool Persist(Action update)
    {
        try
        {
            update();
            _refreshLibrary();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus("本地记录保存失败");
            return false;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_entry is not { } entry) return;
        if (_library.IsFavorite(entry))
        {
            _reviewingNote = true;
            try { Persist(() => _library.RemoveFavorite(entry, history => ProbeWindow.ConfirmNoteLoss(Window.GetWindow(this), history))); }
            finally { _reviewingNote = false; }
        }
        else if (Persist(() => _library.AddFavorite(entry with { SavedAt = DateTimeOffset.Now })) && !_isPinned) Dismiss();
    }

    private void ResetCopyFeedback()
    {
        _copyFeedback.Stop();
        CopyNotice.IsOpen = false;
        CopyIcon.Data = (Geometry)FindResource("CopyGlyph");
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyTranslation(selectedOnly: false);

    private void CopyTranslation(bool selectedOnly)
    {
        if (_entry is not { } entry) return;
        try
        {
            string textToCopy = selectedOnly && !QuickText.Selection.IsEmpty ? QuickText.Selection.Text : entry.Translation;
            _writeClipboard(textToCopy);
            CopyNotice.IsOpen = true;
            CopyIcon.Data = (Geometry)FindResource("CheckGlyph");
            _copyFeedback.Stop();
            _copyFeedback.Start();
        }
        catch (ExternalException) { SetStatus("剪贴板暂不可用，请重试。"); }
    }

    internal Action? ResolveShortcut(int key, bool control, bool focused)
    {
        if (!IsOpen) return null;
        if (key == 0x1B && !control)
        {
            if (_isMoreMenuOpen || MoreMenuPopup.IsOpen)
                return () => { MoreMenuPopup.IsOpen = false; };
            if (IsEditingText)
                return () => Keyboard.Focus(QuickSurface);
            return RequestDismiss;
        }
        if (!focused) return null;
        if (IsEditingText) return null;
        return (key, control) switch
        {
            (0x0D, false) => () => Open_Click(OpenButton, new RoutedEventArgs()),
            (0x20, false) when _spokenWord is not null => () => Speak_Click(WordSpeak, new RoutedEventArgs()),
            (0x50, false) => () => Pin_Click(PinButton, new RoutedEventArgs()),
            (0x43, false) when CopyResultButton.IsEnabled => () => CopyTranslation(selectedOnly: false),
            (0x43, true) when CopyResultButton.IsEnabled => () => CopyTranslation(selectedOnly: true),
            (0x53, false) when SaveButton.IsEnabled => () => Save_Click(SaveButton, new RoutedEventArgs()),
            (0x44, true) when SaveButton.IsEnabled => () => Save_Click(SaveButton, new RoutedEventArgs()),
            _ => null
        };
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_recognition is { } recognition && _pending is { } recognizing && RecognitionHandedOff is { } openRecognition)
        {
            var direction = _recognitionDirection;
            _pending = null;
            Dismiss();
            openRecognition(recognition, direction, () => { if (!recognition.IsCompleted) recognizing.Cancel(); });
            return;
        }
        var original = _source;
        var entry = _entry;
        HandoffContext = _sourceContext;
        if (entry is null && _lookup is { } lookup && _pending is { } operation && TranslationHandedOff is { } handoff)
        {
            _pending = null;
            Dismiss();
            handoff(original, lookup, () => { if (!lookup.IsCompleted) operation.Cancel(); });
            return;
        }
        HandoffStatus = entry is null && original.Length > 0 ? QuickText.Text : null;
        Dismiss();
        _openMain(original, entry);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestDismiss();

    internal NoteDraft? ActiveNote => _note.Shown;

    private void RequestDismiss()
    {
        _reviewingNote = true;
        try { if (DraftReview.CanClose(_library, null, _note.Shown)) Dismiss(); }
        finally { _reviewingNote = false; }
    }

    private void Clipboard_Click(object sender, RoutedEventArgs e) => ClipboardRequested?.Invoke();

    private void Speak_Click(object sender, RoutedEventArgs e)
    {
        if (_spokenWord is not { } word) return;
        try { _pronunciation.Speak(word); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            SetStatus("Windows 英语语音不可用");
        }
    }
}
