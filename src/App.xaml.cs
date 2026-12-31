using System.IO;
using System.ComponentModel;
using System.Drawing;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using WTG0.SelectionProbe.Core;
using WTG0.SelectionProbe.UI;

namespace WTG0.SelectionProbe;

public partial class App : System.Windows.Application
{
    private enum HotkeySlot { Selection, Capture, Rewrite }

    private Mutex? _mutex;
    private bool _ownsMutex;
    private System.Windows.Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;
    private System.Windows.Forms.ToolStripMenuItem? _shortcutMenu;
    private System.Windows.Forms.ToolStripMenuItem? _captureActionMenu;
    private System.Windows.Forms.ToolStripMenuItem? _rewriteActionMenu;
    private System.Windows.Forms.ToolStripMenuItem? _captureSettings;
    private System.Windows.Forms.ToolStripMenuItem? _pinWindowMenu;
    private System.Windows.Forms.ToolStripMenuItem? _recordHistoryMenu;
    private HotkeyService? _hotkeys;
    private HotkeyService.Registration? _hotkey;
    private HotkeyService.Registration? _captureHotkey;
    private HotkeyService.Registration? _rewriteHotkey;
    private TripleSpaceDetector? _tripleSpace;
    private HotkeyGesture _selectionConfigured;
    private HotkeyGesture _captureConfigured;
    private HotkeyGesture _rewriteConfigured;
    private string _selectionHotkeyError = "";
    private string _captureHotkeyError = "";
    private string _rewriteHotkeyError = "";
    private LocalLibrary? _library;
    private string _startupStatus = "输入文字，或在其他软件中划词。";

    // Lazily created on first real user interaction so silent tray residence keeps memory minimal.
    private ProbeWindow? _popup;
    private QuickTranslationPopup? _quick;
    private InlineToneBar? _toneBar;
    private HttpClient? _http;
    private HttpClient? _aiHttp;
    private TranslationClient? _translator;
    private AiSideNoteClient? _aiClient;

    private SelectionReadCoordinator? _selectionCoordinator;
    private bool _readingSelection;
    private bool _capturing;
    private bool _rewriting;
    private int _selectionGeneration;

    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ReadingLabProfile");
    private static readonly string SettingsPath = Path.Combine(DataDirectory, "hotkey.txt");
    private static readonly string CaptureSettingsPath = Path.Combine(DataDirectory, "capture-hotkey.txt");
    private static readonly string RewriteSettingsPath = Path.Combine(DataDirectory, "rewrite-hotkey.txt");
    private static readonly HotkeyGesture DefaultCaptureHotkey =
        new(System.Windows.Input.ModifierKeys.Alt | System.Windows.Input.ModifierKeys.Shift, System.Windows.Input.Key.S);
    private static readonly HotkeyGesture DefaultRewriteHotkey =
        new(System.Windows.Input.ModifierKeys.Alt, System.Windows.Input.Key.W);

    private static HotkeyGesture LoadGesture(string path, HotkeyGesture fallback)
    {
        try
        {
            if (File.Exists(path) && HotkeyGesture.TryParse(File.ReadAllText(path), out var gesture))
                return gesture;
        }
        catch { /* Missing or malformed local settings use a safe default. */ }
        return fallback;
    }

    private static bool SaveGesture(string path, HotkeyGesture gesture)
    {
        string pending = path + ".new";
        try
        {
            Directory.CreateDirectory(DataDirectory);
            string text = gesture == HotkeyGesture.AltQ ? "AltQ" :
                gesture == HotkeyGesture.CtrlAltT ? "CtrlAltT" : gesture.ToString();
            File.WriteAllText(pending, text);
            File.Move(pending, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(pending); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private static readonly Uri IconResource = new("pack://application:,,,/WTG0.SelectionProbe;component/Assets/Pangshi.ico");
    internal static System.Windows.Media.Imaging.BitmapFrame WindowIcon =>
        System.Windows.Media.Imaging.BitmapFrame.Create(IconResource);

    internal static Icon CreateTrayIcon()
    {
        using var source = GetResourceStream(IconResource).Stream;
        return new Icon(source, System.Windows.Forms.SystemInformation.SmallIconSize);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--self-check", StringComparer.Ordinal))
        {
            // Run before the mutex, global hooks, tray, settings and real library are opened.
            Shutdown(CheckStandalonePackage());
            return;
        }
        _mutex = new Mutex(true, @"Local\ReadingLab-Singleton", out _ownsMutex);
        if (!_ownsMutex)
        {
            HotkeyService.NotifyExistingInstance();
            Shutdown();
            return;
        }

        if (DistributionTerms.IsPackaged && !DistributionTerms.Accept(DataDirectory, DistributionTerms.Prompt))
        {
            Shutdown();
            return;
        }

        _hotkeys = new HotkeyService();
        _hotkeys.ActivationRequested += () => _ = Dispatcher.InvokeAsync(ActivateExistingWindow);
        _hotkeys.Start();

        OcrDiagnostics.LogPath = Path.Combine(DataDirectory, "ocr-debug.log");
        _library = new LocalLibrary(Path.Combine(DataDirectory, "library.json"));
        try { _library.Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _startupStatus = "无法读取本地记录。请检查应用数据目录中的 library.json。";
        }

        _ = _library.Drafts; // Load isolated draft records even for a tray-only launch.
        _trayIcon = CreateTrayIcon();
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "旁释 Pangshi",
            Visible = true,
            ContextMenuStrip = new System.Windows.Forms.ContextMenuStrip()
        };
        _shortcutMenu = new System.Windows.Forms.ToolStripMenuItem("划词快捷键");
        foreach (var preset in HotkeyGesture.Presets)
        {
            var choice = new System.Windows.Forms.ToolStripMenuItem(preset.ToString()) { Tag = preset };
            choice.Click += (_, _) => ChangeHotkey(preset);
            _shortcutMenu.DropDownItems.Add(choice);
        }
        _shortcutMenu.DropDownItems.Add("自定义…", null, (_, _) => PromptHotkey(HotkeySlot.Selection));
        _selectionCoordinator = new SelectionReadCoordinator(SelectionReader.Read);

        _tray.ContextMenuStrip.Items.Add("打开主窗口", null, (_, _) => OpenMain());
        _captureActionMenu = new System.Windows.Forms.ToolStripMenuItem("框选描图识字 (Alt+Shift+S)", null, (_, _) => QueueRegionCapture());
        _tray.ContextMenuStrip.Items.Add(_captureActionMenu);
        _rewriteActionMenu = new System.Windows.Forms.ToolStripMenuItem("双语写作预览 (Alt+W)", null, (_, _) => QueueInlineRewrite());
        _tray.ContextMenuStrip.Items.Add(_rewriteActionMenu);
        _tray.ContextMenuStrip.Items.Add("翻译剪贴板", null, (_, _) =>
            _ = Dispatcher.InvokeAsync(TranslateClipboardText));
        _tray.ContextMenuStrip.Items.Add("翻译剪贴板截图", null, (_, _) =>
        {
            OpenMain();
            _ = Dispatcher.InvokeAsync(() => EnsureMainWindow().ReadScreenshotAsync(translate: true));
        });
        _tray.ContextMenuStrip.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _tray.ContextMenuStrip.Items.Add("边注索引台", null, (_, _) => OpenMain(favorites: true));
        _tray.ContextMenuStrip.Items.Add("历史记录", null, (_, _) => OpenHistory());
        _tray.ContextMenuStrip.Items.Add("设置", null, (_, _) =>
        {
            _selectionGeneration++;
            _quick?.Dismiss();
            EnsureMainWindow().OpenSettings();
        });
        _tray.ContextMenuStrip.Items.Add(_shortcutMenu);
        _captureSettings = new System.Windows.Forms.ToolStripMenuItem();
        _captureSettings.Click += (_, _) => PromptHotkey(HotkeySlot.Capture);
        _tray.ContextMenuStrip.Items.Add(_captureSettings);
        _pinWindowMenu = new System.Windows.Forms.ToolStripMenuItem("主窗口置顶") { Checked = _library.PinWindow };
        _pinWindowMenu.Click += (_, _) =>
        {
            var main = EnsureMainWindow();
            if (main.SetPinWindow(!_library.PinWindow)) _pinWindowMenu.Checked = _library.PinWindow;
            else main.OpenInput();
        };
        _recordHistoryMenu = new System.Windows.Forms.ToolStripMenuItem("记录翻译历史") { Checked = _library.RecordHistory };
        _recordHistoryMenu.Click += (_, _) =>
        {
            var main = EnsureMainWindow();
            if (main.SetRecordHistory(!_library.RecordHistory)) _recordHistoryMenu.Checked = _library.RecordHistory;
            else main.OpenInput();
        };
        _tray.ContextMenuStrip.Items.Add(_pinWindowMenu);
        _tray.ContextMenuStrip.Items.Add(_recordHistoryMenu);
        _tray.ContextMenuStrip.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _tray.ContextMenuStrip.Items.Add("退出", null, (_, _) =>
        {
            _popup?.FlushInspector();
            // Inactive, already checkpointed notes remain available at next launch.
            _library.Drafts.Flush();
            var closing = (_popup?.ActiveNotes ?? []).Append(_quick?.ActiveNote)
                .Concat(_library.Drafts.Items.Where(d => !d.Durable || d.WriteFailed)).ToArray();
            if (!DraftReview.CanClose(_library, _popup, closing)) return;
            _quick?.Dismiss();
            _toneBar?.Dismiss();
            _popup?.CloseForExit();
            Shutdown();
        });
        _tray.DoubleClick += (_, _) => OpenMain();

        _hotkey = _hotkeys.Selection;
        _captureHotkey = _hotkeys.Capture;
        _rewriteHotkey = _hotkeys.Rewrite;
        _hotkey.Triggered += QueueSelectionRead;
        _captureHotkey.Triggered += QueueRegionCapture;
        _rewriteHotkey.Triggered += QueueInlineRewrite;

        _selectionConfigured = LoadGesture(SettingsPath, HotkeyGesture.AltQ);
        _captureConfigured = LoadGesture(CaptureSettingsPath, DefaultCaptureHotkey);
        _rewriteConfigured = LoadGesture(RewriteSettingsPath, DefaultRewriteHotkey);

        _hotkey.TrySet(_selectionConfigured, out _selectionHotkeyError);
        if (_captureConfigured == _hotkey.ActiveGesture)
            _captureHotkeyError = "已分配给阅读工作台的划词翻译，请换一组。";
        else _captureHotkey.TrySet(_captureConfigured, out _captureHotkeyError);

        if (_rewriteConfigured == _hotkey.ActiveGesture || _rewriteConfigured == _captureHotkey.ActiveGesture)
            _rewriteHotkeyError = "已分配给阅读工作台的其他操作，请换一组。";
        else _rewriteHotkey.TrySet(_rewriteConfigured, out _rewriteHotkeyError);

        _tripleSpace = new TripleSpaceDetector(Dispatcher);
        _tripleSpace.Triggered += QueueInlineRewrite;
        _tripleSpace.SetEnabled(_library.TripleSpaceRewrite);

        RefreshHotkeyControls();

        bool startInBackground = e.Args.Any(arg =>
            string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase));
        if (!startInBackground)
        {
            OpenMain();
        }
    }

    private static int CheckStandalonePackage()
    {
        try
        {
            var word = EnglishLexicon.FindSync("went");
            if (word?.Origin?.Lemma != "go" || string.IsNullOrEmpty(word.Phonetic) || word.Senses.Count == 0)
                return 11;
            var notices = EmbeddedLicenses.FormatBundle();
            if (!DistributionTerms.IsPackaged || !notices.Contains("© 2026 zjyyy613") ||
                EmbeddedLicenses.LoadAll().Any(item => item.Text.Length < 100) ||
                !notices.Contains("Microsoft.NETCore.App.Runtime.win-x64") ||
                !notices.Contains("Microsoft.WindowsDesktop.App.Runtime.win-x64") ||
                !notices.Contains("THIRD-PARTY-NOTICES.TXT")) return 12;

            var fixture = new LocalLibrary(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "test.json"));
            using var http = new HttpClient(new OfflineProbeHandler());
            var window = new ProbeWindow(new TranslationClient(http), fixture, "")
            {
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                using var trayIcon = CreateTrayIcon();
                if (trayIcon.Handle == IntPtr.Zero || window.Icon is null ||
                    window.WorkspaceBrand.Source is not System.Windows.Media.Imaging.BitmapSource
                        { PixelWidth: 178, PixelHeight: 185 }) return 15;
                return window.IsVisible && window.ActualWidth > 0 && window.ActualHeight > 0 &&
                    window.FindName("SourceText") is System.Windows.Controls.TextBox ? 0 : 13;
            }
            finally { window.CloseForExit(); }
        }
        catch (Exception) { return 14; }
    }

    private sealed class OfflineProbeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => throw new InvalidOperationException("Self-check must stay offline.");
    }

    private TranslationClient EnsureTranslator()
    {
        if (_translator is not null) return _translator;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            MaxResponseContentBufferSize = 1024 * 1024
        };
        _translator = new TranslationClient(_http, _library, EnsureAiClient());
        return _translator;
    }

    private AiSideNoteClient EnsureAiClient()
    {
        if (_aiClient is not null) return _aiClient;
        _aiHttp = AiSideNoteClient.CreateHttpClient();
        _aiClient = new AiSideNoteClient(_aiHttp);
        return _aiClient;
    }

    private ProbeWindow EnsureMainWindow()
    {
        if (_popup is not null) return _popup;
        _popup = new ProbeWindow(EnsureTranslator(), _library!, _startupStatus);
        _popup.OnlineDisabled += () => { _quick?.Dismiss(); _toneBar?.Dismiss(); };
        _popup.ClipboardTranslationRequested += TranslateClipboardText;
        _popup.RegionCaptureRequested += QueueRegionCapture;
        _popup.EditSelectionHotkeyRequested += () => PromptHotkey(HotkeySlot.Selection);
        _popup.EditCaptureHotkeyRequested += () => PromptHotkey(HotkeySlot.Capture);
        _popup.EditRewriteHotkeyRequested += () => PromptHotkey(HotkeySlot.Rewrite);
        _popup.PreferencesChanged += () =>
        {
            if (_pinWindowMenu is not null) _pinWindowMenu.Checked = _library!.PinWindow;
            if (_recordHistoryMenu is not null) _recordHistoryMenu.Checked = _library!.RecordHistory;
            _tripleSpace?.SetEnabled(_library!.TripleSpaceRewrite);
        };
        RefreshHotkeyControls();
        return _popup;
    }

    private QuickTranslationPopup EnsureQuickPopup()
    {
        if (_quick is not null) return _quick;
        _quick = new QuickTranslationPopup(EnsureTranslator(), _library!,
            (text, entry) => OpenMain(source: text, entry: entry, handoffStatus: _quick?.HandoffStatus, context: _quick?.HandoffContext),
            () => _popup?.RefreshLibrary(),
            aiClient: EnsureAiClient());
        _quick.ClipboardRequested += TranslateClipboardText;
        _quick.RegionCaptureRequested += QueueRegionCapture;
        _quick.TranslationHandedOff += (source, lookup, cancel) =>
        {
            OpenMain(source: source, context: _quick.HandoffContext);
            _ = EnsureMainWindow().ContinueLookupAsync(lookup, cancel);
        };
        _quick.RecognitionHandedOff += (recognition, direction, cancel) =>
        {
            OpenMain();
            _ = EnsureMainWindow().ContinueRecognitionAsync(recognition, direction, cancel);
        };
        return _quick;
    }

    private InlineToneBar EnsureToneBar()
    {
        if (_toneBar is not null) return _toneBar;
        _toneBar = new InlineToneBar();
        return _toneBar;
    }

    private string CurrentShortcutText() => _hotkey?.ActiveGesture?.ToString() ?? "未注册";

    private void TranslateClipboardText()
    {
        if (_capturing || Dispatcher.HasShutdownStarted) return;
        _selectionGeneration++;
        var result = ClipboardTextReader.ReadStable(ClipboardBackup.CurrentSequenceNumber, System.Windows.Clipboard.GetText);
        _ = EnsureQuickPopup().PresentAsync(result, _popup?.SelectedDirection ?? TranslationDirection.Auto, "剪贴板文字");
    }

    private void QueueRegionCapture()
    {
        if (_capturing || Dispatcher.HasShutdownStarted || _hotkeys?.DispatchSuspended == true) return;
        _capturing = true;
        int generation = ++_selectionGeneration;
        _ = Dispatcher.InvokeAsync(() => CaptureRegionAsync(generation));
    }

    private async Task CaptureRegionAsync(int generation)
    {
        var quick = EnsureQuickPopup();
        bool restoreMain = _popup is { IsVisible: true };
        var direction = _popup?.SelectedDirection ?? TranslationDirection.Auto;
        try
        {
            quick.Dismiss();
            if (restoreMain) _popup!.Hide();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (generation != _selectionGeneration || Dispatcher.HasShutdownStarted) return;
            var image = await RegionCaptureDialog.CaptureRegionAsync();
            if (image is null || generation != _selectionGeneration || Dispatcher.HasShutdownStarted) return;
            restoreMain = false;
            _ = quick.PresentImageAsync(image, direction);
        }
        catch (Exception ex) when (ex is Win32Exception or ExternalException or InvalidOperationException or ArgumentException)
        {
            if (generation == _selectionGeneration && !Dispatcher.HasShutdownStarted)
                _ = quick.PresentAsync(new("CAPTURE_ERROR", "无法截图。可尝试用系统截图工具。", "", 0), direction, "框选翻译");
        }
        finally
        {
            _capturing = false;
            if (restoreMain && generation == _selectionGeneration && !Dispatcher.HasShutdownStarted) _popup?.Show();
        }
    }

    private void QueueInlineRewrite()
    {
        if (_rewriting || _readingSelection || _capturing || Dispatcher.HasShutdownStarted || _hotkeys?.DispatchSuspended == true) return;
        _rewriting = true;
        var target = RewriteTarget.Current();
        _ = Dispatcher.InvokeAsync(() => RunInlineRewriteAsync(target));
    }

    private async Task RunInlineRewriteAsync(RewriteTarget target)
    {
        try
        {
            if (_library?.OnlineEnabled != true)
            {
                _tray?.ShowBalloonTip(3500, "写作预览未启动", "请先在工作台启用联网翻译。未读取输入内容。", System.Windows.Forms.ToolTipIcon.Info);
                return;
            }
            _quick?.Dismiss();
            var anchor = System.Windows.Forms.Control.MousePosition;
            _toneBar?.Dismiss();
            await SelectionReader.WaitModifiersReleaseAsync();
            target.Check();
            var selection = await _selectionCoordinator!.ReadAsync(target.Window);
            if (selection.Code != "OK" || string.IsNullOrWhiteSpace(selection.Text))
                throw new InvalidOperationException("未获取到可验证的选区。");
            var text = selection.Text;
            if (!_library.OnlineEnabled || Dispatcher.HasShutdownStarted) return;
            target.Check();
            var session = new InlineRewriteSession(text, EnsureTranslator(), _library!, EnsureAiClient());
            await EnsureToneBar().StartAsync(session, anchor, watchTarget: true);
        }
        catch (Exception)
        {
            _tray?.ShowBalloonTip(3000, "写作预览已停止", "请先选中文字并松开快捷键。不支持时请手动复制到工作台。", System.Windows.Forms.ToolTipIcon.Info);
        }
        finally
        {
            _rewriting = false;
        }
    }

    private void OpenMain(bool favorites = false, string? source = null, LibraryEntry? entry = null, string? handoffStatus = null,
        string? context = null)
    {
        _selectionGeneration++;
        _quick?.Dismiss();
        EnsureMainWindow().OpenInput(favorites, source, entry, handoffStatus, context);
    }

    private void ActivateExistingWindow()
    {
        if (Dispatcher.HasShutdownStarted) return;
        var recorder = Windows.OfType<HotkeyRecorder>().FirstOrDefault(window => window.IsVisible);
        if (recorder is not null) recorder.Activate();
        else EnsureMainWindow().ShowAndActivate();
    }

    private void OpenHistory()
    {
        _selectionGeneration++;
        _quick?.Dismiss();
        EnsureMainWindow().OpenHistory();
    }

    private void RefreshHotkeyControls()
    {
        string capture = _captureHotkey?.ActiveGesture?.ToString() ?? "未注册";
        string rewrite = _rewriteHotkey?.ActiveGesture?.ToString() ?? "未注册";
        if (_shortcutMenu is not null)
        {
            foreach (System.Windows.Forms.ToolStripMenuItem choice in _shortcutMenu.DropDownItems)
                choice.Checked = choice.Tag is HotkeyGesture gesture && _hotkey?.ActiveGesture == gesture;
            _shortcutMenu.Text = $"划词快捷键（当前：{CurrentShortcutText()}）";
            _shortcutMenu.ToolTipText = _selectionHotkeyError;
        }
        if (_captureActionMenu is not null)
            _captureActionMenu.Text = $"框选描图识字 ({capture})";
        if (_rewriteActionMenu is not null)
            _rewriteActionMenu.Text = $"双语写作预览 ({rewrite})";
        if (_captureSettings is not null)
        {
            _captureSettings.Text = $"截图快捷键（当前：{capture}）…";
            _captureSettings.ToolTipText = _captureHotkeyError;
        }
        _popup?.SetActiveHotkeys(CurrentShortcutText(), capture, _selectionHotkeyError, _captureHotkeyError, rewrite, _rewriteHotkeyError);
    }

    private void PromptHotkey(HotkeySlot slot)
    {
        if (_hotkeys is null || _hotkey is null || _captureHotkey is null || _rewriteHotkey is null || _hotkeys.DispatchSuspended) return;
        var oldSelection = _hotkey.ActiveGesture;
        var oldCapture = _captureHotkey.ActiveGesture;
        var oldRewrite = _rewriteHotkey.ActiveGesture;
        _selectionGeneration++;
        _quick?.Dismiss();
        _hotkeys.DispatchSuspended = true;
        bool saved = false;
        try
        {
            if (!_hotkey.TryDeactivate(out var error) || !_captureHotkey.TryDeactivate(out error) || !_rewriteHotkey.TryDeactivate(out error))
            {
                _popup?.ShowStatus(error);
                return;
            }
            string title = slot switch
            {
                HotkeySlot.Capture => "录制截图快捷键",
                HotkeySlot.Rewrite => "录制双语写作预览快捷键",
                _ => "录制划词快捷键"
            };
            var current = slot switch { HotkeySlot.Capture => oldCapture, HotkeySlot.Rewrite => oldRewrite, _ => oldSelection };
            var other = slot == HotkeySlot.Selection ? _captureConfigured : _selectionConfigured;
            var recorder = new HotkeyRecorder(_popup is { IsVisible: true } ? _popup : null,
                title, current, other, wanted =>
                {
                    var failure = ApplyHotkey(wanted, slot);
                    saved = failure is null;
                    return failure;
                });
            recorder.ShowDialog();
        }
        finally
        {
            if (!saved || slot != HotkeySlot.Selection) RestoreHotkey(_hotkey, oldSelection, ref _selectionHotkeyError);
            if (!saved || slot != HotkeySlot.Capture) RestoreHotkey(_captureHotkey, oldCapture, ref _captureHotkeyError);
            if (!saved || slot != HotkeySlot.Rewrite) RestoreHotkey(_rewriteHotkey, oldRewrite, ref _rewriteHotkeyError);
            _hotkeys.DispatchSuspended = false;
            RefreshHotkeyControls();
        }
    }

    private void ChangeHotkey(HotkeyGesture wanted)
    {
        if (_hotkeys?.DispatchSuspended != false) return;
        string? error = ApplyHotkey(wanted, HotkeySlot.Selection);
        RefreshHotkeyControls();
        _popup?.ShowStatus(error ?? $"划词快捷键已设置为 {wanted}。");
    }

    private string? ApplyHotkey(HotkeyGesture wanted, HotkeySlot slot)
    {
        var registration = slot switch
        {
            HotkeySlot.Capture => _captureHotkey,
            HotkeySlot.Rewrite => _rewriteHotkey,
            _ => _hotkey
        };
        if (registration is null) return "热键窗口尚未就绪。";
        bool conflict = slot switch
        {
            HotkeySlot.Selection => wanted == _captureConfigured || wanted == _rewriteConfigured,
            HotkeySlot.Capture => wanted == _selectionConfigured || wanted == _rewriteConfigured,
            HotkeySlot.Rewrite => wanted == _selectionConfigured || wanted == _captureConfigured,
            _ => false
        };
        if (conflict) return "已分配给阅读工作台的另一项操作，请换一组。";

        var previous = registration.ActiveGesture;
        if (!registration.TrySet(wanted, out var error))
        {
            if (_hotkeys?.DispatchSuspended == false && registration.ActiveGesture is null)
                SetSlotError(slot, error);
            return error;
        }
        string path = slot switch
        {
            HotkeySlot.Capture => CaptureSettingsPath,
            HotkeySlot.Rewrite => RewriteSettingsPath,
            _ => SettingsPath
        };
        if (!SaveGesture(path, wanted))
        {
            registration.TryDeactivate(out _);
            if (slot == HotkeySlot.Capture) RestoreHotkey(registration, previous, ref _captureHotkeyError);
            else if (slot == HotkeySlot.Rewrite) RestoreHotkey(registration, previous, ref _rewriteHotkeyError);
            else RestoreHotkey(registration, previous, ref _selectionHotkeyError);
            return "无法保存快捷键，请检查本地设置目录后重试。";
        }
        if (slot == HotkeySlot.Capture) { _captureConfigured = wanted; _captureHotkeyError = ""; }
        else if (slot == HotkeySlot.Rewrite) { _rewriteConfigured = wanted; _rewriteHotkeyError = ""; }
        else { _selectionConfigured = wanted; _selectionHotkeyError = ""; }
        return null;
    }

    private void SetSlotError(HotkeySlot slot, string error)
    {
        if (slot == HotkeySlot.Capture) _captureHotkeyError = error;
        else if (slot == HotkeySlot.Rewrite) _rewriteHotkeyError = error;
        else _selectionHotkeyError = error;
    }

    private static void RestoreHotkey(HotkeyService.Registration registration, HotkeyGesture? previous, ref string status)
    {
        if (previous is { } old && registration.ActiveGesture != old && !registration.TrySet(old, out status))
            status = "原快捷键未能恢复。请重新录制。 " + status;
    }

    internal virtual IntPtr SelectionForeground => SelectionReader.GetForegroundWindow();

    private void QueueSelectionRead()
    {
        if (_readingSelection || _rewriting || _capturing || Dispatcher.HasShutdownStarted) return;
        _readingSelection = true;
        var foreground = SelectionForeground;
        int generation = ++_selectionGeneration;
        _ = Dispatcher.InvokeAsync(() => ReadSelectionAsync(foreground, generation));
    }

    private async Task ReadSelectionAsync(IntPtr foreground, int generation)
    {
        try
        {
            _quick?.Dismiss();
            var direction = _popup?.SelectedDirection ?? TranslationDirection.Auto;
            var result = await _selectionCoordinator!.ReadAsync(foreground);
            if (generation == _selectionGeneration && !Dispatcher.HasShutdownStarted && SelectionForeground == foreground)
                _ = EnsureQuickPopup().PresentAsync(result, direction);
        }
        catch (Exception ex)
        {
            if (generation == _selectionGeneration && !Dispatcher.HasShutdownStarted && SelectionForeground == foreground)
                _ = EnsureQuickPopup().PresentAsync(new("ERROR", ex.GetType().Name, "", 0), TranslationDirection.Auto);
        }
        finally
        {
            _readingSelection = false;
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (_library is not null && !_library.Drafts.Flush())
            e.Cancel = !DraftReview.CanClose(_library, _popup, _library.Drafts.Items.ToArray());
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _library?.Drafts.Flush();
        _tripleSpace?.Dispose();
        _toneBar?.Dismiss();
        _quick?.Release();
        _hotkeys?.Dispose();
        _http?.Dispose();
        _aiHttp?.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
        }
        _trayIcon?.Dispose();
        if (_ownsMutex) _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
