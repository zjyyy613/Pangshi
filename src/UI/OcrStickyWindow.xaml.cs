using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using WTG0.SelectionProbe.Core;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace WTG0.SelectionProbe.UI;

public partial class OcrStickyWindow : Window
{
    private BitmapSource? _image;
    private readonly List<OcrWordBox> _words = [];
    private readonly List<Rectangle> _wordRects = [];
    private readonly HashSet<int> _selectedIndices = [];
    private int _hoveredIndex = -1;
    private Point? _dragStart;
    private bool _imageMode;

    public bool IsBitmapReleased => _image is null && SourceImage.Source is null;
    internal bool HasCleanRestingOverlay => _wordRects.All(r => Equals(r.Stroke, Brushes.Transparent) && Equals(r.Fill, Brushes.Transparent));

    public OcrStickyWindow(BitmapSource image, OcrRichResult ocrResult, string translation)
    {
        InitializeComponent();
        _image = image;
        SourceImage.Source = image;
        StickySourceBox.Text = ocrResult.Text;
        StickyTranslationBox.Text = translation;

        double w = Math.Max(1, ocrResult.ImageWidth > 0 ? ocrResult.ImageWidth : image.PixelWidth);
        double h = Math.Max(1, ocrResult.ImageHeight > 0 ? ocrResult.ImageHeight : image.PixelHeight);
        ImageStage.Width = w;
        ImageStage.Height = h;
        SourceImage.Width = w;
        SourceImage.Height = h;
        OverlayCanvas.Width = w;
        OverlayCanvas.Height = h;

        BuildWordOverlays(ocrResult);
        SetViewMode(imageMode: false);
        Opacity = OpacitySlider.Value;
    }

    private void BuildWordOverlays(OcrRichResult ocrResult)
    {
        _words.Clear();
        _wordRects.Clear();
        foreach (var word in ocrResult.AllWords)
        {
            _words.Add(word);
            var rect = new Rectangle
            {
                Width = Math.Max(4, word.Bounds.Width),
                Height = Math.Max(4, word.Bounds.Height),
                Fill = Brushes.Transparent,
                Stroke = Brushes.Transparent,
                StrokeThickness = 1.0,
                RadiusX = 2,
                RadiusY = 2,
                ToolTip = word.Text,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, word.Bounds.X);
            Canvas.SetTop(rect, word.Bounds.Y);
            OverlayCanvas.Children.Add(rect);
            _wordRects.Add(rect);
        }
        System.Windows.Controls.Panel.SetZIndex(DragSelectionRect, 100);
    }

    public void SetViewMode(bool imageMode)
    {
        _imageMode = imageMode;
        TextViewPanel.Visibility = imageMode ? Visibility.Collapsed : Visibility.Visible;
        ImageViewPanel.Visibility = imageMode ? Visibility.Visible : Visibility.Collapsed;
        TextActions.Visibility = imageMode ? Visibility.Collapsed : Visibility.Visible;
        ImageActions.Visibility = imageMode ? Visibility.Visible : Visibility.Collapsed;
        StyleModeButton(ModeCompareBtn, !imageMode);
        StyleModeButton(ModeImageBtn, imageMode);
        StickyStatusText.Text = imageMode
            ? (_words.Count > 0 ? $"识别到 {_words.Count} 个词热区 · 点击或框选即复制纯文本" : "当前截图未检测到可交互文字坐标")
            : "拖拽顶栏可移动 · 调节右上滑块可透视底图";
    }

    public void SetStickyOpacity(double value)
    {
        double clamped = Math.Clamp(value, 0.45, 0.98);
        OpacitySlider.Value = clamped;
        Opacity = clamped;
        OpacityPercentText.Text = $"{Math.Round(clamped * 100):0}%";
    }

    public string SelectRegionAndJoin(Rect region)
    {
        _selectedIndices.Clear();
        for (int i = 0; i < _words.Count; i++)
        {
            if (_words[i].Bounds.IntersectsWith(region))
                _selectedIndices.Add(i);
        }
        RefreshWordHighlights();
        return GetSelectedText();
    }

    public string GetSelectedText() =>
        OcrTextSelector.JoinSelectedWords(_selectedIndices.Select(i => _words[i]));

    private void RefreshWordHighlights()
    {
        var selectedFill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(46, 24, 24, 27));
        var selectedStroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(153, 24, 24, 27));
        var hoverStroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(100, 24, 24, 27));
        for (int i = 0; i < _wordRects.Count; i++)
        {
            bool sel = _selectedIndices.Contains(i);
            bool hov = i == _hoveredIndex;
            _wordRects[i].Fill = sel ? selectedFill : Brushes.Transparent;
            _wordRects[i].Stroke = sel ? selectedStroke : hov ? hoverStroke : Brushes.Transparent;
            _wordRects[i].StrokeThickness = sel ? 1.4 : 0.9;
        }
    }

    private void Overlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(OverlayCanvas);
        OverlayCanvas.CaptureMouse();
        DragSelectionRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(DragSelectionRect, _dragStart.Value.X);
        Canvas.SetTop(DragSelectionRect, _dragStart.Value.Y);
        DragSelectionRect.Width = 0;
        DragSelectionRect.Height = 0;
    }

    private void Overlay_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var current = e.GetPosition(OverlayCanvas);
        if (_dragStart is { } start)
        {
            var rect = new Rect(start, current);
            Canvas.SetLeft(DragSelectionRect, rect.X);
            Canvas.SetTop(DragSelectionRect, rect.Y);
            DragSelectionRect.Width = rect.Width;
            DragSelectionRect.Height = rect.Height;
            return;
        }
        int nextHover = -1;
        for (int i = 0; i < _words.Count; i++)
        {
            if (_words[i].Bounds.Contains(current)) { nextHover = i; break; }
        }
        if (nextHover != _hoveredIndex)
        {
            _hoveredIndex = nextHover;
            RefreshWordHighlights();
        }
    }

    private void Overlay_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_hoveredIndex == -1) return;
        _hoveredIndex = -1;
        RefreshWordHighlights();
    }

    private void Overlay_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is not { } start) return;
        OverlayCanvas.ReleaseMouseCapture();
        DragSelectionRect.Visibility = Visibility.Collapsed;
        var end = e.GetPosition(OverlayCanvas);
        _dragStart = null;

        var rect = new Rect(start, end);
        if (rect.Width < 4 && rect.Height < 4)
            rect = new Rect(end.X - 2, end.Y - 2, 4, 4);

        string text = SelectRegionAndJoin(rect);
        if (text.Length > 0) CopySafe(text, $"已复制选中文字（{_selectedIndices.Count} 词）：{text}");
        else StickyStatusText.Text = "未命中文字区域，可拖框选择多个词";
    }

    private void StyleModeButton(System.Windows.Controls.Button btn, bool active)
    {
        if (active)
        {
            btn.Background = (Brush)FindResource("HeadingInk");
            btn.BorderBrush = Brushes.Transparent;
            btn.Foreground = Brushes.White;
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.BorderBrush = Brushes.Transparent;
            btn.Foreground = (Brush)FindResource("MutedInk");
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityPercentText is null) return;
        Opacity = e.NewValue;
        OpacityPercentText.Text = $"{Math.Round(e.NewValue * 100):0}%";
    }

    private void ModeCompare_Click(object sender, RoutedEventArgs e) => SetViewMode(imageMode: false);
    private void ModeImage_Click(object sender, RoutedEventArgs e) => SetViewMode(imageMode: true);
    private void CopySource_Click(object sender, RoutedEventArgs e) => CopySafe(StickySourceBox.Text, "已复制识别原文");
    private void CopyTranslation_Click(object sender, RoutedEventArgs e) => CopySafe(StickyTranslationBox.Text, "已复制译文");

    private void CopySelectedWords_Click(object sender, RoutedEventArgs e)
    {
        string text = GetSelectedText();
        if (text.Length > 0) CopySafe(text, $"已复制选中文字：{text}");
        else StickyStatusText.Text = "请先在原图上点击或框选文字";
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectedIndices.Clear();
        RefreshWordHighlights();
        StickyStatusText.Text = "已清除选区";
    }

    private void CopySafe(string text, string successMessage)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            StickyStatusText.Text = successMessage;
        }
        catch (ExternalException)
        {
            StickyStatusText.Text = "剪贴板暂不可用，请重试";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
    }

    protected override void OnClosed(EventArgs e)
    {
        SourceImage.Source = null;
        _image = null;
        _words.Clear();
        _wordRects.Clear();
        _selectedIndices.Clear();
        OverlayCanvas.Children.Clear();
        base.OnClosed(e);
    }
}
